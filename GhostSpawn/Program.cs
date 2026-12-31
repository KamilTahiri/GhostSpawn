using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using GhostSpawn;
using GhostSpawn.Native;

// Windows-only tool: Win32, Core Audio and the registry.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

const int ExitUsage = 125;

const string Usage = """
    ghostspawn - run a command on an invisible Windows desktop ("Xvfb for Windows")

    Usage: ghostspawn [options] -- <command> [args...]

    Options:
      -v, --verbose          Log Win32 calls, desktop name, PIDs and exit codes to stderr
      -t, --timeout <sec>    Kill the whole process tree after <sec> seconds (exit code 124)
      -d, --desktop <name>   Desktop name (default: GhostSpawn_<pid>_<guid>, unique per run); an
                             existing one is reused, so parallel runs must not share a name
      -w, --wait-all         Keep running until every process in the tree has exited,
                             not just the main one (e.g. for `cmd /c start app.exe`)
      -s, --screenshot <png> Before the processes are killed, save the hidden desktop as a PNG
                             (all visible windows, composited in Z-order). WPF apps are
                             switched to software rendering for the run, because their
                             GPU frames never reach a hidden desktop (blank/partial capture)
      -g, --keep-gpu         With --screenshot: leave WPF hardware rendering alone
      -r, --software-render  Request software rendering with or without --screenshot:
                             WPF (temporary per-user switch), WebView2/Tauri, Qt and
                             Java2D (child environment only). Conflicts with --keep-gpu
      -a, --allow-audio      Do not mute the command's audio (muted by default; the original
                             mute state of each app is restored when ghostspawn exits). Agents:
                             only when the user asked to hear the app
          --no-tray          Do not show the notification-area icon for this run
      -h, --help             Show this help
      -V, --version          Show the version (with the commit it was built from) and exit

    stdin/stdout/stderr stay attached to this terminal. GUI windows of the command and all of
    its children are created on the hidden desktop and are killed when ghostspawn exits.
    Exit code: the command's exit code, 124 on timeout, 130 on Ctrl+C, 125 on ghostspawn errors.
    If the same exe already runs outside ghostspawn, stderr gets "ghostspawn: warning: already-running"
    (and "likely-handoff" if the command then exits 0 within 10 s without a window), since that
    copy may take the launch over. GHOSTSPAWN_NO_INSTANCE_WARNING=1 turns this off.
    While runs are active, a ghost icon in the notification area lists them; its flyout can
    mute/unmute a run live and stop one or all (that run then cleans up and exits with 130).
    It goes away with the last run. --no-tray or GHOSTSPAWN_NO_TRAY=1 turns it off.

    Examples:
      ghostspawn -- notepad.exe
      ghostspawn --verbose --timeout 5 -- notepad.exe
      ghostspawn -- npm test
      ghostspawn -t 5 -w -s shot.png -- msedge --user-data-dir=%TEMP%\gs-edge https://example.com
    """;

// Internal: the notification-area icon that runs start on demand (see TrayIcon.cs).
if (args is ["--tray"]) return TrayIcon.Run();

// Internal: starts the rest of the command line as a process of its own and exits with its pid (see DetachedProcess).
if (args.Length > 1 && args[0] == DetachedProcess.StubSwitch) return DetachedProcess.RunStub(args[1..]);

// Internal: a detached helper a run starts to clean up after itself if it is killed (see Watchdog.cs).
if (args.Length == 7 && args[0] == "--watchdog" && int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parentPid)
    && long.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out long parentStart))
    return Watchdog.Run(new RunId(parentPid, parentStart), args[2], args[3], args[4], args[5]);

string? desktop = null, screenshot = null;
TimeSpan? timeout = null;
bool verbose = false, waitAll = false, allowAudio = false, keepGpu = false, noTray = false, softwareRender = false;
List<string>? command = null;

for (int i = 0; i < args.Length; i++)
{
    string a = args[i];
    switch (a)
    {
        case "--":
            command = args[(i + 1)..].ToList();
            i = args.Length;
            break;
        case "-h" or "--help" or "/?":
            Console.Out.WriteLine(Usage);
            return 0;
        case "-V" or "--version":
            Console.Out.WriteLine($"ghostspawn {ShortVersion()}");
            return 0;
        case "-v" or "--verbose":
            verbose = true;
            break;
        case "-a" or "--allow-audio":
            allowAudio = true;
            break;
        case "-g" or "--keep-gpu":
            keepGpu = true;
            break;
        case "-r" or "--software-render":
            softwareRender = true;
            break;
        case "--no-tray":
            noTray = true;
            break;
        case "-w" or "--wait-all":
            waitAll = true;
            break;
        case "-t" or "--timeout":
            if (++i >= args.Length || !double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec <= 0 || sec > 4_000_000)
                return Fail($"{a} needs a positive number of seconds");
            timeout = TimeSpan.FromSeconds(sec);
            break;
        case "-s" or "--screenshot":
            if (++i >= args.Length || args[i].Length == 0) return Fail($"{a} needs a file path");
            screenshot = args[i];
            break;
        case "-d" or "--desktop":
            if (++i >= args.Length || args[i].Length == 0) return Fail($"{a} needs a name");
            desktop = args[i];
            break;
        default:
            if (a.StartsWith('-')) return Fail($"unknown option '{a}'");
            command = args[i..].ToList(); // no `--`: the first non-option starts the command
            i = args.Length;
            break;
    }
}

if (command is null || command.Count == 0) return Fail("no command given");
if (softwareRender && keepGpu) return Fail("--software-render cannot be combined with --keep-gpu");

try
{
    return new GhostSpawner(new GhostSpawnOptions(command, desktop, timeout, waitAll, verbose, screenshot,
        allowAudio, keepGpu, noTray, softwareRender)).Run();
}
catch (Win32Exception ex)
{
    Console.Error.WriteLine($"ghostspawn: {ex.Message}");
    return ExitUsage;
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine($"ghostspawn: {ex.Message}");
    return ExitUsage;
}

// "0.5.0+1a2b3c4": the version and the commit the build embeds, shortened (no commit when built outside a Git checkout).
static string ShortVersion()
{
    string full = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    int plus = full.IndexOf('+');
    return plus >= 0 && full.Length > plus + 8 ? full[..(plus + 8)] : full;
}

static int Fail(string message)
{
    Console.Error.WriteLine($"ghostspawn: {message}");
    Console.Error.WriteLine("Usage: ghostspawn [options] -- <command> [args...]   (ghostspawn --help for details)");
    return 125;
}
