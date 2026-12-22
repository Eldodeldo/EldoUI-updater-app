// Aura updates from Wago: the game's list, Wago's answers, the file the game reads, and everything refused.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EldoUI.Updater;
using EldoUI.Updater.Core;
using Xunit;

namespace EldoUI.Updater.Tests
{
	public class LuaDataTests
	{
		[Fact]
		public void ReadsTheGamesSavedSettings()
		{
			var file = LuaData.Parse("\r\nA_DB = {\r\n[\"format\"] = 1,\r\n[\"on\"] = true,\r\n[\"none\"] = nil,\r\n[\"list\"] = {\r\n\"x\", -- [1]\r\n2, -- [2]\r\nfalse,\r\n},\r\n[\"t\\\"\\\\\\110\"] = -1.5e2,\r\nplain = 'y',\r\n[3] = 4,\r\n}\r\nB_DB = nil\r\n");
			var db = (Dictionary<string, object>)file["A_DB"];
			Assert.Equal(1.0, db["format"]);
			Assert.Equal(true, db["on"]);
			Assert.Null(db["none"]);
			Assert.Empty((Dictionary<string, object>)db["list"]);
			Assert.Equal(-150.0, db["t\"\\n"]);
			Assert.Equal("y", db["plain"]);
			Assert.Null(file["B_DB"]);
		}

		[Theory]
		[InlineData("A = {")]
		[InlineData("A = { [\"x\"] = 1")]
		[InlineData("A = \"x")]
		[InlineData("A = \"x\ny\"")]
		[InlineData("A = \"\\999\"")]
		[InlineData("A = os.time()")]
		[InlineData("A = function() end")]
		[InlineData("A = [[x]]")]
		[InlineData("--[[ x ]] A = 1")]
		[InlineData("A")]
		[InlineData("A = 1-")]
		[InlineData("print(1)")]
		public void RefusesAnythingButPlainValues(string text)
		{
			Assert.Throws<FormatException>(() => LuaData.Parse(text));
		}

		[Fact]
		public void RefusesDeepNesting()
		{
			Assert.Throws<FormatException>(() => LuaData.Parse("A = " + new string('{', 5000)));
		}

		[Fact]
		public void EveryByteOutsideLettersDigitsAndSpacesIsWrittenAsANumber()
		{
			Assert.Equal("\"Az 09\\034\\093\\093\\092\\010\\0001\\195\\166\\240\\159\\152\\128\"", LuaData.Quote("Az 09\"]]\\\n\u00001æ😀"));
			var all = new string(Enumerable.Range(0, 0x250).Select(i => (char)i).ToArray());
			Assert.Matches(@"\A""(?:[A-Za-z0-9 ]|\\[0-9]{3})*""\z", LuaData.Quote(all));
		}
	}

	/// <summary>Wago from memory: metadata by address, strings by id, and every request noted.</summary>
	sealed class FakeWago : IWagoWeb
	{
		public readonly Dictionary<string, string> Items = new Dictionary<string, string>();
		public readonly Dictionary<string, string> Strings = new Dictionary<string, string>();
		public readonly List<string> Requests = new List<string>();
		public string Answer;
		public Func<string, Exception> Fail = url => null;
		public Action<string> Before = url => { };

		public int Downloads { get { return Requests.Count(r => r.Contains("/raw/encoded")); } }

		public void Add(string slug, string id, int version, string encoded = "!WA:2!abc", string more = "")
		{
			string item = "{\"_id\":\"" + id + "\",\"slug\":\"" + slug + "\",\"type\":\"WEAKAURA\",\"name\":\"Name of " + slug + "\",\"username\":\"Someone\",\"version\":"
				+ version + ",\"versionString\":\"1.0." + version + "\"" + more + "}";
			Items[slug] = item;
			Items[id] = item;
			Strings[id] = encoded;
		}

		public Task<string> GetWagoAsync(string url, int maxBytes, CancellationToken ct)
		{
			Assert.True(Web.IsAllowedApi(url));
			Requests.Add(url);
			Before(url);
			var fail = Fail(url);
			if (fail != null) throw fail;
			var u = new Uri(url);
			if (u.AbsolutePath == "/api/check")
			{
				if (Answer != null) return Task.FromResult(Answer);
				var asked = u.Query.Substring("?ids=".Length).Split(',').Select(Uri.UnescapeDataString).ToList();
				Assert.InRange(asked.Count, 1, 200);
				return Task.FromResult("[" + string.Join(",", asked.Where(Items.ContainsKey).Select(a => Items[a]).Distinct()) + "]");
			}
			string id = u.Query.Substring("?id=".Length).Split('&')[0];
			string text;
			if (!Strings.TryGetValue(id, out text)) throw new WebFailure(WebFailureKind.NotAvailable, "404");
			return Task.FromResult(text);
		}
	}

	public class AuraUpdatesTests
	{
		sealed class Game : IDisposable
		{
			public readonly TempDir Dir = new TempDir();
			public readonly FakeWago Wago = new FakeWago();
			public readonly Settings Settings;
			public readonly List<string> Log = new List<string>();
			public DateTime Now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
			public AuraUpdates Auras;

			public Game(bool addon = true)
			{
				string addOns = Path.Combine(Dir.Path, "_forever_", "Interface", "AddOns");
				Directory.CreateDirectory(addOns);
				Settings = new Settings { AddOnsDir = addOns, AuraUpdates = true };
				if (addon) InstallAddon();
				Restart();
			}

			public string StatePath { get { return Path.Combine(Dir.Path, "data", "aura-updates.json"); } }
			public string DataPath { get { return Path.Combine(Settings.AddOnsDir, AuraUpdates.Folder, AuraUpdates.DataFile); } }
			public string Data { get { return File.ReadAllText(DataPath); } }

			public void InstallAddon()
			{
				string folder = Path.Combine(Settings.AddOnsDir, AuraUpdates.Folder);
				Directory.CreateDirectory(folder);
				File.WriteAllText(Path.Combine(folder, AuraUpdates.Folder + ".toc"), "## Interface: 16001\n");
				File.WriteAllText(Path.Combine(folder, AuraUpdates.DataFile), AuraUpdates.RenderEmpty());
			}

			public void Restart() { Auras = new AuraUpdates(Wago, StatePath, Log.Add, () => Now); }

			public void Save(string text, string account = "PLAYER")
			{
				string dir = Path.Combine(Dir.Path, "_forever_", "WTF", "Account", account, "SavedVariables");
				Directory.CreateDirectory(dir);
				File.WriteAllText(Path.Combine(dir, AuraUpdates.Folder + ".lua"), text);
			}

			public void List(string account, double asked, params (string Address, int Version)[] auras)
			{
				Save("\nEldoUI_AuraUpdatesDB = {\n[\"check\"] = " + asked + ",\n[\"format\"] = 1,\n[\"auras\"] = {\n"
					+ string.Concat(auras.Select(a => "[\"" + a.Address + "\"] = " + a.Version + ",\n")) + "},\n}\n", account);
			}

			public void List(params (string Address, int Version)[] auras) { List("PLAYER", 0, auras); }

			public AuraResult Check() { return Auras.CheckAsync(Settings, CancellationToken.None).GetAwaiter().GetResult(); }

			public Dictionary<string, object> Written()
			{
				var data = LuaData.Parse(Data).Obj(AuraUpdates.DataName);
				Assert.Equal(1, data.Num("format"));
				return data.Obj("auras");
			}

			public void Dispose() { Dir.Dispose(); }
		}

		[Fact]
		public void ANewerVersionReachesTheGame()
		{
			using (var g = new Game())
			{
				g.List(("RaidAnchors", 5), ("current", 3), ("ahead", 9));
				g.Wago.Add("RaidAnchors", "id1", 6, "!WA:2!S3xd(x)", ",\"changelog\":{\"format\":\"bbcode\",\"text\":\"[b]New[/b] anchors\"}");
				g.Wago.Add("current", "id2", 3);
				g.Wago.Add("ahead", "id3", 8);
				var r = g.Check();
				Assert.Equal(AuraOutcome.Checked, r.Outcome);
				Assert.Equal((3, 1, 1), (r.Auras, r.Updates, r.Fresh));
				var aura = Assert.Single(g.Written());
				Assert.Equal("RaidAnchors", aura.Key);
				var fields = (Dictionary<string, object>)aura.Value;
				Assert.Equal(6, fields.Num("version"));
				Assert.Equal("1.0.6", fields.Str("versionText"));
				Assert.Equal("Name of RaidAnchors", fields.Str("name"));
				Assert.Equal("Someone", fields.Str("author"));
				Assert.Equal("New anchors", fields.Str("note"));
				Assert.Equal("!WA:2!S3xd(x)", fields.Str("string"));
				Assert.Equal(1797940800, LuaData.Parse(g.Data).Obj(AuraUpdates.DataName).Num("checked"));
				Assert.Equal(new[] { "https://data.wago.io/api/check?ids=RaidAnchors,ahead,current",
					"https://data.wago.io/api/raw/encoded?id=id1&version=6" }, g.Wago.Requests);
				Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(g.DataPath)).Length);
			}
		}

		[Fact]
		public void HostileTextsStayText()
		{
			using (var g = new Game())
			{
				const string evil = "\\\"]] } os.exit() --[[ \\\\\\\" \\n]=] |Hx|h \\u0000 æ";
				g.List(("aura", 1));
				g.Wago.Items["aura"] = "[]";
				g.Wago.Answer = "[{\"_id\":\"id\",\"slug\":\"aura\",\"type\":\"WEAKAURA\",\"version\":2,\"name\":\"" + evil + "\",\"username\":\"" + evil
					+ "\",\"versionString\":\"" + evil + "\",\"changelog\":{\"format\":\"\",\"text\":\"" + evil + "\"}}]";
				g.Wago.Strings["id"] = "!WA:2!abc";
				Assert.Equal(1, g.Check().Updates);
				var aura = g.Written().Obj("aura");
				Assert.StartsWith("\"]] } os.exit() --[[ \\\"  ]=] |Hx|h", aura.Str("name"));
				Assert.DoesNotContain('\0', aura.Str("note"));
				// Outside the file's own frame, only quoted letters, digits, spaces and number escapes.
				foreach (string line in g.Data.Split('\n').Skip(1).Where(l => l.Length > 0))
					Assert.Matches(@"\A(?:EldoUI_AuraUpdatesData = \{|\t*\[""(?:[A-Za-z0-9 ]|\\\d{3})*""\] = (?:\{|\d+,|""(?:[A-Za-z0-9 ]|\\\d{3})*"",)|\t*\},?)\z", line);
			}
		}

		[Theory]
		[InlineData("")]
		[InlineData("abc")]
		[InlineData("!WA:2!")]
		[InlineData("!WA:1!abc")]
		[InlineData("!PLATER:2!abc")]
		[InlineData("!WA:2!abc\" evil")]
		[InlineData("!WA:2!abc\ndef")]
		[InlineData("<html>!WA:2!abc</html>")]
		public void AStringThatIsNoAuraIsLeftOut(string encoded)
		{
			using (var g = new Game())
			{
				g.List(("aura", 1), ("good", 1));
				g.Wago.Add("aura", "id1", 2, encoded);
				g.Wago.Add("good", "id2", 2, "!FA:2!abc()\n");
				Assert.Equal(1, g.Check().Updates);
				Assert.Equal("!FA:2!abc()", g.Written().Obj("good").Str("string"));
				Assert.False(g.Written().ContainsKey("aura"));
			}
		}

		[Theory]
		[InlineData("")]
		[InlineData("<html></html>")]
		[InlineData("{\"error\":\"bad\"}")]
		[InlineData("[{\"_id\":")]
		[InlineData("null")]
		public void ABrokenAnswerChangesNothing(string answer)
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				string before = g.Data;
				g.Now = g.Now.AddHours(3);
				g.Wago.Answer = answer;
				Assert.Equal(AuraOutcome.Failed, g.Check().Outcome);
				Assert.Equal(before, g.Data);
			}
		}

		[Theory]
		[InlineData(WebFailureKind.RateLimited, AuraOutcome.RateLimited)]
		[InlineData(WebFailureKind.Offline, AuraOutcome.Offline)]
		[InlineData(WebFailureKind.TooLarge, AuraOutcome.Failed)]
		[InlineData(WebFailureKind.Other, AuraOutcome.Failed)]
		public void AFailedCheckKeepsTheFileAndTheNextOneGoesOn(WebFailureKind kind, AuraOutcome outcome)
		{
			using (var g = new Game())
			{
				g.List(("a", 1), ("b", 1));
				g.Wago.Add("a", "idA", 2);
				string empty = g.Data;
				g.Wago.Add("b", "idB", 2);
				// The first string arrives, then Wago stops answering.
				g.Wago.Fail = url => url.Contains("id=idB") || (kind == WebFailureKind.TooLarge && url.Contains("/check")) ? new WebFailure(kind, "no") : null;
				Assert.Equal(outcome, g.Check().Outcome);
				Assert.Equal(empty, g.Data);
				g.Wago.Fail = url => null;
				g.Wago.Requests.Clear();
				Assert.Equal(2, g.Check().Updates);
				Assert.Equal(kind == WebFailureKind.TooLarge ? 2 : 1, g.Wago.Downloads);
			}
		}

		[Fact]
		public void AnUpdateWagoNoLongerGivesOutKeepsTheOneBefore()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				g.Wago.Add("aura", "id1", 3, "broken");
				Assert.Equal((1, 0), (g.Check().Updates, g.Auras.Last.Fresh));
				Assert.Equal(2, g.Written().Obj("aura").Num("version"));
				// Installed by now: nothing left to offer.
				g.List(("aura", 2));
				Assert.Equal(0, g.Check().Updates);
				Assert.Empty(g.Written());
			}
		}

		[Fact]
		public void AStringIsFetchedOnceAlsoAfterARestart()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				Assert.Equal(1, g.Check().Fresh);
				g.Restart();
				Assert.Equal((1, 0), (g.Check().Updates, g.Auras.Last.Fresh));
				Assert.Equal(1, g.Wago.Downloads);
				g.Wago.Add("aura", "id1", 3);
				Assert.Equal(1, g.Check().Fresh);
				Assert.Equal(2, g.Wago.Downloads);
			}
		}

		[Fact]
		public void TheAnswerIsWrittenAgainAfterAnEldoUIInstallWithoutWago()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				string before = g.Data;
				g.InstallAddon();
				g.Restart();
				g.Wago.Fail = url => new WebFailure(WebFailureKind.Offline, "no");
				Assert.Equal(AuraOutcome.Offline, g.Check().Outcome);
				Assert.Equal(before, g.Data);
			}
		}

		[Fact]
		public void AnInstallDuringAFailedCheckLosesNothing()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				string before = g.Data;
				g.Wago.Before = url => g.InstallAddon();
				g.Wago.Fail = url => new WebFailure(WebFailureKind.RateLimited, "wait");
				g.Check();
				Assert.Equal(before, g.Data);
			}
		}

		[Fact]
		public void OffMeansNoRequestAndNothingWritten()
		{
			using (var g = new Game())
			{
				Assert.False(new Settings().AuraUpdates);
				g.Settings.AuraUpdates = false;
				g.List(("aura", 1));
				string before = g.Data;
				Assert.False(g.Auras.ListChanged(g.Settings));
				Assert.Equal(AuraOutcome.Off, g.Check().Outcome);
				Assert.Empty(g.Wago.Requests);
				Assert.Equal(before, g.Data);
			}
		}

		[Fact]
		public void TurnedOffDuringACheckWritesNothing()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Wago.Before = url => { g.Settings.AuraUpdates = false; g.Auras.Clear(g.Settings.AddOnsDir); };
				Assert.Equal(AuraOutcome.Off, g.Check().Outcome);
				Assert.Equal(AuraUpdates.RenderEmpty(), g.Data);
				Assert.False(File.Exists(g.StatePath));
			}
		}

		[Fact]
		public void TurningItOffEmptiesTheFile()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				g.Settings.AuraUpdates = false;
				g.Auras.Clear(g.Settings.AddOnsDir);
				Assert.Equal(AuraUpdates.RenderEmpty(), g.Data);
				Assert.False(File.Exists(g.StatePath));
			}
		}

		[Fact]
		public void AnEldoUIWithoutTheFolderGetsNothing()
		{
			using (var g = new Game(false))
			{
				g.List(("aura", 1));
				Assert.Equal(AuraOutcome.NoAddon, g.Check().Outcome);
				Assert.Empty(g.Wago.Requests);
				Assert.Empty(Directory.GetFileSystemEntries(g.Settings.AddOnsDir));
			}
		}

		[Fact]
		public void NoListMeansNoRequest()
		{
			using (var g = new Game())
			{
				Assert.Equal(AuraOutcome.NoAuras, g.Check().Outcome);
				g.Save("EldoUI_AuraUpdatesDB = nil\n");
				Assert.Equal(AuraOutcome.NoAuras, g.Check().Outcome);
				Assert.Empty(g.Wago.Requests);
			}
		}

		[Theory]
		[InlineData("EldoUI_AuraUpdatesDB = {")]
		[InlineData("EldoUI_AuraUpdatesDB = 5")]
		[InlineData("EldoUI_AuraUpdatesDB = { [\"format\"] = 2, [\"auras\"] = { [\"aura\"] = 1 } }")]
		public void AnUnreadableListChangesNothing(string text)
		{
			using (var g = new Game())
			{
				g.Save(text);
				string before = g.Data;
				Assert.Equal(AuraOutcome.Failed, g.Check().Outcome);
				Assert.Empty(g.Wago.Requests);
				Assert.Equal(before, g.Data);
				// Another account's list still counts.
				g.List("SECOND", 0, ("aura", 1));
				Assert.Equal(1, g.Check().Auras);
			}
		}

		[Fact]
		public void OnlyAddressesAndWholeVersionsAreTaken()
		{
			using (var g = new Game())
			{
				g.Save("EldoUI_AuraUpdatesDB = { [\"format\"] = 1, [\"other\"] = \"x\", [\"auras\"] = { [\"good_-1\"] = 1, [\"a&key=1\"] = 1, [\"a/b\"] = 1, [\"a b\"] = 1, "
					+ "[\"a,b\"] = 1, [\"\"] = 1, [\"text\"] = \"1\", [\"half\"] = 1.5, [\"minus\"] = -1, [\"huge\"] = 1e99, [\"table\"] = {}, [7] = 1 } }");
				Assert.Equal(new[] { "good_-1" }, AuraUpdates.ReadList(g.Settings.AddOnsDir).Auras.Keys);
			}
		}

		[Fact]
		public void TwoAccountsCountWithTheOlderVersion()
		{
			using (var g = new Game())
			{
				g.List("ONE", 10, ("aura", 4), ("one", 1));
				g.List("TWO", 20, ("aura", 2));
				var list = AuraUpdates.ReadList(g.Settings.AddOnsDir);
				Assert.Equal(2, list.Auras["aura"]);
				Assert.Equal(2, list.Auras.Count);
				Assert.Equal(20, list.Asked);
			}
		}

		[Fact]
		public void ManyAurasAreAskedForInRequestsOfAtMost200()
		{
			using (var g = new Game())
			{
				g.List(Enumerable.Range(0, 450).Select(i => ("a" + i, 1)).ToArray());
				Assert.Equal(450, g.Check().Auras);
				Assert.Equal(3, g.Wago.Requests.Count);
				g.Wago.Requests.Clear();
				g.List(Enumerable.Range(0, 100).Select(i => (new string('x', 120) + i, 1)).ToArray());
				g.Check();
				Assert.All(g.Wago.Requests, r => Assert.InRange(r.Length, 1, 6100));
			}
		}

		[Fact]
		public void OnlyAurasThatWereAskedAboutAreRead()
		{
			const string rest = "\"type\":\"WEAKAURA\",\"version\":2";
			var asked = new[] { "slug", "id2", "x" };
			var found = AuraUpdates.ReadAnswer("[{\"_id\":\"id1\",\"slug\":\"slug\"," + rest + "},{\"_id\":\"id2\",\"slug\":\"other\"," + rest + "},{\"_id\":\"id3\",\"slug\":\"stranger\"," + rest + "},"
				+ "{\"_id\":\"x\",\"type\":\"PLATER\",\"version\":2},{\"_id\":\"x\",\"type\":\"WEAKAURA\",\"version\":\"2\"},{\"_id\":\"x\",\"encrypted\":true," + rest + "},{\"_id\":\"x/y\",\"slug\":\"x\"," + rest + "},5,null]", asked);
			Assert.Equal(new[] { "id2", "slug" }, found.Select(u => u.Address).OrderBy(a => a));
		}

		[Fact]
		public void TheFileHasAnUpperSize()
		{
			string big = "!WA:2!" + new string('a', AuraUpdates.MaxAuraBytes - 100);
			var updates = Enumerable.Range(0, 5).Select(i => new AuraUpdate { Address = "a" + i, Id = "a" + i, Version = 2, Encoded = big }).ToList();
			int left;
			Assert.InRange(AuraUpdates.Render(updates, null, out left).Length, 1, AuraUpdates.MaxDataChars + 100);
			Assert.InRange(left, 1, 2);
			Assert.False(AuraUpdates.IsAuraString(big + new string('a', 200)));
		}

		[Fact]
		public void ANewListIsNoticedOnceAndAtMostOnceAMinute()
		{
			using (var g = new Game())
			{
				Assert.False(g.Auras.ListChanged(g.Settings));
				g.List("PLAYER", 0, ("aura", 1));
				Assert.True(g.Auras.ListChanged(g.Settings));
				g.Check();
				Assert.False(g.Auras.ListChanged(g.Settings));
				// Check now in the game: the same auras, a new time.
				g.List("PLAYER", 100, ("aura", 1));
				Assert.False(g.Auras.ListChanged(g.Settings));
				g.Now = g.Now.AddMinutes(1);
				Assert.True(g.Auras.ListChanged(g.Settings));
				g.Check();
				g.Now = g.Now.AddMinutes(1);
				// Saved again by the game without a change.
				File.SetLastWriteTimeUtc(Directory.GetFiles(Path.Combine(g.Dir.Path, "_forever_", "WTF"), "*.lua", SearchOption.AllDirectories).Single(), new DateTime(2030, 1, 1));
				Assert.False(g.Auras.ListChanged(g.Settings));
			}
		}

		[Fact]
		public void ABrokenCopyOfTheLastAnswerIsFetchedAgain()
		{
			using (var g = new Game())
			{
				g.List(("aura", 1));
				g.Wago.Add("aura", "id1", 2);
				g.Check();
				File.WriteAllText(g.StatePath, "{\"checked\":");
				g.Restart();
				Assert.Equal(1, g.Check().Updates);
				Assert.Equal(2, g.Wago.Downloads);
			}
		}

		[Theory]
		[InlineData("[b]Fixed[/b] [url=https://x.y/z]link[/url] [1] a[i]", "bbcode", "Fixed link [1] a")]
		[InlineData("## Title\r\n- **bold** `code` [text](https://x.y)", "markdown", "Title\n- bold code text")]
		[InlineData(" **as is** ", "", "**as is**")]
		[InlineData(null, null, "")]
		public void ChangeNotesArePlainText(string text, string format, string expected)
		{
			Assert.Equal(expected, AuraNote.Plain(text, format));
		}

		[Fact]
		public void TextsAreCutBetweenCharacters()
		{
			Assert.Equal("ab", AuraNote.Clean("ab😀", 3));
			Assert.Equal(4000, AuraNote.Plain(new string('x', 100000), "").Length);
		}

		[Fact]
		public void TheChoiceIsSaved()
		{
			using (var t = new TempDir())
			{
				string path = Path.Combine(t.Path, "settings.json");
				new Settings { AuraUpdates = true }.Save(path);
				Assert.True(Settings.Load(path).AuraUpdates);
				File.WriteAllText(path, "{}");
				Assert.False(Settings.Load(path).AuraUpdates);
			}
		}

		[Theory]
		[InlineData("en", "Wago sees which auras are checked and your IP address")]
		[InlineData("da", "ser Wago dine tjekkede auras og din IP-adresse")]
		public void TheChoiceSaysWhatWagoSees(string language, string expected)
		{
			T.Use(language);
			Assert.Contains(expected, AuraText.Status(false, false, null));
			foreach (AuraOutcome outcome in Enum.GetValues(typeof(AuraOutcome)))
				Assert.DoesNotMatch(@"^auras\.", AuraText.Status(true, false, new AuraResult { Outcome = outcome, Auras = 3, Updates = 0 }));
			Assert.Contains("2", AuraText.Status(true, false, new AuraResult { Outcome = AuraOutcome.Checked, Auras = 3, Updates = 2 }));
		}
	}

	public class WagoRequestTests
	{
		sealed class Server : HttpMessageHandler
		{
			public readonly List<HttpRequestMessage> Requests = new List<HttpRequestMessage>();
			public Func<string, HttpResponseMessage> Answer;

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
			{
				Requests.Add(request);
				return Task.FromResult(Answer(request.RequestUri.AbsoluteUri));
			}
		}

		const string Raw = "https://data.wago.io/api/raw/encoded?id=x";

		static HttpResponseMessage Text(string body) { return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }; }

		static HttpResponseMessage Redirect(string to)
		{
			var r = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
			r.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
			return r;
		}

		[Theory]
		[InlineData("https://data.wago.io/api/check?ids=a,b", true)]
		[InlineData(Raw, true)]
		[InlineData("http://data.wago.io/api/check?ids=a", false)]
		[InlineData("https://data.wago.io/api/check/weakauras?ids=a", false)]
		[InlineData("https://data.wago.io/api/raw/encoded/../../user/me", false)]
		[InlineData("https://data.wago.io/lookup/wago?id=a", false)]
		[InlineData("https://data.wago.io.example.com/api/check", false)]
		[InlineData("https://wago.io/api/check", false)]
		[InlineData("https://user@data.wago.io/api/check", false)]
		public void OnlyWagosTwoCallsAreAllowed(string url, bool allowed)
		{
			Assert.Equal(allowed, Web.IsAllowedApi(url));
		}

		[Fact]
		public async Task FollowsWagosOwnRedirectAndSendsNothingExtra()
		{
			var server = new Server { Answer = url => url.EndsWith("&version=1.0.5") ? Text("!WA:2!abc") : Redirect("/api/raw/encoded?id=x&version=1.0.5") };
			using (var web = new Web("EldoUI-Updater/test", server))
				Assert.Equal("!WA:2!abc", await web.GetWagoAsync(Raw, 100, CancellationToken.None));
			Assert.Equal(2, server.Requests.Count);
			Assert.All(server.Requests, r => Assert.Equal(new[] { "User-Agent" }, r.Headers.Select(h => h.Key)));
		}

		[Theory]
		[InlineData("https://example.com/api/raw/encoded?id=x")]
		[InlineData("http://data.wago.io/api/raw/encoded?id=x")]
		[InlineData("/other")]
		public async Task ARedirectAnywhereElseIsRefused(string to)
		{
			var server = new Server { Answer = url => Redirect(to) };
			using (var web = new Web("EldoUI-Updater/test", server))
				await Assert.ThrowsAsync<WebFailure>(() => web.GetWagoAsync(Raw, 100, CancellationToken.None));
			Assert.Single(server.Requests);
		}

		[Fact]
		public async Task ARedirectWithoutEndStops()
		{
			var server = new Server { Answer = url => Redirect(Raw) };
			using (var web = new Web("EldoUI-Updater/test", server))
				await Assert.ThrowsAsync<WebFailure>(() => web.GetWagoAsync(Raw, 100, CancellationToken.None));
			Assert.InRange(server.Requests.Count, 1, 5);
		}

		[Theory]
		[InlineData(429, WebFailureKind.RateLimited)]
		[InlineData(403, WebFailureKind.RateLimited)]
		[InlineData(401, WebFailureKind.NotAvailable)]
		[InlineData(404, WebFailureKind.NotAvailable)]
		[InlineData(500, WebFailureKind.Other)]
		public async Task RefusalsAreTold(int status, WebFailureKind kind)
		{
			var server = new Server { Answer = url => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("x") } };
			using (var web = new Web("EldoUI-Updater/test", server))
				Assert.Equal(kind, (await Assert.ThrowsAsync<WebFailure>(() => web.GetWagoAsync(Raw, 100, CancellationToken.None))).Kind);
		}

		[Fact]
		public async Task ALongAnswerIsRefusedNotCut()
		{
			var server = new Server { Answer = url => Text(new string('a', 101)) };
			using (var web = new Web("EldoUI-Updater/test", server))
				Assert.Equal(WebFailureKind.TooLarge, (await Assert.ThrowsAsync<WebFailure>(() => web.GetWagoAsync(Raw, 100, CancellationToken.None))).Kind);
			server.Answer = url => Text(new string('a', 100));
			using (var web = new Web("EldoUI-Updater/test", server))
				Assert.Equal(100, (await web.GetWagoAsync(Raw, 100, CancellationToken.None)).Length);
		}

		[Fact]
		public async Task TheOtherCallsNeverReachWago()
		{
			using (var web = new Web("EldoUI-Updater/test"))
				await Assert.ThrowsAsync<WebFailure>(() => web.GetApiAsync(Raw, CancellationToken.None));
		}
	}
}
