using VoiceInput;
using VoiceInput.Ipc;
using VoiceInput.Process;

// Minimal test-only parent process used by LiveWorkerIntegrationTests to verify
// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE terminates the child immediately when the parent is force-killed.
bool sleepMode = args.Any(static a => string.Equals(a, "--sleep", StringComparison.OrdinalIgnoreCase));
string? configArg = args.FirstOrDefault(static a => !a.StartsWith("--", StringComparison.Ordinal));
string configPath = configArg is not null ? configArg : AppConfig.LocateConfigPath();
AppConfig config = AppConfig.Load(configPath);
PythonRuntimePaths runtime = PythonRuntimeResolver.Resolve(config);

if (sleepMode)
{
    // Pipe-independent sleeping CPython child: cannot exit voluntarily on pipe EOF,
    // proving termination happens solely via JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE.
    using WorkerProcessHost host = WorkerProcessHost.LaunchWithArgs(
        runtime,
        config.BaseDirectory,
        ["-c", "import time; time.sleep(120)"]);

    Console.WriteLine($"WORKER_PID={host.ProcessId}");
    Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
}
else
{
    string pipeName = $"voice-input-jobkill-{Guid.NewGuid():N}";
    using var pipe = new Win32NamedPipeServer(pipeName);
    using WorkerProcessHost host = WorkerProcessHost.Launch(
        runtime,
        config.BaseDirectory,
        config.ConfigPath,
        pipeName,
        ["--no-file-log"]);

    pipe.WaitForClient(TimeSpan.FromSeconds(20));
    Console.WriteLine($"WORKER_PID={host.ProcessId}");
    Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
}
