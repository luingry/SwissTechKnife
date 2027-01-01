using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.CSharp;
using SwissTechKnife.Core;
using SwissTechKnife.Modules;
using SwissTechKnife.Sdk;
using SwissTechKnife.ViewModels;

namespace SwissTechKnife.Tests
{
    /// <summary>Downloads, updates that fail to start, folders of installed modules and repeated crashes.</summary>
    internal static partial class Program
    {
        private static void RunReliability()
        {
            Run("Only https addresses are requested, also after a redirect", HttpsOnly);
            Run("A download stops at the size the catalog announces", DownloadLimit);
            Run("Install refuses a package that is not the version of the catalog", InstallWrongVersion);
            Run("State only accepts folders inside the modules folder", StateConfinement);
            Run("Nothing outside the modules folder is deleted, nor through a link", DeleteConfinement);
            Run("The installer cannot change between its check and its start", InstallerHeldOpen);
            Run("An installer that changed since the download is not started", InstallerChanged);
            Run("The replaced version goes only when the new one has started", UpdateKeepsPrevious);
            Run("An update that does not start goes back to the version before", UpdateGoesBack);
            Run("An update of a disabled module is settled when it is enabled", UpdateSettledLater);
            Run("A failed update that loads from files goes back with a restart", UpdateGoesBackAfterRestart);
            Run("A version that failed is not reinstalled automatically", FailedVersionNotRepaired);
            Run("Updates install on their own only where the user allowed it", AutoUpdateRules);
            Run("Automatic updates are remembered as one until the user looks at them", AutoUpdateUnseen);
            Run("An automatic update that does not start leaves nothing to show and is not tried again", AutoUpdateGoesBack);
            Run("A repaired module keeps its files after it starts", RepairKeepsFiles);
            Run("Going back needs the files of the version before", GoBackNeedsFiles);
            Run("The folder of an installed version is never deleted", InstalledFolderNotDeleted);
            Run("An exception is traced to the module that threw it", ExceptionOwner);
            Run("Three crashes soon after starting turn off the module they point to", CrashLoopTurnsOff);
            Run("Crashes no module can be blamed for leave the modules stopped once", CrashLoopUnknown);
            Run("Normal exits, restarts of the PC and ended processes are not crashes", NotACrash);
            Run("A start that lasts clears the crashes before it", StartThatLasts);
            Run("Windows' crash log names the module by its DLL", LoggedCrash);

            foreach (string left in Directory.GetDirectories(Path.GetTempPath(), "stk-tests-*").Where(d => Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)))
            {
                StateStore.TryDelete(left);
            }
        }

        // ── Downloads ─────────────────────────────────────────

        private static void HttpsOnly()
        {
            using (var sandbox = new Sandbox())
            using (var http = new HttpClient(new RedirectingHandler()))
            {
                var client = new CatalogClient(sandbox.Paths, http);
                CatalogResult Load(string uri) => client.LoadAsync(new Uri(uri), CancellationToken.None).GetAwaiter().GetResult();
                Assert(Load("https://catalog.invalid/ok").Error == null, "https works");
                Assert(Load("http://catalog.invalid/ok").Error != null, "plain http is refused");
                Assert(Load("https://catalog.invalid/moved").Error != null, "a redirect to plain http is refused");
                Assert(Load("http://127.0.0.1/ok").Error == null, "a local development server works");
            }
        }

        /// <summary>Answers like HttpClient after following a redirect: the response carries the last address.</summary>
        private sealed class RedirectingHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request.RequestUri.AbsolutePath == "/moved" ? new HttpRequestMessage(HttpMethod.Get, "http://elsewhere.invalid/") : request,
                    Content = new StringContent("{\"schema\":1,\"modules\":[{\"id\":\"demo\",\"name\":\"Demo\"}]}"),
                });
        }

        private static void DownloadLimit()
        {
            using (var sandbox = new Sandbox())
            {
                string target = Path.Combine(sandbox.Paths.Downloads, "demo.zip");
                void Copy(Uri uri, long size)
                {
                    File.Delete(target);
                    FileDownload.CopyAsync(uri, target, size, null, 1, CancellationToken.None).GetAwaiter().GetResult();
                }

                var file = new Uri(sandbox.FeedFile("plain.zip", new string('x', 2000)));
                Throws<DownloadTooLargeException>(() => Copy(file, 1000), "a file larger than announced");
                Copy(file, 2000);
                Copy(file, 0);
                Throws<DownloadTooLargeException>(() => Copy(file, FileDownload.MaxBytes + 1), "no catalog size goes beyond the absolute limit");

                // A server that never says how much it will send, and does not stop.
                var server = new TcpListener(IPAddress.Loopback, 0);
                server.Start();
                Task serving = Task.Run(() =>
                {
                    using (TcpClient connection = server.AcceptTcpClient())
                    using (NetworkStream stream = connection.GetStream())
                    {
                        stream.Read(new byte[4096], 0, 4096);
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n");
                        stream.Write(head, 0, head.Length);
                        var block = new byte[65536];
                        try
                        {
                            for (int i = 0; i < 1024; i++)
                            {
                                stream.Write(block, 0, block.Length);
                            }
                        }
                        catch (IOException)
                        {
                            // The client hung up, as it should.
                        }
                    }
                });
                Throws<DownloadTooLargeException>(() => Copy(new Uri("http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/demo.zip"), 100000), "an endless answer");
                Assert(new FileInfo(target).Length <= 100000, "nothing beyond the limit was written");
                Assert(serving.Wait(10000), "the connection was closed");
                server.Stop();

                string zip = sandbox.Package("demo", Manifest("demo"), ("Demo.dll", "x"));
                CatalogEntry entry = Entry("demo", zip);
                entry.Size--;
                Throws<ModuleInstallException>(() => sandbox.Install(entry, zip), "the module installer reports it");
                Throws<HostUpdateException>(() => new HostUpdater(sandbox.Paths).DownloadAsync(Release("0.4.0"), file, null, CancellationToken.None).GetAwaiter().GetResult(), "the host updater reports it");
            }
        }

        private static void InstallWrongVersion()
        {
            using (var sandbox = new Sandbox())
            {
                string zip = sandbox.Package("demo", Manifest("demo"), ("Demo.dll", "x"));
                foreach (string version in new[] { "1.0.1", "0.9.0", "", null })
                {
                    CatalogEntry entry = Entry("demo", zip);
                    entry.Version = version;
                    Throws<ModuleInstallException>(() => sandbox.Install(entry, zip), "catalog version '" + version + "' must throw");
                }
            }
        }

        // ── Folders of installed modules ──────────────────────

        private static void StateConfinement()
        {
            using (var sandbox = new Sandbox())
            {
                string outside = Path.Combine(sandbox.Paths.Root, "outside");
                Directory.CreateDirectory(outside);
                Directory.CreateDirectory(sandbox.Paths.ModuleRoot("linked"));
                Junction(sandbox, Path.Combine(sandbox.Paths.ModuleRoot("linked"), "1.0.0"), outside);
                Junction(sandbox, sandbox.Paths.ModuleRoot("linkedroot"), outside);
                Directory.CreateDirectory(Path.Combine(outside, "1.0.0"));

                InstalledModule Module(string id, string folder, string assembly = "Demo.dll")
                {
                    ModuleManifest manifest = Manifest(id);
                    manifest.EntryAssembly = assembly;
                    return new InstalledModule { Id = id, Version = "1.0.0", Folder = folder, Manifest = manifest };
                }
                InstalledModule badPrevious = Module("previous", "1.0.0");
                badPrevious.Previous = Module("previous", @"..\outside");
                var state = new HostState
                {
                    Modules = new List<InstalledModule>
                    {
                        Module("good", "1.0.0"), Module("parent", @"..\outside"), Module("dots", ".."), Module("dot", "."), Module("rooted", outside),
                        Module("nested", @"1.0.0\sub"), Module("stream", "1.0.0:x"), Module("linked", "1.0.0"), Module("linkedroot", "1.0.0"),
                        Module("assembly", "1.0.0", @"..\..\outside\Demo.dll"), badPrevious,
                    },
                };
                Json.WriteFileAtomic(sandbox.Paths.StateFile, state);
                var store = new StateStore(sandbox.Paths);
                store.Load();
                string kept = string.Join(",", store.Modules.Select(m => m.Id).OrderBy(id => id));
                Assert(kept == "good,previous", "accepted: " + kept);
                Assert(store.Find("previous").Previous == null, "the version to go back to is checked too");
            }
        }

        private static void DeleteConfinement()
        {
            using (var sandbox = new Sandbox())
            {
                HostPaths paths = sandbox.Paths;
                string data = paths.ModuleData("demo");
                string installed = Path.Combine(paths.ModuleRoot("demo"), "1.0.0");
                string old = Path.Combine(paths.ModuleRoot("demo"), "0.9.0");
                foreach (string folder in new[] { data, installed, old })
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "file.txt"), "x");
                }
                string link = Path.Combine(paths.Modules, "link");
                Junction(sandbox, link, paths.ModuleData("demo"));
                Json.WriteFileAtomic(paths.StateFile, new HostState
                {
                    Modules = new List<InstalledModule> { new InstalledModule { Id = "demo", Version = "1.0.0", Folder = "1.0.0", Manifest = Manifest("demo") } },
                    PendingDeletes = new List<string> { data, paths.Modules, Path.Combine(paths.Modules, @"..\data"), link, "relative", installed, paths.ModuleRoot("demo"), old },
                });
                var store = new StateStore(paths);
                store.Load();
                store.CollectGarbage();
                store.DeleteOrQueue(data);
                store.DeleteOrQueue(paths.Modules);
                Assert(File.Exists(Path.Combine(data, "file.txt")), "module data survives");
                Assert(File.Exists(Path.Combine(installed, "file.txt")), "the installed version survives a queued delete");
                Assert(!Directory.Exists(old), "a queued old version is deleted");
                Assert(Json.ReadFile<HostState>(paths.StateFile).PendingDeletes.Count == 0, "refused entries do not come back");
            }
        }

        /// <summary>A directory link that needs no special rights.</summary>
        private static void Junction(Sandbox sandbox, string link, string target)
        {
            sandbox.Cleanup.Add(() => Directory.Delete(link)); // A recursive delete refuses it.
            using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
            {
                process.WaitForExit();
                Assert(process.ExitCode == 0, "could not create a junction");
            }
        }

        // ── Installer ─────────────────────────────────────────

        private static void InstallerHeldOpen()
        {
            using (var sandbox = new Sandbox())
            {
                string installer = Path.Combine(sandbox.Paths.Downloads, "fake.exe");
                Compile(installer, @"
                    using System; using System.IO; using System.Linq;
                    static class Fake
                    {
                        static string Try(Action change) { try { change(); return ""allowed""; } catch (Exception) { return ""refused""; } }
                        static void Main(string[] args)
                        {
                            string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                            string signal = args.First(a => a.StartsWith(""/STKSIGNAL="")).Substring(11);
                            string write = Try(() => new FileStream(self, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
                            string move = Try(() => File.Move(self, self + "".moved""));
                            string read = Try(() => new FileStream(self, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose());
                            File.WriteAllText(signal + "".result"", write + "" "" + move + "" "" + read);
                            File.WriteAllText(signal, ""started"");
                        }
                    }");
                var updater = new HostUpdater(sandbox.Paths);
                HostRelease release = Release("0.4.0", FileDownload.HashFile(installer));
                var result = updater.StartInstallerAsync(installer, release, "0.3.0", "mutex", "app.exe", CancellationToken.None).GetAwaiter().GetResult();
                Assert(result.Result == InstallerStartResult.Started, "the installer starts while it is held");
                string seen = File.ReadAllText(updater.SignalFile + ".result");
                // A running image cannot be written by anyone, but it can be renamed unless it is held.
                Assert(seen == "refused refused allowed", "write, rename, read: " + seen);
                for (int i = 0; i < 50 && File.Exists(installer); i++)
                {
                    try
                    {
                        File.Delete(installer);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Thread.Sleep(100);
                    }
                }
                Assert(!File.Exists(installer), "released afterwards");
            }
        }

        private static void InstallerChanged()
        {
            using (var sandbox = new Sandbox())
            {
                string installer = Path.Combine(sandbox.Paths.Downloads, "fake.exe");
                File.WriteAllText(installer, "another file");
                var updater = new HostUpdater(sandbox.Paths);
                Throws<HostUpdateException>(() => updater.StartInstallerAsync(installer, Release("0.4.0", Sha("installer")), "0.3.0", "mutex", "app.exe", CancellationToken.None).GetAwaiter().GetResult(), "must throw");
                Assert(!File.Exists(installer) && !File.Exists(updater.PendingFile), "discarded, and no attempt recorded");
            }
        }

        // ── Updates that fail to start ────────────────────────

        private static void UpdateKeepsPrevious()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                Assert(host.Install(), "installed");
                string first = host.Folder;
                host.Publish("1.1.0");
                Assert(host.Install(), "updated");
                Assert(host.Item.Installed.Version == "1.1.0" && host.Runtime.LoadedVersion("demo") == "1.1.0", "the new version runs");
                Assert(host.State.Find("demo").Previous == null && host.Item.Installed.FailedVersion == null, "settled");
                Assert(WaitUntil(() => !Directory.Exists(first)), "the old version is deleted");
                Assert(host.Starts() == "1.0.0,1.1.0", host.Starts());
            }
        }

        private static void UpdateGoesBack()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                string first = host.Folder;
                host.Publish("1.1.0", fails: true);
                host.State.SetTrayIcon("demo", false);
                Assert(!host.Install(), "the update is not in place");
                Assert(Directory.Exists(first) && host.Folder == first, "the old version is installed again");
                Assert(host.Runtime.IsActive("demo") && host.Runtime.LoadedVersion("demo") == "1.0.0", "and running");
                Assert(host.Starts() == "1.0.0,1.1.0,1.0.0", "all on the same data folder: " + host.Starts());
                Assert(host.Messages.Count == 1 && host.Messages[0].Contains("1.1.0") && host.Messages[0].Contains("1.0.0"), "the user is told");
                Assert(host.Item.Error != null && host.Item.PageError == null && !host.Item.RestartRequired, "shown on the module, whose page works");
                Assert(!host.Item.Installed.ShowTrayIcon, "switches are kept");
                Assert(host.Item.HasUpdate, "a manual update may try again");
                Assert(WaitUntil(() => Directory.GetDirectories(host.Paths.ModuleRoot("demo")).Length == 1), "the failed version is deleted");

                var reloaded = new StateStore(host.Paths);
                reloaded.Load();
                Assert(reloaded.Find("demo").Version == "1.0.0" && reloaded.Find("demo").FailedVersion == "1.1.0", "saved");

                host.Publish("1.1.1");
                Assert(host.Install() && host.Item.Installed.Version == "1.1.1" && host.Item.Installed.FailedVersion == null, "a newer version installs normally");
            }
        }

        private static void UpdateSettledLater()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                string first = host.Folder;
                host.Manager.SetEnabled(host.Item, false);
                host.Publish("1.1.0", fails: true);
                Assert(host.Install(), "a disabled module updates without starting");
                host.State.CollectGarbage();
                Assert(Directory.Exists(first), "the cleanup keeps the version to go back to");

                // Another update before the module ever started: still back to the one that worked.
                host.Publish("1.2.0", fails: true);
                host.Install();
                host.Manager.SetEnabled(host.Item, true);
                Assert(host.Folder == first && host.Item.IsEnabled && host.Runtime.IsActive("demo"), "goes back when it fails to start");
            }
        }

        private static void UpdateGoesBackAfterRestart()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                string first = host.Folder;
                host.Publish("1.1.0", fails: true, loadMode: "file");
                Assert(!host.Install(), "the update is not in place");
                Assert(host.Folder == first && host.Item.RestartRequired && host.Item.RestartReason != null, "back after a restart");
                Assert(!host.Manager.TryActivate(host.Item) && host.Folder == first, "opening it before the restart changes nothing");

                host.Restart();
                Assert(host.Runtime.LoadedVersion("demo") == "1.0.0" && host.Item.PageError == null, "the old version runs after it");
            }
        }

        private static void FailedVersionNotRepaired()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                host.Publish("1.1.0", fails: true);
                host.Install();
                Directory.Delete(host.Folder, true);
                host.Restart();
                Assert(host.Manager.RepairMissingAsync().GetAwaiter().GetResult().Count == 0 && host.Item.Installed.Version == "1.0.0", "the failed version is skipped");
                host.Publish("1.1.1");
                Assert(host.Manager.RepairMissingAsync().GetAwaiter().GetResult().Count == 1 && host.Item.Installed.Version == "1.1.1", "a newer one repairs the module");
            }
        }

        private static void AutoUpdateRules()
        {
            InstalledModule Module(bool enabled = true, bool? own = null, string failed = null) =>
                new InstalledModule { Id = "demo", Version = "1.0.0", Enabled = enabled, AutoUpdate = own, FailedVersion = failed };
            Assert(AutoUpdate.Allows(Module(), "1.1.0", true) && !AutoUpdate.Allows(Module(), "1.1.0", false), "follows the SwissTechKnife setting");
            Assert(AutoUpdate.Allows(Module(own: true), "1.1.0", false) && !AutoUpdate.Allows(Module(own: false), "1.1.0", true), "its own switch wins");
            Assert(!AutoUpdate.Allows(Module(enabled: false, own: true), "1.1.0", true), "never while disabled");
            Assert(!AutoUpdate.Allows(Module(), "1.0.0", true) && !AutoUpdate.Allows(null, "1.1.0", true), "only a newer version of an installed module");
            Assert(!AutoUpdate.Allows(Module(failed: "1.1.0"), "1.1.0", true) && AutoUpdate.Allows(Module(failed: "1.1.0"), "1.1.1", true), "not the version that failed");
            Assert(AutoUpdate.IsUnseen("1.0.0", "1.1.0") && !AutoUpdate.IsUnseen(null, "1.1.0") && !AutoUpdate.IsUnseen("1.1.0", "1.0.0"), "nothing to show after going back to an older version");

            using (var host = new ModuleHost())
            {
                bool setting = true;
                host.Manager.AutoUpdateDefault = () => setting;
                host.Publish("1.0.0");
                host.Install();
                host.Manager.SetAutoUpdate(host.Item, false);
                Assert(host.State.Find("demo").AutoUpdate == false, "turned off for this module");
                host.Manager.SetAutoUpdate(host.Item, true);
                Assert(host.State.Find("demo").AutoUpdate == null, "on again: follows the setting");
                setting = false;
                host.Manager.SetAutoUpdate(host.Item, true);
                host.Publish("1.1.0");
                host.Install();
                var reloaded = new StateStore(host.Paths);
                reloaded.Load();
                Assert(reloaded.Find("demo").AutoUpdate == true, "the switch survives an update and a restart");
            }
        }

        private static void AutoUpdateUnseen()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                host.Publish("1.1.0");
                host.Install();
                Assert(!host.Item.WasUpdated, "an update the user asked for has nothing to show");
                host.Publish("1.2.0");
                Assert(host.Install(automatic: true) && host.Item.WasUpdated, "the dot is there");
                host.Publish("1.3.0");
                host.Install(automatic: true);
                host.Restart();
                UpdatedNotice notice = host.Item.UpdatedNotice();
                Assert(notice.FromText == "v1.1.0" && notice.ToText == "v1.3.0", "from the version the user last knew, also after a restart");
                Assert(string.Join(",", notice.Notes.Select(n => n.VersionText)) == "v1.3.0,v1.2.0", "everything since then, newest first");
                host.Manager.MarkUpdateSeen(host.Item);
                Assert(!host.Item.WasUpdated && host.Item.UpdatedNotice() == null, "gone once seen");
                host.Restart();
                Assert(!host.Item.WasUpdated, "for good");
            }
        }

        private static void AutoUpdateGoesBack()
        {
            using (var host = new ModuleHost())
            {
                host.Manager.AutoUpdateDefault = () => true;
                host.Publish("1.0.0");
                host.Install();
                host.Publish("1.1.0", fails: true);
                Assert(host.Item.UpdatesOnItsOwn, "allowed");
                Assert(!host.Install(automatic: true) && host.Item.Installed.Version == "1.0.0", "back");
                Assert(!host.Item.WasUpdated && !host.Item.UpdatesOnItsOwn && host.Item.HasUpdate, "only the user can try that version again");
            }
        }

        private static void RepairKeepsFiles()
        {
            foreach (bool wholeFolder in new[] { true, false })
            {
                using (var host = new ModuleHost())
                {
                    string what = wholeFolder ? "whole folder missing: " : "only the DLL missing: ";
                    host.Publish("1.0.0");
                    host.Install();
                    string first = host.Folder;
                    if (wholeFolder)
                    {
                        Directory.Delete(first, true);
                    }
                    else
                    {
                        File.Delete(Path.Combine(first, host.Item.Installed.Manifest.EntryAssembly));
                    }
                    host.Restart();
                    Assert(!host.Runtime.IsActive("demo"), what + "nothing to start");
                    Assert(host.Manager.RepairMissingAsync().GetAwaiter().GetResult().Count == 1 && host.Runtime.IsActive("demo"), what + "repaired and running");
                    string entry = Path.Combine(host.Folder, host.Item.Installed.Manifest.EntryAssembly);
                    Assert(!SpinWait.SpinUntil(() => !File.Exists(entry), 1000), what + "the files that were just installed were deleted");
                    Assert(host.State.Find("demo").Previous == null, what + "there is no version to go back to");
                    Assert(wholeFolder || WaitUntil(() => !Directory.Exists(first)), what + "the damaged folder is deleted");

                    host.Restart();
                    Assert(host.Runtime.IsActive("demo") && host.Manager.RepairMissingAsync().GetAwaiter().GetResult().Count == 0, what + "the next start has nothing to repair");
                }
            }
        }

        private static void GoBackNeedsFiles()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                host.Manager.SetEnabled(host.Item, false);
                host.Publish("1.1.0");
                host.Install();
                host.State.SetEnabled("demo", true);
                foreach (string folder in Directory.GetDirectories(host.Paths.ModuleRoot("demo")))
                {
                    Directory.Delete(folder, true);
                }
                host.Restart();
                Assert(host.Item.Installed.Version == "1.1.0" && host.Item.Installed.FailedVersion == null && host.Item.PageError != null, "nothing to go back to: the version stays");
                Assert(host.Manager.RepairMissingAsync().GetAwaiter().GetResult().Count == 1 && host.Runtime.IsActive("demo"), "and is repaired");
            }
        }

        private static void InstalledFolderNotDeleted()
        {
            using (var sandbox = new Sandbox())
            {
                StateStore state = StateWith(sandbox, "demo");
                InstalledModule current = state.Find("demo");
                current.Previous = new InstalledModule { Id = "demo", Version = "0.9.0", Folder = "0.9.0", Manifest = Manifest("demo") };
                string root = sandbox.Paths.ModuleRoot("demo");
                string[] folders = new[] { "1.0.0", "0.9.0", "0.8.0" }.Select(v => Path.Combine(root, v)).ToArray();
                foreach (string folder in folders)
                {
                    Directory.CreateDirectory(folder);
                }
                foreach (string folder in folders.Concat(new[] { root, folders[0].ToUpperInvariant() + "\\" }))
                {
                    state.DeleteOrQueue(folder);
                }
                Assert(Directory.Exists(folders[0]) && Directory.Exists(folders[1]), "the installed version and the one to go back to stay");
                Assert(!Directory.Exists(folders[2]), "any other version goes");
                state.ConfirmUpdate("demo");
                state.DeleteOrQueue(folders[1]);
                Assert(Directory.Exists(folders[0]) && !Directory.Exists(folders[1]), "the replaced version goes once the update is settled");
                state.Remove("demo");
                state.DeleteOrQueue(root);
                Assert(!Directory.Exists(root), "uninstalling deletes everything");
            }
        }

        private static void ExceptionOwner()
        {
            using (var host = new ModuleHost())
            {
                host.Publish("1.0.0");
                host.Install();
                MethodInfo late = host.Runtime.Instance("demo").GetType().GetMethod("Late");
                Exception Catch(Action action)
                {
                    try
                    {
                        action();
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex;
                    }
                }
                var fail = (Action)Delegate.CreateDelegate(typeof(Action), late);
                Exception thrown = Catch(fail);
                Assert(host.Runtime.OwnerOf(thrown) == "demo", "thrown by the module");
                Assert(host.Runtime.OwnerOf(Catch(() => Task.Run(fail).Wait())) == "demo", "wrapped by a task");
                Assert(host.Runtime.OwnerOf(Catch(() => throw new InvalidOperationException())) == null, "thrown by the host");
                Assert(host.Runtime.OwnerOf(null) == null && host.Runtime.OwnerOf(new Exception("never thrown")) == null, "nothing to go by");
            }
        }

        /// <summary>The module manager on a temporary profile, with modules compiled for the test.</summary>
        private sealed class ModuleHost : IDisposable
        {
            private readonly Sandbox _sandbox = new Sandbox();
            private readonly string _feed;
            private readonly List<ReleaseNote> _notes = new List<ReleaseNote>();

            public ModuleHost()
            {
                _feed = Path.GetDirectoryName(_sandbox.FeedFile("catalog.json", "{}"));
                Restart();
            }

            public HostPaths Paths => _sandbox.Paths;
            public StateStore State { get; private set; }
            public ModuleRuntime Runtime { get; private set; }
            public ModuleManager Manager { get; private set; }
            public List<string> Messages { get; } = new List<string>();
            public ModuleItem Item => Manager.Find("demo");
            public string Folder => Runtime.InstallDirectory(Item.Installed);

            /// <summary>What a new process would do with the same profile.</summary>
            public void Restart()
            {
                Runtime?.DeactivateAll();
                State = new StateStore(Paths);
                State.Load();
                Runtime = new ModuleRuntime(Paths, m => new ModuleContext(m, Path.Combine(Paths.ModuleRoot(m.Id), m.Folder), Paths.ModuleData(m.Id), new Version(1, 0), Dispatcher.CurrentDispatcher, (t, k) => { }, id => { }));
                Manager = new ModuleManager(Paths, State, new CatalogClient(Paths), new PackageInstaller(Paths, SdkInfo.ContractVersion), Runtime, null);
                Manager.WentBack += Messages.Add;
                Manager.LoadInstalled();
                Manager.ActivateStartupModules();
                if (new FileInfo(Path.Combine(_feed, "catalog.json")).Length > 2)
                {
                    Refresh();
                }
            }

            public void Publish(string version, bool fails = false, string loadMode = null)
            {
                string dll = Path.Combine(_feed, "Demo" + version.Replace(".", "") + ".dll");
                Compile(dll, @"
                    using System; using System.IO; using SwissTechKnife.Sdk;
                    public class DemoModule : IModule
                    {
                        public void Initialize(IModuleContext context)
                        {
                            File.AppendAllText(Path.Combine(context.DataDirectory, ""starts.txt""), """ + version + @" "");
                            " + (fails ? @"throw new InvalidOperationException(""not today"");" : "") + @"
                        }
                        public System.Windows.FrameworkElement CreateView() { return null; }
                        public void Dispose() { }
                        public static void Late() { throw new InvalidOperationException(""late""); }
                    }");
                var manifest = new ModuleManifest { Id = "demo", Version = version, EntryAssembly = Path.GetFileName(dll), EntryType = "DemoModule", Activation = "startup", LoadMode = loadMode };
                string zip = _sandbox.Package("demo-" + version, manifest);
                using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Update))
                {
                    archive.CreateEntryFromFile(dll, manifest.EntryAssembly);
                }
                CatalogEntry entry = Entry("demo", zip);
                entry.Version = version;
                _notes.Add(new ReleaseNote { Version = version, Notes = new List<string> { "Change " + version } });
                entry.ReleaseNotes = _notes;
                Json.WriteFileAtomic(Path.Combine(_feed, "catalog.json"), new Catalog { Schema = 1, Modules = new List<CatalogEntry> { entry } });
                Refresh();
            }

            private void Refresh() => Manager.RefreshCatalogAsync(new Uri(Path.Combine(_feed, "catalog.json")), true, CancellationToken.None).GetAwaiter().GetResult();

            public bool Install(bool automatic = false) => Manager.InstallAsync(Item, automatic).GetAwaiter().GetResult();

            public string Starts() => File.ReadAllText(Path.Combine(Paths.ModuleData("demo"), "starts.txt")).Trim().Replace(' ', ',');

            public void Dispose()
            {
                Runtime.DeactivateAll();
                try
                {
                    _sandbox.Dispose();
                }
                catch (UnauthorizedAccessException)
                {
                    // A module loaded from its file stays locked until this process ends; a later run removes it.
                }
            }
        }

        private static void Compile(string output, string source)
        {
            var options = new CompilerParameters { OutputAssembly = output, GenerateExecutable = output.EndsWith(".exe"), CompilerOptions = output.EndsWith(".exe") ? "/target:winexe" : null };
            options.ReferencedAssemblies.AddRange(new[] { "System.dll", "System.Core.dll", "System.Xaml.dll", typeof(IModule).Assembly.Location, typeof(FrameworkElement).Assembly.Location, typeof(UIElement).Assembly.Location, typeof(DependencyObject).Assembly.Location });
            using (var compiler = new CSharpCodeProvider())
            {
                CompilerResults results = compiler.CompileAssemblyFromSource(options, source);
                Assert(!results.Errors.HasErrors, "test code: " + results.Errors.Cast<CompilerError>().FirstOrDefault());
            }
        }

        private static bool WaitUntil(Func<bool> condition) => SpinWait.SpinUntil(condition, 5000);

        // ── Repeated crashes ──────────────────────────────────

        private static readonly DateTime Boot = new DateTime(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);

        private static StartGuard Guard(Sandbox sandbox, string logged = null, DateTime? boot = null, TimeSpan? window = null)
        {
            var guard = new StartGuard(sandbox.Paths, window ?? TimeSpan.FromMinutes(5), boot ?? Boot, (process, started) => logged);
            sandbox.Cleanup.Add(guard.Exiting);
            return guard;
        }

        private static StateStore StateWith(Sandbox sandbox, params string[] ids)
        {
            var state = new StateStore(sandbox.Paths);
            state.Load();
            foreach (string id in ids)
            {
                state.Upsert(new InstalledModule { Id = id, Version = "1.0.0", Folder = "1.0.0", Manifest = Manifest(id) });
            }
            return state;
        }

        /// <summary>Ends a start the way a process that just disappears does: nothing more is written.</summary>
        private static void Vanish(Sandbox sandbox, StartGuard guard)
        {
            string journal;
            using (var reader = new StreamReader(new FileStream(sandbox.Paths.StartGuardFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            {
                journal = reader.ReadToEnd();
            }
            guard.Exiting();
            File.WriteAllText(sandbox.Paths.StartGuardFile, journal);
        }

        private static void CrashLoopTurnsOff()
        {
            using (var sandbox = new Sandbox())
            {
                StateStore state = StateWith(sandbox, "calm", "crashy");
                for (int i = 0; i < StartGuard.Threshold; i++)
                {
                    StartGuard guard = Guard(sandbox);
                    StartVerdict verdict = guard.Begin(state);
                    Assert(verdict.StartModules && verdict.TurnedOff == null && state.Find("crashy").Enabled, "too early on start " + (i + 1));
                    guard.Activating("calm");
                    guard.Activated();
                    if (i == 1)
                    {
                        guard.Activating("crashy"); // One of them in the middle of its activation, without a word.
                        Vanish(sandbox, guard);
                    }
                    else
                    {
                        guard.Crashed("crashy");
                    }
                }
                StartGuard next = Guard(sandbox);
                StartVerdict blamed = next.Begin(state);
                Assert(blamed.StartModules && blamed.TurnedOff == "crashy", "the module is named: " + blamed.TurnedOff);
                Assert(!state.Find("crashy").Enabled && state.Find("calm").Enabled, "only that one is off");
                next.Exiting();

                next = Guard(sandbox);
                Assert(next.Begin(state).TurnedOff == "crashy", "the notice stays until the user deals with it");
                next.ForgetTurnedOff();
                next.Exiting();
                next = Guard(sandbox);
                Assert(next.Begin(state).TurnedOff == null, "dismissed");
                next.Exiting();
            }
        }

        private static void CrashLoopUnknown()
        {
            using (var sandbox = new Sandbox())
            {
                StateStore state = StateWith(sandbox, "one", "two");
                for (int i = 0; i < StartGuard.Threshold; i++)
                {
                    StartGuard guard = Guard(sandbox);
                    Assert(guard.Begin(state).StartModules, "too early");
                    guard.Crashed(null);
                }
                StartGuard paused = Guard(sandbox);
                Assert(!paused.Begin(state).StartModules, "no module starts");
                Assert(state.Modules.All(m => m.Enabled), "their switches are untouched");
                paused.Exiting();

                StartGuard again = Guard(sandbox);
                Assert(again.Begin(state).StartModules, "only for that start");
                again.Crashed(null);
                paused = Guard(sandbox);
                Assert(!paused.Begin(state).StartModules, "one more crash is enough to stop again");
                paused.Watch(); // "Start modules"
                paused.Crashed("two");
                Assert(Guard(sandbox).Begin(state).TurnedOff == "two", "a module named meanwhile is turned off");
            }
        }

        private static void NotACrash()
        {
            using (var sandbox = new Sandbox())
            {
                StateStore state = StateWith(sandbox, "demo");
                void Starts(Action<StartGuard, int> end, Func<int, DateTime> boot, string what)
                {
                    for (int i = 0; i < StartGuard.Threshold + 2; i++)
                    {
                        StartGuard guard = Guard(sandbox, boot: boot(i));
                        StartVerdict verdict = guard.Begin(state);
                        Assert(verdict.StartModules && verdict.TurnedOff == null, what);
                        guard.Activating("demo");
                        end(guard, i);
                    }
                }
                Starts((guard, i) => guard.Exiting(), i => Boot, "normal exits");
                Starts((guard, i) => Vanish(sandbox, guard), i => Boot.AddHours(i), "the PC went down");
                Starts((guard, i) =>
                {
                    guard.Activated();
                    Vanish(sandbox, guard);
                }, i => Boot, "ended from outside: Windows logged no crash");

                // The same end counts when Windows did log one.
                for (int i = 0; i < StartGuard.Threshold; i++)
                {
                    StartGuard guard = Guard(sandbox, logged: "demo");
                    guard.Begin(state);
                    Vanish(sandbox, guard);
                }
                Assert(Guard(sandbox, logged: "demo").Begin(state).TurnedOff == "demo", "a logged crash counts");
            }
        }

        private static void StartThatLasts()
        {
            using (var sandbox = new Sandbox())
            {
                StateStore state = StateWith(sandbox, "demo");
                for (int i = 0; i < StartGuard.Threshold - 1; i++)
                {
                    StartGuard guard = Guard(sandbox);
                    guard.Begin(state);
                    guard.Crashed("demo");
                }
                StartGuard lasting = Guard(sandbox, window: TimeSpan.FromMilliseconds(50));
                lasting.Begin(state);
                Assert(WaitUntil(() =>
                {
                    try
                    {
                        return File.ReadAllText(sandbox.Paths.StartGuardFile).Contains("lasted");
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                }), "the start is over");
                lasting.Crashed("demo"); // Hours later: no start loop.
                StartGuard next = Guard(sandbox);
                next.Begin(state);
                next.Crashed("demo");
                Assert(Guard(sandbox).Begin(state).TurnedOff == null && state.Find("demo").Enabled, "counted from zero");
            }
        }

        private static void LoggedCrash()
        {
            using (var sandbox = new Sandbox())
            {
                StartGuard guard = Guard(sandbox);
                string[] Fields(string process, string dll) => new[] { "SwissTechKnife.exe", "0.8.2.0", "0", "x.dll", "1", "0", "c0000005", "0", process, "0", @"C:\app.exe", dll, "report", "", "" };
                string own = Path.Combine(sandbox.Paths.ModuleRoot("demo"), @"1.0.0\native.dll");
                Assert(guard.JudgeLoggedCrash(Fields("4242", own), 4242) == "demo", "a DLL of the module");
                Assert(guard.JudgeLoggedCrash(Fields("0x1092", own), 4242) == "demo", "older Windows writes the id in hexadecimal");
                Assert(guard.JudgeLoggedCrash(Fields("4242", @"C:\Windows\System32\ntdll.dll"), 4242) == "-", "a crash, but nobody's");
                Assert(guard.JudgeLoggedCrash(Fields("4243", own), 4242) == null, "another process");
                Assert(guard.JudgeLoggedCrash(new[] { "text" }, 4242) == null, "another kind of event");
            }
        }
    }
}
