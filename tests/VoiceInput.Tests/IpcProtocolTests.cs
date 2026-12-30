using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using VoiceInput.Ipc;
using VoiceInput.Native;
using VoiceInput.Process;
using Xunit;

namespace VoiceInput.Tests;

public sealed class IpcProtocolTests
{
    [Fact]
    public void EncodeAndParseHeader_MatchesPackedLittleEndianBiiLayout()
    {
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        var frame = new IpcFrame(MsgType.AudioChunk, 0x12345678U, payload);

        byte[] encoded = IpcProtocol.EncodeFrame(frame);

        Assert.Equal(IpcProtocol.HeaderSize + payload.Length, encoded.Length);
        Assert.Equal((byte)0x01, encoded[0]);
        Assert.Equal(0x12345678U, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(1, 4)));
        Assert.Equal((uint)payload.Length, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(5, 4)));
        Assert.Equal(payload, encoded[IpcProtocol.HeaderSize..]);

        var (msgType, taskId, length) = IpcProtocol.ParseHeader(encoded.AsSpan(0, IpcProtocol.HeaderSize));
        Assert.Equal(MsgType.AudioChunk, msgType);
        Assert.Equal(0x12345678U, taskId);
        Assert.Equal(payload.Length, length);
    }

    [Fact]
    public void ParseHeader_RejectsUnknownMsgTypeAndOversizedPayload()
    {
        byte[] unknown = new byte[IpcProtocol.HeaderSize];
        unknown[0] = 0x7F;
        Assert.Throws<IpcProtocolException>(() => IpcProtocol.ParseHeader(unknown));

        byte[] oversized = new byte[IpcProtocol.HeaderSize];
        oversized[0] = (byte)MsgType.AudioChunk;
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(5, 4), (uint)(IpcProtocol.MaxPayloadBytes + 1));
        Assert.Throws<IpcProtocolException>(() => IpcProtocol.ParseHeader(oversized));
    }

    [Fact]
    public void DecodeJsonPayloads_ParsesReadyResultAndErrorSchemas()
    {
        byte[] readyJson = Encoding.UTF8.GetBytes(
            """{"status":"ready","load_ms":8420.5,"warmup_ms":612.3,"hotword_count":29,"rule_count":18}""");
        ReadyPayload ready = IpcProtocol.DecodeJsonPayload<ReadyPayload>(readyJson);
        Assert.Equal("ready", ready.Status);
        Assert.Equal(8420.5, ready.LoadMs);
        Assert.Equal(612.3, ready.WarmupMs);
        Assert.Equal(29, ready.HotwordCount);
        Assert.Equal(18, ready.RuleCount);

        byte[] resultJson = Encoding.UTF8.GetBytes(
            """{"text_normal":"Hello world.","text_stripped":"Hello world","audio_duration_sec":3.2,"asr_ms":482.1,"postprocess_ms":2.4,"final_latency_ms":485.0}""");
        ResultPayload result = IpcProtocol.DecodeJsonPayload<ResultPayload>(resultJson);
        Assert.Equal("Hello world.", result.TextNormal);
        Assert.Equal("Hello world", result.TextStripped);
        Assert.Equal(3.2, result.AudioDurationSec);
        Assert.Equal(485.0, result.FinalLatencyMs);

        byte[] errJson = Encoding.UTF8.GetBytes("""{"code":"INVALID_AUDIO","message":"bad length"}""");
        ErrorPayload err = IpcProtocol.DecodeJsonPayload<ErrorPayload>(errJson);
        Assert.Equal("INVALID_AUDIO", err.Code);
        Assert.Equal("bad length", err.Message);
    }

    [Fact]
    public void SecurityAndJobObjectStructs_AreValidOnWin64()
    {
        if (IntPtr.Size == 8)
        {
            Assert.Equal(144, Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        }

        string sddl = Win32NamedPipeServer.BuildCurrentUserSddl();
        Assert.StartsWith("D:P(A;;GA;;;S-1-", sddl, StringComparison.Ordinal);
        Assert.EndsWith(")", sddl, StringComparison.Ordinal);

        IntPtr job = WorkerProcessHost.CreateKillOnCloseJobObject();
        try
        {
            Assert.NotEqual(IntPtr.Zero, job);
        }
        finally
        {
            Win32.CloseHandle(job);
        }
    }

    [Fact]
    public void SingleInstanceGuard_BlocksSecondInstanceUntilFirstDisposes()
    {
        string uniqueName = $@"Local\VoiceInput_TestMutex_{Guid.NewGuid():N}";
        using var first = new SingleInstanceGuard(uniqueName);
        Assert.True(first.IsPrimaryInstance);

        // Win32 Mutex is re-entrant on the owning thread; verify contention from a distinct thread.
        bool secondAcquired = true;
        var otherThread = new Thread(() =>
        {
            using var second = new SingleInstanceGuard(uniqueName);
            secondAcquired = second.IsPrimaryInstance;
        });
        otherThread.Start();
        otherThread.Join();
        Assert.False(secondAcquired);

        first.Dispose();

        bool thirdAcquired = false;
        var afterReleaseThread = new Thread(() =>
        {
            using var third = new SingleInstanceGuard(uniqueName);
            thirdAcquired = third.IsPrimaryInstance;
        });
        afterReleaseThread.Start();
        afterReleaseThread.Join();
        Assert.True(thirdAcquired);
    }

    [Fact]
    public void WorkerManager_ErrorFrameSanitizesUntrustedMessagesAndNeverLogsDictatedText()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vi_err_privacy_{Guid.NewGuid():N}");
        const string sentinel = "CONFIDENTIAL_TRANSCRIPT_SENTINEL_4242";
        try
        {
            var cfg = new AppConfig
            {
                BaseDirectory = tempLogDir,
                ConfigPath = Path.Combine(tempLogDir, "config.json"),
                Logging = new AppConfig.LoggingSection { Level = LogLevel.Info, Dir = tempLogDir },
            };

            ErrorPayload? received = null;
            using (var logger = new AppLogger(LogLevel.Info, tempLogDir))
            using (var manager = new WorkerManager(cfg, logger))
            {
                manager.ErrorReceived += (_, err) => received = err;
                byte[] payload = Encoding.UTF8.GetBytes(
                    $$$"""{"code":"INFERENCE_ERROR","message":"Failed near {{{sentinel}}}"}""");
                manager.HandleInboundFrame(new IpcFrame(MsgType.Error, 5, payload), generation: 0);
            }

            Assert.NotNull(received);
            Assert.Equal("INFERENCE_ERROR", received!.Code);
            Assert.DoesNotContain(sentinel, received.Message, StringComparison.Ordinal);

            string logText = File.ReadAllText(Path.Combine(tempLogDir, "frontend.log"));
            Assert.Contains("INFERENCE_ERROR", logText, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempLogDir)) Directory.Delete(tempLogDir, recursive: true);
        }
    }

    [Fact]
    public void WorkerManager_ReadyFrameRejectsInvalidStatusOrNonZeroStartupTaskId()
    {
        var cfg = new AppConfig();
        using var logger = new AppLogger(LogLevel.Info);
        using var manager = new WorkerManager(cfg, logger);

        byte[] badStatus = Encoding.UTF8.GetBytes("""{"status":"bogus"}""");
        Assert.Throws<IpcProtocolException>(() =>
            manager.HandleInboundFrame(new IpcFrame(MsgType.Ready, 0, badStatus), generation: 0));

        byte[] badTaskId = Encoding.UTF8.GetBytes("""{"status":"ready"}""");
        Assert.Throws<IpcProtocolException>(() =>
            manager.HandleInboundFrame(new IpcFrame(MsgType.Ready, 99, badTaskId), generation: 0));
    }
}
