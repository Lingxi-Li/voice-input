using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using VoiceInput.Audio;
using VoiceInput.Input;
using VoiceInput.Ipc;
using VoiceInput.Native;
using VoiceInput.Process;
using Xunit;
using Xunit.Abstractions;
using SysProcess = System.Diagnostics.Process;

namespace VoiceInput.Tests;

[CollectionDefinition("LiveWorker", DisableParallelization = true)]
public sealed class LiveWorkerCollection { }

[Collection("LiveWorker")]
[Trait("Category", "Live")]
public sealed class LiveWorkerIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public LiveWorkerIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }
    [Fact]
    public async Task LiveWorker_FullLifecycle_StrictTwoProcesses_ZeroPorts_IpcFlows_AndPrivacy()
    {
        string repoConfigPath = AppConfig.LocateConfigPath();
        AppConfig baseConfig = AppConfig.Load(repoConfigPath);
        string samplePcmPath = Path.Combine(baseConfig.BaseDirectory, "benchmarks", "samples", "short.pcm");
        Assert.True(File.Exists(samplePcmPath), $"Missing PCM fixture: {samplePcmPath}");

        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_live_logs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempLogDir);
        // Place temp config inside repo root so relative paths (llama, config/hot.txt, .venv) resolve identically.
        string tempConfigPath = Path.Combine(baseConfig.BaseDirectory, $".tmp_stage2_test_{Guid.NewGuid():N}.json");

        try
        {
            JsonNode rootNode = JsonNode.Parse(File.ReadAllText(repoConfigPath))!;
            PatchLiveRuntimePaths(rootNode, baseConfig.BaseDirectory);
            rootNode["logging"]!["level"] = "INFO";
            rootNode["logging"]!["dir"] = tempLogDir;
            File.WriteAllText(tempConfigPath, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            AppConfig testConfig = AppConfig.Load(tempConfigPath);
            PythonRuntimePaths expectedRuntime = PythonRuntimeResolver.Resolve(testConfig);

            ResultPayload? firstResult;
            int workerPid;

            using (var logger = new AppLogger(testConfig.Logging.Level, testConfig.Logging.Dir))
            using (var manager = new WorkerManager(testConfig, logger))
            {
                HashSet<uint> preExistingPids = SnapshotProcesses()
                    .Select(static p => p.Pid)
                    .ToHashSet();

                await manager.StartAsync();

                Assert.Equal(WorkerState.Ready, manager.State);
                Assert.NotNull(manager.WorkerProcessId);
                workerPid = manager.WorkerProcessId!.Value;

                // 1. Strict 2-process check: direct CPython (no .venv\Scripts\python.exe shim, no conhost, no child procs).
                string workerExe = GetProcessExecutablePath((uint)workerPid);
                Assert.Equal(
                    ResolveCanonicalPath(expectedRuntime.PythonExecutable),
                    ResolveCanonicalPath(workerExe),
                    ignoreCase: true);
                Assert.DoesNotContain(@"\.venv\Scripts\", workerExe, StringComparison.OrdinalIgnoreCase);

                List<ProcessEntry> allProcs = SnapshotProcesses();
                List<ProcessEntry> workerChildren = allProcs.Where(p => p.ParentPid == workerPid).ToList();
                Assert.Empty(workerChildren);

                List<ProcessEntry> newlySpawnedOurChildren = allProcs
                    .Where(p => p.ParentPid == Environment.ProcessId && !preExistingPids.Contains(p.Pid))
                    .ToList();
                Assert.Single(newlySpawnedOurChildren);
                Assert.Equal((uint)workerPid, newlySpawnedOurChildren[0].Pid);
                Assert.DoesNotContain(newlySpawnedOurChildren, static p =>
                    p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase));

                // 2. Zero listening TCP/UDP ports owned by the worker process.
                Assert.Equal(0, CountOwnedTcpListeners((uint)workerPid));
                Assert.Equal(0, CountOwnedUdpEndpoints((uint)workerPid));

                // 3. Fixed PCM AUDIO_CHUNK + FINAL -> RESULT via real AudioSessionBuffer.
                byte[] pcmBytes = await File.ReadAllBytesAsync(samplePcmPath);
                float[] pcmSamples = MemoryMarshal.Cast<byte, float>(pcmBytes).ToArray();

                var resultTcs1 = new TaskCompletionSource<WorkerResultEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                var unexpectedCancelled = new List<uint>();
                uint? activeExpectedTask = null;

                manager.ResultReceived += ev =>
                {
                    if (activeExpectedTask.HasValue && ev.TaskId == activeExpectedTask.Value)
                    {
                        resultTcs1.TrySetResult(ev);
                    }
                    else
                    {
                        unexpectedCancelled.Add(ev.TaskId);
                    }
                };

                uint taskId1 = manager.AllocateTaskId();
                activeExpectedTask = taskId1;

                var sessionBuf = new AudioSessionBuffer(testConfig.Hotkey.HoldThresholdSec, streamChunkMs: 160);
                long t0 = QpcClock.GetTimestampHns();
                sessionBuf.BeginSession(taskId1, t0);

                // Push in 10ms packets (160 samples) to also exercise real 0.3s threshold crossing end-to-end.
                const int pktFrames = 160;
                for (int off = 0; off < pcmSamples.Length; off += pktFrames)
                {
                    int len = Math.Min(pktFrames, pcmSamples.Length - off);
                    long pktStart = t0 + (long)off * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
                    sessionBuf.PushPacket(
                        pcmSamples.AsSpan(off, len),
                        len,
                        pktStart,
                        isSilent: false,
                        timestampValid: true,
                        (tid, chunk) => Assert.True(manager.TrySendAudioChunk(tid, chunk)));
                }
                AudioFinishResult finished1 = sessionBuf.FinishSession(
                    (tid, chunk) => Assert.True(manager.TrySendAudioChunk(tid, chunk)));
                Assert.Equal(pcmSamples.Length, finished1.TotalSamples);
                Assert.True(manager.TrySendFinal(taskId1));

                WorkerResultEvent ev1 = await resultTcs1.Task.WaitAsync(TimeSpan.FromSeconds(30));
                firstResult = ev1.Payload;
                Assert.Equal(taskId1, ev1.TaskId);
                Assert.False(string.IsNullOrWhiteSpace(firstResult.TextNormal));
                Assert.False(string.IsNullOrWhiteSpace(firstResult.TextStripped));
                Assert.True(firstResult.AudioDurationSec > 1.0);
                Assert.True(firstResult.AsrMs > 0);
                Assert.True(firstResult.FinalLatencyMs > 0);

                // 4. CANCEL flow followed by another valid FINAL task.
                uint cancelTaskId = manager.AllocateTaskId();
                int partialBytes = Math.Min(pcmBytes.Length, 16000 * 4); // 1 second
                Assert.True(manager.TrySendAudioChunk(cancelTaskId, pcmBytes[..partialBytes]));
                Assert.True(manager.TrySendCancel(cancelTaskId));

                var resultTcs2 = new TaskCompletionSource<WorkerResultEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                uint taskId2 = manager.AllocateTaskId();
                manager.ResultReceived += ev =>
                {
                    if (ev.TaskId == taskId2)
                    {
                        resultTcs2.TrySetResult(ev);
                    }
                };
                activeExpectedTask = taskId2;

                const int chunkBytes = 10240; // 160ms
                for (int off = 0; off < pcmBytes.Length; off += chunkBytes)
                {
                    int len = Math.Min(chunkBytes, pcmBytes.Length - off);
                    Assert.True(manager.TrySendAudioChunk(taskId2, pcmBytes[off..(off + len)]));
                }
                Assert.True(manager.TrySendFinal(taskId2));

                WorkerResultEvent ev2 = await resultTcs2.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(taskId2, ev2.TaskId);
                Assert.Equal(firstResult.TextNormal, ev2.Payload.TextNormal);
                Assert.DoesNotContain(cancelTaskId, unexpectedCancelled);

                // 5. RELOAD_HOTWORDS without restarting the model (PID stays identical).
                ReadyPayload reloadAck = await manager.ReloadHotwordsAsync();
                Assert.Equal("reloaded", reloadAck.Status);
                Assert.Equal(3, reloadAck.HotwordCount);
                Assert.Equal(5, reloadAck.RuleCount);
                Assert.Equal(workerPid, manager.WorkerProcessId);

                // 6. Graceful SHUTDOWN.
                await manager.ShutdownAsync();
                Assert.Equal(WorkerState.Stopped, manager.State);
                Assert.True(WaitForProcessGone(workerPid, TimeSpan.FromSeconds(3)), $"Worker PID {workerPid} did not exit cleanly.");
            }

            // 7. Privacy check: default INFO logs must contain zero dictated text.
            string frontendLogPath = Path.Combine(tempLogDir, "frontend.log");
            string workerLogPath = Path.Combine(tempLogDir, "worker.log");
            Assert.True(File.Exists(frontendLogPath), "frontend.log was not created.");
            Assert.True(File.Exists(workerLogPath), "worker.log was not created.");

            string frontendLog = await File.ReadAllTextAsync(frontendLogPath);
            string workerLog = await File.ReadAllTextAsync(workerLogPath);

            // Confirm graceful SHUTDOWN succeeded (rather than fallback termination).
            Assert.Contains("Received SHUTDOWN frame", workerLog, StringComparison.Ordinal);
            Assert.Contains("Worker exited cleanly", workerLog, StringComparison.Ordinal);

            Assert.DoesNotContain(firstResult!.TextNormal, frontendLog, StringComparison.Ordinal);
            Assert.DoesNotContain(firstResult.TextStripped, frontendLog, StringComparison.Ordinal);
            Assert.DoesNotContain(firstResult.TextNormal, workerLog, StringComparison.Ordinal);
            Assert.DoesNotContain(firstResult.TextStripped, workerLog, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempConfigPath)) File.Delete(tempConfigPath);
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("--sleep")] // Pipe-independent child: proves kill happens strictly via JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    [InlineData("")]        // Real Stage 1 worker launched via WorkerProcessHost.Launch
    public async Task ForceKillParentProcess_JobObjectImmediatelyTerminatesWorker(string modeArg)
    {
        string repoConfigPath = AppConfig.LocateConfigPath();
        AppConfig baseConfig = AppConfig.Load(repoConfigPath);
        string harnessExe = Path.Combine(AppContext.BaseDirectory, "JobKillTestHarness.exe");
        Assert.True(File.Exists(harnessExe), $"Missing JobKillTestHarness at '{harnessExe}'.");

        string tempConfigPath = Path.Combine(baseConfig.BaseDirectory, $".tmp_jobkill_test_{Guid.NewGuid():N}.json");
        JsonNode rootNode = JsonNode.Parse(File.ReadAllText(repoConfigPath))!;
        if (string.IsNullOrEmpty(modeArg))
        {
            PatchLiveRuntimePaths(rootNode, baseConfig.BaseDirectory);
        }
        File.WriteAllText(tempConfigPath, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        string args = string.IsNullOrEmpty(modeArg)
            ? $"\"{tempConfigPath}\""
            : $"{modeArg} \"{tempConfigPath}\"";

        using var harness = new SysProcess
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = harnessExe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        bool started = false;
        int workerPid = 0;

        try
        {
            started = harness.Start();
            Assert.True(started);
            string? line = await harness.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.NotNull(line);
            Assert.StartsWith("WORKER_PID=", line, StringComparison.Ordinal);
            workerPid = int.Parse(line["WORKER_PID=".Length..].Trim());

            // Confirm child is genuinely alive and is direct CPython before killing parent.
            Assert.False(WaitForProcessGone(workerPid, TimeSpan.FromMilliseconds(50)));
            string workerExe = GetProcessExecutablePath((uint)workerPid);
            Assert.DoesNotContain(@"\.venv\Scripts\", workerExe, StringComparison.OrdinalIgnoreCase);

            // Hard force-kill the parent process (simulating Task Manager kill / crash — no SHUTDOWN frame!).
            harness.Kill(entireProcessTree: false);
            Assert.True(harness.WaitForExit(3000));

            // Windows Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) must terminate the child immediately.
            Assert.True(
                WaitForProcessGone(workerPid, TimeSpan.FromSeconds(3)),
                $"Orphan child PID {workerPid} (mode='{modeArg}') survived parent force-kill!");
        }
        finally
        {
            if (started && !harness.HasExited)
            {
                try { harness.Kill(entireProcessTree: true); } catch { }
            }
            if (workerPid > 0 && !WaitForProcessGone(workerPid, TimeSpan.FromMilliseconds(10)))
            {
                try { SysProcess.GetProcessById(workerPid).Kill(); } catch { }
            }
            if (File.Exists(tempConfigPath)) File.Delete(tempConfigPath);
        }
    }

    [Fact]
    public void VoiceInputExe_IsWindowsGuiSubsystemWithNoConsoleWindow()
    {
        string exePath = Path.Combine(AppContext.BaseDirectory, "VoiceInput.exe");
        Assert.True(File.Exists(exePath), $"Missing VoiceInput.exe at '{exePath}'.");

        using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs);
        fs.Seek(0x3C, SeekOrigin.Begin);
        int peOffset = br.ReadInt32();
        // PE signature (4) + COFF header (20) + OptionalHeader offset to Subsystem (68) = peOffset + 92
        fs.Seek(peOffset + 92, SeekOrigin.Begin);
        ushort subsystem = br.ReadUInt16();
        const ushort IMAGE_SUBSYSTEM_WINDOWS_GUI = 2;
        Assert.Equal(IMAGE_SUBSYSTEM_WINDOWS_GUI, subsystem);
    }

    [Fact]
    public async Task WasapiAudioCapture_LiveOpenIdleDrainAndDispose_CompletesCleanly()
    {
        using var logger = new AppLogger(LogLevel.Info);
        using var capture = new WasapiAudioCapture(0.3, (_, _) => { }, logger);
        capture.Start();

        long deadline = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < deadline && !(capture.IsCaptureOpen && capture.IdlePacketsDrained > 0))
        {
            await Task.Delay(25);
        }

        Assert.True(capture.IsCaptureOpen, "Expected WASAPI capture to open the default capture endpoint.");
        Assert.True(capture.IdlePacketsDrained > 0, "Expected WASAPI capture to drain idle packets.");
        capture.Dispose();
    }

    [Fact]
    public async Task WasapiAudioCapture_LiveEnumerateSwitchPreferredAndFallback_WorksCleanly()
    {
        using var logger = new AppLogger(LogLevel.Info);

        IReadOnlyList<AudioInputDeviceInfo> devices = WasapiAudioCapture.EnumerateActiveInputDevices(logger);
        Assert.NotEmpty(devices);
        foreach (AudioInputDeviceInfo dev in devices)
        {
            Assert.False(string.IsNullOrWhiteSpace(dev.Id));
            Assert.False(string.IsNullOrWhiteSpace(dev.FriendlyName));
            _output.WriteLine($"Detected WASAPI input device: '{dev.FriendlyName}' (id={dev.Id}, default={dev.IsSystemDefault})");
        }

        AudioInputDeviceInfo defaultDevice = Assert.Single(devices, static d => d.IsSystemDefault);
        AudioInputDeviceInfo targetDevice = devices.FirstOrDefault(static d => !d.IsSystemDefault) ?? defaultDevice;

        static async Task WaitForSessionOpenAsync(WasapiAudioCapture cap, long minSessionCount, long minDrained = 0)
        {
            long deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline &&
                   !(cap.CaptureSessionCount >= minSessionCount && cap.IsCaptureOpen && cap.IdlePacketsDrained >= minDrained))
            {
                await Task.Delay(25);
            }

            Assert.True(
                cap.CaptureSessionCount >= minSessionCount,
                $"Timed out waiting for WASAPI capture session >= {minSessionCount} (actual={cap.CaptureSessionCount}).");
            Assert.True(cap.IsCaptureOpen, "Timed out waiting for WASAPI capture to open.");
            Assert.True(
                cap.IdlePacketsDrained >= minDrained,
                $"Timed out waiting for IdlePacketsDrained >= {minDrained} (actual={cap.IdlePacketsDrained}).");
        }

        // 1. Start on System Default -> switch live to specific active device -> switch back to System Default.
        using (var capture = new WasapiAudioCapture(0.3, (_, _) => { }, logger))
        {
            capture.Start();
            await WaitForSessionOpenAsync(capture, minSessionCount: 1, minDrained: 1);

            Assert.True(capture.IsCaptureOpen);
            Assert.Equal(string.Empty, capture.PreferredDeviceId);
            Assert.Equal(defaultDevice.Id, capture.ActiveDeviceId, ignoreCase: true);
            Assert.False(capture.IsUsingFallbackDefault);

            long beforePin = capture.CaptureSessionCount;
            capture.SetPreferredDeviceId(targetDevice.Id);
            await WaitForSessionOpenAsync(capture, minSessionCount: beforePin + 1);

            Assert.True(capture.IsCaptureOpen);
            Assert.Equal(targetDevice.Id, capture.PreferredDeviceId, ignoreCase: true);
            Assert.Equal(targetDevice.Id, capture.ActiveDeviceId, ignoreCase: true);
            Assert.False(capture.IsUsingFallbackDefault);

            long beforeReset = capture.CaptureSessionCount;
            capture.SetPreferredDeviceId(string.Empty);
            await WaitForSessionOpenAsync(capture, minSessionCount: beforeReset + 1);

            Assert.True(capture.IsCaptureOpen);
            Assert.Equal(string.Empty, capture.PreferredDeviceId);
            Assert.Equal(defaultDevice.Id, capture.ActiveDeviceId, ignoreCase: true);
            Assert.False(capture.IsUsingFallbackDefault);

            // 2. Live switch to a nonexistent endpoint ID falls back cleanly to System Default.
            const string missingId = "{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}";
            long beforeFallback = capture.CaptureSessionCount;
            long drainedBeforeFallback = capture.IdlePacketsDrained;
            capture.SetPreferredDeviceId(missingId);
            await WaitForSessionOpenAsync(capture, minSessionCount: beforeFallback + 1, minDrained: drainedBeforeFallback + 1);

            Assert.True(capture.IsCaptureOpen);
            Assert.Equal(missingId, capture.PreferredDeviceId, ignoreCase: true);
            Assert.True(capture.IsUsingFallbackDefault);
            Assert.Equal(defaultDevice.Id, capture.ActiveDeviceId, ignoreCase: true);
        }

        // 3. Startup with a nonexistent preferredDeviceId falls back cleanly to System Default.
        const string startupMissingId = "{0.0.1.00000000}.{ffffffff-ffff-ffff-ffff-ffffffffffff}";
        using (var fallbackCapture = new WasapiAudioCapture(0.3, (_, _) => { }, logger, preferredDeviceId: startupMissingId))
        {
            fallbackCapture.Start();
            await WaitForSessionOpenAsync(fallbackCapture, minSessionCount: 1, minDrained: 1);

            Assert.True(fallbackCapture.IsCaptureOpen);
            Assert.True(fallbackCapture.IsUsingFallbackDefault);
            Assert.Equal(defaultDevice.Id, fallbackCapture.ActiveDeviceId, ignoreCase: true);
        }
    }

    // =========================================================================
    // Live Model & Runtime Fallback Helpers (keeps committed config.json portable)
    // =========================================================================

    private static void PatchLiveRuntimePaths(JsonNode rootNode, string repoRoot)
    {
        JsonObject modelObj = rootNode["model"]!.AsObject();
        string configuredModelDir = modelObj["dir"]?.GetValue<string>() ?? "models/Qwen3-ASR-1.7B";
        string[] requiredModels =
        [
            modelObj["encoder_frontend"]?.GetValue<string>() ?? "qwen3_asr_encoder_frontend.onnx",
            modelObj["encoder_backend"]?.GetValue<string>() ?? "qwen3_asr_encoder_backend.onnx",
            modelObj["llm_gguf"]?.GetValue<string>() ?? "qwen3_asr_llm.gguf",
        ];

        string resolvedModelDir = ResolveLiveAssetDirectory(
            repoRoot,
            configuredModelDir,
            Path.Combine(repoRoot, "dist", "voice-input", "models", "Qwen3-ASR-1.7B"),
            requiredModels,
            "Qwen3-ASR-1.7B model weights");
        modelObj["dir"] = resolvedModelDir;

        JsonObject runtimeObj = rootNode["runtime"]!.AsObject();
        string configuredLlamaDir = runtimeObj["llama_bin_dir"]?.GetValue<string>() ?? "llama";
        string[] requiredLlamaDlls =
        [
            "llama.dll",
            "ggml.dll",
            "ggml-base.dll",
            "libomp.dll",
            "ggml-vulkan.dll",
            "ggml-cpu-zen4.dll",
            "ggml-cpu-x64.dll",
        ];
        string resolvedLlamaDir = ResolveLiveAssetDirectory(
            repoRoot,
            configuredLlamaDir,
            Path.Combine(repoRoot, "dist", "voice-input", "llama"),
            requiredLlamaDlls,
            "llama.cpp DLLs");
        runtimeObj["llama_bin_dir"] = resolvedLlamaDir;
    }

    private static string ResolveLiveAssetDirectory(
        string repoRoot,
        string configuredPath,
        string deployedFallbackDir,
        IReadOnlyList<string> requiredFiles,
        string assetDescription)
    {
        string primary = AppConfig.ResolvePath(configuredPath, repoRoot);
        if (DirectoryHasAllNonEmptyFiles(primary, requiredFiles))
        {
            return primary;
        }

        if (DirectoryHasAllNonEmptyFiles(deployedFallbackDir, requiredFiles))
        {
            return deployedFallbackDir;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate {assetDescription} in '{primary}' or '{deployedFallbackDir}'. Run 'pwsh -File scripts\\deploy.ps1' first.");
    }

    private static bool DirectoryHasAllNonEmptyFiles(string directory, IReadOnlyList<string> requiredFiles)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        foreach (string fileName in requiredFiles)
        {
            string fullPath = Path.Combine(directory, fileName);
            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length <= 0)
            {
                return false;
            }
        }

        return true;
    }

    // =========================================================================
    // Win32 Process & Socket Inspection Helpers
    // =========================================================================

    private readonly record struct ProcessEntry(uint Pid, uint ParentPid, string Name);

    private static string ResolveCanonicalPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        string file = Path.GetFileName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            FileSystemInfo? resolvedDir = new DirectoryInfo(dir).ResolveLinkTarget(returnFinalTarget: true);
            if (resolvedDir is not null)
            {
                full = Path.Combine(resolvedDir.FullName, file);
            }
        }

        FileSystemInfo? resolvedFile = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true);
        return Path.GetFullPath(resolvedFile?.FullName ?? full);
    }

    private static bool WaitForProcessGone(int pid, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            try
            {
                using SysProcess p = SysProcess.GetProcessById(pid);
                if (p.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }
            Thread.Sleep(50);
        }
    }

    private static unsafe string GetProcessExecutablePath(uint pid)
    {
        IntPtr h = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            uint len = 1024;
            char[] buf = new char[len];
            fixed (char* ptr = buf)
            {
                Assert.True(Win32.QueryFullProcessImageNameW(h, 0, ptr, ref len));
            }
            return new string(buf, 0, (int)len);
        }
        finally
        {
            Win32.CloseHandle(h);
        }
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint AF_INET = 2;
    private const uint AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const int UDP_TABLE_OWNER_PID = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        uint ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        uint ulAf,
        int tableClass,
        uint reserved);

    private static List<ProcessEntry> SnapshotProcesses()
    {
        var list = new List<ProcessEntry>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == Win32.InvalidHandleValue)
        {
            return list;
        }

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    list.Add(new ProcessEntry(entry.th32ProcessID, entry.th32ParentProcessID, entry.szExeFile));
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            Win32.CloseHandle(snap);
        }

        return list;
    }

    private static int CountOwnedTcpListeners(uint pid)
    {
        return CountTcpListenersForFamily(pid, AF_INET, rowSize: 24, pidOffset: 20) +
               CountTcpListenersForFamily(pid, AF_INET6, rowSize: 56, pidOffset: 52);
    }

    private static int CountTcpListenersForFamily(uint pid, uint af, int rowSize, int pidOffset)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int size = 0;
            uint probeRc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
            if (probeRc == Win32.ERROR_SUCCESS && size == 0)
            {
                return 0;
            }
            Assert.True(
                probeRc == Win32.ERROR_INSUFFICIENT_BUFFER || probeRc == Win32.ERROR_SUCCESS,
                $"GetExtendedTcpTable size query failed (af={af}, rc={probeRc}).");

            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                uint rc = GetExtendedTcpTable(buf, ref size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (rc == Win32.ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }
                Assert.Equal((uint)Win32.ERROR_SUCCESS, rc);

                int numEntries = Marshal.ReadInt32(buf, 0);
                int count = 0;
                for (int i = 0; i < numEntries; i++)
                {
                    uint ownerPid = unchecked((uint)Marshal.ReadInt32(buf, 4 + i * rowSize + pidOffset));
                    if (ownerPid == pid)
                    {
                        count++;
                    }
                }
                return count;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        throw new InvalidOperationException($"GetExtendedTcpTable (af={af}) did not stabilize after retries.");
    }

    private static int CountOwnedUdpEndpoints(uint pid)
    {
        return CountUdpForFamily(pid, AF_INET, rowSize: 12, pidOffset: 8) +
               CountUdpForFamily(pid, AF_INET6, rowSize: 28, pidOffset: 24);
    }

    private static int CountUdpForFamily(uint pid, uint af, int rowSize, int pidOffset)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int size = 0;
            uint probeRc = GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, UDP_TABLE_OWNER_PID, 0);
            if (probeRc == Win32.ERROR_SUCCESS && size == 0)
            {
                return 0;
            }
            Assert.True(
                probeRc == Win32.ERROR_INSUFFICIENT_BUFFER || probeRc == Win32.ERROR_SUCCESS,
                $"GetExtendedUdpTable size query failed (af={af}, rc={probeRc}).");

            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                uint rc = GetExtendedUdpTable(buf, ref size, false, af, UDP_TABLE_OWNER_PID, 0);
                if (rc == Win32.ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }
                Assert.Equal((uint)Win32.ERROR_SUCCESS, rc);

                int numEntries = Marshal.ReadInt32(buf, 0);
                int count = 0;
                for (int i = 0; i < numEntries; i++)
                {
                    uint ownerPid = unchecked((uint)Marshal.ReadInt32(buf, 4 + i * rowSize + pidOffset));
                    if (ownerPid == pid)
                    {
                        count++;
                    }
                }
                return count;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        throw new InvalidOperationException($"GetExtendedUdpTable (af={af}) did not stabilize after retries.");
    }
}
