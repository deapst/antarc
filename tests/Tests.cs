using System.IO;
using System.Windows.Input;
using Antarc;

static class Tests
{
    static int failed, passed;
    static void Eq<T>(T actual, T expected, string what)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected)) { passed++; return; }
        failed++;
        Console.WriteLine($"FAIL {what}\n   expected {expected}\n   got      {actual}");
    }

    static int Main()
    {
        const string g = "https://www.google.com/search?q=";
        foreach (var (typed, url) in new[]
        {
            ("example.com", "https://example.com"), ("  seznam.cz/zpravy ", "https://seznam.cz/zpravy"), ("http://a.b/c", "http://a.b/c"),
            ("localhost:3000", "http://localhost:3000"), ("localhost", "http://localhost"), ("192.168.1.1", "http://192.168.1.1"), ("[::1]:80/x", "http://[::1]:80/x"),
            ("router/", "http://router/"), ("nas:8080", "http://nas:8080"), ("example.com:8443/a?b=c", "https://example.com:8443/a?b=c"),
            ("háčky.cz", "https://háčky.cz"), (@"C:\a b\c.html", "file:///C:/a%20b/c.html"), ("about:blank", "about:blank"),
            ("weather brno", g + "weather%20brno"), ("cats", g + "cats"), ("c# & c++", g + "c%23%20%26%20c%2B%2B"), ("node.js", g + "node.js"),
            ("me@example.com", g + "me%40example.com"), ("javascript:alert(1)", g + "javascript%3Aalert%281%29"), ("data:text/html,x", g + "data%3Atext%2Fhtml%2Cx"),
            ("3.14", g + "3.14"), ("1.2.3.999", g + "1.2.3.999"), ("?example.com", g + "example.com"), ("and/or", g + "and%2For"), ("what is 1:2", g + "what%20is%201%3A2"),
            ("define: word", g + "define%3A%20word"), ("příliš žluťoučký", g + "p%C5%99%C3%ADli%C5%A1%20%C5%BElu%C5%A5ou%C4%8Dk%C3%BD"), ("https://", g + "https%3A%2F%2F")
        }) Eq(Address.Resolve(typed)?.Url, url, $"address \"{typed}\"");
        Eq(Address.Resolve("   ") == null, true, "blank address");
        Eq(Address.Resolve("example.com")!.Value.AssumedHttps, true, "https guessed");
        Eq(Address.Resolve("https://example.com")!.Value.AssumedHttps, false, "https typed");
        Eq(Address.Up("https://a.com/b/c?d=1"), "https://a.com/b/c", "up from query");
        Eq(Address.Up("https://a.com/b/c"), "https://a.com/b/", "up from page");
        Eq(Address.Up("https://a.com/b/"), "https://a.com/", "up from folder");
        Eq(Address.Up("https://a.com/"), null, "up from top");
        Eq(Address.Pretty("http://www.a.com/x"), ("Not secure  ", "a.com", "/x"), "http warning");
        Eq(Address.Pretty("https://a.com/", true).Item1, "Not secure  ", "a wrong certificate keeps its warning");
        Address.Resolve("host:\u0663\u0663"); // digits from another script used to throw
        Eq(Address.Pretty("https://user@evil.com/"), ("", "evil.com", ""), "user name hidden, real host shown");

        Store.Dir = Path.Combine(Path.GetTempPath(), "antarc-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            // shortcuts
            Eq(Shortcuts.Apply(null).Count, 0, "default shortcuts are all valid");
            foreach (var c in Shortcuts.All) Eq(Shortcuts.KeysFor(c.Id).Length, c.Keys.Length, $"no default clash for {c.Id}");
            Eq(Shortcuts.Apply(Shortcuts.DefaultFile()).Count, 0, "generated file reads back");
            Eq(Shortcuts.Find(new(ModifierKeys.Control, Key.T)), "newTab", "Ctrl+T");
            Eq(Shortcuts.Apply("""{"newTab":["Ctrl+D"]}""").Count, 0, "taking a default key");
            Eq(Shortcuts.Find(new(ModifierKeys.Control, Key.D)), "newTab", "user key wins");
            Eq(Shortcuts.Find(new(ModifierKeys.Control, Key.T)), null, "old key freed");
            Eq(Shortcuts.Apply("""{"newTab":[]}""").Count, 0, "no keys");
            Eq(Shortcuts.FirstKey("newTab"), "", "removed");
            Eq(Shortcuts.Apply("""{"newTab":["a"], "nope":["F2"], "find":["Ctrl+Banana"]}""").Count, 3, "bad entries reported");
            Eq(Shortcuts.Apply("{ oops").Count, 1, "broken file reported");
            Eq(Shortcuts.FirstKey("newTab"), "Ctrl+T", "broken file keeps defaults");

            // uBlock: the copy that comes with Antarc
            Ublock.Prepare();
            var bundled = Ublock.Installed!;
            Eq(bundled > new Version(2026, 1), true, "uBlock unpacked");
            Eq(Ublock.Next, null, "nothing waiting");
            var lists = BlockRules.Read(Ublock.Folder);
            Eq(lists.Count > 90_000, true, $"uBlock's lists read ({lists.Count:N0})");
            foreach (var (url, page, want, what) in new[]
            {
                ("https://stats.g.doubleclick.net/x", "news.cz", true, "subdomain"), ("https://notdoubleclick.net/x", "news.cz", false, "similar name"),
                ("https://static.criteo.net/js/ld/ld.js", "news.cz", true, "ad domain"), ("https://www.criteo.com/a.css", "www.criteo.com", false, "own site"),
                ("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js", "news.cz", true, "Google ads"), ("https://www.google-analytics.com/analytics.js", "news.cz", true, "Google Analytics"),
                ("https://www.facebook.com/tr/?id=1", "news.cz", true, "Facebook pixel"),
                ("https://connect.facebook.net/en_US/fbevents.js", "news.cz", true, "Facebook pixel script"), ("https://news.cz/js/app.js", "news.cz", false, "ordinary script"),
                ("https://www.google.com/search?q=ads", "www.google.com", false, "Google search"), ("https://www.youtube.com/watch?v=1", "www.youtube.com", false, "YouTube"),
                ("https://i.ytimg.com/vi/1/hq.jpg", "www.youtube.com", false, "YouTube pictures"), ("https://cdn.jsdelivr.net/npm/vue", "news.cz", false, "code library"),
                ("https://upload.wikimedia.org/a.png", "en.wikipedia.org", false, "Wikipedia pictures"), ("https://fonts.googleapis.com/css", "news.cz", false, "fonts"),
                ("https://static.xx.fbcdn.net/a.js", "www.facebook.com", false, "Facebook itself"), ("https://js.stripe.com/v3/", "shop.cz", false, "payments"), ("https://www.gstatic.com/recaptcha/a.js", "shop.cz", false, "human check")
            }) Eq(lists.ShouldBlock(url, page), want, "private windows: " + what);

            var made = new BlockRules();
            made.Add(System.Text.Encoding.UTF8.GetBytes("""
                [{"action":{"type":"block"},"condition":{"requestDomains":["ads.com"]}},
                 {"action":{"type":"block"},"condition":{"requestDomains":["some.com"],"resourceTypes":["image"]}},
                 {"action":{"type":"block"},"condition":{"urlFilter":"||shop.com/Track/"}}, {"action":{"type":"block"},"condition":{"urlFilter":"||shop.com/a*b"}},
                 {"action":{"type":"block"},"condition":{"urlFilter":"||shop.com/exact^"}}, {"action":{"type":"block"},"condition":{"urlFilter":"||whole.com^"}}, {"action":{"type":"block"},"condition":{"urlFilter":"/banner/"}},
                 {"action":{"type":"allow"},"condition":{"initiatorDomains":["good.com"],"urlFilter":"||ads.com/ok*x","resourceTypes":["script"]}},
                 {"action":{"type":"allow"},"condition":{"urlFilter":"||ads.com^","resourceTypes":["image"]}}]
                """));
            foreach (var (url, page, want) in new[]
            {
                ("https://x.ads.com/", "a.com", true), ("https://ads.com/ok/x", "www.good.com", false), ("https://ads.com/no", "good.com", true), ("https://ads.com/ok/x", "bad.com", true),
                ("https://some.com/a.png", "a.com", false), ("https://shop.com/track/1", "shop.com", true), ("https://shop.com/tracks", "shop.com", false), ("https://shop.com/aXb", "a.com", false),
                ("https://shop.com/exactly", "a.com", false), ("https://whole.com/x", "a.com", true), ("https://a.com/banner/", "a.com", false)
            }) Eq(made.ShouldBlock(url, page), want, $"rule: {url} on {page}");

            // uBlock updates, from a pretend GitHub
            using (var web = new System.Net.HttpListener())
            {
                byte[] Zip(string version, bool real = true)
                {
                    var m = new MemoryStream();
                    using (var z = new System.IO.Compression.ZipArchive(m, System.IO.Compression.ZipArchiveMode.Create, true))
                    {
                        using (var w = new StreamWriter(z.CreateEntry("manifest.json").Open())) w.Write($"{{\"version\":\"{version}\"}}");
                        if (real) using (var w = new StreamWriter(z.CreateEntry("js/background.js").Open())) w.Write("//");
                    }
                    return m.ToArray();
                }
                var (tag, zip, digest) = ("", Array.Empty<byte>(), "");
                web.Prefixes.Add("http://127.0.0.1:8799/");
                web.Start();
                _ = Task.Run(async () =>
                {
                    while (web.IsListening)
                    {
                        var c = await web.GetContextAsync();
                        c.Response.OutputStream.Write(c.Request.Url!.AbsolutePath == "/zip" ? zip : System.Text.Encoding.UTF8.GetBytes(
                            $$"""{"tag_name":"{{tag}}","assets":[{"name":"u.firefox.xpi"},{"name":"uBOLite_{{tag}}.edge.zip","digest":"{{digest}}","browser_download_url":"http://127.0.0.1:8799/zip"}]}"""));
                        c.Response.Close();
                    }
                });
                string Try(string version, byte[] file, string? print = null)
                {
                    (tag, zip, digest) = (version, file, print ?? "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant());
                    try { return Ublock.UpdateAsync("http://127.0.0.1:8799/latest").Result ? "new" : "none"; }
                    catch (AggregateException e) when (e.InnerException is InvalidDataException) { return "refused"; }
                }
                Eq(Try("2020.1.1.1", Zip("2020.1.1.1")), "none", "older uBlock ignored");
                Eq(Try(bundled.ToString(), Zip(bundled.ToString())), "none", "same uBlock ignored");
                Eq(Try("2099.1.1.1", Zip("2099.1.1.1"), "sha256:00"), "refused", "wrong fingerprint refused");
                Eq(Try("2099.1.1.1", Zip("2098.1.1.1")), "refused", "wrong version refused");
                Eq(Try("2099.1.1.1", Zip("2099.1.1.1", false)), "refused", "something else refused");
                Eq(Try("oops", Zip("2099.1.1.1")), "refused", "unreadable answer refused");
                Eq(Ublock.Next, null, "nothing waiting after refusals");
                Eq(Try("2099.1.1.1", Zip("2099.1.1.1")), "new", "new uBlock downloaded");
                Eq(Ublock.Next, new Version(2099, 1, 1, 1), "new uBlock waits");
                Eq(Ublock.Installed, bundled, "the one in use isn't touched");
                Eq(Try("2099.1.1.1", Zip("2099.1.1.1")), "none", "not downloaded twice");
                Ublock.Prepare();
                Eq(Ublock.Installed, new Version(2099, 1, 1, 1), "new uBlock used at the next start");
                Eq(Ublock.Restore(), true, "goes back if it doesn't start");
                Eq(Ublock.Installed, bundled, "the included uBlock is back");
                Eq(Directory.GetFileSystemEntries(Store.Dir, "ublock*").Length, 1, "no leftovers");
                web.Stop();
            }

            // updates of Antarc itself
            using (var web = new System.Net.HttpListener())
            {
                var (tag, name, digest, file) = ("", "AntarcSetup.exe", "", new byte[300_000]);
                var sent = 0;
                new Random(1).NextBytes(file);
                web.Prefixes.Add("http://127.0.0.1:8798/");
                web.Start();
                _ = Task.Run(async () =>
                {
                    while (web.IsListening)
                    {
                        var c = await web.GetContextAsync();
                        var isFile = c.Request.Url!.AbsolutePath == "/setup";
                        if (isFile) sent++;
                        var answer = isFile ? file : System.Text.Encoding.UTF8.GetBytes($$"""{"tag_name":"{{tag}}","assets":[{"name":"notes.txt"},{"name":"{{name}}","digest":{{digest}},"browser_download_url":"http://127.0.0.1:8798/setup"}]}""");
                        c.Response.ContentLength64 = answer.Length;
                        c.Response.OutputStream.Write(answer);
                        c.Response.Close();
                    }
                });
                var print = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
                string Ask(string t, string n, string d)
                {
                    (tag, name, digest) = (t, n, d);
                    try { return Updater.AskAsync("http://127.0.0.1:8798/latest").Result.Version.ToString(); }
                    catch (AggregateException e) when (e.InnerException is InvalidDataException) { return "refused"; }
                }
                string Fetch(string d)
                {
                    try { Updater.FetchAsync(new(new(9, 0, 0), "http://127.0.0.1:8798/setup", d), new Progress<int>()).Wait(); return File.Exists(Updater.File) ? "saved" : "missing"; }
                    catch (AggregateException e) when (e.InnerException is InvalidDataException) { return File.Exists(Updater.File) ? "refused but saved" : "refused"; }
                }
                Eq(Updater.Current >= new Version(1, 1, 0) && Updater.Current.Revision == -1, true, "Antarc knows its version");
                Eq(Ask("v9.0.0", "AntarcSetup.exe", $"\"sha256:{print}\""), "9.0.0", "release read");
                Eq(Ask("v9.1", "AntarcSetup.exe", $"\"sha256:{print}\""), "9.1.0", "short version read");
                Eq(Ask("v9.0.0", "Other.exe", $"\"sha256:{print}\""), "refused", "a release without the installer refused");
                Eq(Ask("v9.0.0", "AntarcSetup.exe", "null"), "refused", "a release without a fingerprint refused");
                Eq(Ask("newest", "AntarcSetup.exe", $"\"sha256:{print}\""), "refused", "an unreadable version refused");
                Eq(Fetch("00"), "refused", "wrong fingerprint refused");
                Eq(Directory.GetFiles(Path.GetDirectoryName(Updater.File)!).Length, 0, "a refused download is deleted");
                Eq(Fetch(print), "saved", "installer downloaded");
                sent = 0;
                Eq(Fetch(print) + sent, "saved0", "not downloaded twice");
                File.WriteAllText(Updater.File, "damaged");
                Eq(Fetch(print) + sent, "saved1", "a damaged copy is replaced");
                Eq(Updater.CanInstall, false, "a copy that isn't installed doesn't update itself");
                Directory.Delete(Path.GetDirectoryName(Updater.File)!, true);
                web.Stop();
            }

            // files from before the choice of themes was removed
            const string old = """{"newTab":["Ctrl+Y"], "bookmark":["Ctrl+D"], "bookmarks":["Ctrl+B"], "nextTheme":["Alt+T"], "find":[]}""";
            Eq(Shortcuts.Apply(old).Count, 0, "retired commands aren't reported");
            var tidy = Shortcuts.Tidy(old)!;
            Eq(tidy.Contains("nextTheme"), false, "retired commands removed");
            Eq(Shortcuts.Apply(tidy).Count, 0, "tidied file reads back");
            Eq(Shortcuts.FirstKey("newTab") + Shortcuts.FirstKey("find") + Shortcuts.FirstKey("settings"), "Ctrl+YCtrl+,", "own keys kept");
            Eq(Shortcuts.Tidy(Shortcuts.DefaultFile()), null, "current file left alone");
            Eq(Shortcuts.Tidy("{ oops"), null, "broken file left alone");
            var without = string.Join("\n", Shortcuts.DefaultFile().Split('\n').Where(l => !l.Contains("\"bookmark"))).Replace("Ctrl+T", "Ctrl+Y");
            var filled = Shortcuts.Tidy(without) ?? "";
            Eq(filled.Contains("\"bookmarkAll\"") && filled.Contains("\"newTab\": [\"Ctrl+Y\"]"), true, "a file from before bookmarks came back gets them, own keys kept");
            Eq(Shortcuts.Tidy("""{"newTab":["Ctrl+Y"]}"""), null, "a short file of your own is left alone");
            Shortcuts.Apply(null);

            Eq(new Settings().Bookmarks, false, "bookmarks are off by default");
            Chord.TryParse("Ctrl+D", out var star);
            Eq(Shortcuts.Find(star), null, "bookmarks off: Ctrl+D goes to the website");
            Eq(Shortcuts.Available.Any(c => c.Id.StartsWith("bookmark")), false, "bookmarks off: not in the list of shortcuts");
            Settings.Current.Bookmarks = true;
            Eq(Shortcuts.Find(star), "bookmark", "bookmarks on: Ctrl+D bookmarks");
            Eq(Shortcuts.Available.Count(), Shortcuts.All.Length, "bookmarks on: every shortcut is listed");
            Settings.Current.Bookmarks = false;

            // glass
            static double Light(string hex)
            {
                double Part(int i) { var v = Convert.ToInt32(hex.Substring(i, 2), 16) / 255.0; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
                return 0.2126 * Part(1) + 0.7152 * Part(3) + 0.0722 * Part(5);
            }
            static double Contrast(string a, string b) { var (x, y) = (Light(a), Light(b)); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
            // Lays see-through colours over each other. A blend counts as its middle, where the text is.
            static string Over(string back, params string[] layers)
            {
                foreach (var layer in layers)
                {
                    var stops = layer.Split(',').Select(c => c.Length == 9 ? c : "#FF" + c[1..]).ToList();
                    double Mean(int i) => stops.Average(c => (double)Convert.ToInt32(c.Substring(i, 2), 16));
                    var a = Mean(1) / 255;
                    back = "#" + string.Concat(new[] { 1, 3, 5 }.Select(i => ((int)Math.Round(Mean(i + 2) * a + Convert.ToInt32(back.Substring(i, 2), 16) * (1 - a))).ToString("X2")));
                }
                return back;
            }
            Eq(Themes.MakeGlass(true, new()) == Themes.GlassDark && Themes.MakeGlass(false, new()) == Themes.GlassLight, true, "untouched glass settings give the designed glass");
            Eq(Themes.MakeGlass(false, new() { Shade = "dark" }).Dark && !Themes.MakeGlass(true, new() { Shade = "light" }).Dark, true, "glass shade can differ from Windows");
            Eq(Themes.MakeGlass(true, new() { Shade = "?", Tint = "?", Clearness = 50, Shine = 50 }) == Themes.GlassDark, true, "unknown glass choices are ignored");
            Eq(Themes.MakeGlass(true, new() { Clearness = 900, Shine = -4, Roundness = 900 }) == Themes.MakeGlass(true, new() { Clearness = 100, Shine = 0 }), true, "glass numbers out of range are limited");
            static int Alpha(string c) => Convert.ToInt32(c.Substring(1, 2), 16);
            var steps = Enumerable.Range(0, 11).Select(i => Themes.MakeGlass(true, new() { Clearness = i * 10 })).ToArray();
            Eq(steps.Zip(steps.Skip(1)).All(p => Alpha(p.First.Frame) > Alpha(p.Second.Frame)), true, "each step of clearness is clearer");
            Eq(steps.Skip(5).All(t => t.Sheet == Themes.GlassDark.Sheet), true, "menus never get clearer than designed");
            Eq(System.Text.Json.JsonSerializer.Deserialize<GlassOptions>(System.Text.Json.JsonSerializer.Serialize(new GlassOptions { Tint = "teal", Clearness = 70 })) == new GlassOptions { Tint = "teal", Clearness = 70 }, true, "glass settings survive saving");
            foreach (var q in Themes.Tints.SelectMany(t => new[] { true, false }.SelectMany(d => new[] { 0, 50 }.Select(c => Themes.MakeGlass(d, new() { Tint = t.Id, Clearness = c })))))
                foreach (var behind in new[] { "#FFFFFF", "#000000", "#FFD700", "#0040FF" })
                {
                    var on = new[] { ("frame", Over(behind, q.Frame)), ("field", Over(behind, q.Frame, q.Field)), ("panel", Over(behind, q.Panel)), ("menu", Over(behind, q.Sheet)), ("picked row", Over(behind, q.Sheet, q.Pick)) };
                    var worst = on.SelectMany(x => new[] { (Ratio: Contrast(q.Ink, x.Item2), Pair: "ink on " + x.Item1), (Ratio: Contrast(q.Muted, x.Item2), Pair: "muted on " + x.Item1) })
                        .Append((Contrast(q.Warn, on[1].Item2), "warn on field")).MinBy(x => x.Item1);
                    Eq(worst.Item1 >= 4.5, true, $"glass ({(q.Dark ? "dark" : "light")} {q.Frame}) is readable over {behind} ({worst.Item2} {worst.Item1:F2})");
                    Eq(Contrast(q.Accent, Over(behind, q.Panel)) >= 3, true, $"glass focus ring shows over {behind}");
                    Eq(Contrast(q.Accent, Over(behind, q.Frame, q.Field)) >= 3 && Contrast(q.Accent, Over(behind, q.Frame)) >= 3, true, $"glass tab underline and shield show over {behind}");
                }
            foreach (var d in new[] { true, false })
            {
                var solid = Themes.MakeGlass(d, new() { Clearness = 100 }, false);
                Eq(new[] { solid.Frame, solid.Panel, solid.Sheet }.All(c => Alpha(c) >= 240), true, "glass is solid where Windows can't see through it");
                Eq(solid.Dark, d, "glass matches Windows");
            }
            File.WriteAllText(Store.PathOf("settings.json"), """{"theme":"dark","home":"https://example.com/","glass":{"tint":"teal"}}""");
            Settings.Load();
            Eq(Settings.Current.Home + Settings.Current.Glass.Tint, "https://example.com/teal", "settings that still name a theme are kept");
            Settings.Save();
            Eq(File.ReadAllText(Store.PathOf("settings.json")).Contains("theme"), false, "the old theme choice is dropped");

            // the move from Sliver
            {
                var root = Path.Combine(Store.Dir, "move");
                var (was, now) = (Path.Combine(root, "Sliver"), Path.Combine(root, "Antarc"));
                Eq(OldName.ExtensionId(@"C:\Users\someone\AppData\Local\Sliver\ublock"), "bmaeamihoggoleekdhmlbgonlabanibf", "same extension name as the engine makes");
                Eq(OldName.Waiting(now), null, "nothing to move on a new PC");
                var kept = Path.Combine("engine", "EBWebView", "Default", "Local Extension Settings");
                Directory.CreateDirectory(Path.Combine(was, kept, OldName.ExtensionId(Path.Combine(was, "ublock"))));
                File.WriteAllText(Path.Combine(was, "settings.json"), "{}");
                File.WriteAllText(Path.Combine(was, "history.json"), "mine");
                Eq(OldName.Waiting(Path.Combine(root, "other")), null, "other data folders are left alone");
                Eq(OldName.Waiting(now), was, "old data found");
                using (File.Open(Path.Combine(was, "history.json"), FileMode.Open)) Eq(OldName.Move(was, now, 300), false, "waits while Sliver is open");
                Eq(File.Exists(Path.Combine(was, "history.json")) && !Directory.Exists(now), true, "and moves nothing");
                Directory.CreateDirectory(now);
                Eq(OldName.Move(was, now), true, "moved, also over an empty folder");
                Eq(File.ReadAllText(Path.Combine(now, "history.json")), "mine", "history came along");
                Eq(Directory.Exists(Path.Combine(now, kept, OldName.ExtensionId(Path.Combine(now, "ublock")))), true, "uBlock's settings came along");
                Eq(OldName.Waiting(now), null, "moves only once");
                Directory.CreateDirectory(was);
                File.WriteAllText(Path.Combine(was, "settings.json"), "{}");
                Eq(OldName.Waiting(now), null, "never over Antarc's own data");
            }

            // pop-ups that close themselves: the engine control must still have the handler that Antarc takes off
            Eq(Tab.CloseHandlers?.FieldType, typeof(EventHandler<object>), "the control's own close handler can be found");

            // odd files don't stop Antarc from starting
            Store.WriteText("history.json", "[null, {\"Url\": null}, {\"Url\": \"https://odd.example/\", \"Title\": null}]");
            Store.WriteText("bookmarks.json", "[null, {\"Url\": null}, {\"Url\": \"https://odd.example/\", \"Title\": null}]");
            var odd = new Library();
            Eq(odd.FindHistory("odd", 9).Count, 1, "empty history entries skipped");
            Eq(odd.Suggest("odd", 5).Count > 0, true, "suggestions survive a missing title");
            Eq(odd.IsBookmarked("https://odd.example/"), true, "empty bookmarks skipped");
            Eq(odd.KnowsHttps("https://odd.example/other"), true, "site known over https");
            Eq(odd.KnowsHttps("https://new.example/"), false, "site not known over https");
            Eq(Shortcuts.Apply("{\"back\": [null]}").Count, 1, "an empty shortcut is reported");
            Shortcuts.Apply(null);

            // a file another program holds open is never overwritten
            Store.WriteText("held.json", "[\"keep\"]");
            using (new FileStream(Store.PathOf("held.json"), FileMode.Open, FileAccess.Read, FileShare.None)) Eq(Store.Read<List<string>>("held.json").Count, 0, "held file reads as empty");
            var refused = false;
            try { Store.Write("held.json", new List<string>()); } catch (IOException) { refused = true; }
            Eq(refused, true, "held file is not overwritten");
            Eq(File.ReadAllText(Store.PathOf("held.json")).Contains("keep"), true, "held file is intact");

            // a title that keeps changing doesn't put off saving
            var busy = new Library();
            busy.AddVisit("https://busy.example/", "0");
            for (var i = 1; i < 14; i++) { Thread.Sleep(250); busy.SetTitle("https://busy.example/", $"{i}"); }
            Eq(File.ReadAllText(Store.PathOf("history.json")).Contains("busy.example"), true, "history saved while a title keeps changing");
            busy.Flush();
            foreach (var f in new[] { "history.json", "bookmarks.json", "held.json" }) File.Delete(Store.PathOf(f));

            // library
            var lib = new Library();
            for (var i = 0; i < 5; i++) lib.AddVisit("https://github.com/", "GitHub");
            lib.AddVisit("https://gitlab.com/x", "GitLab");
            lib.AddVisit("about:blank", "");
            lib.AddVisit("https://www.gitea.io/", "Žluťoučký kůň");
            Eq(lib.CompleteHost("gith"), "github.com", "finish host");
            Eq(lib.CompleteHost("git h"), null, "no finishing with spaces");
            Eq(lib.Suggest("git", 5)[0].Url, "https://github.com/", "most used first");
            Eq(lib.FindHistory("žluť", 9).Count, 1, "Czech search");
            lib.Flush();
            var again = new Library();
            Eq(again.FindHistory("", 99).Count, 3, "history saved, blank pages skipped");
            again.ClearHistory();
            Eq(new Library().FindHistory("", 99).Count, 0, "history cleared on disk");
            File.WriteAllText(Store.PathOf("history.json"), "{broken");
            Eq(new Library().FindHistory("", 9).Count, 0, "damaged file doesn't crash");
            Eq(File.Exists(Store.PathOf("history.json.damaged")), true, "damaged file kept");

            static string Args(params string[] a) { var (o, p) = Program.Arguments(a); return string.Join(",", o) + ">" + (p ?? "none"); }
            Eq(Args("--private", "a.cz"), "--private,a.cz>none", "arguments without a link stay as they are");
            Eq(Args("--open", "https://a.cz/?q=1"), ">https://a.cz/?q=1", "a link from Windows");
            Eq(Args("--open", "https://a.cz/", "--data", "C:\\x"), ">https://a.cz/ --data C:\\x", "a link can't pass options");
            Eq(Args("--open", "--private") + Args("--open"), ">none>none", "an option or nothing instead of a link");
            Eq(DefaultBrowser.Command("C:\\A b\\x.exe"), "\"C:\\A b\\x.exe\" --open \"%1\"", "command for links");
            Eq(new Settings().SavePasswords, true, "passwords are offered by default");

            static SavedWindow Win(int active, params string[] urls) => new(urls.Select(u => new SavedTab(u, "T " + u)).ToList(), active);
            static string Show(IEnumerable<SavedWindow> ws) => string.Join(" | ", ws.Select(w => string.Join(" ", w.Tabs.Select(t => t.Url)) + " @" + w.Active));
            string Next(bool reopen) { Session.Load(reopen); return Show(Session.Waiting); }
            var tabsFile = Store.PathOf("tabs.json");
            var a = Win(1, "https://a.cz/", "https://b.cz/");
            var b = Win(0, "https://c.cz/");
            Eq(Next(false) + Next(true), "", "no saved tabs at first");
            Session.Save([a, b], false, false);
            Eq(Next(false), "https://a.cz/ https://b.cz/ @1 | https://c.cz/ @0", "crash: offered with the setting off");
            Eq(Session.WaitingTabs, 3, "crash: tabs counted");
            Session.Save([b], false, false);
            Eq(Next(false), "https://c.cz/ @0 | https://a.cz/ https://b.cz/ @1 | https://c.cz/ @0", "second crash keeps the offer that wasn't taken");
            Session.Seen = true;
            Session.Save([b], true, false);
            Eq(File.Exists(tabsFile), false, "setting off: closing normally removes the tabs");
            Session.Take();
            Session.Save([a], false, false);
            Session.Load(false);
            Session.Save([b], true, false);
            Eq(Next(false), "https://a.cz/ https://b.cz/ @1", "an offer nobody saw survives a normal close");
            Eq(Show(Session.Take()) + "/" + Session.Waiting.Count, "https://a.cz/ https://b.cz/ @1/0", "taken once");
            Session.Save([a, b], true, true);
            Eq(Next(true), "https://a.cz/ https://b.cz/ @1 | https://c.cz/ @0", "setting on: every window comes back");
            Session.Save([a], true, true);
            Eq(Next(false).Length > 0, false, "setting turned off after a normal close: nothing offered");
            Session.Save([a], false, true);
            Session.Freeze();
            Session.Save([], true, false);
            Eq(Next(false), "https://a.cz/ https://b.cz/ @1", "Windows restart: closing can't wipe the tabs");
            Session.Take();
            Session.Save([Win(2, "chrome-extension://x/y.html", "https://a.cz/", "file:///C:/a.html", "javascript:alert(1)"), Win(0, "about:blank")], true, true);
            Eq(Next(true), "https://a.cz/ file:///C:/a.html @1", "only pages that can be opened again");
            Session.Take();
            Session.Save([Win(9, "https://a.cz/")], true, true);
            Session.Load(false);
            Eq(Show(Session.TakeForStart(true)) == "", true, "closed normally: nothing to open");
            Session.Updating = true;
            Session.Save([a, b], true, false);
            Session.Load(false);
            Eq(Session.Updating + "/" + Session.WaitingTabs, "False/0", "update: opened, not offered");
            Eq(Session.TakeForStart(false).Count + "/" + Session.TakeForStart(false).Count, "2/0", "update: every window comes back once, even with the switch off");
            Session.Save([a], true, false);
            Session.Load(false);
            Eq(Session.TakeForStart(false).Count, 0, "only once after an update");
            Session.Save([Win(9, "https://a.cz/")], true, true);
            Eq(Next(true), "https://a.cz/ @0", "a wrong position is corrected");
            File.WriteAllText(tabsFile, """{"windows":[null,{"tabs":null},{"tabs":[null,{"url":null},{"url":"https://a.cz/"}],"active":-4}],"earlier":null}""");
            Eq(Next(false), "https://a.cz/ @0", "gaps in the file don't crash");
            File.WriteAllText(tabsFile, "{broken");
            Eq(Next(true), "", "a damaged tab file doesn't crash");

            var marks = new Library();
            marks.AddBookmark("https://www.zoo.cz/", "Žirafy");
            marks.AddBookmark("https://www.zoo.cz/", "again");
            Eq(marks.Suggest("žirafy", 5).Count, 0, "bookmarks off: not suggested");
            Eq(marks.CompleteHost("zo"), null, "bookmarks off: not used to finish an address");
            Settings.Current.Bookmarks = true;
            Eq(marks.Suggest("žirafy", 5) is [{ Bookmarked: true, Url: "https://www.zoo.cz/" }], true, "bookmarks on: suggested once");
            Eq(marks.CompleteHost("zo"), "zoo.cz", "bookmarks on: finish host");
            marks.ClearHistory();
            Eq(new Library().FindBookmarks("ŽIRAFY").Count, 1, "bookmark saved, and clearing history keeps it");
            marks.RemoveBookmark("https://www.zoo.cz/");
            marks.Flush();
            Eq(new Library().IsBookmarked("https://www.zoo.cz/"), false, "bookmark removed on disk");
            File.WriteAllText(Store.PathOf("bookmarks.json"), "{broken");
            Eq(new Library().FindBookmarks("").Count, 0, "damaged bookmarks don't crash");
            Eq(File.Exists(Store.PathOf("bookmarks.json.damaged")), true, "damaged bookmarks kept");
            Settings.Current.Bookmarks = false;

            var big = new Library();
            for (var i = 0; i < 20000; i++) big.AddVisit($"https://site{i % 997}.com/page/{i}", $"Page number {i}");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 20; i++) big.Suggest("page 199", 7);
            Console.WriteLine($"suggestions over 20,000 pages: {watch.Elapsed.TotalMilliseconds / 20:F1} ms per key press");
        }
        finally { if (Directory.Exists(Store.Dir)) Directory.Delete(Store.Dir, true); }
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed;
    }
}
