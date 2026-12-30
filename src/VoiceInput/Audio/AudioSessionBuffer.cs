using System.Runtime.InteropServices;

namespace VoiceInput.Audio;

public readonly record struct AudioFinishResult(uint TaskId, long TotalSamples, bool EmittedAnyChunk);
public readonly record struct AudioCancelResult(uint TaskId, bool HadEmittedChunk);

/// <summary>
/// Recording buffer and streaming chunk state machine for 16 kHz mono float32 audio.
///
/// Key guarantees:
/// - Applies QPC 100-ns start/end boundary trimming so always-on WASAPI packets are aligned cleanly.
/// - Buffers 0..holdThresholdSec before sending any AUDIO_CHUNK.
/// - Fixes the legacy CapsWriter-Offline recorder.py bug: when crossing holdThresholdSec,
///   flushes BOTH the pre-threshold buffer AND the threshold-crossing packet together with zero drop or duplication.
/// - Streams AUDIO_CHUNK frames at streamChunkMs intervals (100-200ms) after threshold.
/// - Flushes all remaining samples immediately before FINAL.
/// </summary>
public sealed class AudioSessionBuffer
{
    public const int TargetSampleRate = 16000;
    private const long TicksPerSecond = 10_000_000L;

    private readonly long _holdThresholdHns;
    private readonly long _holdThresholdSamples;
    private readonly int _streamChunkSamples;

    private readonly List<float> _buffer = new(8192);
    private bool _active;
    private uint _taskId;
    private long _startHns;
    private bool _thresholdCrossed;
    private bool _emittedAnyChunk;
    private long _totalAcceptedSamples;

    public bool IsActive => _active;
    public uint CurrentTaskId => _taskId;
    public bool ThresholdCrossed => _thresholdCrossed;
    public long TotalAcceptedSamples => _totalAcceptedSamples;

    public AudioSessionBuffer(double holdThresholdSec = 0.3, int streamChunkMs = 160)
    {
        if (holdThresholdSec <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(holdThresholdSec));
        }
        if (streamChunkMs is < 20 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(streamChunkMs));
        }

        _holdThresholdHns = (long)Math.Round(holdThresholdSec * TicksPerSecond);
        _holdThresholdSamples = (long)Math.Round(holdThresholdSec * TargetSampleRate);
        _streamChunkSamples = TargetSampleRate * streamChunkMs / 1000;
    }

    public void BeginSession(uint taskId, long startHns)
    {
        if (taskId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(taskId), "TaskId must be non-zero.");
        }

        _buffer.Clear();
        _active = true;
        _taskId = taskId;
        _startHns = startHns;
        _thresholdCrossed = false;
        _emittedAnyChunk = false;
        _totalAcceptedSamples = 0;
    }

    /// <summary>
    /// Accepts a 16 kHz mono float32 packet (or silent frame count) and emits AUDIO_CHUNK frames as needed.
    /// When <paramref name="endHns"/> is specified, frames at or after <paramref name="endHns"/> are trimmed.
    /// </summary>
    public void PushPacket(
        ReadOnlySpan<float> samples,
        int frameCount,
        long packetStartHns,
        bool isSilent,
        bool timestampValid,
        Action<uint, byte[]> onEmitChunk,
        long? endHns = null)
    {
        if (!_active || frameCount <= 0)
        {
            return;
        }

        if (!isSilent && samples.Length < frameCount)
        {
            frameCount = samples.Length;
        }

        int sliceStart = 0;
        int sliceLength = frameCount;
        long packetDurationHns = (long)frameCount * TicksPerSecond / TargetSampleRate;
        long packetEndHns = packetStartHns + packetDurationHns;

        if (timestampValid && packetStartHns > 0)
        {
            if (packetEndHns <= _startHns)
            {
                // Packet ended entirely before KeyDown.
                return;
            }

            if (packetStartHns < _startHns)
            {
                long skip = (_startHns - packetStartHns) * TargetSampleRate / TicksPerSecond;
                sliceStart = (int)Math.Clamp(skip, 0, frameCount);
                sliceLength = frameCount - sliceStart;
            }

            if (endHns.HasValue)
            {
                long end = endHns.Value;
                if (packetStartHns >= end)
                {
                    return;
                }

                if (packetEndHns > end)
                {
                    long keepUntil = (end - packetStartHns) * TargetSampleRate / TicksPerSecond;
                    int endExclusive = (int)Math.Clamp(keepUntil, 0, frameCount);
                    sliceLength = Math.Max(0, endExclusive - sliceStart);
                }
            }
        }

        if (sliceLength <= 0)
        {
            return;
        }

        // Always append current packet samples before checking threshold so the
        // threshold-crossing packet is NEVER dropped.
        if (isSilent)
        {
            for (int i = 0; i < sliceLength; i++)
            {
                _buffer.Add(0.0f);
            }
        }
        else
        {
            ReadOnlySpan<float> accepted = samples.Slice(sliceStart, sliceLength);
            for (int i = 0; i < accepted.Length; i++)
            {
                _buffer.Add(accepted[i]);
            }
        }

        _totalAcceptedSamples += sliceLength;

        if (!_thresholdCrossed)
        {
            bool elapsedCrossed = timestampValid && packetStartHns > 0 && (packetEndHns - _startHns) >= _holdThresholdHns;
            bool samplesCrossed = _totalAcceptedSamples >= _holdThresholdSamples;

            if (elapsedCrossed || samplesCrossed)
            {
                _thresholdCrossed = true;
                FlushEntireBuffer(onEmitChunk);
            }
            return;
        }

        while (_buffer.Count >= _streamChunkSamples)
        {
            EmitLeadingSamples(_streamChunkSamples, onEmitChunk);
        }
    }

    public AudioFinishResult FinishSession(Action<uint, byte[]> onEmitChunk)
    {
        if (!_active)
        {
            return new AudioFinishResult(0, 0, false);
        }

        if (_buffer.Count > 0)
        {
            FlushEntireBuffer(onEmitChunk);
        }

        var result = new AudioFinishResult(_taskId, _totalAcceptedSamples, _emittedAnyChunk);
        ResetInternal();
        return result;
    }

    public AudioCancelResult CancelSession()
    {
        if (!_active)
        {
            return new AudioCancelResult(0, false);
        }

        var result = new AudioCancelResult(_taskId, _emittedAnyChunk);
        ResetInternal();
        return result;
    }

    private void FlushEntireBuffer(Action<uint, byte[]> onEmitChunk)
    {
        if (_buffer.Count == 0)
        {
            return;
        }

        byte[] pcmBytes = FloatSpanToPcmBytes(CollectionsMarshal.AsSpan(_buffer));
        _buffer.Clear();
        _emittedAnyChunk = true;
        onEmitChunk(_taskId, pcmBytes);
    }

    private void EmitLeadingSamples(int count, Action<uint, byte[]> onEmitChunk)
    {
        byte[] pcmBytes = FloatSpanToPcmBytes(CollectionsMarshal.AsSpan(_buffer)[..count]);
        _buffer.RemoveRange(0, count);
        _emittedAnyChunk = true;
        onEmitChunk(_taskId, pcmBytes);
    }

    private void ResetInternal()
    {
        _buffer.Clear();
        _active = false;
        _taskId = 0;
        _startHns = 0;
        _thresholdCrossed = false;
        _emittedAnyChunk = false;
        _totalAcceptedSamples = 0;
    }

    public static byte[] FloatSpanToPcmBytes(ReadOnlySpan<float> samples)
    {
        return MemoryMarshal.AsBytes(samples).ToArray();
    }
}
