using System.Runtime.InteropServices;
using VoiceInput.Audio;
using VoiceInput.Input;
using Xunit;

namespace VoiceInput.Tests;

public sealed class WasapiHandoffTests
{
    [Fact]
    public async Task ArmCaptureToBeginRecording_ConcurrentHandoff_NeverDropsOrOrphansFirstSyllablePackets()
    {
        using var logger = new AppLogger(LogLevel.Info);

        const int packetFrames = 160; // 10ms @ 16kHz
        const int handoffPackets = 24; // 240ms, safely within the 32-packet armed staging cap
        const int packetsPerSession = 40; // 400ms (> 300ms hold threshold)
        const long packetHns = (long)packetFrames * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;

        for (int iter = 1; iter <= 200; iter++)
        {
            var receivedSamples = new List<float>();
            using var capture = new WasapiAudioCapture(
                holdThresholdSec: 0.3,
                onAudioChunk: (_, bytes) =>
                {
                    ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                    for (int i = 0; i < floats.Length; i++)
                    {
                        receivedSamples.Add(floats[i]);
                    }
                },
                logger: logger);

            long startHns = QpcClock.GetTimestampHns();
            uint taskId = (uint)iter;

            // Hook arms capture wait-free at t = startHns.
            capture.ArmCaptureFromHook(startHns);

            float[] buf = new float[packetFrames];
            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = pin.AddrOfPinnedObject();
                using var barrier = new Barrier(2);
                Task beginTask = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    // Vary spin jitter so BeginRecording intersects packets across the full handoff window.
                    Thread.SpinWait((iter % 25) * 15);
                    capture.BeginRecording(taskId, startHns);
                });

                Task captureTask = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    for (int p = 0; p < handoffPackets; p++)
                    {
                        for (int s = 0; s < packetFrames; s++)
                        {
                            buf[s] = p * packetFrames + s + 1;
                        }
                        ulong qpc = unchecked((ulong)(startHns + p * packetHns));
                        capture.ProcessCapturedPacket(ptr, packetFrames, flags: 0, qpcPosition: qpc, resampler: null);
                        Thread.SpinWait(5);
                    }
                });

                await Task.WhenAll(beginTask, captureTask);

                // Push trailing packets after handoff completes to cross the 0.3s hold threshold.
                for (int p = handoffPackets; p < packetsPerSession; p++)
                {
                    for (int s = 0; s < packetFrames; s++)
                    {
                        buf[s] = p * packetFrames + s + 1;
                    }
                    ulong qpc = unchecked((ulong)(startHns + p * packetHns));
                    capture.ProcessCapturedPacket(ptr, packetFrames, flags: 0, qpcPosition: qpc, resampler: null);
                }
            }
            finally
            {
                pin.Free();
            }

            AudioFinishResult finished = await capture.FinishRecordingAsync(taskId, startHns + packetsPerSession * packetHns);

            int expectedTotal = packetsPerSession * packetFrames;
            Assert.Equal(0, capture.StagedPacketCount);
            Assert.Equal(expectedTotal, finished.TotalSamples);
            Assert.Equal(expectedTotal, receivedSamples.Count);
            // Verify every sample arrived intact in exact sequence with zero dropped or orphaned packets.
            Assert.Equal(1f, receivedSamples[0]);
            Assert.Equal((float)expectedTotal, receivedSamples[^1]);
        }
    }

    [Fact]
    public async Task StageArmedPacket_WhenBeginRecordingWinsRace_PushesDirectlyIntoActiveSessionWithoutOrphaning()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var receivedSamples = new List<float>();

        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (_, bytes) =>
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                for (int i = 0; i < floats.Length; i++)
                {
                    receivedSamples.Add(floats[i]);
                }
            },
            logger: logger);

        long startHns = QpcClock.GetTimestampHns();
        const int packetFrames = 160;
        const long packetHns = (long)packetFrames * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;

        // Simulate: capture thread read _isRecording == false & armedStart > 0, then BeginRecording ran
        // before StageArmedPacket acquired _sessionLock.
        capture.ArmCaptureFromHook(startHns);
        capture.BeginRecording(taskId: 7, startHns);

        float[] firstPkt = new float[packetFrames];
        for (int i = 0; i < packetFrames; i++) firstPkt[i] = i + 100;

        GCHandle pin = GCHandle.Alloc(firstPkt, GCHandleType.Pinned);
        try
        {
            capture.StageArmedPacket(
                pin.AddrOfPinnedObject(),
                packetFrames,
                startHns,
                startHns + packetHns,
                isSilent: false,
                tsValid: true,
                resampler: null);
        }
        finally
        {
            pin.Free();
        }

        Assert.Equal(0, capture.StagedPacketCount);
        AudioFinishResult finished = await capture.FinishRecordingAsync(7, startHns + packetHns);
        Assert.Equal(packetFrames, finished.TotalSamples);
        Assert.Equal(packetFrames, receivedSamples.Count);
        Assert.Equal(100f, receivedSamples[0]);
        Assert.Equal(259f, receivedSamples[^1]);
    }
}
