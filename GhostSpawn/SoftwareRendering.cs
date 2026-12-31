using System.Text;
using GhostSpawn.Native;

namespace GhostSpawn;

/// <summary>Rendering hints for the command's CreateProcessW call only. WPF has its own per-user switch.</summary>
internal static unsafe class SoftwareRendering
{
    public static string ChildEnvironment()
    {
        var env = InheritedEnvironment();
        env.TryAdd("QT_OPENGL", "software");
        env.TryAdd("QT_QUICK_BACKEND", "software");
        // QSG_RHI_BACKEND selects a graphics API. "software" is not a valid API.
        env.TryAdd("QSG_RHI_PREFER_SOFTWARE_RENDERER", "1");
        env.TryAdd("J2D_D3D", "false");
        AppendFlags(env, "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--disable-gpu", "--disable-gpu-compositing");
        AppendFlags(env, "QTWEBENGINE_CHROMIUM_FLAGS", "--disable-gpu");

        // CreateProcessW requires sorted UTF-16 name=value strings and a final empty string.
        var block = new StringBuilder();
        foreach (var (name, value) in env)
            block.Append(name).Append('=').Append(value).Append('\0');
        return block.Append('\0').ToString();
    }

    private static SortedDictionary<string, string> InheritedEnvironment()
    {
        // Environment.GetEnvironmentVariables() omits cmd's per-drive current directories (=C:=...).
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        char* block = Win32Process.GetEnvironmentStringsW();
        if (block == null) throw Win32Error.Last("GetEnvironmentStringsW");
        try
        {
            for (char* p = block; *p != '\0';)
            {
                string entry = new(p);
                int separator = entry.IndexOf('=', 1);
                if (separator > 0) env.TryAdd(entry[..separator], entry[(separator + 1)..]);
                p += entry.Length + 1;
            }
        }
        finally { Win32Process.FreeEnvironmentStringsW(block); }
        return env;
    }

    private static void AppendFlags(SortedDictionary<string, string> env, string name, params string[] flags)
    {
        if (!env.TryGetValue(name, out string? original) || string.IsNullOrWhiteSpace(original))
        {
            env[name] = string.Join(' ', flags);
            return;
        }

        // Parse just for comparison. Preserve the caller's quoting, spacing and switch values verbatim.
        // argv[0] has special quoting rules, so supply a dummy executable name.
        char** argv = Win32Process.CommandLineToArgvW("browser " + original, out int count);
        if (argv == null) throw Win32Error.Last("CommandLineToArgvW");
        try
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool terminator = false;
            for (int i = 1; i < count; i++)
            {
                string token = new(argv[i]);
                if (token == "--") { terminator = true; break; }
                present.Add(token);
            }
            string missing = string.Join(' ', flags.Where(flag => !present.Contains(flag)));
            if (missing.Length != 0)
                env[name] = terminator ? missing + " " + original : original.TrimEnd() + " " + missing;
        }
        finally { Win32Process.LocalFree((nint)argv); }
    }
}
