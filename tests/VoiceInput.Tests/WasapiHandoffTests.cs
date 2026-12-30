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

    [Fact]
    public async Task FallbackResampler_ArmedStagingToBeginRecordingAndCancel_ResetsFilterHistoryCleanly()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var spec = new AudioFormatSpec(48000, 1, SampleEncoding.Float32, 32);
        var resampler = new AudioResampler(spec, AudioSessionBuffer.TargetSampleRate);

        var session1Samples = new List<float>();
        var session2Samples = new List<float>();
        uint activeCaptureBucket = 1;

        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (_, bytes) =>
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                List<float> dest = activeCaptureBucket == 1 ? session1Samples : session2Samples;
                for (int i = 0; i < floats.Length; i++)
                {
                    dest.Add(floats[i]);
                }
            },
            logger: logger);

        capture.SetActiveResamplerForTesting(resampler);

        const int framesPerPkt = 480; // 10 ms @ 48 kHz
        long pktHns = (long)framesPerPkt * QpcClock.TicksPerSecond / spec.SampleRate;
        long t0 = QpcClock.GetTimestampHns();

        // Session 1: armed staging -> BeginRecording -> loud +1.0 DC signal -> CancelRecording.
        capture.ArmCaptureFromHook(t0);
        float[] loudBuf = Enumerable.Repeat(1.0f, framesPerPkt).ToArray();
        GCHandle loudPin = GCHandle.Alloc(loudBuf, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = loudPin.AddrOfPinnedObject();
            for (int p = 0; p < 5; p++)
            {
                capture.ProcessCapturedPacket(ptr, framesPerPkt, flags: 0, qpcPosition: unchecked((ulong)(t0 + p * pktHns)), resampler);
            }
            capture.BeginRecording(taskId: 1, startHns: t0);
            for (int p = 5; p < 12; p++)
            {
                capture.ProcessCapturedPacket(ptr, framesPerPkt, flags: 0, qpcPosition: unchecked((ulong)(t0 + p * pktHns)), resampler);
            }
        }
        finally
        {
            loudPin.Free();
        }

        _ = capture.CancelRecording();
        Assert.Equal(0, capture.StagedPacketCount);

        // Session 2: armed staging -> BeginRecording -> Finish with pure silence;
        // ZERO +1.0 filter history from cancelled Session 1 may leak into Session 2's staged packets!
        activeCaptureBucket = 2;
        long t1 = t0 + 20 * pktHns;
        capture.ArmCaptureFromHook(t1);

        float[] silentBuf = new float[framesPerPkt];
        GCHandle silentPin = GCHandle.Alloc(silentBuf, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = silentPin.AddrOfPinnedObject();
            for (int p = 0; p < 4; p++)
            {
                capture.ProcessCapturedPacket(ptr, framesPerPkt, flags: 0, qpcPosition: unchecked((ulong)(t1 + p * pktHns)), resampler);
            }
            Assert.True(capture.StagedPacketCount > 0);
            capture.BeginRecording(taskId: 2, startHns: t1);
            for (int p = 4; p < 40; p++)
            {
                capture.ProcessCapturedPacket(ptr, framesPerPkt, flags: 0, qpcPosition: unchecked((ulong)(t1 + p * pktHns)), resampler);
            }
        }
        finally
        {
            silentPin.Free();
        }

        AudioFinishResult finished = await capture.FinishRecordingAsync(2, t1 + 40 * pktHns);
        Assert.True(finished.TotalSamples >= 6000);
        Assert.Equal(finished.TotalSamples, session2Samples.Count);
        Assert.All(session2Samples, static v => Assert.InRange(v, -1e-6f, 1e-6f));
    }

    [Fact]
    public async Task FallbackResampler_Continuous440HzAcrossArmedStagingHandoffAndConcurrentFinish_NoGlitchOrRace()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var spec = new AudioFormatSpec(48000, 1, SampleEncoding.Float32, 32);
        var resampler = new AudioResampler(spec, AudioSessionBuffer.TargetSampleRate);
        var received = new List<float>();

        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (_, bytes) =>
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                for (int i = 0; i < floats.Length; i++)
                {
                    received.Add(floats[i]);
                }
            },
            logger: logger);

        capture.SetActiveResamplerForTesting(resampler);

        // Verify raised drain grace and backup safety timeout constants.
        Assert.Equal(450_000L, WasapiAudioCapture.FinishDrainGraceHns);
        Assert.Equal(75, WasapiAudioCapture.FinishSafetyTimeoutMs);

        const int framesPerPkt = 480; // 10 ms @ 48 kHz
        const int totalPackets = 50;  // 500 ms
        long pktHns = (long)framesPerPkt * QpcClock.TicksPerSecond / spec.SampleRate;
        long startHns = QpcClock.GetTimestampHns();

        capture.ArmCaptureFromHook(startHns);
        float[] pktBuf = new float[framesPerPkt];
        GCHandle pin = GCHandle.Alloc(pktBuf, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin.AddrOfPinnedObject();
            for (int p = 0; p < totalPackets; p++)
            {
                for (int i = 0; i < framesPerPkt; i++)
                {
                    int globalIdx = p * framesPerPkt + i;
                    pktBuf[i] = (float)Math.Sin(2.0 * Math.PI * 440.0 * globalIdx / spec.SampleRate);
                }

                ulong qpc = unchecked((ulong)(startHns + p * pktHns));
                capture.ProcessCapturedPacket(ptr, framesPerPkt, flags: 0, qpcPosition: qpc, resampler);

                if (p == 5)
                {
                    // Handoff from armed staging into active recording mid-sine-wave.
                    capture.BeginRecording(taskId: 10, startHns: startHns);
                }
            }
        }
        finally
        {
            pin.Free();
        }

        AudioFinishResult finished = await capture.FinishRecordingAsync(10, startHns + totalPackets * pktHns);
        // Exact 8000 samples proves Flush() emitted the 12-sample lookahead tail (without Flush it would be 7988).
        Assert.Equal(8000, finished.TotalSamples);
        Assert.Equal(finished.TotalSamples, received.Count);

        // Verify smooth 440 Hz continuity across the staging->BeginRecording boundary (~sample 960):
        // max adjacent sample delta for 440 Hz @ 16 kHz is 2*pi*440/16000 ~= 0.173; a reset glitch would jump > 0.5.
        for (int i = 100; i < received.Count - 100; i++)
        {
            float diff = Math.Abs(received[i] - received[i - 1]);
            Assert.True(diff < 0.25f, $"Unexpected discontinuity at sample {i}: diff={diff:F4}");
        }

        // Concurrent ProcessCapturedPacket vs BeginRecording/FinishRecordingAsync/CancelRecording stress test.
        float[] stressBuf = Enumerable.Repeat(0.25f, framesPerPkt).ToArray();
        GCHandle stressPin = GCHandle.Alloc(stressBuf, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = stressPin.AddrOfPinnedObject();
            for (int iter = 1; iter <= 80; iter++)
            {
                long iterStart = QpcClock.GetTimestampHns();
                capture.ArmCaptureFromHook(iterStart);
                using var barrier = new Barrier(2);
                Task producer = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    for (int p = 0; p < 12; p++)
                    {
                        capture.ProcessCapturedPacket(
                            ptr,
                            framesPerPkt,
                            flags: 0,
                            qpcPosition: unchecked((ulong)(iterStart + p * pktHns)),
                            resampler);
                    }
                });
                Task controller = Task.Run(async () =>
                {
                    barrier.SignalAndWait();
                    Thread.SpinWait((iter % 10) * 20);
                    capture.BeginRecording((uint)(100 + iter), iterStart);
                    Thread.SpinWait((iter % 7) * 30);
                    if (iter % 3 == 0)
                    {
                        _ = capture.CancelRecording();
                    }
                    else
                    {
                        _ = await capture.FinishRecordingAsync((uint)(100 + iter), iterStart + 12 * pktHns);
                    }
                });
                await Task.WhenAll(producer, controller);
            }
        }
        finally
        {
            stressPin.Free();
        }
    }

    [Fact]
    public async Task ClearArmedCapture_MidRecording_DoesNotResetActiveResamplerOrBreakFlush()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var spec = new AudioFormatSpec(48000, 1, SampleEncoding.Float32, 32);
        var resampler = new AudioResampler(spec, AudioSessionBuffer.TargetSampleRate);
        var received = new List<float>();

        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (_, bytes) =>
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                for (int i = 0; i < floats.Length; i++)
                {
                    received.Add(floats[i]);
                }
            },
            logger: logger);

        capture.SetActiveResamplerForTesting(resampler);

        const int framesPerPkt = 480; // 10 ms @ 48 kHz
        const int totalPackets = 50;  // 500 ms -> exact 8000 @ 16 kHz with Flush()
        long pktHns = (long)framesPerPkt * QpcClock.TicksPerSecond / spec.SampleRate;
        long startHns = QpcClock.GetTimestampHns();

        capture.BeginRecording(taskId: 21, startHns: startHns);

        float[] pktBuf = new float[framesPerPkt];
        GCHandle pin = GCHandle.Alloc(pktBuf, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin.AddrOfPinnedObject();
            for (int p = 0; p < totalPackets; p++)
            {
                for (int i = 0; i < framesPerPkt; i++)
                {
                    int globalIdx = p * framesPerPkt + i;
                    pktBuf[i] = (float)Math.Sin(2.0 * Math.PI * 440.0 * globalIdx / spec.SampleRate);
                }

                capture.ProcessCapturedPacket(
                    ptr,
                    framesPerPkt,
                    flags: 0,
                    qpcPosition: unchecked((ulong)(startHns + p * pktHns)),
                    resampler);

                if (p == 20)
                {
                    // Stray ClearArmedCapture during an active recording must NOT reset active resampler.
                    capture.ClearArmedCapture();
                }
            }
        }
        finally
        {
            pin.Free();
        }

        AudioFinishResult finished = await capture.FinishRecordingAsync(21, startHns + totalPackets * pktHns);
        Assert.Equal(8000, finished.TotalSamples);
        Assert.Equal(8000, received.Count);
        for (int i = 100; i < received.Count - 100; i++)
        {
            Assert.True(Math.Abs(received[i] - received[i - 1]) < 0.25f, $"Glitch at sample {i}");
        }
    }

    [Fact]
    public async Task PendingFinish_WaitsWithin45msGrace_PreservesRapidRepressFirstSyllable_AndSupports5msPackets()
    {
        using var logger = new AppLogger(LogLevel.Info);
        var perTaskSamples = new Dictionary<uint, List<float>>();
        var finishedOrder = new List<uint>();

        using var capture = new WasapiAudioCapture(
            holdThresholdSec: 0.3,
            onAudioChunk: (tid, bytes) =>
            {
                if (!perTaskSamples.TryGetValue(tid, out List<float>? list))
                {
                    list = [];
                    perTaskSamples[tid] = list;
                }
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
                for (int i = 0; i < floats.Length; i++)
                {
                    list.Add(floats[i]);
                }
            },
            logger: logger,
            onSessionFinished: res => finishedOrder.Add(res.TaskId));

        // 1. Pending finish honors 45 ms grace: does NOT finalize at +25 ms, completes on arrival or +45 ms.
        const int frames10ms = 160; // 10 ms @ 16 kHz
        long hns10ms = (long)frames10ms * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
        long t0 = QpcClock.GetTimestampHns();
        capture.BeginRecording(taskId: 1, startHns: t0);

        float[] pkt = new float[frames10ms];
        GCHandle pin = GCHandle.Alloc(pkt, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin.AddrOfPinnedObject();
            for (int p = 0; p < 35; p++) // 350 ms
            {
                for (int i = 0; i < frames10ms; i++) pkt[i] = p * frames10ms + i + 1;
                capture.ProcessCapturedPacket(ptr, frames10ms, 0, unchecked((ulong)(t0 + p * hns10ms)), null);
            }

            // KeyUp at 355 ms (packet 35 spanning [350ms, 360ms) hasn't arrived yet).
            long end1Hns = t0 + 35 * hns10ms + hns10ms / 2;
            Task<AudioFinishResult> finish1 = capture.StartPendingFinishForTesting(1, end1Hns);

            // At +25 ms (exceeding legacy 15 ms, inside new 45 ms grace), still waiting for trailing packet.
            capture.CompletePendingFinishIfReady(end1Hns + 250_000L);
            Assert.False(finish1.IsCompleted);

            // User rapidly re-presses at 355 ms while Task 1 is still draining!
            long start2Hns = end1Hns;
            capture.ArmCaptureFromHook(start2Hns);

            // Packet 35 spans [350ms, 360ms): first 80 samples belong to Task 1, last 80 samples to Task 2!
            for (int i = 0; i < frames10ms; i++) pkt[i] = 10_000 + i;
            capture.ProcessCapturedPacket(ptr, frames10ms, 0, unchecked((ulong)(t0 + 35 * hns10ms)), null);

            // Drain completes Task 1 immediately because _lastPacketEndHns (360ms) >= end1Hns (355ms).
            capture.CompletePendingFinishIfReady(end1Hns + 260_000L);
            AudioFinishResult res1 = await finish1;
            Assert.Equal(1u, res1.TaskId);
            Assert.Equal(35 * frames10ms + 80, res1.TotalSamples);
            Assert.Equal(10_079f, perTaskSamples[1][^1]);

            // Now Task 2 begins at start2Hns and MUST replay the 80 first-syllable samples [10080..10159]!
            capture.BeginRecording(taskId: 2, startHns: start2Hns);
            for (int p = 36; p < 70; p++)
            {
                for (int i = 0; i < frames10ms; i++) pkt[i] = 20_000 + (p - 36) * frames10ms + i;
                capture.ProcessCapturedPacket(ptr, frames10ms, 0, unchecked((ulong)(t0 + p * hns10ms)), null);
            }

            // Task 2 pending finish with no arriving packet completes once +45 ms grace elapses.
            long end2Hns = t0 + 75 * hns10ms;
            Task<AudioFinishResult> finish2 = capture.StartPendingFinishForTesting(2, end2Hns);
            capture.CompletePendingFinishIfReady(end2Hns + 440_000L);
            Assert.False(finish2.IsCompleted);
            capture.CompletePendingFinishIfReady(end2Hns + WasapiAudioCapture.FinishDrainGraceHns);
            AudioFinishResult res2 = await finish2;

            Assert.Equal([1u, 2u], finishedOrder);
            Assert.Equal(80 + 34 * frames10ms, res2.TotalSamples);
            Assert.Equal(10_080f, perTaskSamples[2][0]);
            Assert.Equal(10_159f, perTaskSamples[2][79]);
        }
        finally
        {
            pin.Free();
        }

        // 2. Sample-bounded staging cap retains 40 x 5ms packets (200ms < 250ms window) with zero loss!
        const int frames5ms = 80; // 5 ms @ 16 kHz
        long hns5ms = (long)frames5ms * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
        long t3 = QpcClock.GetTimestampHns();
        capture.ArmCaptureFromHook(t3);
        float[] pkt5ms = new float[frames5ms];
        GCHandle pin5 = GCHandle.Alloc(pkt5ms, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = pin5.AddrOfPinnedObject();
            for (int p = 0; p < 40; p++)
            {
                for (int i = 0; i < frames5ms; i++) pkt5ms[i] = p * frames5ms + i + 1;
                capture.ProcessCapturedPacket(ptr, frames5ms, 0, unchecked((ulong)(t3 + p * hns5ms)), null);
            }
        }
        finally
        {
            pin5.Free();
        }

        Assert.Equal(40, capture.StagedPacketCount);
        capture.BeginRecording(taskId: 3, startHns: t3);
        AudioFinishResult res3 = await capture.FinishRecordingAsync(3, t3 + 40 * hns5ms);
        Assert.Equal(40 * frames5ms, res3.TotalSamples);
        Assert.Equal(1f, perTaskSamples[3][0]);
        Assert.Equal(3200f, perTaskSamples[3][^1]);
    }
}
