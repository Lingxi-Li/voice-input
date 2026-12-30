using VoiceInput.Process;
using Xunit;

namespace VoiceInput.Tests;

public sealed class PythonRuntimeResolverTests
{
    [Fact]
    public void ParseHomeFromPyvenvCfg_ExtractsHomePath()
    {
        const string cfg = """
            # comment
            home = C:\Users\example\uv\python\cpython-3.14-windows-x86_64-none
            implementation = CPython
            include-system-site-packages = false
            """;

        string home = PythonRuntimeResolver.ParseHomeFromPyvenvCfg(cfg);
        Assert.Equal(@"C:\Users\example\uv\python\cpython-3.14-windows-x86_64-none", home);
    }

    [Fact]
    [Trait("Category", "Live")]
    public void Resolve_FromRepoConfig_ResolvesUnderlyingCPythonNotVenvShim()
    {
        string configPath = AppConfig.LocateConfigPath();
        AppConfig config = AppConfig.Load(configPath);

        PythonRuntimePaths resolved = PythonRuntimeResolver.Resolve(config);

        Assert.True(File.Exists(resolved.PythonExecutable), $"Missing CPython: {resolved.PythonExecutable}");
        Assert.True(Directory.Exists(resolved.SitePackagesDirectory), $"Missing site-packages: {resolved.SitePackagesDirectory}");
        Assert.DoesNotContain(@"\.venv\Scripts\", resolved.PythonExecutable, StringComparison.OrdinalIgnoreCase);
        string exeName = Path.GetFileName(resolved.PythonExecutable);
        Assert.True(
            exeName.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("python.exe", StringComparison.OrdinalIgnoreCase),
            $"Unexpected CPython executable name: '{exeName}'");
    }

    [Fact]
    [Trait("Category", "Live")]
    public void Resolve_ExplicitVenvShim_IsDereferencedToUnderlyingCPython()
    {
        string configPath = AppConfig.LocateConfigPath();
        AppConfig config = AppConfig.Load(configPath);
        string venvShim = Path.Combine(config.BaseDirectory, ".venv", "Scripts", "python.exe");

        if (!File.Exists(venvShim))
        {
            return;
        }

        PythonRuntimePaths resolved = PythonRuntimeResolver.Resolve(config.BaseDirectory, venvShim, "");
        Assert.DoesNotContain(@"\.venv\Scripts\", resolved.PythonExecutable, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(resolved.PythonExecutable));
    }
}
