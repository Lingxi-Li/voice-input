using System.Runtime.InteropServices;

namespace VoiceInput.Audio;

public enum SampleEncoding
{
    Float32,
    Int16,
    Int24,
    Int32,
}

public readonly record struct AudioFormatSpec(
    int SampleRate,
    int Channels,
    SampleEncoding Encoding,
    int BitsPerSample);

/// <summary>
/// Stateful channel downmixer and anti-aliased windowed-sinc resampler converting
/// arbitrary WASAPI device mix formats into 16 kHz mono IEEE float32 PCM.
/// </summary>
public sealed class AudioResampler
{
    private const int BaseHalfWidth = 12;

    private readonly AudioFormatSpec _inputFormat;
    private readonly int _targetSampleRate;
    private readonly double _step;
    private readonly double _cutoff;
    private readonly int _kernelHalfWidth;

    // Continuity buffer storing recent mono input samples across packet boundaries.
    private float[] _inputBuffer;
    private int _inputCount;
    private double _srcPosition;
    private float[] _monoScratch = [];
    private float[] _silenceScratch = [];

    public AudioFormatSpec InputFormat => _inputFormat;
    public int TargetSampleRate => _targetSampleRate;
    public bool IsPassthrough => _inputFormat.SampleRate == _targetSampleRate;
    public int KernelHalfWidth => _kernelHalfWidth;

    public AudioResampler(AudioFormatSpec inputFormat, int targetSampleRate = AudioSessionBuffer.TargetSampleRate)
    {
        if (inputFormat.SampleRate <= 0 || inputFormat.Channels <= 0 || targetSampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputFormat), "Sample rate and channels must be positive.");
        }

        _inputFormat = inputFormat;
        _targetSampleRate = targetSampleRate;
        _step = (double)inputFormat.SampleRate / targetSampleRate;

        if (_step > 1.0)
        {
            // Downsampling: place low-pass cutoff below target Nyquist to prevent aliasing.
            _cutoff = 0.45 / _step;
            _kernelHalfWidth = (int)Math.Ceiling(BaseHalfWidth * _step);
        }
        else
        {
            _cutoff = 0.45;
            _kernelHalfWidth = BaseHalfWidth;
        }

        _inputBuffer = new float[Math.Max(4096, _kernelHalfWidth * 4)];
        Reset();
    }

    public void Reset()
    {
        // Pre-fill left filter wing with zeros so output starts cleanly at sample 0.
        if (!IsPassthrough)
        {
            Array.Clear(_inputBuffer, 0, _kernelHalfWidth);
            _inputCount = _kernelHalfWidth;
            _srcPosition = _kernelHalfWidth;
        }
        else
        {
            _inputCount = 0;
            _srcPosition = 0.0;
        }
    }

    /// <summary>
    /// Decodes raw WASAPI buffer bytes, downmixes to mono float32, and resamples to target rate.
    /// </summary>
    public unsafe float[] ProcessRaw(IntPtr dataPtr, int frameCount)
    {
        if (frameCount <= 0)
        {
            return [];
        }

        if (_monoScratch.Length < frameCount)
        {
            _monoScratch = new float[frameCount];
        }

        DecodeToMono(dataPtr, frameCount, _monoScratch);
        return ProcessMono(_monoScratch.AsSpan(0, frameCount));
    }

    /// <summary>
    /// Feeds silent frames through the stateful filter so silence never replays stale pre-silence history.
    /// </summary>
    public float[] ProcessSilence(int sourceFrameCount)
    {
        if (sourceFrameCount <= 0)
        {
            return [];
        }

        if (_silenceScratch.Length < sourceFrameCount)
        {
            _silenceScratch = new float[sourceFrameCount];
        }

        return ProcessMono(_silenceScratch.AsSpan(0, sourceFrameCount));
    }

    /// <summary>
    /// Drains any buffered lookahead samples at the end of a recording session before FINAL.
    /// </summary>
    public float[] Flush()
    {
        if (IsPassthrough || _inputCount <= _kernelHalfWidth)
        {
            return [];
        }

        return ProcessSilence(_kernelHalfWidth);
    }

    /// <summary>
    /// Processes already-decoded mono float32 samples at the configured input sample rate.
    /// </summary>
    public float[] ProcessMono(ReadOnlySpan<float> monoSamples)
    {
        if (monoSamples.IsEmpty)
        {
            return [];
        }

        if (IsPassthrough)
        {
            return monoSamples.ToArray();
        }

        EnsureCapacity(_inputCount + monoSamples.Length);
        monoSamples.CopyTo(_inputBuffer.AsSpan(_inputCount));
        _inputCount += monoSamples.Length;

        int maxUsableIndex = _inputCount - _kernelHalfWidth - 1;
        if (_srcPosition > maxUsableIndex)
        {
            return [];
        }

        int estimatedOut = (int)Math.Floor((maxUsableIndex - _srcPosition) / _step) + 1;
        float[] output = new float[Math.Max(0, estimatedOut)];
        int outCount = 0;

        while (_srcPosition <= maxUsableIndex && outCount < output.Length)
        {
            int center = (int)Math.Floor(_srcPosition);
            int start = Math.Max(0, center - _kernelHalfWidth);
            int end = Math.Min(_inputCount - 1, center + _kernelHalfWidth);

            double sum = 0.0;
            double weightSum = 0.0;
            double invHalfWidth = 1.0 / _kernelHalfWidth;

            for (int i = start; i <= end; i++)
            {
                double x = i - _srcPosition;
                double norm = x * invHalfWidth;
                if (Math.Abs(norm) >= 1.0)
                {
                    continue;
                }

                // Hann-windowed sinc kernel for smooth stopband attenuation.
                double window = 0.5 * (1.0 + Math.Cos(Math.PI * norm));
                double arg = 2.0 * _cutoff * x;
                double sinc = Math.Abs(arg) < 1e-9
                    ? 1.0
                    : Math.Sin(Math.PI * arg) / (Math.PI * arg);
                double w = 2.0 * _cutoff * sinc * window;

                sum += _inputBuffer[i] * w;
                weightSum += w;
            }

            output[outCount++] = weightSum > 1e-9 ? (float)(sum / weightSum) : 0.0f;
            _srcPosition += _step;
        }

        // Compact consumed samples while retaining _kernelHalfWidth history samples to the left.
        int drop = Math.Max(0, (int)Math.Floor(_srcPosition) - _kernelHalfWidth);
        if (drop > 0)
        {
            int remain = _inputCount - drop;
            Array.Copy(_inputBuffer, drop, _inputBuffer, 0, remain);
            _inputCount = remain;
            _srcPosition -= drop;
        }

        if (outCount == output.Length)
        {
            return output;
        }

        Array.Resize(ref output, outCount);
        return output;
    }

    private void EnsureCapacity(int required)
    {
        if (_inputBuffer.Length >= required)
        {
            return;
        }

        int next = _inputBuffer.Length;
        while (next < required)
        {
            next *= 2;
        }
        Array.Resize(ref _inputBuffer, next);
    }

    private unsafe void DecodeToMono(IntPtr dataPtr, int frameCount, float[] destination)
    {
        int ch = _inputFormat.Channels;
        float invCh = 1.0f / ch;

        switch (_inputFormat.Encoding)
        {
            case SampleEncoding.Float32:
            {
                float* src = (float*)dataPtr;
                if (ch == 1)
                {
                    new ReadOnlySpan<float>(src, frameCount).CopyTo(destination);
                }
                else
                {
                    for (int f = 0; f < frameCount; f++)
                    {
                        float acc = 0.0f;
                        int baseIdx = f * ch;
                        for (int c = 0; c < ch; c++)
                        {
                            acc += src[baseIdx + c];
                        }
                        destination[f] = acc * invCh;
                    }
                }
                break;
            }

            case SampleEncoding.Int16:
            {
                short* src = (short*)dataPtr;
                const float scale = 1.0f / 32768.0f;
                for (int f = 0; f < frameCount; f++)
                {
                    float acc = 0.0f;
                    int baseIdx = f * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        acc += src[baseIdx + c] * scale;
                    }
                    destination[f] = acc * invCh;
                }
                break;
            }

            case SampleEncoding.Int24:
            {
                byte* src = (byte*)dataPtr;
                const float scale = 1.0f / 8388608.0f;
                for (int f = 0; f < frameCount; f++)
                {
                    float acc = 0.0f;
                    int baseByte = f * ch * 3;
                    for (int c = 0; c < ch; c++)
                    {
                        int off = baseByte + c * 3;
                        int sample = src[off] | (src[off + 1] << 8) | ((sbyte)src[off + 2] << 16);
                        acc += sample * scale;
                    }
                    destination[f] = acc * invCh;
                }
                break;
            }

            case SampleEncoding.Int32:
            {
                int* src = (int*)dataPtr;
                const float scale = 1.0f / 2147483648.0f;
                for (int f = 0; f < frameCount; f++)
                {
                    float acc = 0.0f;
                    int baseIdx = f * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        acc += src[baseIdx + c] * scale;
                    }
                    destination[f] = acc * invCh;
                }
                break;
            }

            default:
                throw new NotSupportedException($"Unsupported sample encoding: {_inputFormat.Encoding}.");
        }
    }
}
