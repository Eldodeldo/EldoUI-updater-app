// HTTPS to GitHub's public API and release downloads, and the public version APIs of WoWInterface and TukUI for
// addons the player added from them. When the player turned aura updates on, also Wago's public calls for them.
// No account and no token: only public data.
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace EldoUI.Updater.Core
{
	public interface IWeb
	{
		/// <summary>The body of a GitHub API answer, or null when it has not changed since the last call (ETag).</summary>
		Task<string> GetApiAsync(string url, CancellationToken ct);
		/// <summary>Downloads a file and returns its lower-case hex SHA-256.</summary>
		Task<string> DownloadAsync(string url, string targetPath, long maxBytes, CancellationToken ct);
	}

	public interface IWagoWeb
	{
		/// <summary>The body of an answer from one of Wago's two calls for aura updates, at most maxBytes long.</summary>
		Task<string> GetWagoAsync(string url, int maxBytes, CancellationToken ct);
	}

	public sealed class Web : IWeb, IWagoWeb, IDisposable
	{
		const int MaxWagoRedirects = 3;
		static readonly TimeSpan WagoTimeout = TimeSpan.FromSeconds(60);
		readonly HttpClient _http;
		// Wago's answers: redirects are checked one by one, and no cookie is kept or sent.
		readonly HttpClient _wago;
		readonly System.Collections.Generic.Dictionary<string, Tuple<string, string>> _etags =
			new System.Collections.Generic.Dictionary<string, Tuple<string, string>>();

		/// <summary>wago: what answers the requests to Wago instead of the network, for the tests.</summary>
		public Web(string userAgent, HttpMessageHandler wago = null)
		{
			// .NET Framework picks the TLS versions Windows offers; make sure TLS 1.2 is among them.
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
			var handler = new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
			_http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
			_http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
			_wago = new HttpClient(wago ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { Timeout = WagoTimeout };
			_wago.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
		}

		/// <summary>
		/// The only APIs the app asks: GitHub's, WoWInterface's and TukUI's addon version lists, and Wago's two calls
		/// for aura updates.
		/// </summary>
		public static bool IsAllowedApi(string url)
		{
			Uri u;
			if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || u.UserInfo.Length > 0) return false;
			return string.Equals(u.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
				|| (string.Equals(u.Host, "api.mmoui.com", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.StartsWith("/v3/game/WOW/filedetails/", StringComparison.Ordinal))
				|| (string.Equals(u.Host, "api.tukui.org", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.StartsWith("/v1/addon/", StringComparison.Ordinal))
				|| IsWago(u);
		}

		static bool IsWago(Uri u)
		{
			return string.Equals(u.Host, "data.wago.io", StringComparison.OrdinalIgnoreCase)
				&& (u.AbsolutePath == "/api/check" || u.AbsolutePath == "/api/raw/encoded");
		}

		public async Task<string> GetApiAsync(string url, CancellationToken ct)
		{
			if (!IsAllowedApi(url) || IsWago(new Uri(url))) throw new WebFailure(WebFailureKind.Other, "Refused a request to an unknown site.");
			bool github = new Uri(url).Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);
			using (var req = new HttpRequestMessage(HttpMethod.Get, url))
			{
				if (github)
				{
					req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
					req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
				}
				else req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
				Tuple<string, string> cached;
				lock (_etags) _etags.TryGetValue(url, out cached);
				// An unchanged answer (304) does not count against GitHub's hourly limit.
				if (cached != null) req.Headers.TryAddWithoutValidation("If-None-Match", cached.Item1);
				using (var res = await _http.SendAsync(req, ct).ConfigureAwait(false))
				{
					if (res.StatusCode == HttpStatusCode.NotModified && cached != null) return cached.Item2;
					string site = github ? "GitHub" : new Uri(url).Host;
					if (res.StatusCode == HttpStatusCode.NotFound) throw new WebFailure(WebFailureKind.NoRelease, "No release yet.");
					if ((int)res.StatusCode == 403 || (int)res.StatusCode == 429) throw new WebFailure(WebFailureKind.RateLimited, site + " asks to wait a while.");
					if (!res.IsSuccessStatusCode) throw new WebFailure(WebFailureKind.Other, site + " answered " + (int)res.StatusCode + ".");
					string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
					var tag = res.Headers.ETag;
					if (tag != null)
						lock (_etags) _etags[url] = Tuple.Create(tag.ToString(), body);
					return body;
				}
			}
		}

		public async Task<string> GetWagoAsync(string url, int maxBytes, CancellationToken ct)
		{
			using (var time = CancellationTokenSource.CreateLinkedTokenSource(ct))
			{
				time.CancelAfter(WagoTimeout);
				try
				{
					for (int hop = 0; hop <= MaxWagoRedirects; hop++)
					{
						// Every redirect goes through the same check, so an answer can only come from these two calls.
						if (!IsAllowedApi(url) || !IsWago(new Uri(url))) throw new WebFailure(WebFailureKind.Other, "Refused a request to an unknown site.");
						using (var res = await _wago.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, time.Token).ConfigureAwait(false))
						using (time.Token.Register(res.Dispose))
						{
							int status = (int)res.StatusCode;
							if (status >= 300 && status < 400 && res.Headers.Location != null)
							{
								url = new Uri(new Uri(url), res.Headers.Location).AbsoluteUri;
								continue;
							}
							if (status == 401 || status == 404) throw new WebFailure(WebFailureKind.NotAvailable, "Wago does not share this one (" + status + ").");
							if (status == 403 || status == 429) throw new WebFailure(WebFailureKind.RateLimited, "Wago asks to wait a while.");
							if (!res.IsSuccessStatusCode) throw new WebFailure(WebFailureKind.Other, "Wago answered " + status + ".");
							using (var src = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
								return await ReadTextAsync(src, maxBytes, time.Token).ConfigureAwait(false);
						}
					}
					throw new WebFailure(WebFailureKind.Other, "Wago sent the request around too many times.");
				}
				catch (Exception) when (ct.IsCancellationRequested)
				{
					throw new OperationCanceledException(ct);
				}
				catch (Exception ex) when (!(ex is WebFailure) && time.IsCancellationRequested && !ct.IsCancellationRequested)
				{
					throw new WebFailure(WebFailureKind.Offline, "The connection to Wago timed out.");
				}
				catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
				{
					throw new WebFailure(WebFailureKind.Offline, "No connection to Wago: " + ex.Message);
				}
			}
		}

		/// <summary>Reads a text of at most maxBytes; a longer one is refused, not cut.</summary>
		public static async Task<string> ReadTextAsync(Stream src, int maxBytes, CancellationToken ct)
		{
			using (var body = new MemoryStream())
			{
				var buf = new byte[81920];
				int n;
				while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
				{
					if (body.Length + n > maxBytes) throw new WebFailure(WebFailureKind.TooLarge, "The answer is larger than expected.");
					body.Write(buf, 0, n);
				}
				return System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
			}
		}

		public async Task<string> DownloadAsync(string url, string targetPath, long maxBytes, CancellationToken ct)
		{
			if (!Release.IsGitHubDownload(url)) throw new WebFailure(WebFailureKind.Other, "Refused a download that is not from github.com.");
			using (var res = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
			{
				if (!res.IsSuccessStatusCode) throw new WebFailure(WebFailureKind.Other, "The download answered " + (int)res.StatusCode + ".");
				using (var src = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
				using (var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
				using (var sha = SHA256.Create())
				{
					var buf = new byte[81920];
					long total = 0;
					int n;
					while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
					{
						total += n;
						if (total > maxBytes) throw new WebFailure(WebFailureKind.Other, "The download is larger than expected.");
						sha.TransformBlock(buf, 0, n, null, 0);
						await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
					}
					sha.TransformFinalBlock(new byte[0], 0, 0);
					return Hex(sha.Hash);
				}
			}
		}

		public static string Hex(byte[] bytes)
		{
			var sb = new System.Text.StringBuilder(bytes.Length * 2);
			foreach (byte b in bytes) sb.Append(b.ToString("x2"));
			return sb.ToString();
		}

		public void Dispose() { _http.Dispose(); _wago.Dispose(); }
	}

	public enum WebFailureKind { Offline, NoRelease, RateLimited, NotAvailable, TooLarge, Other }

	public sealed class WebFailure : Exception
	{
		public readonly WebFailureKind Kind;
		public WebFailure(WebFailureKind kind, string message) : base(message) { Kind = kind; }
	}
}
