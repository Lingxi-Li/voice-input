namespace VoiceInput.Process;

public sealed record PythonRuntimePaths(
    string PythonExecutable,
    string SitePackagesDirectory);

/// <summary>
/// Resolves the underlying CPython interpreter and .venv site-packages directory (Option B packaging)
/// so the C# front-end never spawns Windows .venv\Scripts\python.exe launcher shims.
/// </summary>
public static class PythonRuntimeResolver
{
    public static PythonRuntimePaths Resolve(AppConfig config)
    {
        return Resolve(
            config.BaseDirectory,
            config.Runtime.PythonExecutable,
            config.Runtime.PythonSitePackages);
    }

    public static PythonRuntimePaths Resolve(
        string baseDirectory,
        string? configuredPythonExecutable,
        string? configuredSitePackages)
    {
        string appRoot = Path.GetFullPath(baseDirectory);
        string? detectedVenvRoot = null;
        string pythonExe;

        if (!string.IsNullOrWhiteSpace(configuredPythonExecutable))
        {
            string candidate = AppConfig.ResolvePath(configuredPythonExecutable, appRoot);
            if (TryFindEnclosingVenvRoot(candidate, out string? venvRoot))
            {
                // Avoid spawning a Windows venv launcher shim; dereference its pyvenv.cfg home.
                detectedVenvRoot = venvRoot;
                pythonExe = ResolvePythonFromPyvenvCfg(Path.Combine(venvRoot!, "pyvenv.cfg"));
            }
            else
            {
                pythonExe = candidate;
            }
        }
        else
        {
            string defaultVenvRoot = Path.Combine(appRoot, ".venv");
            string pyvenvCfg = Path.Combine(defaultVenvRoot, "pyvenv.cfg");
            if (!File.Exists(pyvenvCfg))
            {
                throw new FileNotFoundException(
                    $"Could not locate '{pyvenvCfg}'. Run 'uv sync --frozen' or set runtime.python_executable in config.json.",
                    pyvenvCfg);
            }

            detectedVenvRoot = defaultVenvRoot;
            pythonExe = ResolvePythonFromPyvenvCfg(pyvenvCfg);
        }

        string sitePackages;
        if (!string.IsNullOrWhiteSpace(configuredSitePackages))
        {
            sitePackages = AppConfig.ResolvePath(configuredSitePackages, appRoot);
        }
        else
        {
            string venvRoot = detectedVenvRoot ?? Path.Combine(appRoot, ".venv");
            sitePackages = Path.Combine(venvRoot, "Lib", "site-packages");
        }

        if (!File.Exists(pythonExe))
        {
            throw new FileNotFoundException(
                $"Resolved CPython executable does not exist: '{pythonExe}'.",
                pythonExe);
        }

        if (!Directory.Exists(sitePackages))
        {
            throw new DirectoryNotFoundException(
                $"Resolved Python site-packages directory does not exist: '{sitePackages}'. Run 'uv sync --frozen'.");
        }

        return new PythonRuntimePaths(
            Path.GetFullPath(pythonExe),
            Path.GetFullPath(sitePackages));
    }

    public static string ParseHomeFromPyvenvCfg(string content)
    {
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = line[..eq].Trim();
            if (!string.Equals(key, "home", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = line[(eq + 1)..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        throw new InvalidDataException("pyvenv.cfg does not contain a valid 'home' entry.");
    }

    private static string ResolvePythonFromPyvenvCfg(string pyvenvCfgPath)
    {
        string content = File.ReadAllText(pyvenvCfgPath);
        string homeDir = ParseHomeFromPyvenvCfg(content);
        // Prefer GUI-subsystem pythonw.exe so Windows never attaches a headless conhost.exe child process.
        string pythonwExe = Path.Combine(homeDir, "pythonw.exe");
        if (File.Exists(pythonwExe))
        {
            return Path.GetFullPath(pythonwExe);
        }

        string pythonExe = Path.Combine(homeDir, "python.exe");
        return Path.GetFullPath(pythonExe);
    }

    private static bool TryFindEnclosingVenvRoot(string executablePath, out string? venvRoot)
    {
        venvRoot = null;
        string? exeDir = Path.GetDirectoryName(Path.GetFullPath(executablePath));
        if (string.IsNullOrEmpty(exeDir))
        {
            return false;
        }

        string dirName = Path.GetFileName(exeDir);
        if (!string.Equals(dirName, "Scripts", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? parent = Path.GetDirectoryName(exeDir);
        if (string.IsNullOrEmpty(parent))
        {
            return false;
        }

        if (File.Exists(Path.Combine(parent, "pyvenv.cfg")))
        {
            venvRoot = parent;
            return true;
        }

        return false;
    }
}
