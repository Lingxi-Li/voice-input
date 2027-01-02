namespace VoiceInput.Audio;

internal enum EndpointSelectionOutcome
{
    OpenedSystemDefault,
    OpenedPreferred,
    OpenedFallbackSystemDefault,
    Unavailable,
}

internal readonly record struct EndpointOpenResult<TDevice>(
    EndpointSelectionOutcome Outcome,
    TDevice? Device,
    string? DeviceId,
    bool IsUsingFallbackDefault,
    string? PreferredFailureReason);

internal readonly record struct PreferredDeviceLookup<TDevice>(
    TDevice? Device,
    string? DeviceId,
    string? UnavailableReason);

internal readonly record struct DefaultDeviceLookup<TDevice>(
    TDevice? Device,
    string? DeviceId);

/// <summary>
/// Pure endpoint routing and hot-plug notification decisions for <see cref="WasapiAudioCapture"/>.
/// </summary>
internal static class AudioDeviceRoutingPolicy
{
    public const uint DeviceStateActive = 0x00000001;

    public static string NormalizeDeviceId(string? deviceId)
    {
        return string.IsNullOrWhiteSpace(deviceId) ? string.Empty : deviceId.Trim();
    }

    public static bool ShouldSignalPreferredDeviceChange(
        string previousPreferredId,
        string newPreferredId,
        bool isCaptureOpen,
        bool isUsingFallbackDefault)
    {
        if (!string.Equals(previousPreferredId, newPreferredId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !isCaptureOpen || isUsingFallbackDefault;
    }

    public static bool ShouldReinitializeOnDeviceStateChanged(
        bool isCaptureOpen,
        string? activeDeviceId,
        string preferredDeviceId,
        string? changedDeviceId,
        uint newState)
    {
        if (!isCaptureOpen)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(activeDeviceId) &&
            string.Equals(changedDeviceId, activeDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(preferredDeviceId) &&
            newState == DeviceStateActive &&
            string.Equals(changedDeviceId, preferredDeviceId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(activeDeviceId, preferredDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool ShouldReinitializeOnDeviceAdded(
        bool isCaptureOpen,
        string? activeDeviceId,
        string preferredDeviceId,
        string? addedDeviceId)
    {
        if (!isCaptureOpen)
        {
            return true;
        }

        return !string.IsNullOrEmpty(preferredDeviceId) &&
               string.Equals(addedDeviceId, preferredDeviceId, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(activeDeviceId, preferredDeviceId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldReinitializeOnDeviceRemoved(
        bool isCaptureOpen,
        string? activeDeviceId,
        string? removedDeviceId)
    {
        if (!isCaptureOpen)
        {
            return true;
        }

        return !string.IsNullOrEmpty(activeDeviceId) &&
               string.Equals(removedDeviceId, activeDeviceId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldReinitializeOnDefaultDeviceChanged(
        bool isCaptureOpen,
        string preferredDeviceId,
        bool isUsingFallbackDefault,
        bool isCaptureConsoleFlow)
    {
        if (!isCaptureConsoleFlow)
        {
            return false;
        }

        return !isCaptureOpen ||
               string.IsNullOrEmpty(preferredDeviceId) ||
               isUsingFallbackDefault;
    }

    /// <summary>
    /// Selects and opens the capture endpoint:
    /// - Empty <paramref name="preferredDeviceId"/> opens System Default directly.
    /// - Non-empty <paramref name="preferredDeviceId"/> attempts the pinned endpoint first and
    ///   deterministically releases any failed handle before falling back to System Default.
    /// </summary>
    public static EndpointOpenResult<TDevice> SelectAndOpenEndpoint<TDevice>(
        string preferredDeviceId,
        Func<string, PreferredDeviceLookup<TDevice>> tryGetPreferred,
        Func<DefaultDeviceLookup<TDevice>> tryGetDefault,
        Func<TDevice, bool> tryOpen,
        Action<TDevice> releaseDevice)
        where TDevice : class
    {
        string normalizedPreferred = NormalizeDeviceId(preferredDeviceId);
        string? preferredFailureReason = null;

        if (!string.IsNullOrEmpty(normalizedPreferred))
        {
            PreferredDeviceLookup<TDevice> pref = tryGetPreferred(normalizedPreferred);
            if (pref.Device is not null && pref.UnavailableReason is null)
            {
                if (tryOpen(pref.Device))
                {
                    return new EndpointOpenResult<TDevice>(
                        EndpointSelectionOutcome.OpenedPreferred,
                        pref.Device,
                        pref.DeviceId ?? normalizedPreferred,
                        IsUsingFallbackDefault: false,
                        PreferredFailureReason: null);
                }

                releaseDevice(pref.Device);
                preferredFailureReason = "failed to initialize or start audio client";
            }
            else
            {
                if (pref.Device is not null)
                {
                    releaseDevice(pref.Device);
                }
                preferredFailureReason = pref.UnavailableReason ?? "device not found";
            }
        }

        DefaultDeviceLookup<TDevice> def = tryGetDefault();
        if (def.Device is null)
        {
            return new EndpointOpenResult<TDevice>(
                EndpointSelectionOutcome.Unavailable,
                Device: null,
                DeviceId: null,
                IsUsingFallbackDefault: false,
                PreferredFailureReason: preferredFailureReason);
        }

        if (!tryOpen(def.Device))
        {
            releaseDevice(def.Device);
            return new EndpointOpenResult<TDevice>(
                EndpointSelectionOutcome.Unavailable,
                Device: null,
                DeviceId: null,
                IsUsingFallbackDefault: false,
                PreferredFailureReason: preferredFailureReason);
        }

        if (string.IsNullOrEmpty(normalizedPreferred))
        {
            return new EndpointOpenResult<TDevice>(
                EndpointSelectionOutcome.OpenedSystemDefault,
                def.Device,
                def.DeviceId,
                IsUsingFallbackDefault: false,
                PreferredFailureReason: null);
        }

        bool isFallback = !string.Equals(def.DeviceId, normalizedPreferred, StringComparison.OrdinalIgnoreCase);
        return new EndpointOpenResult<TDevice>(
            isFallback ? EndpointSelectionOutcome.OpenedFallbackSystemDefault : EndpointSelectionOutcome.OpenedPreferred,
            def.Device,
            def.DeviceId,
            IsUsingFallbackDefault: isFallback,
            PreferredFailureReason: isFallback ? preferredFailureReason : null);
    }
}
