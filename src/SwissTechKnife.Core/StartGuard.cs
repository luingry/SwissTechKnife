using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SwissTechKnife.Core
{
    /// <summary>What a start should do about the ones before it.</summary>
    public sealed class StartVerdict
    {
        public StartVerdict(bool startModules, string turnedOff)
        {
            StartModules = startModules;
            TurnedOff = turnedOff;
        }

        /// <summary>False = leave every module stopped this time: the crashes could not be tied to one of them.</summary>
        public bool StartModules { get; }

        /// <summary>Module the guard turned off, until the user has dealt with the notice; otherwise null.</summary>
        public string TurnedOff { get; }
    }

    /// <summary>
    /// Breaks crash loops. Modules share the host's process, so one that crashes takes the host down again on every
    /// start. start-guard.txt is a small journal of the current start; the next start reads how it ended.
    /// </summary>
    /// <remarks>
    /// Counted as a crash, only within <see cref="Window"/> of starting the modules: an unhandled exception, an end in
    /// the middle of a module's activation, or an end that Windows logged as an application crash. Not counted: a normal
    /// exit, sign-out, restart, being ended by Task Manager or a debugger, and a PC that went down. After
    /// <see cref="Threshold"/> crashes without one start that lasted, the module they point to is turned off.
    /// The journal is flushed to Windows, not to the disk: that survives a crash of this process, which is all it is for.
    /// </remarks>
    public sealed class StartGuard
    {
        /// <summary>
        /// Long enough for a module that fails on its first or second background round (30 s is a common interval), short
        /// enough that ordinary use, where SwissTechKnife runs for hours, never adds up.
        /// </summary>
        public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

        public const int Threshold = 3;

        private const string Source = "StartGuard";
        private const string Unknown = "-";
        private readonly object _gate = new object();
        private readonly HostPaths _paths;
        private readonly TimeSpan _window;
        private readonly DateTime _bootUtc;
        private readonly Func<int, DateTime, string> _findCrash;
        private FileStream _journal;
        private Timer _timer;

        public StartGuard(HostPaths paths) : this(paths, Window, DateTime.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64()), null)
        {
        }

        /// <param name="findCrash">Replaces the Windows event log (tests): process id and start → null, "-" or a module id.</param>
        internal StartGuard(HostPaths paths, TimeSpan window, DateTime bootUtc, Func<int, DateTime, string> findCrash)
        {
            _paths = paths;
            _window = window;
            _bootUtc = bootUtc;
            _findCrash = findCrash ?? FindLoggedCrash;
        }

        /// <summary>
        /// Judges the previous starts, turns off the module they point to (only its switch changes) and starts watching
        /// this one. Call once, after the state is loaded and before any module runs. Never throws.
        /// </summary>
        public StartVerdict Begin(StateStore state)
        {
            try
            {
                Read(out List<string> crashes, out string turnedOff);
                bool startModules = true;
                if (crashes.Count >= Threshold)
                {
                    // The module named most often, the latest one on a tie. One that is already off is not running any more.
                    string blamed = crashes.Where(id => state.Find(id)?.Enabled == true)
                        .GroupBy(id => id).OrderByDescending(g => g.Count()).ThenByDescending(g => crashes.LastIndexOf(g.Key))
                        .Select(g => g.Key).FirstOrDefault();
                    if (blamed != null)
                    {
                        Log.Warn(Source, $"Ended unexpectedly {crashes.Count} times soon after starting; turning off {blamed}");
                        state.SetEnabled(blamed, false);
                        turnedOff = blamed;
                        crashes.Clear();
                    }
                    else if (crashes.Contains(Unknown))
                    {
                        Log.Warn(Source, $"Ended unexpectedly {crashes.Count} times soon after starting; not starting any module this time");
                        startModules = false;
                        // One more crash is enough to stop here again; a start that lasts clears them all.
                        crashes.RemoveRange(0, crashes.Count - (Threshold - 1));
                    }
                    else
                    {
                        crashes.Clear();
                    }
                }
                if (turnedOff != null && state.Find(turnedOff)?.Enabled != false)
                {
                    turnedOff = null; // Turned on again, or uninstalled.
                }
                File.WriteAllLines(_paths.StartGuardFile, crashes.Select(id => "crashed " + id).Concat(turnedOff == null ? new string[0] : new[] { "off " + turnedOff }));
                if (startModules)
                {
                    Watch();
                }
                return new StartVerdict(startModules, turnedOff);
            }
            catch (Exception ex)
            {
                Log.Error(Source, "Could not check how the last starts ended", ex);
                return new StartVerdict(startModules: true, turnedOff: null);
            }
        }

        /// <summary>Watches from now until <see cref="Window"/> has passed; the only timer here, and it runs once.</summary>
        public void Watch()
        {
            if (Debugger.IsAttached)
            {
                return;
            }
            lock (_gate)
            {
                if (_journal != null)
                {
                    return;
                }
                try
                {
                    _journal = new FileStream(_paths.StartGuardFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 256);
                    Write(string.Join(" ", "start", _bootUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                        DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture), Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)));
                    _timer = new Timer(_ => Finish("lasted"), null, _window, Timeout.InfiniteTimeSpan);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn(Source, "Could not watch this start: " + ex.Message);
                    Close();
                }
            }
        }

        /// <summary>A module's code is about to run for the first time in this start.</summary>
        public void Activating(string id) => WriteIfWatching("activating " + id);

        public void Activated() => WriteIfWatching("activated");

        /// <summary>The process is going down with an unhandled exception from <paramref name="id"/> (null = unknown).</summary>
        public void Crashed(string id) => Finish("crash " + (id ?? Unknown));

        /// <summary>The process is ending on purpose; whatever happens while modules stop no longer counts.</summary>
        public void Exiting() => Finish("exit");

        /// <summary>The user has seen that a module was turned off.</summary>
        public void ForgetTurnedOff()
        {
            lock (_gate)
            {
                try
                {
                    if (_journal != null)
                    {
                        Write("seen");
                    }
                    else
                    {
                        File.AppendAllText(_paths.StartGuardFile, "seen" + Environment.NewLine);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn(Source, "Could not dismiss the notice: " + ex.Message);
                }
            }
        }

        private void WriteIfWatching(string line)
        {
            lock (_gate)
            {
                if (_journal == null)
                {
                    return;
                }
                try
                {
                    Write(line);
                }
                catch (IOException ex)
                {
                    Log.Warn(Source, "Could not record the start: " + ex.Message);
                }
            }
        }

        private void Finish(string line)
        {
            // The process may be crashing: never wait for good on a thread that no longer runs.
            if (!Monitor.TryEnter(_gate, 1000))
            {
                return;
            }
            try
            {
                WriteIfWatching(line);
                Close();
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        private void Write(string line)
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(line + Environment.NewLine);
            _journal.Write(bytes, 0, bytes.Length);
            _journal.Flush();
        }

        private void Close()
        {
            _timer?.Dispose();
            _timer = null;
            _journal?.Dispose();
            _journal = null;
        }

        private void Read(out List<string> crashes, out string turnedOff)
        {
            crashes = new List<string>();
            turnedOff = null;
            if (!File.Exists(_paths.StartGuardFile))
            {
                return;
            }
            string[] start = null;
            string activating = null;
            string crash = null;
            foreach (string line in File.ReadAllLines(_paths.StartGuardFile))
            {
                string[] parts = line.Split(' ');
                string id = parts.Length == 2 && ModuleId.IsValid(parts[1]) ? parts[1] : Unknown;
                switch (parts[0])
                {
                    case "crashed": // An earlier start.
                        crashes.Add(id);
                        break;
                    case "off":
                        turnedOff = id;
                        break;
                    case "seen":
                        turnedOff = null;
                        break;
                    case "start":
                        start = parts;
                        activating = crash = null;
                        break;
                    case "activating":
                        activating = id;
                        break;
                    case "activated":
                        activating = null;
                        break;
                    case "crash":
                        crash = id;
                        break;
                    case "lasted":
                        start = null;
                        crashes.Clear();
                        break;
                    case "exit":
                        start = null;
                        break;
                }
            }
            if (start == null)
            {
                return;
            }
            if (crash == null)
            {
                crash = JudgeUnrecordedEnd(start, activating);
            }
            else if (crash == Unknown)
            {
                crash = activating ?? Unknown;
            }
            if (crash != null)
            {
                crashes.Add(crash);
            }
        }

        /// <summary>The start just stopped being written. Null when that was not a crash.</summary>
        private string JudgeUnrecordedEnd(string[] start, string activating)
        {
            if (start.Length != 4
                || !long.TryParse(start[1], out long boot) || !long.TryParse(start[2], out long started) || !int.TryParse(start[3], out int process)
                || Math.Abs(_bootUtc.Ticks - boot) > TimeSpan.FromSeconds(10).Ticks)
            {
                return null; // Windows itself went down since then.
            }
            return activating ?? _findCrash(process, new DateTime(started, DateTimeKind.Utc));
        }

        /// <summary>
        /// Native crashes end the process before it can record anything, but Windows logs them with the process id and the
        /// failing DLL. Null when it logged none (the process was ended from outside); unknown when the log can't be read.
        /// </summary>
        private string FindLoggedCrash(int process, DateTime startedUtc)
        {
            string query = "*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[@SystemTime>='"
                + startedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']]]";
            try
            {
                using (var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query)))
                {
                    for (EventRecord record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
                    {
                        using (record)
                        {
                            string crash = JudgeLoggedCrash(record.Properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)).ToList(), process);
                            if (crash != null)
                            {
                                return crash;
                            }
                        }
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is EventLogException || ex is UnauthorizedAccessException)
            {
                Log.Warn(Source, "Windows event log unavailable: " + ex.Message);
                return Unknown;
            }
        }

        /// <param name="fields">The event's fields: 8 is the process id, 11 the path of the DLL that failed.</param>
        internal string JudgeLoggedCrash(IReadOnlyList<string> fields, int process)
        {
            if (fields.Count < 12)
            {
                return null;
            }
            string id = fields[8];
            bool hex = id.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (!int.TryParse(hex ? id.Substring(2) : id, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out int logged) || logged != process)
            {
                return null;
            }
            string modules = Path.GetFullPath(_paths.Modules) + "\\";
            string module = fields[11].StartsWith(modules, StringComparison.OrdinalIgnoreCase) ? fields[11].Substring(modules.Length).Split('\\')[0] : null;
            return ModuleId.IsValid(module) ? module : Unknown;
        }

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();
    }
}
