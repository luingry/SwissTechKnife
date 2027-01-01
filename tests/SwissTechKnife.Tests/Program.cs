using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SwissTechKnife.Core;

namespace SwissTechKnife.Tests
{
    internal static partial class Program
    {
        private static int _failed;
        private static int _passed;

        private static int Main()
        {
            Run("Module ids reject path tricks", ModuleIds);
            Run("Versions compare numerically", Versions);
            Run("Catalog entries can require a newer host", MinHostVersion);
            Run("Catalog drops invalid and duplicate entries", CatalogSanitize);
            Run("Catalog package URLs resolve relative to the catalog", PackageUris);
            Run("Catalog timeout falls back to the saved catalog; a user cancellation does not", CatalogTimeout);
            Run("Saved catalog loads without the network, only for its own address", CatalogSaved);
            Run("A repeated catalog check only delivers a catalog that changed", CatalogCheck);
            Run("An announced catalog is read from its commit, not from the branch's cached file", CatalogAnnounced);
            Run("Update checks run every 2 minutes unless announced or another frequency was chosen", Schedule);
            Run("The update listener reports announced catalogs and comes back after a drop", ListenerReconnects);
            Run("IPv4 takes over only when IPv6 does not answer", Ipv4TakesOver);
            Run("A failed request looks for the route again", FailedRequestProbesAgain);
            Run("Install extracts a valid package", InstallValid);
            Run("Install refuses a hash mismatch and leaves nothing behind", InstallHashMismatch);
            Run("Install refuses zip-slip entries", InstallZipSlip);
            Run("Install refuses a package for another module", InstallWrongId);
            Run("Install refuses a newer SDK contract", InstallNewerSdk);
            Run("module.json tolerates catalog-only fields such as releaseNotes", ManifestReleaseNotes);
            Run("State survives a corrupt state.json via .bak", StateBackup);
            Run("Garbage collection removes orphan folders", CollectGarbage);
            Run("Garbage collection keeps the self-update record and installer", CollectGarbageKeepsHostUpdate);
            Run("SHA-256 text is 64 hex characters", Sha256Format);
            Run("Host update is offered only for a newer, valid release", HostOffered);
            Run("Host update notes cover running (exclusive) to offered (inclusive)", HostNotes);
            Run("Catalog keeps a valid host entry and drops an invalid one", HostSanitize);
            Run("Host update outcome follows the running version", HostOutcome);
            Run("Installer command line is unattended and quoted", HostArguments);
            Run("Installer download verifies SHA-256 and reuses a verified file", HostDownload);
            Run("Installer download refuses a hash mismatch and keeps nothing", HostDownloadMismatch);
            Run("Every UI string has a pt-BR translation; unknown languages fall back to English", Localization);
            Run("Catalog tile images are opaque, full-bleed 256 px squares", CatalogTileImages);
            Run("The theme alone makes scrolling follow the wheel delta (SmoothMice, touchpads)", WheelFollowsDelta);
            RunReliability();

            Console.WriteLine();
            Console.WriteLine($"{_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine("  PASS  " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("  FAIL  " + name + ": " + ex.Message);
            }
        }

        /// <summary>Only the theme is loaded, as in a module's development host: nothing here installs the handler.</summary>
        private static void WheelFollowsDelta()
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    new Application();
                    var theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/SwissTechKnife.Sdk;component/Theme/Theme.xaml") };
                    var viewer = new ScrollViewer { Resources = theme, Content = new Border { Height = 5000 } };
                    double Scroll(int delta, int messages)
                    {
                        double from = viewer.VerticalOffset;
                        for (int i = 0; i < messages; i++)
                        {
                            viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = UIElement.MouseWheelEvent });
                        }
                        viewer.UpdateLayout();
                        return viewer.VerticalOffset - from;
                    }
                    viewer.Measure(new Size(300, 200));
                    viewer.Arrange(new Rect(0, 0, 300, 200));
                    viewer.UpdateLayout();
                    double notch = Scroll(-120, 1);
                    double smooth = Scroll(-8, 15);
                    Assert(notch > 0, "a whole notch scrolls");
                    Assert(Math.Abs(smooth - notch) < 0.5, $"15 messages of 8 are one notch: {smooth} instead of {notch}");
                    Assert(Math.Abs(Scroll(8, 15) + notch) < 0.5, "and back");
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
            {
                throw new Exception(failure.Message, failure);
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }

        private static void Throws<T>(Action action, string message) where T : Exception
        {
            try
            {
                action();
            }
            catch (T)
            {
                return;
            }
            catch (AggregateException ex) when (ex.InnerException is T)
            {
                return;
            }
            throw new Exception(message);
        }

        // ── Tests ─────────────────────────────────────────────

        private static void Localization()
        {
            string missing = string.Join(", ", Strings.MissingTranslations());
            Assert(missing.Length == 0, "missing pt-BR strings: " + missing);
            Assert(Strings.Normalize(null) == Strings.English && Strings.Normalize("fr") == Strings.English, "unknown language is English");
            Assert(Strings.Normalize("PT-br") == Strings.PortugueseBrazil, "language codes are case-insensitive");
            try
            {
                Strings.SetLanguage(Strings.PortugueseBrazil);
                Assert(Strings.Get("Install") == "Instalar", "pt-BR table is used");
                Assert(Strings.Get("NoSuchKey") == "NoSuchKey", "unknown key returns itself");
            }
            finally
            {
                Strings.SetLanguage(Strings.English);
            }
            Assert(Strings.Get("Install") == "Install", "English is restored");
        }

        /// <summary>The rule in docs/DESIGN_SYSTEM.md ("Module tile images"): the host fills the whole tile with the image and rounds
        /// its corners, so a margin, plate or rounded corner of its own shows as a border. Fix with scripts/normalize-module-icon.ps1.</summary>
        private static void CatalogTileImages()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "catalog", "catalog.json"))) dir = Path.GetDirectoryName(dir);
            Assert(dir != null, "repository catalog found");
            Catalog catalog = Json.Deserialize<Catalog>(File.ReadAllBytes(Path.Combine(dir, "catalog", "catalog.json")));
            foreach (CatalogEntry module in catalog.Modules.Where(m => !string.IsNullOrWhiteSpace(m.IconImage)))
            {
                string path = Path.Combine(dir, "catalog", module.IconImage.Replace('/', Path.DirectorySeparatorChar));
                Assert(File.Exists(path), module.Id + ": " + module.IconImage + " exists");
                using (var image = new System.Drawing.Bitmap(path))
                {
                    Assert(image.Width == 256 && image.Height == 256, module.Id + ": 256x256, not " + image.Width + "x" + image.Height);
                    for (int y = 0; y < image.Height; y += 5)
                    {
                        for (int x = 0; x < image.Width; x += 5)
                        {
                            Assert(image.GetPixel(x, y).A == 255, module.Id + ": opaque to the edges (transparent at " + x + "," + y + ")");
                        }
                    }
                }
            }
        }

        private static void ModuleIds()
        {
            foreach (string ok in new[] { "smooth-mice", "winput-lan", "aq-tracker", "a1" })
            {
                Assert(ModuleId.IsValid(ok), ok + " should be valid");
            }
            foreach (string bad in new[] { null, "", "a", "../x", "..", "A-b", "-x", "x/y", "x\\y", "x.y", "c:", new string('a', 65) })
            {
                Assert(!ModuleId.IsValid(bad), (bad ?? "null") + " should be invalid");
            }
        }

        private static void Versions()
        {
            Assert(VersionText.IsNewer("1.10.0", "1.9.9"), "1.10.0 > 1.9.9");
            Assert(!VersionText.IsNewer("1.0.0", "1.0.0"), "equal is not newer");
            Assert(VersionText.IsNewer("2.0", "1.9.9"), "2.0 > 1.9.9");
            Assert(!VersionText.IsNewer("1.2.3-beta", "1.2.3"), "pre-release suffix ignored");
            Assert(VersionText.ParseOrZero("garbage") == new Version(0, 0, 0), "garbage parses to zero");
        }

        private static void MinHostVersion()
        {
            Assert(!new CatalogEntry().RequiresNewerHost("0.5.0"), "no minimum accepts any host");
            Assert(new CatalogEntry { MinHostVersion = "0.5.1" }.RequiresNewerHost("0.5.0"), "older host is refused");
            Assert(!new CatalogEntry { MinHostVersion = "0.5.1" }.RequiresNewerHost("0.5.1"), "equal host is accepted");
            Assert(!new CatalogEntry { MinHostVersion = "0.5.1" }.RequiresNewerHost("0.10.0"), "newer host is accepted");
        }

        private static string Sha(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return FileDownload.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
            }
        }

        private static HostRelease Release(string version, string sha = null) => new HostRelease
        {
            Version = version,
            Installer = "SwissTechKnife-" + version + "-setup.exe",
            Sha256 = sha ?? new string('a', 64),
            Size = 10,
            ReleaseNotes = new List<ReleaseNote>
            {
                new ReleaseNote { Version = "0.3.0", Notes = { "old" } },
                new ReleaseNote { Version = "0.5.0", Notes = { "future" } },
                new ReleaseNote { Version = "0.3.1", Notes = { "fix" } },
                new ReleaseNote { Version = "0.4.0", Notes = { "new" } },
                new ReleaseNote { Version = "bad", Notes = { "ignored" } },
                null,
            },
        };

        private static void Sha256Format()
        {
            Assert(HostUpdate.IsSha256(new string('a', 64)), "lowercase hex");
            Assert(HostUpdate.IsSha256(" " + new string('F', 64) + " "), "uppercase, trimmed");
            Assert(!HostUpdate.IsSha256(new string('a', 63)), "too short");
            Assert(!HostUpdate.IsSha256(new string('g', 64)), "not hex");
            Assert(!HostUpdate.IsSha256(null), "null");
            Assert(FileDownload.HashEquals("ABC", " abc "), "hash compare ignores case and spaces");
            Assert(!FileDownload.HashEquals("abc", null), "missing expected hash never matches");
        }

        private static void HostOffered()
        {
            Assert(HostUpdate.IsOffered(Release("0.4.0"), "0.3.0"), "newer is offered");
            Assert(!HostUpdate.IsOffered(Release("0.3.0"), "0.3.0"), "same version is not offered");
            Assert(!HostUpdate.IsOffered(Release("0.2.9"), "0.3.0"), "older is not offered");
            Assert(HostUpdate.IsOffered(Release("0.10.0"), "0.9.0"), "numeric ordering");
            Assert(!HostUpdate.IsOffered(null, "0.3.0"), "no entry");
            Assert(!HostUpdate.IsOffered(Release("x.y"), "0.3.0"), "unparseable version");
            Assert(!HostUpdate.IsOffered(Release("0.4.0", "nothex"), "0.3.0"), "bad hash");
            HostRelease noInstaller = Release("0.4.0");
            noInstaller.Installer = " ";
            Assert(!HostUpdate.IsOffered(noInstaller, "0.3.0"), "no installer");
            Assert(HostUpdate.InstallerFileName("0.4.0") == "SwissTechKnife-0.4.0-setup.exe", "installer file name");
            Assert(HostUpdate.InstallerFileName(@"..\..\evil") == "SwissTechKnife-0.0.0-setup.exe", "version cannot inject a path");
        }

        private static void HostNotes()
        {
            IReadOnlyList<ReleaseNote> notes = HostUpdate.NotesFor(Release("0.4.0"), "0.3.0");
            Assert(string.Join(",", notes.Select(n => n.Version)) == "0.4.0,0.3.1", "newest first, (0.3.0, 0.4.0]: " + string.Join(",", notes.Select(n => n.Version)));
            Assert(HostUpdate.NotesFor(Release("0.3.0"), "0.3.0").Count == 0, "no notes without an update");
            HostRelease bare = Release("0.4.0");
            bare.ReleaseNotes = null;
            Assert(HostUpdate.NotesFor(bare, "0.3.0").Count == 0, "missing notes");
            Assert(HostUpdate.NotesOf(Release("0.4.0"), "0.3.1").Single().Version == "0.3.1", "running version's own notes");
            Assert(HostUpdate.NotesOf(Release("0.4.0"), "0.2.9").Count == 0, "no notes for an unknown version");
            Assert(HostUpdate.NotesOf(bare, "0.4.0").Count == 0 && HostUpdate.NotesOf(null, "0.4.0").Count == 0, "no catalog notes");
        }

        private static void HostSanitize()
        {
            Catalog clean = CatalogClient.Sanitize(new Catalog { Host = Release("0.4.0") });
            Assert(clean.Host != null && clean.Host.Version == "0.4.0", "valid host kept");
            Catalog dirty = CatalogClient.Sanitize(new Catalog { Host = Release("0.4.0", "short") });
            Assert(dirty.Host == null, "invalid host dropped");
            byte[] json = Encoding.UTF8.GetBytes("{\"schema\":1,\"modules\":[],\"host\":{\"version\":\"0.4.0\",\"installer\":\"x.exe\",\"sha256\":\"" + new string('b', 64) + "\",\"size\":5,\"releaseNotes\":[{\"version\":\"0.4.0\",\"date\":\"2026-10-20\",\"notes\":[\"Automatic updates.\"]}]}}");
            Catalog parsed = CatalogClient.Sanitize(Json.Deserialize<Catalog>(json));
            Assert(parsed.Host?.ReleaseNotes?.Single().Notes.Single() == "Automatic updates.", "host entry parses from catalog.json");
            Assert(CatalogClient.Sanitize(Json.Deserialize<Catalog>(Encoding.UTF8.GetBytes("{\"modules\":[]}"))).Host == null, "catalog without host");
        }

        private static void HostOutcome()
        {
            var pending = new PendingHostUpdate { FromVersion = "0.3.0", ToVersion = "0.4.0" };
            Assert(HostUpdate.Evaluate(pending, "0.4.0") == HostUpdateOutcome.Succeeded, "target running");
            Assert(HostUpdate.Evaluate(pending, "0.4.1") == HostUpdateOutcome.Succeeded, "newer than target running");
            Assert(HostUpdate.Evaluate(pending, "0.3.0") == HostUpdateOutcome.Failed, "old version still running");
            Assert(HostUpdate.Evaluate(null, "0.3.0") == HostUpdateOutcome.None, "no attempt");
            Assert(HostUpdate.Evaluate(new PendingHostUpdate { ToVersion = "?" }, "0.3.0") == HostUpdateOutcome.None, "unusable record");
        }

        private static void HostArguments()
        {
            string args = HostUpdate.InstallerArguments(@"C:\Users\A B\log.txt", @"C:\Users\A B\s.signal", @"Local\SwissTechKnife.Host", @"C:\Program Files\SwissTechKnife\SwissTechKnife.exe");
            foreach (string flag in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/STKUPDATE" })
            {
                Assert(args.Contains(flag), "missing " + flag);
            }
            Assert(args.Contains("\"/LOG=C:\\Users\\A B\\log.txt\""), "log path quoted: " + args);
            Assert(args.Contains("\"/STKAPP=C:\\Program Files\\SwissTechKnife\\SwissTechKnife.exe\""), "app path quoted");
            Assert(!HostUpdate.InstallerArguments("a\"b", "s", "m", "x").Contains("a\"b"), "quotes cannot break out");
        }

        private static void HostDownload()
        {
            using (var sandbox = new Sandbox())
            {
                string source = sandbox.FeedFile("SwissTechKnife-0.4.0-setup.exe", "installer bytes");
                HostRelease release = Release("0.4.0", Sha("installer bytes"));
                release.Size = "installer bytes".Length;
                var updater = new HostUpdater(sandbox.Paths);
                string path = updater.DownloadAsync(release, new Uri(source), null, CancellationToken.None).GetAwaiter().GetResult();
                Assert(path == Path.Combine(sandbox.Paths.Downloads, "SwissTechKnife-0.4.0-setup.exe"), "lands in downloads: " + path);
                Assert(File.ReadAllText(path) == "installer bytes", "content copied");
                Assert(Directory.GetFiles(sandbox.Paths.Downloads).Length == 1, "no partial files left");

                File.Delete(source);
                string again = updater.DownloadAsync(release, new Uri(source), null, CancellationToken.None).GetAwaiter().GetResult();
                Assert(again == path, "verified download reused without the source");
            }
        }

        private static void HostDownloadMismatch()
        {
            using (var sandbox = new Sandbox())
            {
                string source = sandbox.FeedFile("SwissTechKnife-0.4.0-setup.exe", "tampered");
                var updater = new HostUpdater(sandbox.Paths);
                Throws<HostUpdateException>(() => updater.DownloadAsync(Release("0.4.0", Sha("original")), new Uri(source), null, CancellationToken.None).GetAwaiter().GetResult(), "mismatch must throw");
                Assert(!Directory.EnumerateFiles(sandbox.Paths.Downloads).Any(), "nothing kept after a mismatch");
            }
        }

        /// <summary>HttpClient reports a timeout as a cancellation: it used to skip the fallback and leave modules without icons.</summary>
        private static void CatalogTimeout()
        {
            var silent = new TcpListener(IPAddress.Loopback, 0); // accepts connections and never answers
            silent.Start();
            try
            {
                using (var sandbox = new Sandbox())
                using (var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(400) })
                {
                    var uri = new Uri("http://127.0.0.1:" + ((IPEndPoint)silent.LocalEndpoint).Port + "/catalog.json");
                    SaveCatalog(sandbox.Paths, uri);
                    var client = new CatalogClient(sandbox.Paths, http);
                    CatalogResult result = client.LoadAsync(uri, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(result.FromCache && result.Catalog.Modules.Count == 1, "saved catalog used");
                    Assert(result.Error is HttpRequestException, "timeout reported as a network failure: " + result.Error);

                    using (var cancel = new CancellationTokenSource(100))
                    {
                        Throws<OperationCanceledException>(() => client.LoadAsync(uri, cancel.Token).GetAwaiter().GetResult(), "cancellation must pass through");
                    }
                }
            }
            finally
            {
                silent.Stop();
            }
        }

        private static void CatalogSaved()
        {
            using (var sandbox = new Sandbox())
            {
                var uri = new Uri("https://catalog.invalid/catalog.json");
                var client = new CatalogClient(sandbox.Paths);
                Assert(client.TryLoadSavedAsync(uri, CancellationToken.None).GetAwaiter().GetResult() == null, "nothing saved yet");
                SaveCatalog(sandbox.Paths, uri);
                CatalogResult saved = client.TryLoadSavedAsync(uri, CancellationToken.None).GetAwaiter().GetResult();
                Assert(saved.Catalog.Modules.Count == 1 && saved.Error == null, "saved catalog read");
                Assert(client.TryLoadSavedAsync(new Uri("https://other.invalid/catalog.json"), CancellationToken.None).GetAwaiter().GetResult() == null, "another address has no saved catalog");
            }
        }

        private static void CatalogCheck()
        {
            using (var sandbox = new Sandbox())
            {
                var server = new CatalogHandler { Module = "first", ETag = "\"1\"" };
                using (var http = new HttpClient(server))
                {
                    var uri = new Uri("https://catalog.invalid/catalog.json");
                    var client = new CatalogClient(sandbox.Paths, http);
                    CatalogResult Check() => client.CheckAsync(uri, CancellationToken.None).GetAwaiter().GetResult();

                    Assert(Check().Catalog.Modules.Single().Id == "first", "the first check delivers the catalog");
                    Assert(Check() == null && server.NotModified == 1, "unchanged: answered by the ETag alone");

                    server.Module = "second";
                    server.ETag = "\"2\"";
                    Assert(Check().Catalog.Modules.Single().Id == "second", "a changed catalog is delivered");
                    CatalogResult saved = client.TryLoadSavedAsync(uri, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(saved.Catalog.Modules.Single().Id == "second", "and saved for offline starts");

                    server.ETag = null;
                    Assert(Check() == null && Check() == null && server.NotModified == 1, "unchanged content without an ETag");

                    server.Fail = true;
                    Throws<HttpRequestException>(() => Check(), "an unreachable source must reach the caller");
                    server.Fail = false;
                    Assert(Check() == null, "a failed check does not forget the catalog shown");

                    server.Fail = true;
                    Assert(client.LoadAsync(uri, CancellationToken.None).GetAwaiter().GetResult().Error != null, "failed load");
                    server.Fail = false;
                    Assert(Check() != null, "after a failed load the next check delivers the catalog again");
                }
            }
        }

        private static void CatalogAnnounced()
        {
            using (var sandbox = new Sandbox())
            {
                var server = new CatalogHandler { Module = "first", ETag = "\"1\"" };
                using (var http = new HttpClient(server))
                {
                    var published = new Uri(CatalogClient.DefaultCatalogUrl);
                    string commit = new string('a', 40);
                    var client = new CatalogClient(sandbox.Paths, http);
                    client.CheckAsync(published, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(server.Requested == published, "the branch until something is announced");

                    Assert(client.Announce(commit) && !client.Announce(commit), "a repeated announcement is not news");
                    server.Module = "second";
                    server.ETag = "\"2\"";
                    CatalogResult result = client.CheckAsync(published, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(server.Requested.AbsoluteUri == published.AbsoluteUri.Replace("/main/", "/" + commit + "/"), "read from the commit: " + server.Requested);
                    Assert(result.Source == published && result.Catalog.Modules.Single().Id == "second", "still known by the published address");
                    Assert(client.TryLoadSavedAsync(published, CancellationToken.None).GetAwaiter().GetResult() != null, "and saved under it");

                    client.LoadAsync(published, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(server.Requested.AbsoluteUri.Contains(commit), "a manual check does not go back to the older file");
                    var other = new Uri("https://catalog.invalid/catalog.json");
                    client.LoadAsync(other, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(server.Requested == other, "another catalog is left alone");
                }
            }
        }

        private static void ListenerReconnects()
        {
            string first = new string('1', 40), second = new string('2', 40);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using (var server = new HttpListener())
            using (var heard = new System.Collections.Concurrent.BlockingCollection<string>())
            using (var listener = new UpdateListener(new Uri("ws://localhost:" + port + "/updates"), heard.Add, TimeSpan.FromMilliseconds(50)))
            {
                server.Prefixes.Add("http://localhost:" + port + "/");
                server.Start();
                System.Net.WebSockets.WebSocket Accept()
                {
                    Task<HttpListenerContext> request = server.GetContextAsync();
                    Assert(request.Wait(10000), "the app connects");
                    return request.Result.AcceptWebSocketAsync(null).GetAwaiter().GetResult().WebSocket;
                }
                void Send(System.Net.WebSockets.WebSocket socket, string text) => socket.SendAsync(new ArraySegment<byte>(System.Text.Encoding.UTF8.GetBytes(text)),
                    System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
                string Next() => heard.TryTake(out string commit, 10000) ? commit : null;

                listener.Listen(true);
                listener.Listen(true); // no second connection
                System.Net.WebSockets.WebSocket connection = Accept();
                Send(connection, "something newer");
                Send(connection, "catalog ../../evil");
                Send(connection, "catalog " + first + new string('x', 600));
                Send(connection, "catalog " + first);
                Assert(Next() == first && heard.Count == 0, "only a well-formed announcement counts");
                Assert(listener.IsConnected, "connected");

                connection.Abort();
                connection = Accept();
                Send(connection, "catalog " + second);
                Assert(Next() == second && listener.IsConnected, "back after a drop");

                Task<HttpListenerContext> another = server.GetContextAsync();
                listener.Listen(false);
                Assert(!listener.IsConnected && !another.Wait(500), "stays away once stopped");
                connection.Abort();
            }
        }

        private sealed class CatalogHandler : HttpMessageHandler
        {
            public Uri Requested;
            public string Module;
            public string ETag;
            public bool Fail;
            public int NotModified;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requested = request.RequestUri;
                if (Fail)
                {
                    return Task.FromException<HttpResponseMessage>(new HttpRequestException("scripted"));
                }
                if (ETag != null && request.Headers.IfNoneMatch.Any(t => t.ToString() == ETag))
                {
                    NotModified++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"schema\":1,\"modules\":[{\"id\":\"" + Module + "\",\"name\":\"Module\"}]}"),
                };
                if (ETag != null)
                {
                    response.Headers.TryAddWithoutValidation("ETag", ETag);
                }
                return Task.FromResult(response);
            }
        }

        private static void Schedule()
        {
            var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
            bool Due(string frequency, TimeSpan ago) => UpdateSchedule.IsDue(frequency, UpdateSchedule.FormatUtc(now - ago), now);
            Assert(Due(null, TimeSpan.FromMinutes(2)) && !Due(null, TimeSpan.FromSeconds(119)), "every 2 minutes by default");
            bool Listening(string frequency, TimeSpan ago) => UpdateSchedule.IsDue(frequency, UpdateSchedule.FormatUtc(now - ago), now, listening: true);
            Assert(!Listening(null, TimeSpan.FromMinutes(59)) && Listening(null, TimeSpan.FromHours(1)), "hourly while updates are announced");
            Assert(Listening("daily", TimeSpan.FromDays(1)) && !Listening("never", TimeSpan.FromDays(999)), "other frequencies do not change");
            Assert(!Due("daily", TimeSpan.FromHours(23)) && Due("daily", TimeSpan.FromDays(1)), "a chosen daily check stays daily");
            Assert(!Due("weekly", TimeSpan.FromDays(6)) && !Due("never", TimeSpan.FromDays(999)), "weekly and never");
            Assert(UpdateSchedule.IsDue(null, null, now), "never checked before");
        }

        private static void SaveCatalog(HostPaths paths, Uri source)
        {
            File.WriteAllText(paths.CatalogCacheFile, "{\"schema\":1,\"modules\":[{\"id\":\"saved\",\"name\":\"Saved\"}]}");
            File.WriteAllText(paths.CatalogCacheFile + ".source", source.AbsoluteUri);
        }

        private static void Ipv4TakesOver()
        {
            var both = new[] { IPAddress.IPv6Loopback, IPAddress.Loopback };
            Assert(Ipv4Wins(both, six: null, four: 0), "IPv6 silent, IPv4 alive");
            Assert(Ipv4Wins(both, six: null, four: 400), "IPv6 silent, IPv4 slower than the head start");
            Assert(Ipv4Wins(both, six: -1, four: 0), "IPv6 refused, IPv4 alive");
            Assert(Ipv4Wins(both, six: -1, four: 400), "IPv6 refused, IPv4 slow");
            Assert(!Ipv4Wins(both, six: 30, four: 0), "IPv6 kept while it answers within the head start");
            Assert(!Ipv4Wins(both, six: 300, four: null), "IPv6 kept when it is the first to answer");
            Assert(!Ipv4Wins(both, six: -1, four: -1), "offline: nothing to switch to");
            Assert(!Ipv4Wins(new[] { IPAddress.Loopback }, six: null, four: 0), "nothing to skip without IPv6 addresses");
        }

        /// <param name="six">Milliseconds until the address answers; -1 refuses at once, null stays silent for 2 s.</param>
        private static bool Ipv4Wins(IPAddress[] addresses, int? six, int? four)
        {
            return Ipv4Fallback.OnlyIpv4AnswersAsync(addresses, async address =>
            {
                int? after = address.AddressFamily == AddressFamily.InterNetworkV6 ? six : four;
                if (after == -1)
                {
                    return false;
                }
                await Task.Delay(after ?? 2000).ConfigureAwait(false);
                return after != null;
            }, TimeSpan.FromMilliseconds(150)).GetAwaiter().GetResult();
        }

        /// <summary>A wrong answer used to stay for 10 minutes, and every update check in between timed out.</summary>
        private static void FailedRequestProbesAgain()
        {
            var inner = new ScriptedHandler();
            var handler = new Ipv4Fallback(inner);
            var uri = new Uri("http://localhost:9/");
            using (var http = new HttpClient(handler))
            {
                http.GetAsync(uri).GetAwaiter().GetResult().Dispose();
                Assert(handler.Remembers(uri), "the route is remembered after a success");
                inner.Fail = true;
                Throws<HttpRequestException>(() => http.GetAsync(uri).GetAwaiter().GetResult(), "the failure must reach the caller");
                Assert(!handler.Remembers(uri), "the route is forgotten after a failure");
            }
        }

        private sealed class ScriptedHandler : HttpMessageHandler
        {
            public bool Fail;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Fail ? Task.FromException<HttpResponseMessage>(new HttpRequestException("scripted")) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }

        private static void CatalogSanitize()
        {
            var catalog = new Catalog
            {
                Modules = new List<CatalogEntry>
                {
                    new CatalogEntry { Id = "good", Name = "Good" },
                    new CatalogEntry { Id = "good", Name = "Duplicate" },
                    new CatalogEntry { Id = "../evil", Name = "Evil" },
                    new CatalogEntry { Id = "noname" },
                    null,
                },
            };
            Catalog clean = CatalogClient.Sanitize(catalog);
            Assert(clean.Modules.Count == 1 && clean.Modules[0].Name == "Good", "only the first valid entry survives");
        }

        private static void PackageUris()
        {
            var http = new Uri("https://example.com/feed/catalog.json");
            Assert(CatalogClient.TryResolve(http, "a-1.0.0.zip", out Uri package) && package.ToString() == "https://example.com/feed/a-1.0.0.zip", "relative http");
            Assert(CatalogClient.TryResolve(http, "https://cdn.example.com/a.zip", out package) && package.Host == "cdn.example.com", "absolute wins");
            foreach (string refused in new[] { "http://cdn.example.com/a.zip", @"C:\a.zip", "file:///C:/a.zip", @"\\server\share\a.zip", "http://localhost/a.zip" })
            {
                Assert(!CatalogClient.TryResolve(http, refused, out _), "a published catalog must not name " + refused);
            }
            foreach (string source in new[] { "file:///C:/feed/catalog.json", "http://localhost:8080/catalog.json" })
            {
                Assert(CatalogClient.TryResolve(new Uri(source), "a.zip", out _), "a development feed names its own files: " + source);
                Assert(!CatalogClient.TryResolve(new Uri(source), "http://cdn.example.com/a.zip", out _), "but no plain http elsewhere");
            }
            Uri remote = CatalogClient.ResolveCatalogUri(null, @"C:\App");
            Assert(remote.AbsoluteUri == CatalogClient.DefaultCatalogUrl, "default catalog is the published one: " + remote);
            Uri bundled = CatalogClient.BundledCatalogUri(@"C:\App");
            Assert(bundled.IsFile && bundled.LocalPath == @"C:\App\feed\catalog.json", "bundled catalog is next to the exe: " + bundled.LocalPath);
            Uri relative = CatalogClient.ResolveCatalogUri(@"feed\catalog.json", @"C:\App");
            Assert(relative.IsFile && relative.LocalPath == @"C:\App\feed\catalog.json", "relative setting resolves next to the exe");
        }

        private static void InstallValid()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("demo"), ("Demo.dll", "x"));
                InstalledModule installed = sandbox.Install(Entry("demo", zip), zip);
                string folder = Path.Combine(sandbox.Paths.ModuleRoot("demo"), installed.Folder);
                Assert(File.Exists(Path.Combine(folder, "Demo.dll")), "entry assembly extracted");
                Assert(installed.Version == "1.0.0" && installed.Enabled, "state reflects the manifest");
                Assert(!Directory.EnumerateDirectories(sandbox.Paths.ModuleRoot("demo"), ".staging-*").Any(), "staging cleaned");
                Assert(!Directory.EnumerateFiles(sandbox.Paths.Downloads).Any(), "download cleaned");
            }
        }

        private static void InstallHashMismatch()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("demo"), ("Demo.dll", "x"));
                CatalogEntry entry = Entry("demo", zip);
                entry.Sha256 = new string('0', 64);
                Throws<ModuleInstallException>(() => sandbox.Install(entry, zip), "mismatch must throw");
                Assert(!Directory.Exists(sandbox.Paths.ModuleRoot("demo")) || !Directory.EnumerateFileSystemEntries(sandbox.Paths.ModuleRoot("demo")).Any(), "nothing installed");
            }
        }

        private static void InstallZipSlip()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("demo"), ("Demo.dll", "x"), ("../../escaped.txt", "pwned"));
                Throws<ModuleInstallException>(() => sandbox.Install(Entry("demo", zip), zip), "zip-slip must throw");
                Assert(!File.Exists(Path.Combine(sandbox.Paths.Modules, "escaped.txt")) && !File.Exists(Path.Combine(sandbox.Paths.Root, "escaped.txt")), "nothing escaped");
            }
        }

        private static void InstallWrongId()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("other"), ("Demo.dll", "x"));
                Throws<ModuleInstallException>(() => sandbox.Install(Entry("demo", zip), zip), "id mismatch must throw");
            }
        }

        private static void InstallNewerSdk()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("demo", sdk: 99), ("Demo.dll", "x"));
                Throws<ModuleInstallException>(() => sandbox.Install(Entry("demo", zip), zip), "newer sdk must throw");
            }
        }

        private static void StateBackup()
        {
            using (var sandbox = new Sandbox())
            {
                var store = new StateStore(sandbox.Paths);
                store.Load();
                store.Upsert(new InstalledModule { Id = "demo", Version = "1.0.0", Folder = "1.0.0", Manifest = Manifest("demo") });
                store.SetEnabled("demo", false); // second write creates state.json.bak with the first state
                File.WriteAllText(sandbox.Paths.StateFile, "{ corrupt");
                var reloaded = new StateStore(sandbox.Paths);
                reloaded.Load();
                Assert(reloaded.Find("demo") != null, "backup state recovered");
            }
        }

        private static void CollectGarbage()
        {
            using (var sandbox = new Sandbox())
            {
                var store = new StateStore(sandbox.Paths);
                store.Load();
                store.Upsert(new InstalledModule { Id = "demo", Version = "1.0.0", Folder = "1.0.0", Manifest = Manifest("demo") });
                string kept = Path.Combine(sandbox.Paths.ModuleRoot("demo"), "1.0.0");
                string orphanVersion = Path.Combine(sandbox.Paths.ModuleRoot("demo"), "0.9.0");
                string orphanModule = Path.Combine(sandbox.Paths.Modules, "gone", "1.0.0");
                foreach (string dir in new[] { kept, orphanVersion, orphanModule })
                {
                    Directory.CreateDirectory(dir);
                }
                store.CollectGarbage();
                Assert(Directory.Exists(kept), "installed version kept");
                Assert(!Directory.Exists(orphanVersion), "old version removed");
                Assert(!Directory.Exists(Path.Combine(sandbox.Paths.Modules, "gone")), "uninstalled module removed");
            }
        }

        private static void CollectGarbageKeepsHostUpdate()
        {
            using (var sandbox = new Sandbox())
            {
                string[] kept = { "host-update.json", "host-update.signal", "host-update-0.4.0.log", "SwissTechKnife-0.4.0-setup.exe" };
                string[] removed = { "demo-1a2b.zip", "SwissTechKnife-0.4.0-setup.exe.1a2b3c4d.partial" };
                foreach (string name in kept.Concat(removed))
                {
                    File.WriteAllText(Path.Combine(sandbox.Paths.Downloads, name), "x");
                }
                var store = new StateStore(sandbox.Paths);
                store.Load();
                store.CollectGarbage();
                foreach (string name in kept)
                {
                    Assert(File.Exists(Path.Combine(sandbox.Paths.Downloads, name)), name + " must survive the restart the update causes");
                }
                foreach (string name in removed)
                {
                    Assert(!File.Exists(Path.Combine(sandbox.Paths.Downloads, name)), name + " should be cleaned");
                }
            }
        }

        // ── Helpers ───────────────────────────────────────────

        private static void ManifestReleaseNotes()
        {
            const string json = "{ \"id\": \"demo\", \"version\": \"1.2.0\", \"entryAssembly\": \"Demo.dll\", \"entryType\": \"Demo.Module\", \"sdkVersion\": 1, \"releaseNotes\": [{ \"version\": \"1.2.0\", \"notes\": [\"First.\"] }] }";
            ModuleManifest manifest = Json.Deserialize<ModuleManifest>(Encoding.UTF8.GetBytes(json));
            Assert(manifest.Id == "demo" && manifest.Version == "1.2.0" && manifest.EntryType == "Demo.Module", "known fields still read");
        }

        private static ModuleManifest Manifest(string id, int sdk = 1) => new ModuleManifest
        {
            Id = id,
            Version = "1.0.0",
            EntryAssembly = "Demo.dll",
            EntryType = "Demo.Module",
            SdkVersion = sdk,
        };

        private static CatalogEntry Entry(string id, string zip) => new CatalogEntry
        {
            Id = id,
            Name = id,
            Version = "1.0.0",
            Package = Path.GetFileName(zip),
            Sha256 = Sha256(zip),
            Size = new FileInfo(zip).Length,
        };

        private static string Sha256(string file)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(file))
            {
                return string.Concat(sha.ComputeHash(stream).Select(b => b.ToString("x2")));
            }
        }

        private sealed class Sandbox : IDisposable
        {
            private readonly string _dir = Path.Combine(Path.GetTempPath(), "stk-tests-" + Guid.NewGuid().ToString("N"));

            public Sandbox()
            {
                Paths = new HostPaths(Path.Combine(_dir, "root"));
                Paths.EnsureCreated();
                Directory.CreateDirectory(Path.Combine(_dir, "feed"));
            }

            public HostPaths Paths { get; }

            /// <summary>What has to be released before the folder can be deleted.</summary>
            public List<Action> Cleanup { get; } = new List<Action>();

            public string Package(string name, ModuleManifest manifest, params (string Path, string Content)[] files)
            {
                string zip = Path.Combine(_dir, "feed", name + ".zip");
                using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    Write(archive, "module.json", Encoding.UTF8.GetString(Json.Serialize(manifest)));
                    foreach (var file in files)
                    {
                        Write(archive, file.Path, file.Content);
                    }
                }
                return zip;
            }

            public string FeedFile(string name, string content)
            {
                string path = Path.Combine(_dir, "feed", name);
                File.WriteAllText(path, content);
                return path;
            }

            public InstalledModule Install(CatalogEntry entry, string zip)
            {
                var installer = new PackageInstaller(Paths, maxSdkVersion: 1);
                return installer.InstallAsync(entry, new Uri(zip), null, CancellationToken.None).GetAwaiter().GetResult();
            }

            public void Dispose()
            {
                Cleanup.ForEach(release => release());
                try
                {
                    Directory.Delete(_dir, recursive: true);
                }
                catch (IOException)
                {
                }
            }

            private static void Write(ZipArchive archive, string path, string content)
            {
                using (var writer = new StreamWriter(archive.CreateEntry(path).Open()))
                {
                    writer.Write(content);
                }
            }
        }
    }
}
