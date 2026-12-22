// Newer versions of the player's auras from Wago, for EldoUI to show in the game.
//
// An addon cannot reach the internet, so the two share the work through files:
//   WTF\Account\ACCOUNT\SavedVariables\EldoUI_AuraUpdates.lua   the game's list: Wago addresses and installed versions
//   Interface\AddOns\EldoUI_AuraUpdates\Data.lua                the answer: newer versions, read at login or /reload
// The updater reads only that list, asks Wago's two public calls about it, and writes only that one file. Nothing
// is installed here: the player sees each update in the game and accepts it there. Wago publishes no checksum, so
// the answer is treated as untrusted text: checked, limited in size, and written so it can never become code.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace EldoUI.Updater.Core
{
	public enum AuraOutcome
	{
		/// <summary>The player has not turned this on, or turned it off during the check.</summary>
		Off,
		/// <summary>The installed EldoUI has no aura updates folder.</summary>
		NoAddon,
		/// <summary>The game's list has no aura with a Wago address yet.</summary>
		NoAuras,
		Checked,
		/// <summary>Wago asks to wait. The last answer stays.</summary>
		RateLimited,
		Offline,
		Failed,
	}

	public sealed class AuraResult
	{
		public AuraOutcome Outcome;
		/// <summary>How many auras the game's list holds.</summary>
		public int Auras;
		/// <summary>How many of them have a newer version waiting in the game.</summary>
		public int Updates;
		/// <summary>How many of those were not there after the check before.</summary>
		public int Fresh;
		public string Error;
	}

	/// <summary>A newer version of one aura, as Wago describes it.</summary>
	public sealed class AuraUpdate
	{
		/// <summary>The aura's address as the game's list has it: the last part of its wago.io link.</summary>
		public string Address;
		/// <summary>Wago's own id of the aura.</summary>
		public string Id;
		public int Version;
		public string VersionText;
		public string Name;
		public string Author;
		public string Note;
		public string Encoded;
	}

	/// <summary>What the game saved: every aura with its installed version, and what tells one list from the next.</summary>
	public sealed class AuraList
	{
		public readonly SortedDictionary<string, int> Auras = new SortedDictionary<string, int>(StringComparer.Ordinal);
		/// <summary>When the player last asked for a check in the game.</summary>
		public double Asked;
		/// <summary>A list is there but could not be read.</summary>
		public bool Unreadable;

		public string Fingerprint
		{
			get
			{
				return Asked.ToString("R", CultureInfo.InvariantCulture) + "|"
					+ string.Join("|", Auras.Select(a => a.Key + "=" + a.Value.ToString(CultureInfo.InvariantCulture)));
			}
		}
	}

	public sealed class AuraUpdates
	{
		public const string Folder = "EldoUI_AuraUpdates";
		public const string DataFile = "Data.lua";
		public const string SavedName = "EldoUI_AuraUpdatesDB";
		public const string DataName = "EldoUI_AuraUpdatesData";
		public const int Format = 1;
		/// <summary>Wago reads at most this many addresses in one request.</summary>
		public const int MaxPerRequest = 200;
		public const int MaxAuras = 2000;
		public const int MaxAuraBytes = 4 * 1024 * 1024;
		public const int MaxDataChars = 16 * 1024 * 1024;
		const int MaxListBytes = 1024 * 1024;
		const int MaxAnswerBytes = 16 * 1024 * 1024;
		const int MaxRequestLength = 6000;
		const string CheckUrl = "https://data.wago.io/api/check?ids=";
		const string RawUrl = "https://data.wago.io/api/raw/encoded?id=";
		static readonly TimeSpan BetweenAsks = TimeSpan.FromMinutes(1);
		// Wago allows no space, %, #, /, \, < or > in an address; the rest would change the request.
		static readonly Regex Address = new Regex(@"\A[^\s%#/\\<>,?&=+""'\x00-\x1f\x7f]{1,128}\z", RegexOptions.CultureInvariant);
		static readonly Regex AuraString = new Regex(@"\A!(?:WA|FA):2![A-Za-z0-9()]+\z", RegexOptions.CultureInvariant);

		readonly IWagoWeb _web;
		readonly string _statePath;
		readonly Action<string> _log;
		readonly Func<DateTime> _now;
		readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
		// The last complete answer, kept on disk: it is written again after an EldoUI install, and a string is fetched once.
		List<AuraUpdate> _updates = new List<AuraUpdate>();
		DateTime? _checked;
		// Strings fetched by a check that then had to stop, for the next one.
		readonly Dictionary<string, AuraUpdate> _fetched = new Dictionary<string, AuraUpdate>(StringComparer.Ordinal);
		string _seenFile, _askedList;
		DateTime _askedAt = DateTime.MinValue;

		public AuraUpdates(IWagoWeb web, string statePath, Action<string> log, Func<DateTime> now = null)
		{
			_web = web;
			_statePath = statePath;
			_log = log ?? (_ => { });
			_now = now ?? (() => DateTime.UtcNow);
			LoadState();
		}

		public bool Busy { get { return _gate.CurrentCount == 0; } }
		/// <summary>The last check's result, or null before the first.</summary>
		public AuraResult Last { get; private set; }

		/// <summary>True for a string the game can import as an aura, and nothing else in it.</summary>
		public static bool IsAuraString(string text)
		{
			return text != null && text.Length <= MaxAuraBytes && AuraString.IsMatch(text);
		}

		public static bool IsAddress(string text)
		{
			return text != null && Address.IsMatch(text);
		}

		/// <summary>True when the installed EldoUI can show aura updates.</summary>
		public static bool HasAddon(string addOnsDir)
		{
			return !string.IsNullOrEmpty(addOnsDir) && File.Exists(Path.Combine(addOnsDir, Folder, Folder + ".toc"));
		}

		// ---- the game's list -------------------------------------------------------------------------------

		static List<string> ListFiles(string addOnsDir)
		{
			var files = new List<string>();
			string game = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(addOnsDir).TrimEnd('\\', '/')));
			string accounts = game == null ? null : Path.Combine(game, "WTF", "Account");
			if (accounts == null || !Directory.Exists(accounts)) return files;
			foreach (string account in Directory.GetDirectories(accounts).OrderBy(d => d, StringComparer.Ordinal))
			{
				string file = Path.Combine(account, "SavedVariables", Folder + ".lua");
				if (File.Exists(file)) files.Add(file);
			}
			return files;
		}

		/// <summary>
		/// The lists of every account on this PC as one; an aura two accounts have counts with its older version, so
		/// both get the update. A list that cannot be read is left out and noted.
		/// </summary>
		public static AuraList ReadList(string addOnsDir)
		{
			var list = new AuraList();
			List<string> files;
			try { files = ListFiles(addOnsDir); }
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { list.Unreadable = true; return list; }
			foreach (string file in files)
			{
				try { Read(file, list); }
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException) { list.Unreadable = true; }
			}
			return list;
		}

		static void Read(string file, AuraList list)
		{
			string text;
			// The game may be writing it: share everything, and take a half-written file as unreadable.
			using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				if (src.Length > MaxListBytes) throw new FormatException("The aura list is too large.");
				using (var reader = new StreamReader(src, Encoding.UTF8)) text = reader.ReadToEnd();
			}
			object value;
			if (!LuaData.Parse(text).TryGetValue(SavedName, out value) || value == null) return;
			var saved = value as Dictionary<string, object>;
			if (saved == null || saved.Num("format") != Format) throw new FormatException("The aura list has another format.");
			list.Asked = Math.Max(list.Asked, saved.Num("check"));
			foreach (var aura in saved.Obj("auras") ?? new Dictionary<string, object>())
			{
				int version, other;
				if (!IsAddress(aura.Key) || !Whole(aura.Value, out version)) continue;
				if (list.Auras.TryGetValue(aura.Key, out other)) list.Auras[aura.Key] = Math.Min(other, version);
				else if (list.Auras.Count < MaxAuras) list.Auras[aura.Key] = version;
			}
		}

		static bool Whole(object value, out int number)
		{
			number = 0;
			if (!(value is double)) return false;
			double d = (double)value;
			if (!(d >= 0 && d <= int.MaxValue) || d != Math.Floor(d)) return false;
			number = (int)d;
			return true;
		}

		/// <summary>
		/// True when the game saved a list that Wago was not asked about yet, at most once a minute. Cheap enough to
		/// call every few seconds: a file is only read again after it changed.
		/// </summary>
		public bool ListChanged(Settings settings)
		{
			if (!settings.AuraUpdates || Busy || _now() - _askedAt < BetweenAsks || !HasAddon(settings.AddOnsDir)) return false;
			string seen = Stamp(settings.AddOnsDir);
			if (seen == null || seen == _seenFile) return false;
			_seenFile = seen;
			var list = ReadList(settings.AddOnsDir);
			return !(list.Unreadable && list.Auras.Count == 0) && list.Fingerprint != (_askedList ?? new AuraList().Fingerprint);
		}

		static string Stamp(string addOnsDir)
		{
			try
			{
				return string.Join("|", ListFiles(addOnsDir).Select(f => new FileInfo(f))
					.Select(f => f.FullName + ":" + f.Length + ":" + f.LastWriteTimeUtc.Ticks));
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
		}

		// ---- the check -------------------------------------------------------------------------------------

		/// <summary>
		/// Asks Wago about every aura in the game's list and writes the newer versions where EldoUI reads them. On any
		/// failure the last answer stays as it is. Throws only when cancelled.
		/// </summary>
		public async Task<AuraResult> CheckAsync(Settings settings, CancellationToken ct)
		{
			await _gate.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				var r = new AuraResult();
				string addOns = settings.AddOnsDir;
				try
				{
					await CheckAsync(settings, addOns, r, ct).ConfigureAwait(false);
				}
				catch (WebFailure ex)
				{
					r.Outcome = ex.Kind == WebFailureKind.RateLimited ? AuraOutcome.RateLimited
						: ex.Kind == WebFailureKind.Offline ? AuraOutcome.Offline : AuraOutcome.Failed;
					r.Error = ex.Message;
				}
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException)
				{
					r.Outcome = AuraOutcome.Failed;
					r.Error = ex.Message;
				}
				if (r.Error != null)
				{
					_log("Aura updates not checked: " + r.Error);
					// EldoUI may have been installed meanwhile, with an empty file.
					Restore(settings, addOns);
				}
				return Last = r;
			}
			finally { _gate.Release(); }
		}

		async Task CheckAsync(Settings settings, string addOns, AuraResult r, CancellationToken ct)
		{
			if (!settings.AuraUpdates) { r.Outcome = AuraOutcome.Off; return; }
			if (!HasAddon(addOns)) { r.Outcome = AuraOutcome.NoAddon; return; }
			Restore(settings, addOns);
			_askedAt = _now();
			_seenFile = Stamp(addOns);
			var list = ReadList(addOns);
			if (list.Unreadable) _log("An aura list could not be read; it is left out");
			if (list.Unreadable && list.Auras.Count == 0) throw new FormatException("The game's aura list could not be read.");
			_askedList = list.Fingerprint;
			r.Auras = list.Auras.Count;
			var found = new List<AuraUpdate>();
			foreach (var batch in Batches(list.Auras.Keys))
			{
				string body = await _web.GetWagoAsync(CheckUrl + string.Join(",", batch.Select(Uri.EscapeDataString)), MaxAnswerBytes, ct).ConfigureAwait(false);
				found.AddRange(ReadAnswer(body, batch).Where(u => u.Version > list.Auras[u.Address]));
			}
			var updates = new List<AuraUpdate>();
			foreach (var update in found.OrderBy(u => u.Address, StringComparer.Ordinal))
			{
				var ready = await FetchAsync(update, list.Auras[update.Address], ct).ConfigureAwait(false);
				if (ready != null) updates.Add(ready);
			}
			int left;
			DateTime at = _now();
			string data = Render(updates, at, out left);
			if (left > 0)
			{
				_log(left + " aura updates left out: the file would be too large");
				updates.RemoveRange(updates.Count - left, left);
			}
			lock (AddonInstaller.FolderLock)
			{
				// Turned off, or another game folder chosen, while Wago was asked.
				if (!settings.AuraUpdates || settings.AddOnsDir != addOns) { r.Outcome = AuraOutcome.Off; return; }
				if (!HasAddon(addOns)) { r.Outcome = AuraOutcome.NoAddon; return; }
				WriteData(addOns, data);
				r.Fresh = updates.Count(u => !_updates.Any(o => Same(o, u)));
				_updates = updates;
				_checked = at;
				_fetched.Clear();
				SaveState();
			}
			r.Updates = updates.Count;
			r.Outcome = list.Auras.Count == 0 ? AuraOutcome.NoAuras : AuraOutcome.Checked;
			_log("Asked Wago about " + r.Auras + " auras: " + r.Updates + " have a newer version");
		}

		static bool Same(AuraUpdate a, AuraUpdate b)
		{
			return a.Address == b.Address && a.Id == b.Id && a.Version == b.Version;
		}

		/// <summary>The addresses in requests of at most 200 each, and no longer than a server takes.</summary>
		static IEnumerable<List<string>> Batches(IEnumerable<string> addresses)
		{
			var batch = new List<string>();
			int length = 0;
			foreach (string a in addresses)
			{
				int size = Uri.EscapeDataString(a).Length + 1;
				if (batch.Count > 0 && (batch.Count == MaxPerRequest || length + size > MaxRequestLength))
				{
					yield return batch;
					batch = new List<string>();
					length = 0;
				}
				batch.Add(a);
				length += size;
			}
			if (batch.Count > 0) yield return batch;
		}

		/// <summary>
		/// Wago's answer for the auras asked about, without their strings. Anything that is not an aura that was asked
		/// about is left out. Throws FormatException when the answer is not a list.
		/// </summary>
		public static List<AuraUpdate> ReadAnswer(string body, ICollection<string> asked)
		{
			var items = Json.Parse(body) as List<object>;
			if (items == null) throw new FormatException("Wago's answer is not a list.");
			var found = new Dictionary<string, AuraUpdate>(StringComparer.Ordinal);
			foreach (var item in items.OfType<Dictionary<string, object>>())
			{
				string id = item.Str("_id"), slug = item.Str("slug");
				object raw;
				int version;
				if (!IsAddress(id) || item.Str("type") != "WEAKAURA" || item.Bool("encrypted")
					|| !item.TryGetValue("version", out raw) || !Whole(raw, out version)) continue;
				var note = item.Obj("changelog");
				foreach (string address in new[] { slug, id }.Where(a => a != null && asked.Contains(a)).Distinct())
				{
					AuraUpdate other;
					if (found.TryGetValue(address, out other) && other.Version >= version) continue;
					found[address] = new AuraUpdate
					{
						Address = address,
						Id = id,
						Version = version,
						VersionText = Line(item.Str("versionString"), 40),
						Name = Line(item.Str("name"), 200),
						Author = Line(item.Str("username"), 100),
						Note = AuraNote.Plain(note.Str("text"), note.Str("format")),
					};
				}
			}
			return found.Values.ToList();
		}

		static string Line(string text, int max)
		{
			return AuraNote.Clean(text, max).Replace('\n', ' ');
		}

		/// <summary>
		/// The update with its string: from the last check when the version is the same, else from Wago. When Wago does
		/// not give out a usable string, the update known before (if the player still needs it), or null.
		/// </summary>
		async Task<AuraUpdate> FetchAsync(AuraUpdate update, int installed, CancellationToken ct)
		{
			AuraUpdate have;
			string key = update.Id + "/" + update.Version.ToString(CultureInfo.InvariantCulture);
			if (!_fetched.TryGetValue(key, out have))
				have = _updates.FirstOrDefault(u => u.Id == update.Id && u.Version == update.Version);
			if (have != null)
			{
				update.Encoded = have.Encoded;
				return update;
			}
			string problem;
			try
			{
				string text = (await _web.GetWagoAsync(RawUrl + Uri.EscapeDataString(update.Id)
					+ "&version=" + update.Version.ToString(CultureInfo.InvariantCulture), MaxAuraBytes, ct).ConfigureAwait(false)).Trim();
				if (IsAuraString(text))
				{
					update.Encoded = text;
					_fetched[key] = update;
					return update;
				}
				problem = "it is not an aura string";
			}
			catch (WebFailure ex) when (ex.Kind == WebFailureKind.NotAvailable || ex.Kind == WebFailureKind.TooLarge)
			{
				problem = ex.Message;
			}
			_log("Update of aura " + update.Address + " left out: " + problem);
			return _updates.FirstOrDefault(u => u.Address == update.Address && u.Version > installed);
		}

		// ---- the file the game reads -----------------------------------------------------------------------

		/// <summary>The file EldoUI ships: no update, never checked.</summary>
		public static string RenderEmpty()
		{
			int left;
			return Render(new List<AuraUpdate>(), null, out left);
		}

		/// <summary>The updates as Lua data. The last ones are left out (and counted) when the file would be too large.</summary>
		public static string Render(IList<AuraUpdate> updates, DateTime? at, out int left)
		{
			var sb = new StringBuilder();
			sb.Append("-- Newer versions of your auras on Wago. EldoUI Updater writes this file; EldoUI shows them in the game.\n");
			sb.Append(DataName).Append(" = {\n");
			sb.Append("\t[\"format\"] = ").Append(Format.ToString(CultureInfo.InvariantCulture)).Append(",\n");
			if (at.HasValue)
				sb.Append("\t[\"checked\"] = ").Append(Unix(at.Value).ToString(CultureInfo.InvariantCulture)).Append(",\n");
			sb.Append("\t[\"auras\"] = {\n");
			left = 0;
			for (int i = 0; i < updates.Count; i++)
			{
				string one = Render(updates[i]);
				if (sb.Length + one.Length > MaxDataChars) { left = updates.Count - i; break; }
				sb.Append(one);
			}
			return sb.Append("\t},\n}\n").ToString();
		}

		static string Render(AuraUpdate u)
		{
			var sb = new StringBuilder();
			sb.Append("\t\t[").Append(LuaData.Quote(u.Address)).Append("] = {\n");
			sb.Append("\t\t\t[\"version\"] = ").Append(u.Version.ToString(CultureInfo.InvariantCulture)).Append(",\n");
			foreach (var field in new[] { Tuple.Create("versionText", u.VersionText), Tuple.Create("name", u.Name),
				Tuple.Create("author", u.Author), Tuple.Create("note", u.Note), Tuple.Create("string", u.Encoded) })
				if (!string.IsNullOrEmpty(field.Item2))
					sb.Append("\t\t\t[\"").Append(field.Item1).Append("\"] = ").Append(LuaData.Quote(field.Item2)).Append(",\n");
			return sb.Append("\t\t},\n").ToString();
		}

		static long Unix(DateTime t)
		{
			return (long)(t.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
		}

		/// <summary>Writes the file next to the old one and swaps it in. Nothing is written when it is the same already.</summary>
		static void WriteData(string addOnsDir, string data)
		{
			string path = Path.Combine(addOnsDir, Folder, DataFile);
			if (File.Exists(path) && File.ReadAllText(path) == data) return;
			string fresh = path + ".new";
			try
			{
				File.WriteAllText(fresh, data, new UTF8Encoding(false));
				if (File.Exists(path)) File.Replace(fresh, path, null);
				else File.Move(fresh, path);
			}
			catch
			{
				try { File.Delete(fresh); } catch { }
				throw;
			}
		}

		/// <summary>Puts the last answer back when an EldoUI install (or anything else) replaced the file.</summary>
		void Restore(Settings settings, string addOnsDir)
		{
			if (!_checked.HasValue) return;
			try
			{
				lock (AddonInstaller.FolderLock)
				{
					if (!settings.AuraUpdates || !HasAddon(addOnsDir)) return;
					int left;
					WriteData(addOnsDir, Render(_updates, _checked, out left));
				}
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _log("Aura updates not written: " + ex.Message); }
		}

		/// <summary>The player turned aura updates off: the game's file is empty again and nothing fetched is kept.</summary>
		public void Clear(string addOnsDir)
		{
			lock (AddonInstaller.FolderLock)
			{
				_updates = new List<AuraUpdate>();
				_checked = null;
				_seenFile = _askedList = null;
				_askedAt = DateTime.MinValue;
				Last = null;
				try
				{
					File.Delete(_statePath);
					if (HasAddon(addOnsDir)) WriteData(addOnsDir, RenderEmpty());
				}
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _log("Aura updates not cleared: " + ex.Message); }
			}
		}

		// ---- the updater's own copy ------------------------------------------------------------------------

		void LoadState()
		{
			try
			{
				if (!File.Exists(_statePath)) return;
				var o = Json.ParseObject(File.ReadAllText(_statePath, Encoding.UTF8));
				DateTime at;
				if (!DateTime.TryParse(o.Str("checked"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out at)) return;
				foreach (var item in (o.Arr("auras") ?? new List<object>()).OfType<Dictionary<string, object>>())
				{
					object raw;
					int version;
					if (!IsAddress(item.Str("address")) || !IsAddress(item.Str("id")) || !IsAuraString(item.Str("string"))
						|| !item.TryGetValue("version", out raw) || !Whole(raw, out version)) continue;
					_updates.Add(new AuraUpdate
					{
						Address = item.Str("address"), Id = item.Str("id"), Version = version, VersionText = item.Str("versionText"),
						Name = item.Str("name"), Author = item.Str("author"), Note = item.Str("note"), Encoded = item.Str("string"),
					});
				}
				_checked = at;
			}
			catch
			{
				// A broken copy is fetched again.
				_updates = new List<AuraUpdate>();
			}
		}

		void SaveState()
		{
			var auras = _updates.Select(u => (object)new Dictionary<string, object>
			{
				{ "address", u.Address }, { "id", u.Id }, { "version", u.Version }, { "versionText", u.VersionText },
				{ "name", u.Name }, { "author", u.Author }, { "note", u.Note }, { "string", u.Encoded },
			}).ToList();
			var o = new Dictionary<string, object>
			{
				{ "checked", _checked.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) },
				{ "auras", auras },
			};
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(_statePath));
				string fresh = _statePath + ".tmp";
				File.WriteAllText(fresh, Json.Write(o), new UTF8Encoding(false));
				if (File.Exists(_statePath)) File.Replace(fresh, _statePath, null);
				else File.Move(fresh, _statePath);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _log("Aura updates not kept: " + ex.Message); }
		}
	}

	/// <summary>An author's change note as plain text: the game shows no web markup.</summary>
	public static class AuraNote
	{
		const int MaxNote = 4000;
		static readonly Regex BbTag = new Regex(@"\[/?[A-Za-z*][A-Za-z0-9]{0,15}(?:=[^\[\]\n]{0,500})?\]", RegexOptions.CultureInvariant);
		static readonly Regex MdLink = new Regex(@"!?\[([^\[\]\n]{0,500})\]\([^()\n]{0,500}\)", RegexOptions.CultureInvariant);
		static readonly Regex MdMark = new Regex(@"^[ \t]{0,3}(?:#{1,6}|>)[ \t]+|\*\*|__|~~|`{1,3}", RegexOptions.CultureInvariant | RegexOptions.Multiline);

		public static string Plain(string text, string format)
		{
			string s = Clean(text, MaxNote * 4);
			if (format == "bbcode") s = BbTag.Replace(s, "");
			else if (format == "markdown") s = MdMark.Replace(MdLink.Replace(s, "$1"), "");
			return Clean(s, MaxNote);
		}

		/// <summary>Without control characters (line breaks stay), trimmed, and at most max characters long.</summary>
		public static string Clean(string text, int max)
		{
			if (string.IsNullOrEmpty(text)) return "";
			var sb = new StringBuilder(Math.Min(text.Length, max));
			foreach (char c in text.Replace("\r\n", "\n").Replace('\r', '\n').Trim())
			{
				if (sb.Length == max) break;
				if (c == '\t') sb.Append(' ');
				else if (c == '\n' || !char.IsControl(c)) sb.Append(c);
			}
			// Never half of a character that takes two.
			if (sb.Length > 0 && char.IsHighSurrogate(sb[sb.Length - 1])) sb.Length--;
			return sb.ToString();
		}
	}
}
