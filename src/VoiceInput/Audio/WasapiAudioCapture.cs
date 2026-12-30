using System.ComponentModel;
using System.Runtime.InteropServices;
using VoiceInput.Input;
using VoiceInput.Native;

namespace VoiceInput.Audio;

/// <summary>
/// Always-on, shared-mode, event-driven WASAPI audio capture engine targeting 16 kHz mono float32.
///
/// - Attempts AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY first
///   with shared-mode zero buffer duration; falls back to a freshly activated IAudioClient using
///   the device mix format + stateful anti-aliased AudioResampler if unsupported.
/// - Drains and releases all WASAPI packets while idle without copying or allocating.
/// - Accepts wait-free hook-thread KeyDown arming so first-syllable packets are never dropped
///   while keyboard dispatch is in flight.
/// - Serializes rapid-repress session finalization so a prior task's remaining AUDIO_CHUNK and FINAL
///   are strictly emitted before any new task's audio begins.
/// - Subscribes to IMMNotificationClient (with zero blocking work in COM callbacks) to follow
///   default microphone changes and hot-plug events, and recovers from AUDCLNT_E_DEVICE_INVALIDATED.
/// </summary>
public sealed class WasapiAudioCapture : IDisposable
{
    private const uint CLSCTX_ALL = 0x17;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;

    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x00000004;

    private const int S_OK = 0;
    private const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
    private const int E_NOTFOUND = unchecked((int)0x80070490);

    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private const long ArmedStagingWindowHns = 2_500_000L; // 250 ms max staging window

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly record struct StagedPacket(float[] Samples, int FrameCount, long StartHns, bool IsSilent, bool TimestampValid);

    private readonly AppLogger _logger;
    private readonly AudioSessionBuffer _sessionBuffer;
    private readonly Action<uint, byte[]> _onAudioChunk;
    private readonly Action<AudioFinishResult>? _onSessionFinished;

    private readonly object _sessionLock = new();
    private readonly List<StagedPacket> _stagedPackets = new(16);
    private long _armedStartHns;
    private bool _isRecording;
    private long _sessionGeneration;
    private uint _activeTaskId;
    private bool _resetResamplerOnNextPacket;
    private long _lastPacketEndHns;
    private long _resampledOutputStartHns;
    private bool _resampledTimestampInitialized;
    private long? _pendingFinishEndHns;
    private uint _pendingFinishTaskId;
    private TaskCompletionSource<AudioFinishResult>? _pendingFinishTcs;
    private AudioResampler? _activeResampler;
    private string? _activeDeviceId;
    private int _deviceChangeReasonFlags;
    private long _idlePacketsDrained;

    private IntPtr _stopEvent;
    private IntPtr _audioEvent;
    private IntPtr _deviceChangeEvent;
    private IntPtr _controlEvent;

    private Thread? _captureThread;
    private bool _disposed;
    private bool _isCaptureOpen;

    public event Action<bool>? CaptureAvailabilityChanged;

    public bool IsUsingAutoConvert { get; private set; }
    public bool IsCaptureOpen => Volatile.Read(ref _isCaptureOpen);
    internal long IdlePacketsDrained => Volatile.Read(ref _idlePacketsDrained);

    public WasapiAudioCapture(
        double holdThresholdSec,
        Action<uint, byte[]> onAudioChunk,
        AppLogger logger,
        int streamChunkMs = 160,
        Action<AudioFinishResult>? onSessionFinished = null)
    {
        _logger = logger;
        _onAudioChunk = onAudioChunk;
        _onSessionFinished = onSessionFinished;
        _sessionBuffer = new AudioSessionBuffer(holdThresholdSec, streamChunkMs);
    }

    public void Start()
    {
        if (_captureThread is not null)
        {
            return;
        }

        _stopEvent = Win32.CreateEventW(IntPtr.Zero, true, false, null);
        _audioEvent = Win32.CreateEventW(IntPtr.Zero, false, false, null);
        _deviceChangeEvent = Win32.CreateEventW(IntPtr.Zero, false, false, null);
        _controlEvent = Win32.CreateEventW(IntPtr.Zero, false, false, null);

        if (_stopEvent == IntPtr.Zero || _audioEvent == IntPtr.Zero ||
            _deviceChangeEvent == IntPtr.Zero || _controlEvent == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            CloseAllEvents();
            throw new Win32Exception(err, "Failed to create WASAPI synchronization event handles.");
        }

        _captureThread = new Thread(CaptureThreadMain)
        {
            IsBackground = true,
            Name = "voice-input-wasapi-capture",
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    /// <summary>
    /// Wait-free hint invoked from WH_KEYBOARD_LL on KeyDown so packets at t = 0 are retained
    /// even if keyboard event dispatch lags behind WASAPI callbacks.
    /// </summary>
    public void ArmCaptureFromHook(long startHns)
    {
        if (startHns > 0)
        {
            Interlocked.CompareExchange(ref _armedStartHns, startHns, 0);
        }
    }

    public void ClearArmedCapture()
    {
        lock (_sessionLock)
        {
            Interlocked.Exchange(ref _armedStartHns, 0);
            _stagedPackets.Clear();
        }
    }

    internal int StagedPacketCount
    {
        get { lock (_sessionLock) return _stagedPackets.Count; }
    }

    public void BeginRecording(uint taskId, long startHns)
    {
        TaskCompletionSource<AudioFinishResult>? flushedTcs = null;
        AudioFinishResult? flushedResult = null;

        lock (_sessionLock)
        {
            // If a prior session was still awaiting async finish (rapid re-press), finalize it
            // synchronously first so its trailing AUDIO_CHUNK and FINAL precede the new task.
            if (_isRecording && _activeTaskId != 0)
            {
                if (_pendingFinishTcs is not null)
                {
                    flushedTcs = _pendingFinishTcs;
                    flushedResult = FinalizeCurrentSessionLocked();
                }
                else
                {
                    // Defensive cleanup if a prior recording wasn't closed cleanly.
                    _ = _sessionBuffer.CancelSession();
                    _isRecording = false;
                    _activeTaskId = 0;
                    _sessionGeneration++;
                }
            }

            _sessionGeneration++;
            _activeTaskId = taskId;
            _sessionBuffer.BeginSession(taskId, startHns);
            _resetResamplerOnNextPacket = _stagedPackets.Count == 0;
            _lastPacketEndHns = 0;
            _resampledTimestampInitialized = false;
            _isRecording = true;
            // Clear the armed hint inside _sessionLock alongside _isRecording = true so the capture
            // thread never observes both _isRecording == false and _armedStartHns == 0 during handoff.
            Interlocked.Exchange(ref _armedStartHns, 0);

            // Replay any first-syllable packets retained during the hook->dispatch window.
            if (_stagedPackets.Count > 0)
            {
                foreach (StagedPacket pkt in _stagedPackets)
                {
                    _sessionBuffer.PushPacket(
                        pkt.Samples,
                        pkt.FrameCount,
                        pkt.StartHns,
                        pkt.IsSilent,
                        pkt.TimestampValid,
                        _onAudioChunk);
                }
                _stagedPackets.Clear();
            }
        }

        if (flushedResult.HasValue)
        {
            flushedTcs?.TrySetResult(flushedResult.Value);
        }
    }

    public AudioCancelResult CancelRecording()
    {
        TaskCompletionSource<AudioFinishResult>? abandonedTcs;
        AudioCancelResult cancelled;

        lock (_sessionLock)
        {
            Interlocked.Exchange(ref _armedStartHns, 0);
            _stagedPackets.Clear();
            _isRecording = false;
            _activeTaskId = 0;
            _sessionGeneration++;
            _pendingFinishEndHns = null;
            _pendingFinishTaskId = 0;
            abandonedTcs = _pendingFinishTcs;
            _pendingFinishTcs = null;
            cancelled = _sessionBuffer.CancelSession();
        }

        abandonedTcs?.TrySetResult(new AudioFinishResult(0, 0, false));
        return cancelled;
    }

    public AudioCancelResult CancelRecordingForTask(uint expectedTaskId)
    {
        if (expectedTaskId == 0)
        {
            return new AudioCancelResult(0, false);
        }

        TaskCompletionSource<AudioFinishResult>? abandonedTcs;
        AudioCancelResult cancelled;

        lock (_sessionLock)
        {
            if (!_isRecording || _activeTaskId != expectedTaskId)
            {
                return new AudioCancelResult(0, false);
            }

            Interlocked.Exchange(ref _armedStartHns, 0);
            _stagedPackets.Clear();
            _isRecording = false;
            _activeTaskId = 0;
            _sessionGeneration++;
            _pendingFinishEndHns = null;
            _pendingFinishTaskId = 0;
            abandonedTcs = _pendingFinishTcs;
            _pendingFinishTcs = null;
            cancelled = _sessionBuffer.CancelSession();
        }

        abandonedTcs?.TrySetResult(new AudioFinishResult(0, 0, false));
        return cancelled;
    }

    /// <summary>
    /// Requests the capture thread to drain pending WASAPI packets up to <paramref name="endHns"/>
    /// and flush all remaining samples (including resampler lookahead) immediately before FINAL.
    /// Bound strictly to <paramref name="taskId"/> so a delayed completion never affects a later task.
    /// </summary>
    public Task<AudioFinishResult> FinishRecordingAsync(uint taskId, long endHns)
    {
        var tcs = new TaskCompletionSource<AudioFinishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        long expectedGen;

        lock (_sessionLock)
        {
            Interlocked.Exchange(ref _armedStartHns, 0);
            if (!_isRecording || _activeTaskId != taskId)
            {
                return Task.FromResult(new AudioFinishResult(0, 0, false));
            }

            if (!IsCaptureOpen || _controlEvent == IntPtr.Zero)
            {
                AudioFinishResult immediate = FinalizeCurrentSessionLocked();
                return Task.FromResult(immediate);
            }

            expectedGen = _sessionGeneration;
            _pendingFinishTaskId = taskId;
            _pendingFinishEndHns = endHns;
            _pendingFinishTcs = tcs;
        }

        Win32.SetEvent(_controlEvent);

        // Safety timeout (~35ms) ensures KeyUp never stalls if audio hardware stopped signaling.
        _ = Task.Delay(35).ContinueWith(_ =>
        {
            TaskCompletionSource<AudioFinishResult>? pending = null;
            AudioFinishResult? result = null;

            lock (_sessionLock)
            {
                if (_sessionGeneration == expectedGen && _pendingFinishTcs == tcs)
                {
                    pending = _pendingFinishTcs;
                    result = FinalizeCurrentSessionLocked();
                }
            }

            if (result.HasValue)
            {
                pending?.TrySetResult(result.Value);
            }
        }, TaskScheduler.Default);

        return tcs.Task;
    }

    private AudioFinishResult FinalizeCurrentSessionLocked()
    {
        // Drain resampler lookahead tail before flushing session buffer.
        if (_activeResampler is not null && !_activeResampler.IsPassthrough)
        {
            float[] tail = _activeResampler.Flush();
            if (tail.Length > 0)
            {
                long tailStart = _resampledTimestampInitialized ? _resampledOutputStartHns : 0L;
                _sessionBuffer.PushPacket(
                    tail,
                    tail.Length,
                    tailStart,
                    isSilent: false,
                    timestampValid: _resampledTimestampInitialized,
                    _onAudioChunk,
                    _pendingFinishEndHns);
            }
        }

        AudioFinishResult result = _sessionBuffer.FinishSession(_onAudioChunk);
        _isRecording = false;
        _activeTaskId = 0;
        _pendingFinishTaskId = 0;
        _pendingFinishEndHns = null;
        _pendingFinishTcs = null;
        _sessionGeneration++;

        // Emit FINAL strictly inside the serialized session lock (WorkerManager.TrySendFinal is non-blocking).
        _onSessionFinished?.Invoke(result);
        return result;
    }

    private void SetCaptureOpen(bool open)
    {
        bool previous = Interlocked.Exchange(ref _isCaptureOpen, open);
        if (previous != open)
        {
            CaptureAvailabilityChanged?.Invoke(open);
        }
    }

    private void CaptureThreadMain()
    {
        IMMDeviceEnumerator? enumerator = null;
        DeviceNotificationClient? notificationClient = null;

        try
        {
            Type? enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType is null)
            {
                _logger.Error("WasapiCapture", "Failed to resolve CLSID_MMDeviceEnumerator.");
                return;
            }

            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            notificationClient = new DeviceNotificationClient(
                () => Volatile.Read(ref _activeDeviceId),
                () => IsCaptureOpen,
                reasonFlag =>
                {
                    Interlocked.Or(ref _deviceChangeReasonFlags, reasonFlag);
                    IntPtr ev = Volatile.Read(ref _deviceChangeEvent);
                    if (ev != IntPtr.Zero)
                    {
                        Win32.SetEvent(ev);
                    }
                });

            int regHr = enumerator.RegisterEndpointNotificationCallback(notificationClient);
            if (regHr < 0)
            {
                _logger.Warning("WasapiCapture", $"RegisterEndpointNotificationCallback returned 0x{regHr:X8}.");
            }

            int retryBackoffMs = 500;
            while (!IsStopSignaled())
            {
                LogPendingDeviceChangeReasons();
                bool shouldRetryImmediately = RunSingleCaptureSession(enumerator, ref retryBackoffMs);
                if (IsStopSignaled())
                {
                    break;
                }

                if (!shouldRetryImmediately)
                {
                    uint waitRc = Win32.WaitForMultipleObjects(
                        2, [_stopEvent, _deviceChangeEvent], false, (uint)retryBackoffMs);
                    if (waitRc == Win32.WAIT_OBJECT_0 || waitRc == Win32.WAIT_FAILED)
                    {
                        break;
                    }
                    retryBackoffMs = Math.Min(3000, retryBackoffMs * 2);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("WasapiCapture", $"WASAPI capture thread exited unexpectedly ({ex.GetType().Name}).");
        }
        finally
        {
            SetCaptureOpen(false);
            if (enumerator is not null && notificationClient is not null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(notificationClient); } catch { }
            }
            if (enumerator is not null)
            {
                try { Marshal.ReleaseComObject(enumerator); } catch { }
            }

            if (Volatile.Read(ref _disposed))
            {
                CloseAllEvents();
            }
        }
    }

    private void LogPendingDeviceChangeReasons()
    {
        int flags = Interlocked.Exchange(ref _deviceChangeReasonFlags, 0);
        if (flags == 0)
        {
            return;
        }
        _logger.Info("WasapiCapture", $"Audio capture endpoint change notification received (flags=0x{flags:X}).");
    }

    private bool RunSingleCaptureSession(IMMDeviceEnumerator enumerator, ref int retryBackoffMs)
    {
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;

        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eConsole, out device);
            if (hr < 0 || device is null)
            {
                if (hr == E_NOTFOUND)
                {
                    _logger.Warning("WasapiCapture", "No default audio capture device is currently available.");
                }
                else
                {
                    _logger.Warning("WasapiCapture", $"GetDefaultAudioEndpoint failed (HRESULT=0x{hr:X8}).");
                }
                return false;
            }

            if (device.GetId(out string deviceId) >= 0)
            {
                Volatile.Write(ref _activeDeviceId, deviceId);
            }

            if (!InitializeAudioClient(device, out audioClient, out AudioResampler? resampler, out bool autoConvert))
            {
                return false;
            }

            lock (_sessionLock)
            {
                _activeResampler = resampler;
            }

            IsUsingAutoConvert = autoConvert;
            hr = audioClient!.SetEventHandle(_audioEvent);
            if (hr < 0)
            {
                _logger.Warning("WasapiCapture", $"IAudioClient.SetEventHandle failed (HRESULT=0x{hr:X8}).");
                return false;
            }

            Guid iidCapture = IID_IAudioCaptureClient;
            hr = audioClient.GetService(ref iidCapture, out object capObj);
            if (hr < 0 || capObj is not IAudioCaptureClient acc)
            {
                _logger.Warning("WasapiCapture", $"IAudioClient.GetService(IAudioCaptureClient) failed (HRESULT=0x{hr:X8}).");
                return false;
            }
            captureClient = acc;

            hr = audioClient.Start();
            if (hr < 0)
            {
                _logger.Warning("WasapiCapture", $"IAudioClient.Start failed (HRESULT=0x{hr:X8}).");
                return false;
            }

            SetCaptureOpen(true);
            retryBackoffMs = 500;
            _logger.Info(
                "WasapiCapture",
                autoConvert
                    ? "WASAPI capture opened (16kHz Mono float32 via AUTOCONVERTPCM)."
                    : $"WASAPI capture opened (device mix {resampler!.InputFormat.SampleRate}Hz/{resampler.InputFormat.Channels}ch/{resampler.InputFormat.Encoding} + resampler).");

            IntPtr[] waitHandles = [_stopEvent, _deviceChangeEvent, _audioEvent, _controlEvent];

            while (true)
            {
                uint waitRc = Win32.WaitForMultipleObjects(4, waitHandles, false, 200);
                if (waitRc == Win32.WAIT_OBJECT_0)
                {
                    return false;
                }

                if (waitRc == Win32.WAIT_FAILED)
                {
                    _logger.Warning("WasapiCapture", $"WaitForMultipleObjects failed (winerror={Marshal.GetLastWin32Error()}).");
                    return false;
                }

                if (waitRc == Win32.WAIT_OBJECT_0 + 1)
                {
                    LogPendingDeviceChangeReasons();
                    _logger.Info("WasapiCapture", "Reinitializing WASAPI capture stream after endpoint change.");
                    return true;
                }

                int drainHr = DrainPackets(captureClient, resampler);
                if (drainHr == AUDCLNT_E_DEVICE_INVALIDATED || drainHr == AUDCLNT_E_SERVICE_NOT_RUNNING)
                {
                    _logger.Warning("WasapiCapture", $"WASAPI device invalidated (HRESULT=0x{drainHr:X8}); reinitializing.");
                    return true;
                }
                if (drainHr < 0)
                {
                    _logger.Warning("WasapiCapture", $"WASAPI packet drain error (HRESULT=0x{drainHr:X8}); reinitializing.");
                    return false;
                }

                CompletePendingFinishIfReady();
            }
        }
        finally
        {
            SetCaptureOpen(false);
            Volatile.Write(ref _activeDeviceId, null);
            lock (_sessionLock)
            {
                _activeResampler = null;
            }
            if (audioClient is not null)
            {
                try { audioClient.Stop(); } catch { }
            }
            if (captureClient is not null)
            {
                try { Marshal.ReleaseComObject(captureClient); } catch { }
            }
            if (audioClient is not null)
            {
                try { Marshal.ReleaseComObject(audioClient); } catch { }
            }
            if (device is not null)
            {
                try { Marshal.ReleaseComObject(device); } catch { }
            }
        }
    }

    private bool InitializeAudioClient(
        IMMDevice device,
        out IAudioClient? audioClient,
        out AudioResampler? resampler,
        out bool usedAutoConvert)
    {
        audioClient = null;
        resampler = null;
        usedAutoConvert = false;

        // Shared event-driven mode: request 0 buffer duration and 0 periodicity per WASAPI contract.
        const long sharedEventBufferDurationHns = 0;

        // Attempt 1: Native OS resampling to 16 kHz Mono IEEE float32 via AUTOCONVERTPCM.
        IAudioClient? primaryClient = ActivateAudioClient(device);
        if (primaryClient is null)
        {
            return false;
        }

        var targetFormat = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_IEEE_FLOAT,
            nChannels = 1,
            nSamplesPerSec = AudioSessionBuffer.TargetSampleRate,
            wBitsPerSample = 32,
            nBlockAlign = 4,
            nAvgBytesPerSec = AudioSessionBuffer.TargetSampleRate * 4,
            cbSize = 0,
        };

        IntPtr targetPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
        try
        {
            Marshal.StructureToPtr(targetFormat, targetPtr, false);
            uint autoFlags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                             AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                             AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

            int hr = primaryClient.Initialize(
                AudioClientShareMode.Shared,
                autoFlags,
                sharedEventBufferDurationHns,
                0,
                targetPtr,
                IntPtr.Zero);

            if (hr >= 0)
            {
                audioClient = primaryClient;
                usedAutoConvert = true;
                return true;
            }

            _logger.Info("WasapiCapture", $"AUTOCONVERTPCM init returned 0x{hr:X8}; falling back to fresh IAudioClient with device mix format.");
        }
        finally
        {
            Marshal.FreeHGlobal(targetPtr);
        }

        // Release the failed primary IAudioClient before activating a fresh one for fallback.
        try { Marshal.ReleaseComObject(primaryClient); } catch { }

        // Attempt 2: Fresh IAudioClient initialized with device mix format + stateful anti-aliased resampler.
        IAudioClient? fallbackClient = ActivateAudioClient(device);
        if (fallbackClient is null)
        {
            return false;
        }

        int mixHr = fallbackClient.GetMixFormat(out IntPtr mixPtr);
        if (mixHr < 0 || mixPtr == IntPtr.Zero)
        {
            _logger.Warning("WasapiCapture", $"IAudioClient.GetMixFormat failed (HRESULT=0x{mixHr:X8}).");
            try { Marshal.ReleaseComObject(fallbackClient); } catch { }
            return false;
        }

        try
        {
            AudioFormatSpec spec = ParseWaveFormat(mixPtr);
            int initHr = fallbackClient.Initialize(
                AudioClientShareMode.Shared,
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                sharedEventBufferDurationHns,
                0,
                mixPtr,
                IntPtr.Zero);

            if (initHr < 0)
            {
                _logger.Warning("WasapiCapture", $"Device mix format IAudioClient.Initialize failed (HRESULT=0x{initHr:X8}).");
                try { Marshal.ReleaseComObject(fallbackClient); } catch { }
                return false;
            }

            audioClient = fallbackClient;
            resampler = new AudioResampler(spec, AudioSessionBuffer.TargetSampleRate);
            usedAutoConvert = false;
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warning("WasapiCapture", $"Unsupported WASAPI mix format: {ex.Message}");
            try { Marshal.ReleaseComObject(fallbackClient); } catch { }
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(mixPtr);
        }
    }

    private IAudioClient? ActivateAudioClient(IMMDevice device)
    {
        Guid iidClient = IID_IAudioClient;
        int hr = device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out object clientObj);
        if (hr < 0 || clientObj is not IAudioClient ac)
        {
            _logger.Warning("WasapiCapture", $"IMMDevice.Activate(IAudioClient) failed (HRESULT=0x{hr:X8}).");
            return null;
        }
        return ac;
    }

    private unsafe int DrainPackets(IAudioCaptureClient captureClient, AudioResampler? resampler)
    {
        while (true)
        {
            int hr = captureClient.GetNextPacketSize(out uint packetFrames);
            if (hr < 0)
            {
                return hr;
            }
            if (packetFrames == 0)
            {
                return S_OK;
            }

            hr = captureClient.GetBuffer(
                out IntPtr dataPtr,
                out uint numFrames,
                out uint flags,
                out _,
                out ulong qpcPosition);

            if (hr == AUDCLNT_S_BUFFER_EMPTY)
            {
                return S_OK;
            }
            if (hr < 0)
            {
                return hr;
            }

            try
            {
                ProcessCapturedPacket(dataPtr, (int)numFrames, flags, qpcPosition, resampler);
            }
            finally
            {
                captureClient.ReleaseBuffer(numFrames);
            }
        }
    }

    internal unsafe void ProcessCapturedPacket(
        IntPtr dataPtr,
        int numFrames,
        uint flags,
        ulong qpcPosition,
        AudioResampler? resampler)
    {
        if (numFrames <= 0)
        {
            return;
        }

        bool recording;
        long armedStart;
        bool resetResampler;
        long sessionGen;
        lock (_sessionLock)
        {
            recording = _isRecording;
            armedStart = recording ? 0L : Volatile.Read(ref _armedStartHns);
            sessionGen = _sessionGeneration;
            resetResampler = _resetResamplerOnNextPacket;
            if (resetResampler)
            {
                _resetResamplerOnNextPacket = false;
            }
        }

        if (!recording && armedStart == 0L)
        {
            // Idle path: release immediately with zero copying and zero allocations.
            Interlocked.Increment(ref _idlePacketsDrained);
            return;
        }

        bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
        bool tsValid = (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) == 0 && qpcPosition > 0;
        long packetStartHns = tsValid ? unchecked((long)qpcPosition) : 0L;
        int sourceRate = resampler?.InputFormat.SampleRate ?? AudioSessionBuffer.TargetSampleRate;
        long packetEndHns = tsValid
            ? packetStartHns + (long)numFrames * QpcClock.TicksPerSecond / sourceRate
            : 0L;

        // Hook-armed staging path: retain packets spanning KeyDown until BeginRecording arrives.
        if (!recording)
        {
            long now = QpcClock.GetTimestampHns();
            if (now - armedStart > ArmedStagingWindowHns)
            {
                lock (_sessionLock)
                {
                    if (!_isRecording && Interlocked.CompareExchange(ref _armedStartHns, 0, armedStart) == armedStart)
                    {
                        _stagedPackets.Clear();
                    }
                }
                return;
            }

            if (tsValid && packetEndHns <= armedStart)
            {
                return;
            }

            StageArmedPacket(dataPtr, numFrames, packetStartHns, packetEndHns, isSilent, tsValid, resampler);
            return;
        }

        if (resetResampler)
        {
            resampler?.Reset();
            lock (_sessionLock)
            {
                if (_sessionGeneration == sessionGen)
                {
                    _resampledTimestampInitialized = false;
                }
            }
        }

        if (resampler is null)
        {
            ReadOnlySpan<float> span = isSilent
                ? ReadOnlySpan<float>.Empty
                : new ReadOnlySpan<float>((void*)dataPtr, numFrames);

            lock (_sessionLock)
            {
                if (_isRecording && _sessionGeneration == sessionGen)
                {
                    _sessionBuffer.PushPacket(
                        span,
                        numFrames,
                        packetStartHns,
                        isSilent,
                        tsValid,
                        _onAudioChunk,
                        _pendingFinishEndHns);
                    if (packetEndHns > _lastPacketEndHns)
                    {
                        _lastPacketEndHns = packetEndHns;
                    }
                }
            }
        }
        else
        {
            // Route both speech and silent frames through the stateful resampler so filter history
            // and output sample timestamps remain strictly continuous.
            float[] resampled = isSilent
                ? resampler.ProcessSilence(numFrames)
                : resampler.ProcessRaw(dataPtr, numFrames);

            lock (_sessionLock)
            {
                if (_isRecording && _sessionGeneration == sessionGen)
                {
                    if (tsValid && !_resampledTimestampInitialized)
                    {
                        _resampledOutputStartHns = packetStartHns;
                        _resampledTimestampInitialized = true;
                    }

                    if (resampled.Length > 0)
                    {
                        long outStartHns = _resampledTimestampInitialized ? _resampledOutputStartHns : 0L;
                        long outDurationHns = (long)resampled.Length * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
                        _sessionBuffer.PushPacket(
                            resampled,
                            resampled.Length,
                            outStartHns,
                            isSilent: false,
                            timestampValid: _resampledTimestampInitialized,
                            _onAudioChunk,
                            _pendingFinishEndHns);

                        if (_resampledTimestampInitialized)
                        {
                            _resampledOutputStartHns += outDurationHns;
                        }
                    }

                    if (packetEndHns > _lastPacketEndHns)
                    {
                        _lastPacketEndHns = packetEndHns;
                    }
                }
            }
        }
    }

    internal unsafe void StageArmedPacket(
        IntPtr dataPtr,
        int numFrames,
        long packetStartHns,
        long packetEndHns,
        bool isSilent,
        bool tsValid,
        AudioResampler? resampler)
    {
        float[] samples;
        int count;
        if (resampler is null)
        {
            count = numFrames;
            samples = isSilent ? [] : new ReadOnlySpan<float>((void*)dataPtr, numFrames).ToArray();
        }
        else
        {
            samples = isSilent ? resampler.ProcessSilence(numFrames) : resampler.ProcessRaw(dataPtr, numFrames);
            count = samples.Length;
            isSilent = false;
        }

        if (count == 0)
        {
            return;
        }

        lock (_sessionLock)
        {
            if (_isRecording)
            {
                // BeginRecording arrived concurrently before StageArmedPacket acquired _sessionLock;
                // push directly into the active session instead of leaving the packet orphaned in _stagedPackets.
                if (resampler is not null)
                {
                    _resetResamplerOnNextPacket = false;
                    if (tsValid && !_resampledTimestampInitialized)
                    {
                        _resampledOutputStartHns = packetStartHns;
                        _resampledTimestampInitialized = true;
                    }

                    long outStartHns = _resampledTimestampInitialized ? _resampledOutputStartHns : 0L;
                    long outDurationHns = (long)count * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
                    _sessionBuffer.PushPacket(
                        samples,
                        count,
                        outStartHns,
                        isSilent: false,
                        timestampValid: _resampledTimestampInitialized,
                        _onAudioChunk,
                        _pendingFinishEndHns);
                    if (_resampledTimestampInitialized)
                    {
                        _resampledOutputStartHns += outDurationHns;
                    }
                }
                else
                {
                    _sessionBuffer.PushPacket(
                        samples,
                        count,
                        packetStartHns,
                        isSilent,
                        tsValid,
                        _onAudioChunk,
                        _pendingFinishEndHns);
                }

                if (packetEndHns > _lastPacketEndHns)
                {
                    _lastPacketEndHns = packetEndHns;
                }
                return;
            }

            if (_stagedPackets.Count < 32)
            {
                _stagedPackets.Add(new StagedPacket(samples, count, packetStartHns, isSilent, tsValid));
            }
        }
    }

    private void CompletePendingFinishIfReady()
    {
        TaskCompletionSource<AudioFinishResult>? toComplete = null;
        AudioFinishResult? result = null;

        lock (_sessionLock)
        {
            if (_pendingFinishTcs is null || !_pendingFinishEndHns.HasValue)
            {
                return;
            }

            long endHns = _pendingFinishEndHns.Value;
            long now = QpcClock.GetTimestampHns();
            if (_lastPacketEndHns >= endHns || now >= endHns + 150_000L)
            {
                toComplete = _pendingFinishTcs;
                result = FinalizeCurrentSessionLocked();
            }
        }

        if (result.HasValue)
        {
            toComplete?.TrySetResult(result.Value);
        }
    }

    private bool IsStopSignaled()
    {
        IntPtr ev = Volatile.Read(ref _stopEvent);
        return ev == IntPtr.Zero || Win32.WaitForSingleObject(ev, 0) == Win32.WAIT_OBJECT_0;
    }

    private static AudioFormatSpec ParseWaveFormat(IntPtr ptr)
    {
        WAVEFORMATEX wf = Marshal.PtrToStructure<WAVEFORMATEX>(ptr);
        SampleEncoding encoding;

        if (wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT && wf.wBitsPerSample == 32)
        {
            encoding = SampleEncoding.Float32;
        }
        else if (wf.wFormatTag == WAVE_FORMAT_PCM)
        {
            encoding = wf.wBitsPerSample switch
            {
                16 => SampleEncoding.Int16,
                24 => SampleEncoding.Int24,
                32 => SampleEncoding.Int32,
                _ => throw new NotSupportedException($"Unsupported PCM bit depth: {wf.wBitsPerSample}."),
            };
        }
        else if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            WAVEFORMATEXTENSIBLE ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(ptr);
            if (ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && wf.wBitsPerSample == 32)
            {
                encoding = SampleEncoding.Float32;
            }
            else if (ext.SubFormat == KSDATAFORMAT_SUBTYPE_PCM)
            {
                encoding = wf.wBitsPerSample switch
                {
                    16 => SampleEncoding.Int16,
                    24 => SampleEncoding.Int24,
                    32 => SampleEncoding.Int32,
                    _ => throw new NotSupportedException($"Unsupported extensible PCM bit depth: {wf.wBitsPerSample}."),
                };
            }
            else
            {
                throw new NotSupportedException($"Unsupported WAVEFORMATEXTENSIBLE subtype: {ext.SubFormat}.");
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported WAVEFORMATEX tag: 0x{wf.wFormatTag:X4}.");
        }

        return new AudioFormatSpec((int)wf.nSamplesPerSec, wf.nChannels, encoding, wf.wBitsPerSample);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        IntPtr stopEv = Volatile.Read(ref _stopEvent);
        if (stopEv != IntPtr.Zero)
        {
            Win32.SetEvent(stopEv);
        }

        bool exited = true;
        if (_captureThread is not null && _captureThread.IsAlive)
        {
            exited = _captureThread.Join(1500);
        }

        // Only close event handles from Dispose if the capture thread has exited;
        // otherwise CaptureThreadMain's finally block closes them safely upon unwind.
        if (exited)
        {
            CloseAllEvents();
        }
    }

    private void CloseAllEvents()
    {
        CloseEvent(ref _stopEvent);
        CloseEvent(ref _audioEvent);
        CloseEvent(ref _deviceChangeEvent);
        CloseEvent(ref _controlEvent);
    }

    private static void CloseEvent(ref IntPtr handle)
    {
        IntPtr h = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
        {
            Win32.CloseHandle(h);
        }
    }

    // =========================================================================
    // WASAPI COM Interop Declarations
    // =========================================================================

    private enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2,
    }

    private enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2,
    }

    private enum AudioClientShareMode
    {
        Shared = 0,
        Exclusive = 1,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            AudioClientShareMode shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr ppData,
            out uint pNumFramesToRead,
            out uint pdwFlags,
            out ulong pu64DevicePosition,
            out ulong pu64QPCPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    /// <summary>
    /// Non-blocking COM notification sink; performs zero I/O or lock acquisition inside callbacks.
    /// </summary>
    private sealed class DeviceNotificationClient : IMMNotificationClient
    {
        private readonly Func<string?> _getActiveDeviceId;
        private readonly Func<bool> _isCaptureOpen;
        private readonly Action<int> _onCaptureDeviceChanged;

        public DeviceNotificationClient(
            Func<string?> getActiveDeviceId,
            Func<bool> isCaptureOpen,
            Action<int> onCaptureDeviceChanged)
        {
            _getActiveDeviceId = getActiveDeviceId;
            _isCaptureOpen = isCaptureOpen;
            _onCaptureDeviceChanged = onCaptureDeviceChanged;
        }

        private bool ShouldReinitializeForDevice(string? deviceId)
        {
            if (!_isCaptureOpen())
            {
                return true;
            }

            string? activeId = _getActiveDeviceId();
            return !string.IsNullOrEmpty(activeId) &&
                   string.Equals(activeId, deviceId, StringComparison.OrdinalIgnoreCase);
        }

        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            if (ShouldReinitializeForDevice(pwstrDeviceId))
            {
                _onCaptureDeviceChanged(0x1);
            }
            return S_OK;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            if (!_isCaptureOpen())
            {
                _onCaptureDeviceChanged(0x2);
            }
            return S_OK;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            if (ShouldReinitializeForDevice(pwstrDeviceId))
            {
                _onCaptureDeviceChanged(0x4);
            }
            return S_OK;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow.eCapture && role == ERole.eConsole)
            {
                _onCaptureDeviceChanged(0x8);
            }
            return S_OK;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            return S_OK;
        }
    }
}
