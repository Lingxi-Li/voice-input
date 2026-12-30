using System.Runtime.InteropServices;
using VoiceInput.Audio;
using Xunit;

namespace VoiceInput.Tests;

public sealed class AudioSessionBufferTests
{
    private const long TicksPerSecond = 10_000_000L;

    [Fact]
    public void ThresholdCrossing_FlushesPreBufferAndCrossingPacketWithZeroDropOrDuplication()
    {
        // 10ms packets at 16 kHz = 160 samples per packet.
        // 0.3s threshold = 4800 samples = 30 packets.
        var buffer = new AudioSessionBuffer(holdThresholdSec: 0.3, streamChunkMs: 160);
        long startHns = 100 * TicksPerSecond;
        buffer.BeginSession(taskId: 42, startHns: startHns);

        var emittedChunks = new List<(uint TaskId, float[] Samples)>();
        void Emit(uint id, byte[] pcm)
        {
            float[] floats = MemoryMarshal.Cast<byte, float>(pcm).ToArray();
            emittedChunks.Add((id, floats));
        }

        const int packetFrames = 160; // 10ms
        int nextSampleValue = 0;

        // Push 29 packets (290ms < 300ms): must stay buffered, zero chunks emitted.
        for (int p = 0; p < 29; p++)
        {
            float[] pkt = new float[packetFrames];
            for (int i = 0; i < packetFrames; i++) pkt[i] = nextSampleValue++;
            long pktStart = startHns + (long)p * 100_000L;
            buffer.PushPacket(pkt, packetFrames, pktStart, isSilent: false, timestampValid: true, Emit);
        }

        Assert.Empty(emittedChunks);
        Assert.False(buffer.ThresholdCrossed);

        // Push packet #30 (290ms..300ms) crossing the 0.3s threshold!
        // Legacy recorder.py dropped this packet; our implementation MUST include it!
        float[] crossingPkt = new float[packetFrames];
        for (int i = 0; i < packetFrames; i++) crossingPkt[i] = nextSampleValue++;
        buffer.PushPacket(crossingPkt, packetFrames, startHns + 29L * 100_000L, isSilent: false, timestampValid: true, Emit);

        Assert.True(buffer.ThresholdCrossed);
        Assert.Single(emittedChunks);
        Assert.Equal(42U, emittedChunks[0].TaskId);
        Assert.Equal(4800, emittedChunks[0].Samples.Length);
        for (int i = 0; i < 4800; i++)
        {
            Assert.Equal((float)i, emittedChunks[0].Samples[i]);
        }

        // Push 25 more packets (250ms = 4000 samples): should emit 1 streaming chunk of 2560 samples (160ms),
        // leaving 1440 samples to be flushed by FinishSession.
        for (int p = 30; p < 55; p++)
        {
            float[] pkt = new float[packetFrames];
            for (int i = 0; i < packetFrames; i++) pkt[i] = nextSampleValue++;
            long pktStart = startHns + (long)p * 100_000L;
            buffer.PushPacket(pkt, packetFrames, pktStart, isSilent: false, timestampValid: true, Emit);
        }

        Assert.Equal(2, emittedChunks.Count);
        Assert.Equal(2560, emittedChunks[1].Samples.Length);

        AudioFinishResult finish = buffer.FinishSession(Emit);
        Assert.Equal(42U, finish.TaskId);
        Assert.Equal(55 * packetFrames, finish.TotalSamples);
        Assert.True(finish.EmittedAnyChunk);
        Assert.Equal(3, emittedChunks.Count);
        Assert.Equal(1440, emittedChunks[2].Samples.Length);

        // Verify full bit-exact signal continuity across all chunks (zero drop, zero duplication).
        float[] reconstructed = emittedChunks.SelectMany(static c => c.Samples).ToArray();
        Assert.Equal(nextSampleValue, reconstructed.Length);
        for (int i = 0; i < reconstructed.Length; i++)
        {
            Assert.Equal((float)i, reconstructed[i]);
        }
    }

    [Fact]
    public void ShortPressCancel_EmitsNothingAndReportsNoSentAudio()
    {
        var buffer = new AudioSessionBuffer(holdThresholdSec: 0.3, streamChunkMs: 160);
        long startHns = 50 * TicksPerSecond;
        buffer.BeginSession(7, startHns);

        int emitted = 0;
        float[] pkt = Enumerable.Repeat(0.5f, 160).ToArray();
        for (int p = 0; p < 15; p++) // 150ms < 300ms
        {
            buffer.PushPacket(pkt, 160, startHns + p * 100_000L, false, true, (_, _) => emitted++);
        }

        AudioCancelResult cancelled = buffer.CancelSession();
        Assert.Equal(7U, cancelled.TaskId);
        Assert.False(cancelled.HadEmittedChunk);
        Assert.Equal(0, emitted);
        Assert.False(buffer.IsActive);
    }

    [Fact]
    public void SilentFlag_EmitsExactZerosIgnoringGarbageBuffer()
    {
        var buffer = new AudioSessionBuffer(holdThresholdSec: 0.3, streamChunkMs: 160);
        long startHns = 10 * TicksPerSecond;
        buffer.BeginSession(9, startHns);

        float[] garbage = Enumerable.Repeat(999.0f, 4800).ToArray();
        var emitted = new List<float[]>();
        buffer.PushPacket(
            garbage,
            4800,
            startHns,
            isSilent: true,
            timestampValid: true,
            (_, bytes) => emitted.Add(MemoryMarshal.Cast<byte, float>(bytes).ToArray()));

        Assert.Single(emitted);
        Assert.Equal(4800, emitted[0].Length);
        Assert.All(emitted[0], static v => Assert.Equal(0.0f, v));
    }

    [Fact]
    public void QpcBoundaries_TrimPreStartAndPostEndFramesAccurately()
    {
        var buffer = new AudioSessionBuffer(holdThresholdSec: 0.3, streamChunkMs: 160);
        long startHns = 20 * TicksPerSecond + 50_000L; // +5ms into a 10ms packet
        long endHns = startHns + 100_000L;            // 10ms total window = 160 samples
        buffer.BeginSession(3, startHns);

        var emitted = new List<float[]>();
        void Emit(uint _, byte[] b) => emitted.Add(MemoryMarshal.Cast<byte, float>(b).ToArray());

        // Packet 0: wholly before startHns -> skipped.
        float[] p0 = Enumerable.Range(0, 160).Select(static i => (float)i).ToArray();
        buffer.PushPacket(p0, 160, 20 * TicksPerSecond - 100_000L, false, true, Emit, endHns);

        // Packet 1: straddles startHns (0..10ms, start is at 5ms -> keep second half: 80..159).
        float[] p1 = Enumerable.Range(1000, 160).Select(static i => (float)i).ToArray();
        buffer.PushPacket(p1, 160, 20 * TicksPerSecond, false, true, Emit, endHns);

        // Packet 2: straddles endHns (10..20ms, end is at 15ms -> keep first half: 2000..2079).
        float[] p2 = Enumerable.Range(2000, 160).Select(static i => (float)i).ToArray();
        buffer.PushPacket(p2, 160, 20 * TicksPerSecond + 100_000L, false, true, Emit, endHns);

        // Packet 3: wholly after endHns -> skipped.
        float[] p3 = Enumerable.Range(3000, 160).Select(static i => (float)i).ToArray();
        buffer.PushPacket(p3, 160, 20 * TicksPerSecond + 200_000L, false, true, Emit, endHns);

        AudioFinishResult finish = buffer.FinishSession(Emit);
        Assert.Equal(160, finish.TotalSamples);
        Assert.Single(emitted);
        Assert.Equal(1080.0f, emitted[0][0]);
        Assert.Equal(1159.0f, emitted[0][79]);
        Assert.Equal(2000.0f, emitted[0][80]);
        Assert.Equal(2079.0f, emitted[0][159]);
    }

    [Fact]
    public async Task WasapiCapture_RapidRepress_SynchronouslyFinalizesFirstTaskBeforeSecondBegins()
    {
        var events = new List<string>();
        using var logger = new AppLogger(LogLevel.Info);
        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (tid, _) => events.Add($"CHUNK:{tid}"),
            logger: logger,
            onSessionFinished: res => events.Add($"FINAL:{res.TaskId}"));

        // Start session 1 without starting the WASAPI hardware thread (pure state synchronization check).
        long t0 = 100 * TicksPerSecond;
        capture.BeginRecording(taskId: 1, startHns: t0);
        AudioFinishResult finish1 = await capture.FinishRecordingAsync(taskId: 1, endHns: t0 + 4_000_000L);
        Assert.Equal(1U, finish1.TaskId);

        // Rapid second KeyDown immediately starts task 2 without dropping task 1's FINAL!
        capture.BeginRecording(taskId: 2, startHns: t0 + 4_200_000L);
        AudioFinishResult finish2 = await capture.FinishRecordingAsync(taskId: 2, endHns: t0 + 8_000_000L);
        Assert.Equal(2U, finish2.TaskId);

        Assert.Equal(["FINAL:1", "FINAL:2"], events);
    }
}
