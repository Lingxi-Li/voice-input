using System.Text;
using System.Text.Json.Nodes;
using VoiceInput.Audio;
using Xunit;

namespace VoiceInput.Tests;

public sealed class AudioDeviceRoutingAndConfigTests
{
    private sealed class FakeDevice(string id)
    {
        public string Id { get; } = id;
        public int ReleaseCount { get; private set; }
        public void Release() => ReleaseCount++;
    }

    // =========================================================================
    // Pure Endpoint Selection & Fallback Tests
    // =========================================================================

    [Fact]
    public void SelectAndOpenEndpoint_SystemDefaultMode_OpensDefaultWithoutFallback()
    {
        var defaultDev = new FakeDevice("default-1");
        bool preferredQueried = false;

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "",
            tryGetPreferred: _ =>
            {
                preferredQueried = true;
                return default;
            },
            tryGetDefault: () => new DefaultDeviceLookup<FakeDevice>(defaultDev, defaultDev.Id),
            tryOpen: _ => true,
            releaseDevice: d => d.Release());

        Assert.False(preferredQueried);
        Assert.Equal(EndpointSelectionOutcome.OpenedSystemDefault, result.Outcome);
        Assert.Same(defaultDev, result.Device);
        Assert.Equal("default-1", result.DeviceId);
        Assert.False(result.IsUsingFallbackDefault);
        Assert.Equal(0, defaultDev.ReleaseCount);
    }

    [Fact]
    public void SelectAndOpenEndpoint_PinnedDeviceActiveAndOpens_SkipsDefaultAndNotFallback()
    {
        var preferredDev = new FakeDevice("usb-mic");
        bool defaultQueried = false;

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "  usb-mic  ",
            tryGetPreferred: id => new PreferredDeviceLookup<FakeDevice>(preferredDev, id, UnavailableReason: null),
            tryGetDefault: () =>
            {
                defaultQueried = true;
                return default;
            },
            tryOpen: d => ReferenceEquals(d, preferredDev),
            releaseDevice: d => d.Release());

        Assert.False(defaultQueried);
        Assert.Equal(EndpointSelectionOutcome.OpenedPreferred, result.Outcome);
        Assert.Same(preferredDev, result.Device);
        Assert.Equal("usb-mic", result.DeviceId);
        Assert.False(result.IsUsingFallbackDefault);
        Assert.Equal(0, preferredDev.ReleaseCount);
    }

    [Fact]
    public void SelectAndOpenEndpoint_PinnedDeviceMissing_FallsBackToSystemDefault()
    {
        var defaultDev = new FakeDevice("default-1");

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "missing-mic",
            tryGetPreferred: _ => new PreferredDeviceLookup<FakeDevice>(null, null, "not found"),
            tryGetDefault: () => new DefaultDeviceLookup<FakeDevice>(defaultDev, defaultDev.Id),
            tryOpen: _ => true,
            releaseDevice: d => d.Release());

        Assert.Equal(EndpointSelectionOutcome.OpenedFallbackSystemDefault, result.Outcome);
        Assert.Same(defaultDev, result.Device);
        Assert.Equal("default-1", result.DeviceId);
        Assert.True(result.IsUsingFallbackDefault);
        Assert.Equal("not found", result.PreferredFailureReason);
        Assert.Equal(0, defaultDev.ReleaseCount);
    }

    [Fact]
    public void SelectAndOpenEndpoint_PinnedDeviceInactive_ReleasesHandleAndFallsBackToSystemDefault()
    {
        var unpluggedDev = new FakeDevice("usb-mic");
        var defaultDev = new FakeDevice("default-1");

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "usb-mic",
            tryGetPreferred: _ => new PreferredDeviceLookup<FakeDevice>(unpluggedDev, null, "not active"),
            tryGetDefault: () => new DefaultDeviceLookup<FakeDevice>(defaultDev, defaultDev.Id),
            tryOpen: d => ReferenceEquals(d, defaultDev),
            releaseDevice: d => d.Release());

        Assert.Equal(1, unpluggedDev.ReleaseCount);
        Assert.Equal(EndpointSelectionOutcome.OpenedFallbackSystemDefault, result.Outcome);
        Assert.Same(defaultDev, result.Device);
        Assert.True(result.IsUsingFallbackDefault);
        Assert.Equal(0, defaultDev.ReleaseCount);
    }

    [Fact]
    public void SelectAndOpenEndpoint_PinnedDeviceOpenFails_ReleasesHandleAndFallsBackToSystemDefault()
    {
        var brokenPreferred = new FakeDevice("broken-mic");
        var defaultDev = new FakeDevice("default-1");

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "broken-mic",
            tryGetPreferred: id => new PreferredDeviceLookup<FakeDevice>(brokenPreferred, id, UnavailableReason: null),
            tryGetDefault: () => new DefaultDeviceLookup<FakeDevice>(defaultDev, defaultDev.Id),
            tryOpen: d => ReferenceEquals(d, defaultDev),
            releaseDevice: d => d.Release());

        Assert.Equal(1, brokenPreferred.ReleaseCount);
        Assert.Equal(EndpointSelectionOutcome.OpenedFallbackSystemDefault, result.Outcome);
        Assert.Same(defaultDev, result.Device);
        Assert.True(result.IsUsingFallbackDefault);
        Assert.Equal(0, defaultDev.ReleaseCount);
    }

    [Fact]
    public void SelectAndOpenEndpoint_BothPreferredAndDefaultFailToOpen_ReleasesAllAndReturnsUnavailable()
    {
        var brokenPreferred = new FakeDevice("broken-mic");
        var brokenDefault = new FakeDevice("broken-default");

        EndpointOpenResult<FakeDevice> result = AudioDeviceRoutingPolicy.SelectAndOpenEndpoint(
            preferredDeviceId: "broken-mic",
            tryGetPreferred: id => new PreferredDeviceLookup<FakeDevice>(brokenPreferred, id, UnavailableReason: null),
            tryGetDefault: () => new DefaultDeviceLookup<FakeDevice>(brokenDefault, brokenDefault.Id),
            tryOpen: _ => false,
            releaseDevice: d => d.Release());

        Assert.Equal(1, brokenPreferred.ReleaseCount);
        Assert.Equal(1, brokenDefault.ReleaseCount);
        Assert.Equal(EndpointSelectionOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Device);
        Assert.False(result.IsUsingFallbackDefault);
    }

    // =========================================================================
    // Event-Driven Notification Policy Tests
    // =========================================================================

    [Fact]
    public void DefaultDeviceChanged_IgnoredWhenPinnedDeviceIsActive_HonoredOnDefaultOrFallbackOrClosed()
    {
        // Pinned device active: Bluetooth headset or other default change must NOT disrupt capture.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
            isCaptureOpen: true,
            preferredDeviceId: "usb-mic",
            isUsingFallbackDefault: false,
            isCaptureConsoleFlow: true));

        // Non-capture/non-console role (e.g. speakers or communications) always ignored.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
            isCaptureOpen: true,
            preferredDeviceId: "",
            isUsingFallbackDefault: false,
            isCaptureConsoleFlow: false));

        // System Default mode follows default changes.
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
            isCaptureOpen: true,
            preferredDeviceId: "",
            isUsingFallbackDefault: false,
            isCaptureConsoleFlow: true));

        // Fallback default mode follows default changes.
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
            isCaptureOpen: true,
            preferredDeviceId: "offline-mic",
            isUsingFallbackDefault: true,
            isCaptureConsoleFlow: true));

        // Capture currently closed retries on any capture console default change.
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDefaultDeviceChanged(
            isCaptureOpen: false,
            preferredDeviceId: "offline-mic",
            isUsingFallbackDefault: false,
            isCaptureConsoleFlow: true));
    }

    [Fact]
    public void DeviceStateChanged_TriggersSwitchBackWhenPreferredReturnsActive_AndReinitOnActiveDeviceChange()
    {
        // Preferred mic comes back online while currently running on fallback default -> auto switch-back!
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
            isCaptureOpen: true,
            activeDeviceId: "default-1",
            preferredDeviceId: "USB-MIC",
            changedDeviceId: "usb-mic",
            newState: AudioDeviceRoutingPolicy.DeviceStateActive));

        // Preferred mic transitions to non-active while already on fallback -> ignore.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
            isCaptureOpen: true,
            activeDeviceId: "default-1",
            preferredDeviceId: "usb-mic",
            changedDeviceId: "usb-mic",
            newState: 0x00000008)); // DEVICE_STATE_UNPLUGGED

        // Active device unplugged -> reinit (triggers fallback).
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
            isCaptureOpen: true,
            activeDeviceId: "usb-mic",
            preferredDeviceId: "usb-mic",
            changedDeviceId: "USB-MIC",
            newState: 0x00000008));

        // Unrelated device changes state -> ignore.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
            isCaptureOpen: true,
            activeDeviceId: "usb-mic",
            preferredDeviceId: "usb-mic",
            changedDeviceId: "other-mic",
            newState: AudioDeviceRoutingPolicy.DeviceStateActive));

        // Capture closed -> always retry.
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceStateChanged(
            isCaptureOpen: false,
            activeDeviceId: null,
            preferredDeviceId: "usb-mic",
            changedDeviceId: "other-mic",
            newState: AudioDeviceRoutingPolicy.DeviceStateActive));
    }

    [Fact]
    public void DeviceAddedAndRemoved_TriggerSwitchBackAndDisconnectRecoveryCorrectly()
    {
        // Preferred mic re-added while running on fallback -> switch back!
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceAdded(
            isCaptureOpen: true,
            activeDeviceId: "default-1",
            preferredDeviceId: "usb-mic",
            addedDeviceId: "USB-MIC"));

        // Unrelated device added while open -> ignore.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceAdded(
            isCaptureOpen: true,
            activeDeviceId: "default-1",
            preferredDeviceId: "usb-mic",
            addedDeviceId: "webcam-mic"));

        // Active device removed -> reinit.
        Assert.True(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceRemoved(
            isCaptureOpen: true,
            activeDeviceId: "usb-mic",
            removedDeviceId: "USB-MIC"));

        // Unrelated device removed -> ignore.
        Assert.False(AudioDeviceRoutingPolicy.ShouldReinitializeOnDeviceRemoved(
            isCaptureOpen: true,
            activeDeviceId: "usb-mic",
            removedDeviceId: "webcam-mic"));
    }

    [Fact]
    public void ShouldSignalPreferredDeviceChange_AvoidsNoOpSignals_SignalsOnChangeOrFallbackOrClosed()
    {
        Assert.False(AudioDeviceRoutingPolicy.ShouldSignalPreferredDeviceChange(
            previousPreferredId: "usb-mic",
            newPreferredId: "USB-MIC",
            isCaptureOpen: true,
            isUsingFallbackDefault: false));

        Assert.True(AudioDeviceRoutingPolicy.ShouldSignalPreferredDeviceChange(
            previousPreferredId: "",
            newPreferredId: "usb-mic",
            isCaptureOpen: true,
            isUsingFallbackDefault: false));

        Assert.True(AudioDeviceRoutingPolicy.ShouldSignalPreferredDeviceChange(
            previousPreferredId: "usb-mic",
            newPreferredId: "usb-mic",
            isCaptureOpen: true,
            isUsingFallbackDefault: true));

        Assert.True(AudioDeviceRoutingPolicy.ShouldSignalPreferredDeviceChange(
            previousPreferredId: "",
            newPreferredId: "",
            isCaptureOpen: false,
            isUsingFallbackDefault: false));
    }

    // =========================================================================
    // AppConfig Audio Loading & Atomic Persistence Tests
    // =========================================================================

    [Fact]
    public void AppConfig_LoadAndSaveInputDeviceId_PreservesUnrelatedFieldsAndZeroAbsolutePaths()
    {
        string repoConfigPath = AppConfig.LocateConfigPath();
        AppConfig repoConfig = AppConfig.Load(repoConfigPath);
        Assert.Equal(string.Empty, repoConfig.Audio.InputDeviceId);

        string tempDir = Path.Combine(Path.GetTempPath(), $"vi_cfg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempConfigPath = Path.Combine(tempDir, "config.json");
        try
        {
            File.Copy(repoConfigPath, tempConfigPath);
            const string endpointId = "{0.0.1.00000000}.{11111111-2222-3333-4444-555555555555}";

            // Save padded endpoint ID -> trimmed and persisted atomically.
            AppConfig.SaveInputDeviceId(tempConfigPath, $"  {endpointId}  ");

            byte[] rawBytes = File.ReadAllBytes(tempConfigPath);
            // Verify UTF-8 without BOM.
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
            // Verify zero leftover temp files.
            Assert.Single(Directory.GetFiles(tempDir));

            string savedText = Encoding.UTF8.GetString(rawBytes);
            // Verify non-ASCII postprocess punctuation was preserved verbatim (not unicode-escaped).
            Assert.Contains("，。,.", savedText, StringComparison.Ordinal);

            AppConfig reloaded = AppConfig.Load(tempConfigPath);
            Assert.Equal(endpointId, reloaded.Audio.InputDeviceId);
            Assert.Equal(0.3, reloaded.Hotkey.HoldThresholdSec);
            Assert.Equal(LogLevel.Info, reloaded.Logging.Level);

            // Verify unrelated sections (model, segmentation, postprocess) remained intact and portable.
            JsonObject root = JsonNode.Parse(savedText)!.AsObject();
            Assert.Equal("models/Qwen3-ASR-1.7B", root["model"]!["dir"]!.GetValue<string>());
            Assert.Equal(60.0, root["segmentation"]!["seg_duration_sec"]!.GetValue<double>());
            Assert.Equal("config/hot.txt", root["postprocess"]!["hot_path"]!.GetValue<string>());
            Assert.False(Path.IsPathRooted(root["audio"]!["input_device_id"]!.GetValue<string>()));

            // Reset back to System Default ("").
            AppConfig.SaveInputDeviceId(tempConfigPath, null);
            Assert.Equal(string.Empty, AppConfig.Load(tempConfigPath).Audio.InputDeviceId);

            // Reject rooted filesystem paths.
            Assert.Throws<ArgumentException>(() => AppConfig.SaveInputDeviceId(tempConfigPath, @"C:\invalid\path"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppConfig_SaveInputDeviceId_CreatesMissingAudioSectionAndHandlesConcurrentWrites()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vi_cfg_missing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempConfigPath = Path.Combine(tempDir, "config.json");
        try
        {
            File.WriteAllText(tempConfigPath, """
            {
              "hotkey": {
                "hold_threshold_sec": 0.35
              },
              "logging": {
                "level": "INFO",
                "dir": "logs"
              }
            }
            """);

            Assert.Equal(string.Empty, AppConfig.Load(tempConfigPath).Audio.InputDeviceId);

            const string idA = "{0.0.1.00000000}.{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}";
            const string idB = "{0.0.1.00000000}.{bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb}";

            // Stress concurrent SaveInputDeviceId calls.
            Task[] writers = Enumerable.Range(0, 16)
                .Select(i => Task.Run(() => AppConfig.SaveInputDeviceId(tempConfigPath, i % 2 == 0 ? idA : idB)))
                .ToArray();
            await Task.WhenAll(writers);

            Assert.Single(Directory.GetFiles(tempDir));
            AppConfig finalCfg = AppConfig.Load(tempConfigPath);
            Assert.Equal(0.35, finalCfg.Hotkey.HoldThresholdSec);
            Assert.True(finalCfg.Audio.InputDeviceId == idA || finalCfg.Audio.InputDeviceId == idB);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
