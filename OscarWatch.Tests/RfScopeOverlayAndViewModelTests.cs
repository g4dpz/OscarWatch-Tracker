using OscarWatch.Core.Display;
using OscarWatch.Core.Hardware;
using OscarWatch.Core.Models;
using OscarWatch.Core.Radio;
using OscarWatch.Core.Services;
using OscarWatch.Hardware;
using OscarWatch.Localization;
using OscarWatch.Recording;
using OscarWatch.Rig;
using OscarWatch.ViewModels;

namespace OscarWatch.Tests;

public sealed class RfScopeOverlayAndViewModelTests
{
    [Fact]
    public void Projects_linear_passband_and_beacons_to_doppler_rf_and_maps_clicks_back()
    {
        var passband = new PassbandIndicatorState(
            DownlinkMinKHz: 145_910.0,
            DownlinkMaxKHz: 145_970.0,
            UplinkMinKHz: 435_070.0,
            UplinkMaxKHz: 435_130.0,
            SatelliteDownlinkKHz: 145_940.0,
            SatelliteUplinkKHz: 435_100.0,
            IsInverting: true,
            WidthKHz: 60.0,
            DownlinkMarkerPosition: 0.5,
            Zone: PassbandZone.InBand,
            OffsetFromCentreKHz: 0.0,
            OutOfBandDeltaKHz: 0.0,
            Spots:
            [
                new PassbandSpot("CW BCN", 145_905.0, 0.05, null, IsBeacon: true),
                new PassbandSpot("FT4", 145_935.0, 0.43, 0.04, IsBeacon: false)
            ]);

        // +3.2 kHz downlink Doppler (approaching satellite): radio RX = 145,943.2 kHz
        var overlay = RfScopeOverlayMath.ProjectPassbandToRf(passband, downlinkDopplerKHz: 3.2, radioReceiveKHz: 145_943.2);

        Assert.NotNull(overlay);
        Assert.Equal(145_913_200, overlay!.DownlinkMinRfHz);
        Assert.Equal(145_973_200, overlay.DownlinkMaxRfHz);
        Assert.Equal(145_943_200, overlay.TunedRfHz);
        Assert.Equal(2, overlay.Spots.Count);
        Assert.Equal(145_908_200, overlay.Spots[0].RfFrequencyHz);
        Assert.True(overlay.Spots[0].IsBeacon);
        Assert.Equal(145_938_200, overlay.Spots[1].RfFrequencyHz);
        Assert.Equal(2_500, overlay.Spots[1].RfSpanHz);

        // Clicking 10 kHz above current RF frequency maps to 10 kHz higher in satellite frame.
        Assert.True(RfScopeOverlayMath.TryMapClickedRfHzToSatelliteDownlinkKHz(145_953_200, overlay, out var targetSatKHz));
        Assert.Equal(145_950.0, targetSatKHz, 3);
    }

    [Fact]
    public void Frequency_pixel_mapping_and_center_mode_shift_are_consistent()
    {
        Assert.True(RfScopeOverlayMath.TryFrequencyToNormalizedX(145_925_000, 145_900_000, 145_950_000, out var x));
        Assert.Equal(0.5, x, 9);

        Assert.True(RfScopeOverlayMath.TryNormalizedXToFrequencyHz(0.25, 145_900_000, 145_950_000, out var hz));
        Assert.Equal(145_912_500, hz);

        // Same 50 kHz span shifted +1 kHz over 475 columns -> +10 px
        var shift = RfScopeOverlayMath.ComputeCenterModePixelShift(
            145_900_000, 145_950_000,
            145_901_000, 145_951_000,
            475);
        Assert.Equal(10, shift);

        // Span width change returns 0 (caller resets waterfall)
        var spanChanged = RfScopeOverlayMath.ComputeCenterModePixelShift(
            145_900_000, 145_950_000,
            145_875_000, 145_975_000,
            475);
        Assert.Equal(0, spanChanged);

        var ticks = RfScopeOverlayMath.ComputeFrequencyTicks(145_900_000, 145_950_000, maxTicks: 6);
        Assert.NotEmpty(ticks);
        Assert.All(ticks, t => Assert.InRange(t.NormalizedX, 0.02, 0.98));
    }

    [Fact]
    public void ViewModel_manages_scope_lifecycle_coalesces_frames_and_routes_tuning()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsRxAudioAvailable = true };
        var settings = new StubSettingsService();
        var audioPlayer = new StubLivePcmAudioPlayer();
        PassbandIndicatorState? activePassband = new(
            DownlinkMinKHz: 145_910.0,
            DownlinkMaxKHz: 145_970.0,
            UplinkMinKHz: 435_070.0,
            UplinkMaxKHz: 435_130.0,
            SatelliteDownlinkKHz: 145_940.0,
            SatelliteUplinkKHz: 435_100.0,
            IsInverting: true,
            WidthKHz: 60.0,
            DownlinkMarkerPosition: 0.5,
            Zone: PassbandZone.InBand,
            OffsetFromCentreKHz: 0.0,
            OutOfBandDeltaKHz: 0.0,
            Spots: []);
        var nudgedPassbandHz = 0;
        string? activeSatName = "RS-44";
        string? activeTransponder = "60 kHz · REV";

        using var vm = new RfScopeViewModel(
            rig,
            settings,
            audioPlayer,
            LocalizationService.Instance,
            frequencies: null,
            getPassbandState: () => activePassband,
            getDownlinkDopplerKHz: () => 2.0,
            getRadioReceiveKHz: () => 145_942.0,
            nudgePassbandHz: delta => nudgedPassbandHz += delta,
            getSatelliteName: () => activeSatName,
            getTransponderSummary: () => activeTransponder);

        Assert.True(vm.HasSatelliteBadge);
        Assert.Equal("RS-44 · 60 kHz · REV", vm.SatelliteBadgeText);
        Assert.Contains("RS-44", vm.WindowTitle, StringComparison.Ordinal);

        vm.OnWindowOpened(startDispatcherTimer: false);
        Assert.Equal([true], rig.ScopeEnabledCalls);
        // Opening onto a 60 kHz passband automatically selects ±50 kHz (100 kHz total) once.
        Assert.Equal([(IcomScopeReceiver.Main, 50_000L)], rig.CenterSpanCalls);

        // Two rapid frames arrive before tick: coalescer keeps only the latest.
        var frame1 = new IcomScopeFrame(IcomScopeReceiver.Main, IcomScopeMode.Center, 145_900_000, 145_950_000, false, [10, 20], DateTime.UtcNow);
        var frame2 = new IcomScopeFrame(IcomScopeReceiver.Main, IcomScopeMode.Center, 145_900_000, 145_950_000, false, [30, 40], DateTime.UtcNow);
        rig.RaiseFrame(frame1);
        rig.RaiseFrame(frame2);

        vm.ProcessPendingTick();
        // Same passband key must NOT resend span (so operator front-panel adjustments are respected).
        Assert.Single(rig.CenterSpanCalls);
        Assert.Same(frame2, vm.CurrentFrame);
        Assert.Contains("Main", vm.HeaderSummaryText, StringComparison.Ordinal);
        Assert.Contains("Center", vm.HeaderSummaryText, StringComparison.Ordinal);
        Assert.Contains("±25 kHz", vm.HeaderSummaryText, StringComparison.Ordinal);
        Assert.Equal("", vm.StatusOverlayText);

        // With linear passband active: click & wheel route to passband trim.
        vm.HandleFrequencyClicked(145_952_000);
        Assert.Equal(145_950.0, rig.LastPassbandDownlinkKHz!.Value, 3);
        vm.HandleFrequencyNudged(100);
        Assert.Equal(100, nudgedPassbandHz);

        // Switching to a 100 kHz passband triggers auto-span to ±100 kHz (200 kHz total).
        activePassband = activePassband with { DownlinkMinKHz = 435_800.0, DownlinkMaxKHz = 435_900.0, WidthKHz = 100.0 };
        vm.ProcessPendingTick();
        Assert.Equal(2, rig.CenterSpanCalls.Count);
        Assert.Equal((IcomScopeReceiver.Main, 100_000L), rig.CenterSpanCalls[1]);

        // Without linear passband or satellite: badge hides and click & wheel route to direct Main VFO tune.
        activePassband = null;
        activeSatName = "—";
        activeTransponder = null;
        vm.ProcessPendingTick();
        Assert.False(vm.HasSatelliteBadge);
        Assert.Equal("", vm.SatelliteBadgeText);
        Assert.DoesNotContain("RS-44", vm.WindowTitle, StringComparison.Ordinal);
        Assert.Null(vm.PassbandOverlay);
        vm.HandleFrequencyClicked(145_800_000);
        Assert.Equal(145_800_000, rig.LastDirectMainHz);
        vm.HandleFrequencyNudged(-1000);
        Assert.Equal(-1000, rig.LastDirectMainNudgeHz);

        vm.OnWindowClosed();
        Assert.Equal([true, false], rig.ScopeEnabledCalls);

        // Positive-direction sliders: dragging right lifts Ref (lowers FloorLevel) and boosts Gain (narrows RangeLevel).
        var initialFloor = vm.FloorLevel;
        vm.RefSliderValue += 10;
        Assert.Equal(initialFloor - 10, vm.FloorLevel);

        var initialRange = vm.RangeLevel;
        vm.GainSliderValue += 15;
        Assert.Equal(initialRange - 15, vm.RangeLevel);

        vm.ResetDisplayLevelsCommand.Execute(null);
        Assert.Equal(RfScopeSettings.DefaultFloorLevel, vm.FloorLevel);
        Assert.Equal(RfScopeSettings.DefaultRangeLevel, vm.RangeLevel);
    }

    [Fact]
    public void ViewModel_manages_rx_audio_lifecycle_device_switch_and_clean_stop_on_close()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsRxAudioAvailable = true };
        var settings = new StubSettingsService();
        var player = new StubLivePcmAudioPlayer { PeakLevelToReport = 0.65f };

        using var vm = new RfScopeViewModel(
            rig,
            settings,
            player,
            LocalizationService.Instance,
            frequencies: null,
            getPassbandState: () => null,
            getDownlinkDopplerKHz: () => 0,
            getRadioReceiveKHz: () => null,
            nudgePassbandHz: null);

        vm.OnWindowOpened(startDispatcherTimer: false);
        vm.ApplyOutputDevices([new AudioInputDevice("dev-headset", "USB Headset")]);
        Assert.True(vm.IsRxAudioAvailable);
        Assert.False(vm.IsRxAudioEnabled);

        vm.IsRxAudioEnabled = true;
        Assert.True(player.IsPlaying);
        Assert.Equal([true], rig.RxAudioEnabledCalls);

        rig.RaiseRxAudio([0x10, 0x20, 0x30, 0x40]);
        Assert.Equal(4, player.BytesWritten);

        vm.ProcessPendingTick();
        Assert.Equal(65.0, vm.RxAudioLevelPercent, 1);

        // Switching output device while streaming restarts player on the new device.
        vm.SelectedOutputDevice = vm.OutputDevices.Single(d => d.Id == "dev-headset");
        Assert.Equal("dev-headset", player.LastDeviceId);
        Assert.Equal(2, player.StartCalls);

        // Closing the window cleanly stops playback and disables rig RX audio.
        vm.OnWindowClosed();
        Assert.False(vm.IsRxAudioEnabled);
        Assert.False(player.IsPlaying);
        Assert.Equal([true, false], rig.RxAudioEnabledCalls);
    }

    [Fact]
    public void RigController_enables_scope_on_connect_forwards_frames_tunes_main_and_disables_on_teardown()
    {
        var fakeDriver = new FakeScopeRigDriver();
        using var controller = new RigController(driverFactory: _ => fakeDriver);

        var received = new List<IcomScopeFrame>();
        controller.ScopeFrameReceived += f => received.Add(f);

        // Request scope before the radio connects: controller should turn it on automatically upon connect.
        controller.SetSpectrumScopeEnabled(true);

        var settings = new RigSettings
        {
            Enabled = true,
            Type = RigType.IcomIc9700,
            Connection = RigConnectionKind.Lan,
            NetworkHost = "192.168.1.50",
            NetworkPort = 50001,
            NetworkUser = "u",
            NetworkPassword = "p"
        };

        controller.Update(settings, context: null);
        Assert.True(controller.IsSpectrumScopeAvailable);
        Assert.Equal([true], fakeDriver.ScopeToggleHistory);

        var sampleFrame = new IcomScopeFrame(
            IcomScopeReceiver.Main, IcomScopeMode.Center, 145_900_000, 145_950_000, false, [42, 84], DateTime.UtcNow);
        fakeDriver.EmitFrame(sampleFrame);
        Assert.Single(received);
        Assert.Same(sampleFrame, received[0]);

        controller.SetMainFrequencyHz(145_912_500);
        controller.NudgeMainFrequencyHz(500);
        controller.DisconnectAndWait();

        Assert.Equal(145_913_000, fakeDriver.FrequencyHz);
        Assert.False(controller.IsSpectrumScopeAvailable);
        Assert.Equal([true, false], fakeDriver.ScopeToggleHistory);
    }

    [Fact]
    public void RfScopeViewModel_blocks_lan_ptt_when_disabled_in_settings()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsTxAudioAvailable = true };
        var settings = new StubSettingsService();
        settings.Current.RfScope.EnableLanPtt = false;
        var player = new StubLivePcmAudioPlayer();
        var capturer = new StubLivePcmAudioCapturer();

        using var vm = new RfScopeViewModel(
            rig, settings, player, LocalizationService.Instance,
            frequencies: null, () => null, () => 0.0, () => null, null,
            audioCapturer: capturer);
        vm.OnWindowOpened(startDispatcherTimer: false);

        Assert.False(vm.IsLanPttSettingEnabled);
        Assert.False(vm.IsTxPttAvailable);

        vm.TogglePttCommand.Execute(null);
        vm.StartMomentaryPtt();

        Assert.False(vm.IsTransmitting);
        Assert.Empty(rig.PttCalls);
        Assert.Empty(rig.TxAudioEnabledCalls);
        Assert.Equal(0, capturer.StartCalls);
    }

    [Fact]
    public void RfScopeViewModel_manages_tx_lifecycle_mute_rx_and_silence_tail()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsRxAudioAvailable = true, IsTxAudioAvailable = true };
        var settings = new StubSettingsService();
        settings.Current.RfScope.EnableLanPtt = true;
        settings.Current.RfScope.TxWatchdogSeconds = 90;
        settings.Current.RfScope.RxAudioVolume = 0.75;
        settings.Current.RfScope.MuteRxOnTx = true;
        var player = new StubLivePcmAudioPlayer();
        var capturer = new StubLivePcmAudioCapturer { PeakLevelToReport = 0.6f };
        var now = new DateTime(2026, 12, 20, 18, 0, 0, DateTimeKind.Utc);
        var markerPath = Path.Combine(Path.GetTempPath(), $"oscarwatch-rfscope-ptt-{Guid.NewGuid():N}.marker");
        var marker = new PttSessionMarker(markerPath);

        try
        {
            using var vm = new RfScopeViewModel(
                rig, settings, player, LocalizationService.Instance,
                frequencies: null, () => null, () => 0.0, () => null, null,
                audioCapturer: capturer,
                utcNow: () => now,
                pttMarker: marker);
            vm.OnWindowOpened(startDispatcherTimer: false);
            vm.IsRxAudioEnabled = true;
            Assert.Equal(0.75f, player.Volume, 3);

            vm.TogglePttCommand.Execute(null);
            Assert.True(vm.IsTransmitting);
            Assert.True(capturer.IsCapturing);
            Assert.True(marker.Exists);
            Assert.Equal([true], rig.TxAudioEnabledCalls);
            Assert.Equal([true], rig.PttCalls);
            Assert.Equal(0f, player.Volume);

            // Stream a mic chunk and advance clock by 12 s
            capturer.EmitPcm(new byte[960]);
            Assert.Equal(960, rig.TxAudioBytesSent);
            now = now.AddSeconds(12);
            vm.ProcessPendingTick();
            Assert.Equal("TX 0:12 / 1:30", vm.PttButtonText);
            Assert.InRange(vm.TxAudioLevelPercent, 59.0, 61.0);

            // StopMomentaryPtt must NOT drop a latched click-toggle TX
            vm.StopMomentaryPtt();
            Assert.True(vm.IsTransmitting);

            // Second toggle unkeys, sends silence tail, restores RX volume, clears marker
            vm.TogglePttCommand.Execute(null);
            Assert.False(vm.IsTransmitting);
            Assert.False(capturer.IsCapturing);
            Assert.False(marker.Exists);
            Assert.Equal([true, false], rig.PttCalls);
            Assert.Equal([true, false], rig.TxAudioEnabledCalls);
            Assert.Equal(960 + 3840, rig.TxAudioBytesSent); // 960 mic + 40 ms silence tail
            Assert.Equal(0.75f, player.Volume, 3);
            Assert.Equal("PTT", vm.PttButtonText);
        }
        finally
        {
            marker.Clear();
        }
    }

    [Fact]
    public void RfScopeViewModel_watchdog_and_safety_guards_auto_unkey()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsTxAudioAvailable = true };
        var settings = new StubSettingsService();
        settings.Current.RfScope.EnableLanPtt = true;
        settings.Current.RfScope.TxWatchdogSeconds = 15;
        var player = new StubLivePcmAudioPlayer();
        var capturer = new StubLivePcmAudioCapturer();
        var now = new DateTime(2026, 12, 20, 18, 10, 0, DateTimeKind.Utc);

        using var vm = new RfScopeViewModel(
            rig, settings, player, LocalizationService.Instance,
            frequencies: null, () => null, () => 0.0, () => null, null,
            audioCapturer: capturer,
            utcNow: () => now);
        vm.OnWindowOpened(startDispatcherTimer: false);

        // 1. Watchdog expiry auto-unkeys
        vm.TogglePttCommand.Execute(null);
        Assert.True(vm.IsTransmitting);
        now = now.AddSeconds(15);
        vm.ProcessPendingTick();
        Assert.False(vm.IsTransmitting);
        Assert.Contains("15", vm.TxAudioErrorText);
        Assert.Equal([true, false], rig.PttCalls);

        // 2. Flipping EnableLanPtt off mid-TX unkeys immediately
        vm.TogglePttCommand.Execute(null);
        Assert.True(vm.IsTransmitting);
        settings.Current.RfScope.EnableLanPtt = false;
        vm.ProcessPendingTick();
        Assert.False(vm.IsTransmitting);
        Assert.Equal([true, false, true, false], rig.PttCalls);

        // 3. Re-enable, test momentary PTT + window close auto-unkey
        settings.Current.RfScope.EnableLanPtt = true;
        vm.ProcessPendingTick();
        vm.StartMomentaryPtt();
        Assert.True(vm.IsTransmitting);
        vm.StopMomentaryPtt();
        Assert.False(vm.IsTransmitting);

        vm.TogglePttCommand.Execute(null);
        Assert.True(vm.IsTransmitting);
        vm.OnWindowClosed();
        Assert.False(vm.IsTransmitting);
        Assert.False(rig.PttCalls[^1]);
    }

    [Fact]
    public void RfScopeViewModel_unkeys_safely_when_mic_capture_fails()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController { IsSpectrumScopeAvailable = true, IsTxAudioAvailable = true };
        var settings = new StubSettingsService();
        settings.Current.RfScope.EnableLanPtt = true;
        var player = new StubLivePcmAudioPlayer();
        var capturer = new StubLivePcmAudioCapturer { ThrowOnStart = new InvalidOperationException("No microphone") };

        using var vm = new RfScopeViewModel(
            rig, settings, player, LocalizationService.Instance,
            frequencies: null, () => null, () => 0.0, () => null, null,
            audioCapturer: capturer);
        vm.OnWindowOpened(startDispatcherTimer: false);

        vm.TogglePttCommand.Execute(null);

        Assert.False(vm.IsTransmitting);
        Assert.Contains("No microphone", vm.TxAudioErrorText);
        Assert.Equal([false], rig.PttCalls);
        Assert.Equal([true, false], rig.TxAudioEnabledCalls);
    }

    [Fact]
    public void IcomCivCodec_encodes_and_decodes_rx_rf_gain_and_percent_conversion()
    {
        Assert.Equal(new byte[] { 0x14, 0x02 }, IcomCivCodec.EncodeReadRxRfGainCommand());
        Assert.Equal(new byte[] { 0x14, 0x02, 0x00, 0x00 }, IcomCivCodec.EncodeWriteRxRfGainCommand(-10));
        Assert.Equal(new byte[] { 0x14, 0x02, 0x01, 0x28 }, IcomCivCodec.EncodeWriteRxRfGainCommand(128));
        Assert.Equal(new byte[] { 0x14, 0x02, 0x02, 0x55 }, IcomCivCodec.EncodeWriteRxRfGainCommand(999));

        byte[] rfGainReply = [0xFE, 0xFE, 0xE0, 0xA2, 0x14, 0x02, 0x01, 0x91, 0xFD];
        byte[] rfPowerReply = [0xFE, 0xFE, 0xE0, 0xA2, 0x14, 0x0A, 0x01, 0x28, 0xFD];

        Assert.Equal(191, IcomCivCodec.DecodeRxRfGainFromResponse(rfGainReply));
        Assert.Null(IcomCivCodec.DecodeRxRfGainFromResponse(rfPowerReply));
        Assert.Equal(128, IcomCivCodec.DecodeLevel255FromResponse(rfPowerReply));

        Assert.Equal(0, IcomCivCodec.RfGainPercentToLevel255(0));
        Assert.Equal(128, IcomCivCodec.RfGainPercentToLevel255(50));
        Assert.Equal(255, IcomCivCodec.RfGainPercentToLevel255(100));
        Assert.Equal(255, IcomCivCodec.RfGainPercentToLevel255(double.NaN));
        Assert.Equal(0.0, IcomCivCodec.Level255ToRfGainPercent(0));
        Assert.Equal(75.0, IcomCivCodec.Level255ToRfGainPercent(191));
        Assert.Equal(100.0, IcomCivCodec.Level255ToRfGainPercent(255));
    }

    [Fact]
    public void RfScopeViewModel_reads_debounces_and_syncs_rx_rf_gain_without_overwriting_radio()
    {
        using var _ = TestUiCulture.Apply(LocalizationCulture.DefaultLanguage);
        var rig = new StubScopeRigController
        {
            IsSpectrumScopeAvailable = true,
            IsRxRfGainAvailable = true,
            RxRfGainLevel = 191 // ~75%
        };
        var settings = new StubSettingsService();
        var player = new StubLivePcmAudioPlayer();
        var now = new DateTime(2026, 12, 20, 18, 50, 0, DateTimeKind.Utc);

        using var vm = new RfScopeViewModel(
            rig, settings, player, LocalizationService.Instance,
            frequencies: null, () => null, () => 0.0, () => null, null,
            utcNow: () => now);
        vm.OnWindowOpened(startDispatcherTimer: false);

        // Initial open reads from radio and mirrors 75% without writing back.
        Assert.True(vm.IsRxRfGainAvailable);
        Assert.Equal(1, rig.RxRfGainRefreshCalls);
        Assert.Equal(75.0, vm.RxRfGainPercent);
        Assert.Equal("75%", vm.RxRfGainPercentText);
        Assert.Empty(rig.RxRfGainSetCalls);

        // Rapid slider drags debounce into a single coalesced write after 80 ms.
        vm.RxRfGainPercent = 60;
        now = now.AddMilliseconds(30);
        vm.ProcessPendingTick();
        vm.RxRfGainPercent = 40;
        now = now.AddMilliseconds(50);
        vm.ProcessPendingTick();
        Assert.Empty(rig.RxRfGainSetCalls);

        now = now.AddMilliseconds(40);
        vm.ProcessPendingTick();
        Assert.Equal([102], rig.RxRfGainSetCalls); // 40% of 255 = 102
        Assert.Equal("40%", vm.RxRfGainPercentText);

        // Stale radio level (still 191) must NOT snap slider back during 500 ms echo-suppress window.
        now = now.AddMilliseconds(200);
        vm.ProcessPendingTick();
        Assert.Equal(40.0, vm.RxRfGainPercent);

        // Once echo-suppress + 2 s poll window passes, radio front-panel knob change mirrors back.
        rig.RxRfGainLevel = 255;
        now = now.AddSeconds(2);
        vm.ProcessPendingTick();
        Assert.Equal(100.0, vm.RxRfGainPercent);
        Assert.Equal("100%", vm.RxRfGainPercentText);
        Assert.Equal(2, rig.RxRfGainRefreshCalls);

        // Disconnect hides RF gain cleanly and does not write on reconnect.
        rig.IsRxRfGainAvailable = false;
        vm.ProcessPendingTick();
        Assert.False(vm.IsRxRfGainAvailable);

        rig.IsRxRfGainAvailable = true;
        rig.RxRfGainLevel = 128;
        vm.ProcessPendingTick();
        Assert.True(vm.IsRxRfGainAvailable);
        Assert.Equal(3, rig.RxRfGainRefreshCalls);
        Assert.Equal(50.0, vm.RxRfGainPercent);
        Assert.Single(rig.RxRfGainSetCalls);
    }

    private sealed class FakeScopeRigDriver : IRigDriver
    {
        public bool IsConnected { get; private set; }
        public RigType RigType => RigType.IcomIc9700;
        public bool SupportsTracking => true;
        public bool SupportsSpectrumScope => true;
        public long FrequencyHz { get; private set; } = 145_900_000;
        public List<bool> ScopeToggleHistory { get; } = [];

        public event Action<IcomScopeFrame>? ScopeFrameReceived;

        public void Open() => IsConnected = true;
        public long? ReadFrequencyHz(RigVfo vfo) => FrequencyHz;
        public bool SetFrequencyHz(long hz) { FrequencyHz = hz; return true; }
        public void SelectVfo(RigVfo vfo, bool force = false) { }
        public void SetMode(string mode) { }
        public void SetSplitOn(bool on) { }
        public void SetSatelliteMode(bool on) { }
        public void ExchangeVfos() { }
        public void SetToneOn(bool on) { }
        public void SetToneSquelchOn(bool on) { }
        public void SetToneHz(double hz, bool squelchTone) { }

        public bool TrySetScopeDataOutput(bool enabled)
        {
            ScopeToggleHistory.Add(enabled);
            return true;
        }

        public void EmitFrame(IcomScopeFrame frame) => ScopeFrameReceived?.Invoke(frame);
        public void Dispose() => IsConnected = false;
    }

    private sealed class StubLivePcmAudioPlayer : ILivePcmAudioPlayer
    {
        public bool IsPlaying { get; private set; }
        public float Volume { get; set; } = 0.8f;
        public float PeakLevelToReport { get; set; }
        public float PeakLevel => IsPlaying ? PeakLevelToReport : 0f;
        public int StartCalls { get; private set; }
        public string? LastDeviceId { get; private set; }
        public int BytesWritten { get; private set; }

        public IReadOnlyList<AudioInputDevice> GetOutputDevices() => [];

        public void Start(string? deviceId, string? deviceDisplayName, int sourceSampleRate = IcomAudioJitterBuffer.DefaultSampleRate)
        {
            StartCalls++;
            LastDeviceId = deviceId;
            IsPlaying = true;
        }

        public void WritePcm16Le(ReadOnlySpan<byte> pcmBytes) => BytesWritten += pcmBytes.Length;

        public void Stop() => IsPlaying = false;

        public void Dispose() => Stop();
    }

    private sealed class StubLivePcmAudioCapturer : ILivePcmAudioCapturer
    {
        private Action<ReadOnlySpan<byte>>? _onPcm;

        public bool IsCapturing { get; private set; }
        public float Gain { get; set; } = 1.0f;
        public float PeakLevelToReport { get; set; }
        public float PeakLevel => IsCapturing ? PeakLevelToReport : 0f;
        public int StartCalls { get; private set; }
        public Exception? ThrowOnStart { get; set; }

        public IReadOnlyList<AudioInputDevice> GetInputDevices() => [];

        public void Start(string? deviceId, string? deviceDisplayName, Action<ReadOnlySpan<byte>> onPcm16Le48kHz)
        {
            StartCalls++;
            if (ThrowOnStart is not null)
                throw ThrowOnStart;
            _onPcm = onPcm16Le48kHz;
            IsCapturing = true;
        }

        public void EmitPcm(byte[] pcmBytes) => _onPcm?.Invoke(pcmBytes);

        public void Stop()
        {
            IsCapturing = false;
            _onPcm = null;
        }

        public void Dispose() => Stop();
    }

    private sealed class StubScopeRigController : IRigController
    {
        public bool IsSpectrumScopeAvailable { get; set; }
        public bool IsRxAudioAvailable { get; set; }
        public bool IsTxAudioAvailable { get; set; }
        public bool IsRxRfGainAvailable { get; set; }
        public int? RxRfGainLevel { get; set; }
        public int RxRfGainRefreshCalls { get; private set; }
        public List<int> RxRfGainSetCalls { get; } = [];
        public List<bool> ScopeEnabledCalls { get; } = [];
        public List<bool> RxAudioEnabledCalls { get; } = [];
        public List<bool> TxAudioEnabledCalls { get; } = [];
        public List<bool> PttCalls { get; } = [];
        public int TxAudioBytesSent { get; private set; }
        public List<(IcomScopeReceiver Receiver, long HalfSpanHz)> CenterSpanCalls { get; } = [];
        public double? LastPassbandDownlinkKHz { get; private set; }
        public long? LastDirectMainHz { get; private set; }
        public int? LastDirectMainNudgeHz { get; private set; }

        public event Action<IcomScopeFrame>? ScopeFrameReceived;
        public event Action<ReadOnlyMemory<byte>>? RxAudioPcmReceived;

        public void RaiseFrame(IcomScopeFrame frame) => ScopeFrameReceived?.Invoke(frame);
        public void RaiseRxAudio(byte[] pcmBytes) => RxAudioPcmReceived?.Invoke(pcmBytes);

        public void SetSpectrumScopeEnabled(bool enabled) => ScopeEnabledCalls.Add(enabled);
        public void SetRxAudioEnabled(bool enabled) => RxAudioEnabledCalls.Add(enabled);
        public void SetTxAudioEnabled(bool enabled) => TxAudioEnabledCalls.Add(enabled);
        public bool TrySendTxAudioPcm(ReadOnlySpan<byte> pcm16Le48kHz)
        {
            TxAudioBytesSent += pcm16Le48kHz.Length;
            return true;
        }
        public void RequestRxRfGainRefresh() => RxRfGainRefreshCalls++;
        public void SetRxRfGainLevel(int level0To255) => RxRfGainSetCalls.Add(level0To255);
        public void SetSpectrumScopeCenterSpanHz(IcomScopeReceiver receiver, long halfSpanHz) =>
            CenterSpanCalls.Add((receiver, halfSpanHz));
        public void SetPassbandSatelliteDownlinkKHz(double targetSatelliteDownlinkKHz) => LastPassbandDownlinkKHz = targetSatelliteDownlinkKHz;
        public void SetMainFrequencyHz(long hz) => LastDirectMainHz = hz;
        public void NudgeMainFrequencyHz(int deltaHz) => LastDirectMainNudgeHz = deltaHz;

        public RigConnectionStatus GetStatus() => new(true, false, RigStatusKind.Connected, "192.168.1.50:50001", null, 145_942_000, null);
        public void PublishContext(RigSettings settings, RigTrackingContext? context, bool reinitializePass = false, bool? catPausedOverride = null) { }
        public void Update(RigSettings settings, RigTrackingContext? context) { }
        public void ApplySelectedCtcss(RigSettings settings, RigTrackingContext? context) { }
        public void SetPtt(bool transmit) => PttCalls.Add(transmit);
        public void SetHandshakePtt(bool useRts, bool assert) { }
        public void SetFt4SlotGatedDoppler(bool hold) { }
        public void SetCwTextDopplerHold(bool hold) { }
        public void ForceFt4DopplerStep() { }
        public bool TryForceFt4DopplerStep(DateTime frequencyAtUtc, TimeSpan timeout) => false;
        public bool TryGetUplinkRfPowerWatts(out double watts) { watts = 0; return false; }
        public bool TrySetUplinkRfPowerWatts(double watts) => false;
        public void RequireIdentityRecheck() { }
        public void Disconnect() { }
        public void DisconnectAndWait() { }
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsPath => "";
        public string? LoadError => null;
        public bool CanPersist => true;
        public string SerializeCurrent() => "{}";
        public Task ReplaceAndSaveAsync(AppSettings imported, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Load() { }
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void RequestSave() { }
        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void SyncGridFromLatLon() { }
        public void SyncLatLonFromGrid() { }
        public void EnsureSavedStations() { }
        public void ApplyActiveStation() { }
        public void SyncActiveStationFromGroundStation() { }
    }
}
