using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using VoiceInput.Input;
using VoiceInput.Native;

namespace VoiceInput.Audio;

public sealed record AudioInputDeviceInfo(string Id, string FriendlyName, bool IsSystemDefault);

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
/// - Subscribes to IMMNotificationClient (with zero blocking work in COM callbacks) to support
///   pinned preferred input devices, automatic System Default fallback/recovery, and hot-plug events,
///   and recovers from AUDCLNT_E_DEVICE_INVALIDATED.
/// </summary>
public sealed class WasapiAudioCapture : IDisposable
{
    private const uint CLSCTX_ALL = 0x17;
    private const uint STGM_READ = 0x00000000;
    private const ushort VT_LPWSTR = 31;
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

    private const int DeviceChangeReasonStateChanged = 0x1;
    private const int DeviceChangeReasonDeviceAdded = 0x2;
    private const int DeviceChangeReasonDeviceRemoved = 0x4;
    private const int DeviceChangeReasonDefaultChanged = 0x8;
    private const int DeviceChangeReasonPreferredSelected = 0x10;

    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private const long ArmedStagingWindowHns = 2_500_000L; // 250 ms max staging window
    private const int MaxStagedSamples = AudioSessionBuffer.TargetSampleRate / 2; // 500 ms @ 16 kHz (handles 3-5 ms packets)
    private const int MaxStagedPackets = 256;
    internal const long FinishDrainGraceHns = 450_000L;  // 45 ms grace for higher-latency USB/Bluetooth/DSP mics
    internal const int FinishSafetyTimeoutMs = 75;       // 75 ms backup safety timeout if capture stops signaling

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly PropertyKey PKEY_Device_FriendlyName = new()
    {
        FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        PropertyId = 14,
    };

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
    private bool _resamplerNeedsReset = true;
    private bool _resamplerActiveForArmedWindow;
    private long _armedResamplerStartHns;
    private int _stagedSampleCount;
    private long _stagedLastPacketEndHns;
    private long _lastPacketEndHns;
    private long _resampledOutputStartHns;
    private bool _resampledTimestampInitialized;
    private long? _pendingFinishEndHns;
    private uint _pendingFinishTaskId;
    private TaskCompletionSource<AudioFinishResult>? _pendingFinishTcs;
    private AudioResampler? _activeResampler;
    private string _preferredDeviceId;
    private string? _activeDeviceId;
    private bool _isUsingFallbackDefault;
    private int _deviceChangeReasonFlags;
    private long _idlePacketsDrained;
    private long _captureSessionCount;

    private SafeWaitHandle? _stopEvent;
    private SafeWaitHandle? _audioEvent;
    private SafeWaitHandle? _deviceChangeEvent;
    private SafeWaitHandle? _controlEvent;

    private Thread? _captureThread;
    private bool _disposed;
    private bool _isCaptureOpen;

    public event Action<bool>? CaptureAvailabilityChanged;

    public bool IsUsingAutoConvert { get; private set; }
    public bool IsCaptureOpen => Volatile.Read(ref _isCaptureOpen);
    public string PreferredDeviceId => Volatile.Read(ref _preferredDeviceId);
    public string? ActiveDeviceId => Volatile.Read(ref _activeDeviceId);
    public bool IsUsingFallbackDefault => Volatile.Read(ref _isUsingFallbackDefault);
    internal long IdlePacketsDrained => Volatile.Read(ref _idlePacketsDrained);
    internal long CaptureSessionCount => Volatile.Read(ref _captureSessionCount);

    public WasapiAudioCapture(
        double holdThresholdSec,
        Action<uint, byte[]> onAudioChunk,
        AppLogger logger,
        int streamChunkMs = 160,
        Action<AudioFinishResult>? onSessionFinished = null,
        string? preferredDeviceId = null)
    {
        _logger = logger;
        _onAudioChunk = onAudioChunk;
        _onSessionFinished = onSessionFinished;
        _preferredDeviceId = AudioDeviceRoutingPolicy.NormalizeDeviceId(preferredDeviceId);
        _sessionBuffer = new AudioSessionBuffer(holdThresholdSec, streamChunkMs);
    }

    public void SetPreferredDeviceId(string? deviceId)
    {
        string normalized = AudioDeviceRoutingPolicy.NormalizeDeviceId(deviceId);
        string previous = Interlocked.Exchange(ref _preferredDeviceId, normalized);
        if (AudioDeviceRoutingPolicy.ShouldSignalPreferredDeviceChange(
                previous,
                normalized,
                IsCaptureOpen,
                IsUsingFallbackDefault))
        {
            Interlocked.Or(ref _deviceChangeReasonFlags, DeviceChangeReasonPreferredSelected);
            SignalEvent(Volatile.Read(ref _deviceChangeEvent));
        }
    }

    /// <summary>
    /// Enumerates all currently active (<c>DEVICE_STATE_ACTIVE</c>) WASAPI audio capture endpoints.
    /// Safe to invoke from STA UI threads or MTA background/test threads; returns an empty list on failure.
    /// </summary>
    public static IReadOnlyList<AudioInputDeviceInfo> EnumerateActiveInputDevices(AppLogger? logger = null)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            Type? enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType is null)
            {
                logger?.Warning("WasapiCapture", "Failed to resolve CLSID_MMDeviceEnumerator while enumerating input devices.");
                return [];
            }

            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

            string? defaultDeviceId = null;
            IMMDevice? defaultDevice = null;
            try
            {
                int defHr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eConsole, out defaultDevice);
                if (defHr >= 0 && defaultDevice is not null && defaultDevice.GetId(out string defId) >= 0)
                {
                    defaultDeviceId = defId;
                }
            }
            finally
            {
                ReleaseComQuietly(defaultDevice);
            }

            int enumHr = enumerator.EnumAudioEndpoints(
                EDataFlow.eCapture,
                AudioDeviceRoutingPolicy.DeviceStateActive,
                out collection);
            if (enumHr < 0 || collection is null)
            {
                logger?.Warning("WasapiCapture", $"EnumAudioEndpoints failed (HRESULT=0x{enumHr:X8}).");
                return [];
            }

            int countHr = collection.GetCount(out uint count);
            if (countHr < 0 || count == 0)
            {
                return [];
            }

            var devices = new List<AudioInputDeviceInfo>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                try
                {
                    if (collection.Item(i, out dev) < 0 || dev is null)
                    {
                        continue;
                    }

                    if (dev.GetId(out string devId) < 0 || string.IsNullOrWhiteSpace(devId))
                    {
                        continue;
                    }

                    string friendlyName = TryReadFriendlyName(dev) ?? devId;
                    bool isDefault = !string.IsNullOrEmpty(defaultDeviceId) &&
                                     string.Equals(devId, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
                    devices.Add(new AudioInputDeviceInfo(devId, friendlyName, isDefault));
                }
                finally
                {
                    ReleaseComQuietly(dev);
                }
            }

            devices.Sort(static (a, b) =>
            {
                int cmp = StringComparer.CurrentCultureIgnoreCase.Compare(a.FriendlyName, b.FriendlyName);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
            });
            return devices;
        }
        catch (Exception ex)
        {
            logger?.Warning("WasapiCapture", $"Failed to enumerate active audio input devices ({ex.GetType().Name}).");
            return [];
        }
        finally
        {
            ReleaseComQuietly(collection);
            ReleaseComQuietly(enumerator);
        }
    }

    public void Start()
    {
        if (_captureThread is not null)
        {
            return;
        }

        _stopEvent = new SafeWaitHandle(Win32.CreateEventW(IntPtr.Zero, true, false, null), ownsHandle: true);
        _audioEvent = new SafeWaitHandle(Win32.CreateEventW(IntPtr.Zero, false, false, null), ownsHandle: true);
        _deviceChangeEvent = new SafeWaitHandle(Win32.CreateEventW(IntPtr.Zero, false, false, null), ownsHandle: true);
        _controlEvent = new SafeWaitHandle(Win32.CreateEventW(IntPtr.Zero, false, false, null), ownsHandle: true);

        if (_stopEvent.IsInvalid || _audioEvent.IsInvalid ||
            _deviceChangeEvent.IsInvalid || _controlEvent.IsInvalid)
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
            ClearStagedPacketsLocked();
            _armedResamplerStartHns = 0;
            if (!_isRecording)
            {
                ResetResamplerTrackingLocked();
            }
        }
    }

    internal int StagedPacketCount
    {
        get { lock (_sessionLock) return _stagedPackets.Count; }
    }

    internal void SetActiveResamplerForTesting(AudioResampler? resampler)
    {
        lock (_sessionLock)
        {
            _activeResampler = resampler;
            ResetResamplerTrackingLocked();
        }
    }

    internal Task<AudioFinishResult> StartPendingFinishForTesting(uint taskId, long endHns)
    {
        var tcs = new TaskCompletionSource<AudioFinishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sessionLock)
        {
            if (!_isRecording || _activeTaskId != taskId)
            {
                return Task.FromResult(new AudioFinishResult(0, 0, false));
            }

            _pendingFinishTaskId = taskId;
            _pendingFinishEndHns = endHns;
            _pendingFinishTcs = tcs;
        }
        return tcs.Task;
    }

    private void ClearStagedPacketsLocked()
    {
        _stagedPackets.Clear();
        _stagedSampleCount = 0;
        _stagedLastPacketEndHns = 0;
    }

    private void TryAddStagedPacketLocked(
        float[] samples,
        int count,
        long startHns,
        bool isSilent,
        bool tsValid,
        long packetEndHns)
    {
        if (count <= 0)
        {
            return;
        }

        if (_stagedPackets.Count < MaxStagedPackets && _stagedSampleCount + count <= MaxStagedSamples)
        {
            _stagedPackets.Add(new StagedPacket(samples, count, startHns, isSilent, tsValid));
            _stagedSampleCount += count;
            if (packetEndHns > _stagedLastPacketEndHns)
            {
                _stagedLastPacketEndHns = packetEndHns;
            }
        }
    }

    private void StageDuringPendingFinishLocked(
        long nextArmedStart,
        float[] samples,
        int count,
        long startHns,
        bool isSilent,
        bool tsValid,
        long packetEndHns)
    {
        if (_armedResamplerStartHns != nextArmedStart)
        {
            ClearStagedPacketsLocked();
            _armedResamplerStartHns = nextArmedStart;
        }

        TryAddStagedPacketLocked(samples, count, startHns, isSilent, tsValid, packetEndHns);
    }

    private void ResetResamplerTrackingLocked(AudioResampler? extraResampler = null, bool preserveArmedStart = false)
    {
        _activeResampler?.Reset();
        if (extraResampler is not null && !ReferenceEquals(extraResampler, _activeResampler))
        {
            extraResampler.Reset();
        }

        _resamplerNeedsReset = true;
        _resampledTimestampInitialized = false;
        _resamplerActiveForArmedWindow = false;
        if (!preserveArmedStart)
        {
            _armedResamplerStartHns = 0;
            _stagedLastPacketEndHns = 0;
        }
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
                    ResetResamplerTrackingLocked();
                }
            }

            _sessionGeneration++;
            _activeTaskId = taskId;
            _sessionBuffer.BeginSession(taskId, startHns);

            bool continuingStagedResampler = _resamplerActiveForArmedWindow;
            _resamplerActiveForArmedWindow = false;
            _armedResamplerStartHns = 0;
            if (!continuingStagedResampler)
            {
                _resamplerNeedsReset = true;
                _resampledTimestampInitialized = false;
            }

            _lastPacketEndHns = _stagedLastPacketEndHns;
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
                ClearStagedPacketsLocked();
            }
            else
            {
                _stagedLastPacketEndHns = 0;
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
            ClearStagedPacketsLocked();
            _isRecording = false;
            _activeTaskId = 0;
            _sessionGeneration++;
            _pendingFinishEndHns = null;
            _pendingFinishTaskId = 0;
            abandonedTcs = _pendingFinishTcs;
            _pendingFinishTcs = null;
            ResetResamplerTrackingLocked();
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
            ClearStagedPacketsLocked();
            _isRecording = false;
            _activeTaskId = 0;
            _sessionGeneration++;
            _pendingFinishEndHns = null;
            _pendingFinishTaskId = 0;
            abandonedTcs = _pendingFinishTcs;
            _pendingFinishTcs = null;
            ResetResamplerTrackingLocked();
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
        SafeWaitHandle? controlEvent = Volatile.Read(ref _controlEvent);

        lock (_sessionLock)
        {
            // Clear only an armed hint from on or before KeyUp; preserve a rapid re-press armed after endHns.
            long curArmed = Volatile.Read(ref _armedStartHns);
            if (curArmed > 0L && curArmed <= endHns)
            {
                Interlocked.CompareExchange(ref _armedStartHns, 0, curArmed);
            }

            if (!_isRecording || _activeTaskId != taskId)
            {
                return Task.FromResult(new AudioFinishResult(0, 0, false));
            }

            if (!IsCaptureOpen || controlEvent is null || controlEvent.IsClosed || controlEvent.IsInvalid)
            {
                AudioFinishResult immediate = FinalizeCurrentSessionLocked();
                return Task.FromResult(immediate);
            }

            expectedGen = _sessionGeneration;
            _pendingFinishTaskId = taskId;
            _pendingFinishEndHns = endHns;
            _pendingFinishTcs = tcs;
        }

        SignalEvent(controlEvent);

        // Safety timeout (~75ms) ensures KeyUp never stalls if audio hardware stopped signaling.
        _ = Task.Delay(FinishSafetyTimeoutMs).ContinueWith(_ =>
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
        long nextArmedStart = Volatile.Read(ref _armedStartHns);

        // Drain resampler lookahead tail before flushing session buffer (serialized under _sessionLock).
        if (_activeResampler is not null && !_activeResampler.IsPassthrough && !_resamplerNeedsReset)
        {
            float[] tail = _activeResampler.Flush();
            if (tail.Length > 0)
            {
                long tailStart = _resampledTimestampInitialized ? _resampledOutputStartHns : 0L;
                long tailEndHns = _resampledTimestampInitialized
                    ? tailStart + (long)tail.Length * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate
                    : 0L;
                _sessionBuffer.PushPacket(
                    tail,
                    tail.Length,
                    tailStart,
                    isSilent: false,
                    timestampValid: _resampledTimestampInitialized,
                    _onAudioChunk,
                    _pendingFinishEndHns);

                if (nextArmedStart > 0L && (!_resampledTimestampInitialized || tailEndHns > nextArmedStart))
                {
                    StageDuringPendingFinishLocked(
                        nextArmedStart,
                        tail,
                        tail.Length,
                        tailStart,
                        isSilent: false,
                        tsValid: _resampledTimestampInitialized,
                        tailEndHns);
                }
            }
        }

        AudioFinishResult result = _sessionBuffer.FinishSession(_onAudioChunk);
        _isRecording = false;
        _activeTaskId = 0;
        _pendingFinishTaskId = 0;
        _pendingFinishEndHns = null;
        _pendingFinishTcs = null;
        _sessionGeneration++;
        ResetResamplerTrackingLocked(preserveArmedStart: nextArmedStart > 0L);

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
        SafeWaitHandle? stopWaitHandle = Volatile.Read(ref _stopEvent);
        SafeWaitHandle? audioWaitHandle = Volatile.Read(ref _audioEvent);
        SafeWaitHandle? deviceChangeWaitHandle = Volatile.Read(ref _deviceChangeEvent);
        SafeWaitHandle? controlWaitHandle = Volatile.Read(ref _controlEvent);

        bool stopRef = false;
        bool audioRef = false;
        bool deviceChangeRef = false;
        bool controlRef = false;

        try
        {
            if (stopWaitHandle is null || audioWaitHandle is null ||
                deviceChangeWaitHandle is null || controlWaitHandle is null)
            {
                return;
            }

            stopWaitHandle.DangerousAddRef(ref stopRef);
            audioWaitHandle.DangerousAddRef(ref audioRef);
            deviceChangeWaitHandle.DangerousAddRef(ref deviceChangeRef);
            controlWaitHandle.DangerousAddRef(ref controlRef);

            IntPtr stopHandle = stopWaitHandle.DangerousGetHandle();
            IntPtr audioHandle = audioWaitHandle.DangerousGetHandle();
            IntPtr deviceChangeHandle = deviceChangeWaitHandle.DangerousGetHandle();
            IntPtr controlHandle = controlWaitHandle.DangerousGetHandle();

            Type? enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType is null)
            {
                _logger.Error("WasapiCapture", "Failed to resolve CLSID_MMDeviceEnumerator.");
                return;
            }

            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            notificationClient = new DeviceNotificationClient(
                () => Volatile.Read(ref _activeDeviceId),
                () => Volatile.Read(ref _preferredDeviceId),
                () => IsCaptureOpen,
                () => IsUsingFallbackDefault,
                reasonFlag =>
                {
                    Interlocked.Or(ref _deviceChangeReasonFlags, reasonFlag);
                    SignalEvent(Volatile.Read(ref _deviceChangeEvent));
                });

            int regHr = enumerator.RegisterEndpointNotificationCallback(notificationClient);
            if (regHr < 0)
            {
                _logger.Warning("WasapiCapture", $"RegisterEndpointNotificationCallback returned 0x{regHr:X8}.");
            }

            int retryBackoffMs = 500;
            while (!IsStopSignaled(stopHandle))
            {
                LogPendingDeviceChangeReasons();
                bool shouldRetryImmediately = RunSingleCaptureSession(
                    enumerator,
                    stopHandle,
                    audioHandle,
                    deviceChangeHandle,
                    controlHandle,
                    ref retryBackoffMs);
                if (IsStopSignaled(stopHandle))
                {
                    break;
                }

                if (!shouldRetryImmediately)
                {
                    uint waitRc = Win32.WaitForMultipleObjects(
                        2, [stopHandle, deviceChangeHandle], false, (uint)retryBackoffMs);
                    if (waitRc == Win32.WAIT_OBJECT_0 || waitRc == Win32.WAIT_FAILED)
                    {
                        break;
                    }
                    retryBackoffMs = waitRc == Win32.WAIT_OBJECT_0 + 1
                        ? 500
                        : Math.Min(3000, retryBackoffMs * 2);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Disposed before capture thread could pin synchronization handles.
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
            ReleaseComQuietly(enumerator);

            if (controlRef) controlWaitHandle!.DangerousRelease();
            if (deviceChangeRef) deviceChangeWaitHandle!.DangerousRelease();
            if (audioRef) audioWaitHandle!.DangerousRelease();
            if (stopRef) stopWaitHandle!.DangerousRelease();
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

    private bool RunSingleCaptureSession(
        IMMDeviceEnumerator enumerator,
        IntPtr stopHandle,
        IntPtr audioHandle,
        IntPtr deviceChangeHandle,
        IntPtr controlHandle,
        ref int retryBackoffMs)
    {
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        AudioResampler? resampler = null;
        bool autoConvert = false;

        try
        {
            string preferredId = Volatile.Read(ref _preferredDeviceId);

            PreferredDeviceLookup<IMMDevice> TryGetPreferred(string targetId)
            {
                int prefHr = enumerator.GetDevice(targetId, out IMMDevice? prefDevice);
                if (prefHr < 0 || prefDevice is null)
                {
                    return new PreferredDeviceLookup<IMMDevice>(null, null, $"GetDevice failed (HRESULT=0x{prefHr:X8})");
                }

                int stateHr = prefDevice.GetState(out uint state);
                if (stateHr < 0)
                {
                    return new PreferredDeviceLookup<IMMDevice>(prefDevice, null, $"GetState failed (HRESULT=0x{stateHr:X8})");
                }

                if (state != AudioDeviceRoutingPolicy.DeviceStateActive)
                {
                    return new PreferredDeviceLookup<IMMDevice>(prefDevice, null, $"device is not active (state=0x{state:X8})");
                }

                string resolvedId = prefDevice.GetId(out string fetchedId) >= 0 && !string.IsNullOrWhiteSpace(fetchedId)
                    ? fetchedId
                    : targetId;
                return new PreferredDeviceLookup<IMMDevice>(prefDevice, resolvedId, UnavailableReason: null);
            }

            DefaultDeviceLookup<IMMDevice> TryGetDefault()
            {
                int defHr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, ERole.eConsole, out IMMDevice? defDevice);
                if (defHr < 0 || defDevice is null)
                {
                    if (defHr == E_NOTFOUND)
                    {
                        _logger.Warning("WasapiCapture", "No default audio capture device is currently available.");
                    }
                    else
                    {
                        _logger.Warning("WasapiCapture", $"GetDefaultAudioEndpoint failed (HRESULT=0x{defHr:X8}).");
                    }
                    return default;
                }

                string? defId = defDevice.GetId(out string fetchedId) >= 0 ? fetchedId : null;
                return new DefaultDeviceLookup<IMMDevice>(defDevice, defId);
            }

            bool TryOpenDevice(IMMDevice candidate)
            {
                IAudioClient? candidateAudioClient = null;
                IAudioCaptureClient? candidateCaptureClient = null;
                try
                {
                    if (!InitializeAudioClient(candidate, out candidateAudioClient, out AudioResampler? candidateResampler, out bool candidateAutoConvert))
                    {
                        return false;
                    }

                    int setHr = candidateAudioClient!.SetEventHandle(audioHandle);
                    if (setHr < 0)
                    {
                        _logger.Warning("WasapiCapture", $"IAudioClient.SetEventHandle failed (HRESULT=0x{setHr:X8}).");
                        return false;
                    }

                    Guid iidCapture = IID_IAudioCaptureClient;
                    int svcHr = candidateAudioClient.GetService(ref iidCapture, out object capObj);
                    if (svcHr < 0 || capObj is not IAudioCaptureClient acc)
                    {
                        _logger.Warning("WasapiCapture", $"IAudioClient.GetService(IAudioCaptureClient) failed (HRESULT=0x{svcHr:X8}).");
                        return false;
                    }
                    candidateCaptureClient = acc;

                    int startHr = candidateAudioClient.Start();
                    if (startHr < 0)
                    {
                        _logger.Warning("WasapiCapture", $"IAudioClient.Start failed (HRESULT=0x{startHr:X8}).");
                        return false;
                    }

                    audioClient = candidateAudioClient;
                    captureClient = candidateCaptureClient;
                    resampler = candidateResampler;
                    autoConvert = candidateAutoConvert;
                    candidateAudioClient = null;
                    candidateCaptureClient = null;
                    return true;
                }
                finally
                {
                    ReleaseComQuietly(candidateCaptureClient);
                    ReleaseComQuietly(candidateAudioClient);
                }
            }

            EndpointOpenResult<IMMDevice> openResult = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
                preferredId,
                TryGetPreferred,
                TryGetDefault,
                TryOpenDevice,
                ReleaseComQuietly);

            device = openResult.Device;
            if (openResult.Outcome == EndpointSelectionOutcome.Unavailable || device is null || audioClient is null || captureClient is null)
            {
                if (!string.IsNullOrEmpty(preferredId) && !string.IsNullOrEmpty(openResult.PreferredFailureReason))
                {
                    _logger.Warning(
                        "WasapiCapture",
                        $"Preferred audio input device '{preferredId}' is unavailable ({openResult.PreferredFailureReason}); System Default fallback also unavailable.");
                }
                return false;
            }

            if (openResult.Outcome == EndpointSelectionOutcome.OpenedFallbackSystemDefault)
            {
                _logger.Warning(
                    "WasapiCapture",
                    $"Preferred audio input device '{preferredId}' is unavailable ({openResult.PreferredFailureReason}); falling back to System Default.");
            }

            string friendlyName = TryReadFriendlyName(device) ?? openResult.DeviceId ?? "unknown";

            lock (_sessionLock)
            {
                _activeResampler = resampler;
                ResetResamplerTrackingLocked();
            }

            IsUsingAutoConvert = autoConvert;
            Volatile.Write(ref _activeDeviceId, openResult.DeviceId);
            Volatile.Write(ref _isUsingFallbackDefault, openResult.IsUsingFallbackDefault);
            Interlocked.Increment(ref _captureSessionCount);
            SetCaptureOpen(true);
            retryBackoffMs = 500;

            string routingMode = openResult.Outcome switch
            {
                EndpointSelectionOutcome.OpenedPreferred => "pinned",
                EndpointSelectionOutcome.OpenedFallbackSystemDefault => "fallback System Default",
                _ => "System Default",
            };
            _logger.Info(
                "WasapiCapture",
                autoConvert
                    ? $"WASAPI capture opened [{routingMode}] '{friendlyName}' (16kHz Mono float32 via AUTOCONVERTPCM)."
                    : $"WASAPI capture opened [{routingMode}] '{friendlyName}' (device mix {resampler!.InputFormat.SampleRate}Hz/{resampler.InputFormat.Channels}ch/{resampler.InputFormat.Encoding} + resampler).");

            IntPtr[] waitHandles = [stopHandle, deviceChangeHandle, audioHandle, controlHandle];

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
            Volatile.Write(ref _isUsingFallbackDefault, false);
            lock (_sessionLock)
            {
                _activeResampler = null;
                ResetResamplerTrackingLocked();
            }
            if (audioClient is not null)
            {
                try { audioClient.Stop(); } catch { }
            }
            ReleaseComQuietly(captureClient);
            ReleaseComQuietly(audioClient);
            ReleaseComQuietly(device);
        }
    }

    private static string? TryReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? propertyStore = null;
        try
        {
            int hr = device.OpenPropertyStore(STGM_READ, out propertyStore);
            if (hr < 0 || propertyStore is null)
            {
                return null;
            }

            PropertyKey key = PKEY_Device_FriendlyName;
            Win32.PROPVARIANT pv = default;
            try
            {
                hr = propertyStore.GetValue(ref key, out pv);
                if (hr >= 0 && pv.vt == VT_LPWSTR && pv.pwszVal != IntPtr.Zero)
                {
                    string? name = Marshal.PtrToStringUni(pv.pwszVal);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name.Trim();
                    }
                }
            }
            finally
            {
                _ = Win32.PropVariantClear(ref pv);
            }
        }
        catch
        {
            // Fall back to device ID when friendly name property cannot be read.
        }
        finally
        {
            ReleaseComQuietly(propertyStore);
        }

        return null;
    }

    private static void ReleaseComQuietly(object? comObject)
    {
        if (comObject is not null)
        {
            try { Marshal.ReleaseComObject(comObject); } catch { }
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

        bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
        bool tsValid = (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) == 0 && qpcPosition > 0;
        long packetStartHns = tsValid ? unchecked((long)qpcPosition) : 0L;
        int sourceRate = resampler?.InputFormat.SampleRate ?? AudioSessionBuffer.TargetSampleRate;
        long packetEndHns = tsValid
            ? packetStartHns + (long)numFrames * QpcClock.TicksPerSecond / sourceRate
            : 0L;

        // Serialize packet processing and all AudioResampler calls under _sessionLock so
        // ProcessRaw/ProcessSilence/Reset never race with FinalizeCurrentSessionLocked().Flush().
        lock (_sessionLock)
        {
            if (!_isRecording)
            {
                long armedStart = Volatile.Read(ref _armedStartHns);
                if (armedStart == 0L)
                {
                    // Idle path: release immediately with zero copying and zero allocations.
                    Interlocked.Increment(ref _idlePacketsDrained);
                    return;
                }

                long now = QpcClock.GetTimestampHns();
                if (now - armedStart > ArmedStagingWindowHns)
                {
                    if (Interlocked.CompareExchange(ref _armedStartHns, 0, armedStart) == armedStart)
                    {
                        ClearStagedPacketsLocked();
                        ResetResamplerTrackingLocked(resampler);
                    }
                    return;
                }

                if (tsValid && packetEndHns <= armedStart)
                {
                    return;
                }

                StageArmedPacketLocked(
                    dataPtr,
                    numFrames,
                    packetStartHns,
                    packetEndHns,
                    isSilent,
                    tsValid,
                    armedStart,
                    resampler);
                return;
            }

            ProcessRecordingPacketLocked(
                dataPtr,
                numFrames,
                packetStartHns,
                packetEndHns,
                isSilent,
                tsValid,
                resampler);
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
        if (numFrames <= 0)
        {
            return;
        }

        lock (_sessionLock)
        {
            if (_isRecording)
            {
                ProcessRecordingPacketLocked(
                    dataPtr,
                    numFrames,
                    packetStartHns,
                    packetEndHns,
                    isSilent,
                    tsValid,
                    resampler);
                return;
            }

            long armedStart = Volatile.Read(ref _armedStartHns);
            if (armedStart == 0L)
            {
                return;
            }

            StageArmedPacketLocked(
                dataPtr,
                numFrames,
                packetStartHns,
                packetEndHns,
                isSilent,
                tsValid,
                armedStart,
                resampler);
        }
    }

    private unsafe void StageArmedPacketLocked(
        IntPtr dataPtr,
        int numFrames,
        long packetStartHns,
        long packetEndHns,
        bool isSilent,
        bool tsValid,
        long armedStart,
        AudioResampler? resampler)
    {
        bool isNewArmedWindow = _armedResamplerStartHns != armedStart;
        if (isNewArmedWindow)
        {
            ClearStagedPacketsLocked();
            _armedResamplerStartHns = armedStart;
        }

        if (resampler is not null && (_resamplerNeedsReset || isNewArmedWindow))
        {
            resampler.Reset();
            _resamplerNeedsReset = false;
            _resampledTimestampInitialized = false;
            _resamplerActiveForArmedWindow = false;
        }

        float[] samples;
        int count;
        long stagedStartHns;
        bool stagedTsValid;

        if (resampler is null)
        {
            count = numFrames;
            samples = isSilent ? [] : new ReadOnlySpan<float>((void*)dataPtr, numFrames).ToArray();
            stagedStartHns = packetStartHns;
            stagedTsValid = tsValid;
        }
        else
        {
            if (tsValid && !_resampledTimestampInitialized)
            {
                _resampledOutputStartHns = packetStartHns;
                _resampledTimestampInitialized = true;
            }

            samples = isSilent ? resampler.ProcessSilence(numFrames) : resampler.ProcessRaw(dataPtr, numFrames);
            _resamplerActiveForArmedWindow = true;
            count = samples.Length;
            isSilent = false;
            stagedTsValid = _resampledTimestampInitialized;
            stagedStartHns = stagedTsValid ? _resampledOutputStartHns : 0L;

            if (count > 0 && _resampledTimestampInitialized)
            {
                long outDurationHns = (long)count * QpcClock.TicksPerSecond / AudioSessionBuffer.TargetSampleRate;
                _resampledOutputStartHns += outDurationHns;
            }
        }

        TryAddStagedPacketLocked(samples, count, stagedStartHns, isSilent, stagedTsValid, packetEndHns);
    }

    private unsafe void ProcessRecordingPacketLocked(
        IntPtr dataPtr,
        int numFrames,
        long packetStartHns,
        long packetEndHns,
        bool isSilent,
        bool tsValid,
        AudioResampler? resampler)
    {
        long nextArmedStart = _pendingFinishTcs is not null ? Volatile.Read(ref _armedStartHns) : 0L;
        bool stageForNextArmed = nextArmedStart > 0L && (!tsValid || packetEndHns > nextArmedStart);

        if (resampler is null)
        {
            ReadOnlySpan<float> span = isSilent
                ? ReadOnlySpan<float>.Empty
                : new ReadOnlySpan<float>((void*)dataPtr, numFrames);

            _sessionBuffer.PushPacket(
                span,
                numFrames,
                packetStartHns,
                isSilent,
                tsValid,
                _onAudioChunk,
                _pendingFinishEndHns);

            if (stageForNextArmed)
            {
                float[] copy = isSilent ? [] : span.ToArray();
                StageDuringPendingFinishLocked(
                    nextArmedStart,
                    copy,
                    numFrames,
                    packetStartHns,
                    isSilent,
                    tsValid,
                    packetEndHns);
            }

            if (packetEndHns > _lastPacketEndHns)
            {
                _lastPacketEndHns = packetEndHns;
            }
            return;
        }

        if (_resamplerNeedsReset)
        {
            resampler.Reset();
            _resamplerNeedsReset = false;
            _resampledTimestampInitialized = false;
        }

        if (tsValid && !_resampledTimestampInitialized)
        {
            _resampledOutputStartHns = packetStartHns;
            _resampledTimestampInitialized = true;
        }

        // Route both speech and silent frames through the stateful resampler so filter history
        // and output sample timestamps remain strictly continuous.
        float[] resampled = isSilent
            ? resampler.ProcessSilence(numFrames)
            : resampler.ProcessRaw(dataPtr, numFrames);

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

            if (stageForNextArmed)
            {
                StageDuringPendingFinishLocked(
                    nextArmedStart,
                    resampled,
                    resampled.Length,
                    outStartHns,
                    isSilent: false,
                    tsValid: _resampledTimestampInitialized,
                    packetEndHns);
            }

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

    internal void CompletePendingFinishIfReady(long? nowHnsOverride = null)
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
            long now = nowHnsOverride ?? QpcClock.GetTimestampHns();
            if (_lastPacketEndHns >= endHns || now >= endHns + FinishDrainGraceHns)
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

    private static bool IsStopSignaled(IntPtr stopHandle)
    {
        return stopHandle == IntPtr.Zero || Win32.WaitForSingleObject(stopHandle, 0) == Win32.WAIT_OBJECT_0;
    }

    private static void SignalEvent(SafeWaitHandle? handle)
    {
        if (handle is null || handle.IsClosed || handle.IsInvalid)
        {
            return;
        }

        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            if (addedRef)
            {
                Win32.SetEvent(handle.DangerousGetHandle());
            }
        }
        catch (ObjectDisposedException)
        {
            // Handle was disposed concurrently during shutdown.
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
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

        SignalEvent(Volatile.Read(ref _stopEvent));

        if (_captureThread is not null && _captureThread.IsAlive)
        {
            _captureThread.Join(1500);
        }

        // SafeWaitHandle defers CloseHandle until all DangerousAddRef holders release,
        // so disposing here is safe even if the capture thread or a COM callback is unwinding.
        CloseAllEvents();
    }

    private void CloseAllEvents()
    {
        CloseEvent(ref _stopEvent);
        CloseEvent(ref _audioEvent);
        CloseEvent(ref _deviceChangeEvent);
        CloseEvent(ref _controlEvent);
    }

    private static void CloseEvent(ref SafeWaitHandle? handle)
    {
        SafeWaitHandle? h = Interlocked.Exchange(ref handle, null);
        h?.Dispose();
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
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PropertyKey pkey);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out Win32.PROPVARIANT pv);

        [PreserveSig]
        int SetValue(ref PropertyKey key, ref Win32.PROPVARIANT propvar);

        [PreserveSig]
        int Commit();
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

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
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);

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
        private readonly Func<string> _getPreferredDeviceId;
        private readonly Func<bool> _isCaptureOpen;
        private readonly Func<bool> _isUsingFallbackDefault;
        private readonly Action<int> _onCaptureDeviceChanged;

        public DeviceNotificationClient(
            Func<string?> getActiveDeviceId,
            Func<string> getPreferredDeviceId,
            Func<bool> isCaptureOpen,
            Func<bool> isUsingFallbackDefault,
            Action<int> onCaptureDeviceChanged)
        {
            _getActiveDeviceId = getActiveDeviceId;
            _getPreferredDeviceId = getPreferredDeviceId;
            _isCaptureOpen = isCaptureOpen;
            _isUsingFallbackDefault = isUsingFallbackDefault;
            _onCaptureDeviceChanged = onCaptureDeviceChanged;
        }

        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            if (AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
                    _isCaptureOpen(),
                    _getActiveDeviceId(),
                    _getPreferredDeviceId(),
                    pwstrDeviceId,
                    dwNewState))
            {
                _onCaptureDeviceChanged(DeviceChangeReasonStateChanged);
            }
            return S_OK;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            if (AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceAdded(
                    _isCaptureOpen(),
                    _getActiveDeviceId(),
                    _getPreferredDeviceId(),
                    pwstrDeviceId))
            {
                _onCaptureDeviceChanged(DeviceChangeReasonDeviceAdded);
            }
            return S_OK;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            if (AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceRemoved(
                    _isCaptureOpen(),
                    _getActiveDeviceId(),
                    pwstrDeviceId))
            {
                _onCaptureDeviceChanged(DeviceChangeReasonDeviceRemoved);
            }
            return S_OK;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            bool isCaptureConsoleFlow = flow == EDataFlow.eCapture && role == ERole.eConsole;
            if (AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
                    _isCaptureOpen(),
                    _getPreferredDeviceId(),
                    _isUsingFallbackDefault(),
                    isCaptureConsoleFlow))
            {
                _onCaptureDeviceChanged(DeviceChangeReasonDefaultChanged);
            }
            return S_OK;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            return S_OK;
        }
    }
}
