using System.Runtime.InteropServices;
using VoiceInput.Audio;
using Xunit;

namespace VoiceInput.Tests;

public sealed class ResamplerTests
{
    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    public void ChunkedResampling_PreservesPassband440HzSineWaveAcrossPacketBoundaries(int sourceRate)
    {
        var spec = new AudioFormatSpec(sourceRate, 1, SampleEncoding.Float32, 32);
        var resampler = new AudioResampler(spec, targetSampleRate: 16000);

        double freq = 440.0;
        int totalInputSamples = sourceRate; // 1.0 second
        int chunkSize = sourceRate / 100;   // 10 ms packets

        var output = new List<float>();
        for (int offset = 0; offset < totalInputSamples; offset += chunkSize)
        {
            int len = Math.Min(chunkSize, totalInputSamples - offset);
            float[] chunk = new float[len];
            for (int i = 0; i < len; i++)
            {
                chunk[i] = (float)Math.Sin(2.0 * Math.PI * freq * (offset + i) / sourceRate);
            }
            output.AddRange(resampler.ProcessMono(chunk));
        }

        // Expect ~16,000 samples (minus small filter lookahead tail).
        Assert.InRange(output.Count, 15900, 16050);

        // Skip transient startup/tail and measure RMS energy and dominant frequency via Goertzel/DFT at 440 Hz.
        int skip = 200;
        int measureLen = output.Count - 2 * skip;
        double sumSq = 0;
        double cosAcc = 0, sinAcc = 0;
        for (int i = 0; i < measureLen; i++)
        {
            double s = output[skip + i];
            sumSq += s * s;
            double phase = 2.0 * Math.PI * freq * i / 16000.0;
            cosAcc += s * Math.Cos(phase);
            sinAcc += s * Math.Sin(phase);
        }

        double rms = Math.Sqrt(sumSq / measureLen);
        double toneAmp = 2.0 * Math.Sqrt(cosAcc * cosAcc + sinAcc * sinAcc) / measureLen;

        Assert.InRange(rms, 0.65, 0.75);      // Pure unit sine RMS is 0.7071
        Assert.InRange(toneAmp, 0.92, 1.05);  // Accurate 440 Hz amplitude preservation
    }

    [Fact]
    public void AntiAliasingFilter_Attenuates12kHzAboveNyquistWhenDownsampling48kTo16k()
    {
        var spec = new AudioFormatSpec(48000, 1, SampleEncoding.Float32, 32);
        var resampler = new AudioResampler(spec, targetSampleRate: 16000);

        // 12 kHz is above 16kHz's 8 kHz Nyquist (naive [::3] decimation aliases it at 100% amplitude to 4 kHz!).
        float[] input = new float[24000]; // 0.5 s
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (float)Math.Sin(2.0 * Math.PI * 12000.0 * i / 48000.0);
        }

        float[] output = resampler.ProcessMono(input);
        int skip = 200;
        double sumSq = 0;
        int count = output.Length - 2 * skip;
        for (int i = 0; i < count; i++)
        {
            double s = output[skip + i];
            sumSq += s * s;
        }
        double rms = Math.Sqrt(sumSq / count);
        double dbRelativeToFullSine = 20.0 * Math.Log10(Math.Max(rms, 1e-12) / 0.70710678);

        // Must attenuate aliasing energy by > 35 dB.
        Assert.True(dbRelativeToFullSine < -35.0, $"Expected < -35 dB stopband attenuation, got {dbRelativeToFullSine:F1} dB.");
    }

    [Fact]
    public unsafe void ProcessRaw_DecodesStereoInt16AndDownmixesToMonoFloat32()
    {
        var spec = new AudioFormatSpec(16000, 2, SampleEncoding.Int16, 16);
        var resampler = new AudioResampler(spec, targetSampleRate: 16000);

        // 4 stereo frames: (L=+16384, R=0) -> mono=+0.25; (L=-16384, R=-16384) -> mono=-0.5
        short[] interleaved = [16384, 0, -16384, -16384, 32767, -32767, 0, 16384];
        fixed (short* ptr = interleaved)
        {
            float[] mono = resampler.ProcessRaw((IntPtr)ptr, 4);
            Assert.Equal(4, mono.Length);
            Assert.InRange(mono[0], 0.249f, 0.251f);
            Assert.InRange(mono[1], -0.501f, -0.499f);
            Assert.InRange(mono[2], -0.001f, 0.001f);
            Assert.InRange(mono[3], 0.249f, 0.251f);
        }
    }

    [Fact]
    public void ProcessSilenceAndFlush_DrainsFilterWithoutReplayingPreSilenceSamples()
    {
            var spec = new AudioFormatSpec(48000, 1, SampleEncoding.Float32, 32);
            var resampler = new AudioResampler(spec, targetSampleRate: 16000);

            // Push 100ms of full-scale signal, then 50ms of silence through ProcessSilence, then more silence.
            float[] signal = Enumerable.Repeat(1.0f, 4800).ToArray();
            _ = resampler.ProcessMono(signal);
            _ = resampler.ProcessSilence(2400);
            float[] lateSilence = resampler.ProcessSilence(2400);

            Assert.True(lateSilence.Length > 700);
            Assert.All(lateSilence, static v => Assert.InRange(v, -1e-4f, 1e-4f));

            // Flush on a non-silent tail emits remaining lookahead samples cleanly.
            float[] trailing = resampler.ProcessMono(Enumerable.Repeat(0.5f, 480).ToArray());
            float[] flushed = resampler.Flush();
            Assert.True(trailing.Length + flushed.Length > 0);
    }
}
