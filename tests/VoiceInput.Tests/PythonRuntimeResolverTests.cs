using System.Text.Json.Nodes;
using VoiceInput.Process;
using Xunit;

namespace VoiceInput.Tests;

public sealed class PythonRuntimeResolverTests
{
    [Fact]
    public void CommittedConfigJson_ContainsZeroAbsolutePaths()
    {
        string configPath = AppConfig.LocateConfigPath();
        JsonNode root = JsonNode.Parse(File.ReadAllText(configPath))!;

        Assert.Equal("models/Qwen3-ASR-1.7B", root["model"]!["dir"]!.GetValue<string>());
        Assert.Equal("llama", root["runtime"]!["llama_bin_dir"]!.GetValue<string>());
        Assert.Equal(string.Empty, root["runtime"]!["python_executable"]!.GetValue<string>());
        Assert.Equal(string.Empty, root["runtime"]!["python_site_packages"]!.GetValue<string>());
        Assert.Equal("config/hot.txt", root["postprocess"]!["hot_path"]!.GetValue<string>());
        Assert.Equal("config/hot-rule.txt", root["postprocess"]!["hot_rule_path"]!.GetValue<string>());
        Assert.Equal("logs", root["logging"]!["dir"]!.GetValue<string>());

        AssertNoRootedStrings(root, string.Empty);
    }

    private static void AssertNoRootedStrings(JsonNode node, string jsonPath)
    {
        if (node is JsonObject obj)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (kvp.Value is null)
                {
                    continue;
                }
                string childPath = string.IsNullOrEmpty(jsonPath) ? kvp.Key : $"{jsonPath}.{kvp.Key}";
                AssertNoRootedStrings(kvp.Value, childPath);
            }
            return;
        }

        if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not null)
                {
                    AssertNoRootedStrings(arr[i]!, $"{jsonPath}[{i}]");
                }
            }
            return;
        }

        if (node is JsonValue val && val.TryGetValue(out string? strVal) && !string.IsNullOrWhiteSpace(strVal))
        {
            if (string.Equals(jsonPath, "model.context", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            Assert.False(Path.IsPathRooted(strVal), $"Found rooted path at '{jsonPath}': '{strVal}'");
        }
    }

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
