using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Fsp;
using TimeCapsuleDrive.Afp;
using TimeCapsuleDrive.Fs;
using TimeCapsuleDrive.Install;

namespace TimeCapsuleDrive;

static class Program
{
    static readonly object LogLock = new();
    static string? _logFile;
    static string _stopName = Installer.StopEventName;
    static bool _testSystem;

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    static void Log(string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}";
        lock (LogLock)
        {
            try { Console.WriteLine(line); } catch (Exception) { }
            if (_logFile == null) return;
            try
            {
                var fi = new FileInfo(_logFile);
                if (fi.Exists && fi.Length > 2 << 20) File.Move(_logFile, _logFile + ".old", true);
                File.AppendAllText(_logFile, line + Environment.NewLine);
            }
            catch (Exception) { }
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        var rest = new List<string>();
        string? configPath = null, share = null, logPath = null;
        bool network = false, system = false, silent = false;
        int chaos = 0, parent = 0, testCrash = 0;
        long parentStarted = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length) configPath = args[++i];
            else if (args[i] == "--share" && i + 1 < args.Length) share = args[++i];
            else if (args[i] == "--log" && i + 1 < args.Length) logPath = args[++i];
            else if (args[i] == "--chaos" && i + 1 < args.Length) chaos = int.Parse(args[++i]);
            else if (args[i] == "--taken" && i + 1 < args.Length) Installer.UserLetters = args[++i].ToUpperInvariant().Where(char.IsLetter).ToHashSet();
            else if (args[i] == "--net") network = true;
            else if (args[i] == "--system") system = true;
            else if (args[i] == "--silent") silent = true;
            // Internal: the supervisor's process id and start time (id:ticks), given to the copy of the program it starts.
            else if (args[i] == "--parent" && i + 1 < args.Length)
            {
                var id = args[++i].Split(':');
                parent = int.Parse(id[0]);
                if (id.Length > 1) parentStarted = long.Parse(id[1]);
            }
            // Testing aids: a stop event of one's own, and a crash of the drive after so many seconds.
            else if (args[i] == "--stop-event" && i + 1 < args.Length) _stopName = args[++i];
            // ...and everything --system does, short of needing administrator rights for the drive letter.
            else if (args[i] == "--test-system") system = _testSystem = true;
            else if (args[i] == "--test-crash" && i + 1 < args.Length) testCrash = int.Parse(args[++i]);
            else rest.Add(args[i]);
        }
        string cmd = rest.Count > 0 ? rest[0].ToLowerInvariant() : "setup";

        // The WinFsp .NET library is not part of the program file itself; see WinFspLibrary.
#if NETFRAMEWORK
        Libraries.Hook();
#else
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
            name.Name == "winfsp-msil" ? context.LoadFromAssemblyPath(WinFspLibrary.Locate()) : null;
#endif

        // Whatever goes wrong unexpectedly must end up in the log: the background drive has no screen.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("fatal: " + e.ExceptionObject);

        // The program is a windowed application (so that the setup window opens without a console);
        // for command-line use it borrows the console it was started from.
        if (cmd != "setup" && cmd != "update-check") AttachConsole(-1);
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch (Exception) { }

        try
        {
            switch (cmd)
            {
                case "help" or "-h" or "--help" or "/?": Usage(); return 0;
                case "setup": return Setup(preview: rest.Contains("--preview"));
                case "install": return InstallSilently(configPath, share, logPath);
                case "uninstall": return Uninstall(silent, logPath);
                case "stop": return Stop();
                case "update-check":
                {
                    int at = rest.IndexOf("--as-version");
                    return NewVersion.Check(rest.Contains("--force"), at >= 0 && at + 1 < rest.Count ? rest[at + 1] : null,
                        rest.Contains("--preview"));
                }
                case "winfsp-check":
                    Console.WriteLine(Installer.BundledWinFsp() == null ? "WinFsp installer: not included in this build (will be downloaded)"
                        : Installer.BundledWinFspIsValid() ? "WinFsp installer: included and verified" : "WinFsp installer: included but NOT the expected file");
                    Console.WriteLine("WinFsp on this computer: " + (Installer.WinFspInstalled() ? "installed" : "not installed"));
                    Console.WriteLine("WinFsp .NET library: " + WinFspLibrary.Bytes().Length + " bytes inside, loads from " + WinFspLibrary.Locate());
                    return 0;
            }

            if (cmd == "mount")
            {
                // The log comes first: settings that cannot be read must be reported somewhere.
                _logFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath ?? Config.Find() ?? Config.InstalledPath))!, "timecapsule.log");
                // So does the stop event: a stop request must be heard while the drive is still connecting.
                using var stop = CreateStopEvent();
                if (system && parent == 0) return Supervise(args, stop);
                if (testCrash > 0) new Thread(() => { Thread.Sleep(testCrash * 1000); throw new InvalidOperationException("crash for testing"); }) { IsBackground = true }.Start();
                var settings = Config.Load(configPath);
                return Mount(settings, rest.Count > 1 ? rest[1] : settings.Drive, network, system, stop, parent, parentStarted, chaos);
            }
            var cfg = Config.Load(configPath);
            using var afp = new AfpClient(cfg.Host, cfg.Port, cfg.Volume, cfg.Login, cfg.Password, null, Log);
            switch (cmd)
            {
                case "ls": return Ls(afp, rest.Count > 1 ? rest[1] : "\\");
                case "selftest": return SelfTest.Run(cfg, Log, rest.Contains("--zombie"));
                case "probe":
                    Console.WriteLine(AfpClient.Probe(cfg.Host, cfg.Port));
                    Console.WriteLine("volumes: " + string.Join(", ", AfpClient.ListVolumes(cfg.Host, cfg.Port, cfg.Login, cfg.Password)));
                    return 0;
                case "idletest": return IdleTest(afp, rest[1], int.Parse(rest[2]));
                case "mkdir": afp.CreateDir(rest[1]); return 0;
                case "touch": afp.CreateFile(rest[1]); return 0;
                case "rm": afp.Delete(rest[1]); return 0;
                case "bench": return Bench(afp, rest[1], rest.Count > 2 ? int.Parse(rest[2]) : 400, rest.Count > 3 ? int.Parse(rest[3]) : 4);
                case "benchw": return BenchWrite(afp, rest[1], rest.Count > 2 ? int.Parse(rest[2]) : 200, rest.Count > 3 ? int.Parse(rest[3]) : 1, rest.Count > 4 ? int.Parse(rest[4]) : 0);
                default: Usage(); return 2;
            }
        }
        catch (Exception e) when (e is AfpException or IOException or InvalidDataException or InvalidOperationException or FormatException
            or OverflowException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log("failed: " + Describe(e));
            return 1;
        }
    }

    /// <summary>
    /// The message alone, except for a library that could not be loaded: there the type and the error code
    /// (0x800711C7 when Smart App Control blocks it) are what tells what happened.
    /// </summary>
    static string Describe(Exception e) => e is FileLoadException ? e.ToString() : e.Message.Trim();

    static void Usage() => Console.WriteLine(
        """
        TimeCapsuleDrive - mounts an Apple Time Capsule (AFP) as a Windows drive.

          TimeCapsuleDrive                      open the setup window (install, change settings, uninstall)
          TimeCapsuleDrive install --config F   install without a window, settings taken from file F
                                   [--share N]  ...and share the drive on the network under the name N
          TimeCapsuleDrive uninstall [--silent] remove the program from this computer
          TimeCapsuleDrive stop                 stop the running drive (it starts again with Windows)

        Tools (use the installed settings, or --config <file>):
          mount [T:] [--system] [--net]         mount in the foreground; --system = visible to all users
          ls [\folder]                          list a folder
          probe                                 show what the server says about itself and its disks
          selftest                              check write protection, durable flush and reconnect on the server
          bench \file [MB] [N]                  read speed, N requests in flight
          benchw \file [MB] [N] [KB]            write speed (creates and deletes the file)
        """);

    // ---------------------------------------------------------------- setup / install / uninstall

    /// <summary>Starts this program again with administrator rights and waits for it.</summary>
    static int Elevate(string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        psi.Arguments = CommandLine.Join(args);
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception) { return 1223; } // the user declined
    }

    /// <param name="preview">Show the window without asking for administrator rights (installing will then be refused).</param>
    static int Setup(bool preview)
    {
        if (!preview && !Installer.IsElevated()) return Elevate(new[] { "setup", "--taken", Installer.LettersTakenInThisSession() });
        if (preview) Installer.UserLetters = Installer.LettersTakenInThisSession().Where(char.IsLetter).ToHashSet();
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.SystemAware);
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        System.Windows.Forms.Application.Run(new SetupForm());
        return 0;
    }

    static int InstallSilently(string? configPath, string? share, string? logPath)
    {
        // Resolve the settings file before elevating: the elevated copy may run in another folder.
        var cfg = Config.Load(configPath);
        if (!Installer.IsElevated())
        {
            var a = new List<string> { "install", "--config", cfg.File, "--log", logPath ?? Path.Combine(Path.GetTempPath(), "TimeCapsuleDrive-install.log"),
                "--taken", Installer.LettersTakenInThisSession() };
            if (share != null) { a.Add("--share"); a.Add(share); }
            return Elevate(a.ToArray());
        }
        _logFile = logPath;
        if (_logFile != null) try { File.Delete(_logFile); } catch (Exception) { }
        if (share != null) cfg.Share = share;
        try
        {
            Installer.Install(cfg, Log);
            return 0;
        }
        catch (Exception e)
        {
            Log("install failed: " + e.Message);
            return 1;
        }
    }

    static int Uninstall(bool silent, string? logPath)
    {
        if (!silent && System.Windows.Forms.MessageBox.Show(T.ConfirmRemove, T.Title, System.Windows.Forms.MessageBoxButtons.OKCancel,
                System.Windows.Forms.MessageBoxIcon.Question) != System.Windows.Forms.DialogResult.OK) return 1;
        if (!Installer.IsElevated())
            return Elevate(new[] { "uninstall", "--silent", "--log", logPath ?? Path.Combine(Path.GetTempPath(), "TimeCapsuleDrive-uninstall.log") });
        _logFile = logPath;
        try
        {
            Installer.Uninstall(Log);
            return 0;
        }
        catch (Exception e)
        {
            Log("uninstall failed: " + e.Message);
            return 1;
        }
    }

    static int Stop()
    {
        if (!EventWaitHandle.TryOpenExisting(_stopName, out var ev))
        {
            Console.WriteLine("the drive is not running (or this needs administrator rights)");
            return 1;
        }
        using (ev) ev.Set();
        Console.WriteLine("stop requested");
        return 0;
    }

    // ---------------------------------------------------------------- the drive

    /// <summary>
    /// What the scheduled task runs. The drive itself is a second copy of the program, started here and started
    /// again whenever it ends without having been asked to: the task scheduler does not restart a program that
    /// crashed or was killed.
    /// </summary>
    static int Supervise(string[] args, EventWaitHandle? stop)
    {
        int[] delays = { 5_000, 30_000, 120_000, 300_000 };
        using var never = new ManualResetEvent(false);
        WaitHandle asked = stop ?? (WaitHandle)never;
        using var self = Process.GetCurrentProcess();
        var command = CommandLine.Join(args.Concat(new[] { "--parent", self.Id + ":" + self.StartTime.ToUniversalTime().Ticks }));
        int failures = 0;
        while (!asked.WaitOne(0))
        {
            long started = Environment.TickCount64;
            string ending;
            try
            {
                using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, command) { UseShellExecute = false, CreateNoWindow = true })!;
                child.WaitForExit();
                // Only a stop request ends the supervisor; exit code 0 alone does not say there was one. Without
                // a stop event nobody can ask, and 0 is then a deliberate quit (Ctrl+C).
                if (child.ExitCode == 0 && stop == null) break;
                ending = $"the drive ended unexpectedly (exit code {child.ExitCode})";
            }
            catch (Exception e) { ending = "the drive could not be started: " + e.Message; }
            if (asked.WaitOne(0)) break;
            if (Environment.TickCount64 - started > 600_000) failures = 0; // it had been running well
            int delay = delays[Math.Min(failures++, delays.Length - 1)];
            Log($"{ending}; starting it again in {delay / 1000} s");
            if (asked.WaitOne(delay)) break;
        }
        return 0;
    }

    /// <summary>Becomes signalled when the supervising process ends, however it ends.</summary>
    static WaitHandle WatchParent(int parent, long started)
    {
        var gone = new ManualResetEvent(false);
        try
        {
            var p = Process.GetProcessById(parent); // kept alive by the event subscription
            p.Exited += (_, _) => gone.Set();
            p.EnableRaisingEvents = true;
            // A process with another start time only reuses the number of a supervisor that is already gone. (The
            // exact time is compared: "older than this one" would be wrong after the clock has been set back.)
            if (p.HasExited || p.StartTime.ToUniversalTime().Ticks != started) gone.Set();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { gone.Set(); }
        return gone;
    }

    /// <summary>
    /// Runs a step that may block for long (connecting) on a thread of its own, so that a request to quit is
    /// obeyed at once. Returns false in that case; the abandoned thread ends with the process.
    /// </summary>
    static bool Finish(Action step, WaitHandle[] quit, out Exception? error)
    {
        var done = new ManualResetEvent(false);
        Exception? failure = null;
        new Thread(() =>
        {
            try { step(); }
            catch (Exception e) { failure = e; }
            finally { done.Set(); }
        }) { IsBackground = true }.Start();
        bool finished = WaitHandle.WaitAny(quit.Append(done).ToArray()) == quit.Length;
        error = finished ? failure : null;
        return finished;
    }

    /// <param name="parent">Process id of the supervisor, or 0 when there is none.</param>
    /// <param name="chaos">Testing aid: cut the connection every this many seconds (0 = never).</param>
    static int Mount(Config cfg, string drive, bool network, bool system, EventWaitHandle? stop, int parent, long parentStarted,
        int chaos)
    {
        // Every read and write of an application waits for this process to be woken, often for a few kilobytes at a
        // time. On a busy computer each wake-up at normal priority costs about 10 ms: reading falls below 1 MB/s.
        try { using var me = Process.GetCurrentProcess(); me.PriorityClass = ProcessPriorityClass.AboveNormal; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // only speed is at stake
        var ctrlC = new ManualResetEvent(false);
        Console.CancelKeyPress += (_, a) => { a.Cancel = true; ctrlC.Set(); };
        var signals = new List<WaitHandle> { ctrlC };
        if (stop != null) signals.Add(stop);
        if (parent != 0) signals.Add(WatchParent(parent, parentStarted));
        var quit = signals.ToArray();

        // The system-wide drive announces itself under the installation's name, so that a restart cleans up after a
        // crash. Any other instance gets a name of its own: two programs sharing one name would keep throwing each
        // other's session out.
        // (A test of the background drive keeps one name across restarts of its child, but never the installed one's.)
        string clientId = !system ? cfg.ClientId + "-" + Environment.ProcessId : _testSystem ? cfg.ClientId + "-test" + parent : cfg.ClientId;
        var afp = new AfpClient(cfg.Host, cfg.Port, cfg.Volume, cfg.Login, cfg.Password, clientId, Log);
        bool installed = string.Equals(cfg.File, Config.InstalledPath, StringComparison.OrdinalIgnoreCase);
        if (system && installed) Status.Enable(cfg.Host, drive.TrimEnd('\\'));
        Status.Report(Status.Connecting);
        afp.ConnectionChanged = (up, code, message) =>
        {
            if (up && afp.Host != cfg.Host)
            {
                // The device was found at a new address: keep using it after a restart too.
                cfg.Host = afp.Host;
                Status.SetHost(cfg.Host);
                if (installed)
                    try { cfg.SaveInstalled(); } catch (Exception e) { Log("could not save the new address: " + e.Message); }
            }
            if (up) Status.Report(Status.Connected);
            else if (code is AfpError.UserNotAuth or AfpError.AccessDenied or AfpError.ParamErr) Status.Report(Status.WrongPassword, message);
            else if (code != 0) Status.Report(Status.Error, message);
            else Status.Report(Status.Unreachable, message);
        };
        if (cfg.ServerName.Length > 0)
            afp.Relocate = () => Discovery.FindByName(cfg.ServerName, cfg.Model);

        // The supervisor's handle is the last one watched.
        void LogOrphaned()
        {
            if (parent != 0 && quit[quit.Length - 1].WaitOne(0)) Log("the supervising process is gone; stopping");
        }
        int Abandoned()
        {
            LogOrphaned();
            Log("stopped before the drive was mounted");
            return 0;
        }

        // "\\.\T:" asks WinFsp to mount through the Mount Manager: the drive then exists for every user and
        // for Windows services (file sharing), not only for the account that started this process.
        string mountPoint = system && !_testSystem ? "\\\\.\\" + drive.TrimEnd('\\') : drive;
        CapsuleFs? fs = null;
        FileSystemHost? host = null;

        // Connect and log in before the drive appears, then mount it. The background drive keeps trying whatever
        // goes wrong (at boot the network may not be up yet); a mount in the foreground reports the error at once.
        afp.PatienceMs = 0; // the waiting is done here
        int backoff = 30_000;
        string logged = "";
        long loggedAt = 0;
        while (true)
        {
            if (!Finish(() => afp.Stat("\\"), quit, out var error))
                return Abandoned();
            string problem;
            int wait = 0; // 0 = the growing pause
            if (error == null)
            {
                try
                {
                    fs = new CapsuleFs(afp, cfg.Volume, Log);
                    host = new FileSystemHost(fs)
                    {
                        SectorSize = 4096,
                        SectorsPerAllocationUnit = 1,
                        MaxComponentLength = 255,
                        FileInfoTimeout = 1000,
                        CaseSensitiveSearch = false,
                        CasePreservedNames = true,
                        UnicodeOnDisk = true,
                        PersistentAcls = false,
                        PostCleanupWhenModifiedOnly = false, // the file system finishes a file as soon as its last handle is closed
                        VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc(),
                        VolumeSerialNumber = 0x54434150,
                        FileSystemName = Installer.FileSystemName,
                    };
                    if (network) host.Prefix = $"\\{cfg.Host}\\{cfg.Volume}";
                    int status = host.Mount(mountPoint, null, false, 0);
                    if (status >= 0) break;
                    problem = $"cannot mount {mountPoint}: status 0x{status:X8}";
                }
                catch (TypeInitializationException e) when (parent != 0)
                {
                    // .NET remembers a failed type initialiser (WinFsp's) for the life of the process: only a
                    // new process can try again, and the supervisor starts one.
                    problem = $"cannot mount {mountPoint}: {e.InnerException?.Message ?? e.Message}";
                    Log(problem);
                    Status.Report(Status.Error, problem);
                    fs?.CloseAll();
                    afp.Dispose();
                    return 1;
                }
                catch (Exception e) { problem = $"cannot mount {mountPoint}: {Describe(e)}"; }
                fs?.CloseAll();
                host?.Dispose();
                Status.Report(Status.Error, problem);
            }
            else
            {
                problem = error.Message.Trim();
                if (error is AfpConnectionException) wait = 10_000;
                else if (error is AfpException { Code: AfpError.UserNotAuth or AfpError.AccessDenied or AfpError.ParamErr }) wait = 300_000;
                else if (error is not AfpException) Status.Report(Status.Error, error.Message);
            }
            if (!system)
            {
                Log(problem);
                afp.Dispose();
                return 1;
            }
            if (wait == 0)
            {
                wait = backoff;
                backoff = Math.Min(backoff * 2, 300_000);
            }
            else backoff = 30_000;
            // The same trouble is written down once, then every half hour.
            if (problem != logged || Environment.TickCount64 - loggedAt > 1_800_000)
            {
                Log(problem + "; will keep trying");
                logged = problem;
                loggedAt = Environment.TickCount64;
            }
            if (WaitHandle.WaitAny(quit, wait) != WaitHandle.WaitTimeout)
            {
                afp.Dispose(); // nothing is connecting now: log out politely
                return Abandoned();
            }
        }
        Log($"mounted {cfg.Host} '{cfg.Volume}' as {host.MountPoint()}");
        afp.PatienceMs = AfpClient.DefaultPatienceMs;
        Status.Report(Status.Connected);

        Power.Watch(onSuspend: () => { fs.FlushAll(); afp.Sleep(); }, onResume: afp.Wake, Log);

        if (system && !_testSystem && cfg.Share.Length > 0)
        {
            // Sharing is redone after every mount: at boot the Windows sharing service starts before this drive
            // exists and silently drops a share whose drive is missing.
            try
            {
                Installer.EnsureShare(cfg.Share, drive.TrimEnd('\\') + "\\");
                Log($"shared as \\\\{Environment.MachineName}\\{cfg.Share}");
            }
            catch (Exception e) { Log("could not share the drive: " + e.Message); }
        }
        using var chaosTimer = chaos > 0 ? new Timer(_ => afp.DebugCutConnection(), null, chaos * 1000, chaos * 1000) : null;

        WaitHandle.WaitAny(quit);
        LogOrphaned();

        // Orderly shutdown: take the drive away, close every file on the server, log out.
        afp.PatienceMs = 0; // nobody is to sit out an outage now
        host.Unmount();
        fs.CloseAll();
        afp.Dispose();
        Log("unmounted");
        return 0;
    }

    /// <summary>A named event that lets an administrator (the setup program) ask the running drive to stop cleanly.</summary>
    static EventWaitHandle? CreateStopEvent()
    {
        try
        {
            var sec = new EventWaitHandleSecurity();
            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(sid, null), EventWaitHandleRights.FullControl, AccessControlType.Allow));
            // A test's own event is also opened by the test, which runs as an ordinary user.
            if (_stopName != Installer.StopEventName)
                sec.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, _stopName, out _, sec);
        }
        catch (Exception) { return null; } // not allowed to create machine-wide objects: Ctrl+C still works
    }

    // ---------------------------------------------------------------- tools

    static int Ls(AfpClient afp, string path)
    {
        foreach (var e in afp.List(path).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"{(e.IsDir ? "<DIR>" : e.Size.ToString()),14}  {e.Name}");
        var (free, total) = afp.VolumeSpace();
        Console.WriteLine($"free {free / 1e9:F1} GB of {total / 1e9:F1} GB");
        return 0;
    }

    /// <summary>
    /// Stays connected but silent for a while, then times a read from the disk.
    /// A long first answer means the server's disk had gone to sleep although a client was connected.
    /// </summary>
    static int IdleTest(AfpClient afp, string file, int minutes)
    {
        var buf = new byte[65536];
        long size = (long)afp.Stat(file)!.Size;
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} connected, staying idle for {minutes} min");
        Thread.Sleep(minutes * 60_000);
        var sw = Stopwatch.StartNew();
        var fork = afp.OpenFork(file, false);
        afp.EndRead(afp.BeginRead(fork, Math.Max(0, size - (500 << 20)), buf.Length, buf));
        sw.Stop();
        afp.CloseFork(fork);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} first read after {minutes} min idle took {sw.Elapsed.TotalSeconds:F1} s");
        return 0;
    }

    static int Bench(AfpClient afp, string path, int megabytes, int window)
    {
        var e = afp.Stat(path);
        if (e == null || e.IsDir) { Console.Error.WriteLine("no such file: " + path); return 1; }
        const int chunk = 256 * 1024;
        long limit = Math.Min((long)e.Size, (long)megabytes << 20), next = 0, got = 0;
        var fork = afp.OpenFork(path, false);
        var q = new Queue<AfpClient.PendingRead>();
        var sw = Stopwatch.StartNew();
        while (got < limit)
        {
            while (q.Count < window && next < limit)
            {
                q.Enqueue(afp.BeginRead(fork, next, chunk, new byte[chunk]));
                next += chunk;
            }
            int n = afp.EndRead(q.Dequeue());
            if (n == 0) break;
            got += n;
        }
        sw.Stop();
        afp.CloseFork(fork);
        Console.WriteLine($"read {got / 1048576.0:F0} MB in {sw.Elapsed.TotalSeconds:F1}s = {got / 1048576.0 / sw.Elapsed.TotalSeconds:F1} MB/s (in flight: {window})");
        return 0;
    }

    static int BenchWrite(AfpClient afp, string path, int megabytes, int window, int chunkKb)
    {
        afp.Stat("\\");
        int chunk = chunkKb > 0 ? chunkKb * 1024 : afp.MaxWrite;
        var data = new byte[chunk];
        new Random(1).NextBytes(data);
        afp.CreateFile(path);
        var fork = afp.OpenFork(path, true);
        long limit = (long)megabytes << 20, next = 0;
        var q = new Queue<AfpClient.PendingWrite>();
        var sw = Stopwatch.StartNew();
        while (next < limit || q.Count > 0)
        {
            while (q.Count < window && next < limit)
            {
                q.Enqueue(afp.BeginWrite(fork, next, data));
                next += chunk;
            }
            afp.EndWrite(q.Dequeue());
        }
        afp.Sync(fork);
        sw.Stop();
        afp.CloseFork(fork);
        afp.Delete(path);
        Console.WriteLine($"wrote {next / 1048576.0:F0} MB in {sw.Elapsed.TotalSeconds:F1}s = {next / 1048576.0 / sw.Elapsed.TotalSeconds:F1} MB/s (chunk {chunk / 1024} KB, in flight: {window})");
        return 0;
    }
}
