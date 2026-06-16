using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HismithController.Audio;
using HismithController.BeatDetection;
using HismithController.Configuration;
using HismithController.Devices;
using HismithController.SoundMode;

namespace HismithController.ViewModels;

public partial class SoundModeViewModel : ObservableObject
{
    private readonly IAudioCaptureService    _audioService;
    private readonly SpectrumAnalyzer        _spectrumAnalyzer;
    private readonly IBeatDetector           _beatDetector;
    private readonly UserPreferencesStore    _prefsStore;
    private readonly IConnectedDeviceService _connectedDevice;

    // Paces BLE writes while actively driving. Phase 3 sends the mapper output on a
    // fixed 50 ms cadence (matching Manual mode's BLE floor); each tick writes only
    // when the target changed, so a steady BPM produces no redundant traffic while a
    // tempo change reaches the device within one tick. Runs on the UI thread.
    private const int BleWriteIntervalMs = 50;
    private readonly DispatcherTimer _bleWriteTimer;

    // Last device BPM handed to SetTargetBpmAsync. -1 = nothing sent yet, so the
    // first stop still emits an explicit 0. Read/written only on the UI thread.
    private int _lastSentBpm = -1;

    // Safety ramp (OpenPoints §6): a large *upward* jump in the commanded device BPM is
    // approached gradually instead of being applied instantly. Stepped once per BLE write
    // tick (so the rate is expressed against BleWriteIntervalMs: 60 BPM/s = 3 BPM / 50 ms).
    // Downward and small upward changes pass straight through, so slowing and the emergency
    // stop stay instant. Resuming from pause onto a fast track ramps too: the device sits at
    // 0 while paused, so the first push sees a ≥ 80 jump from 0.
    private const int    SafetyRampJumpThresholdBpm = 80;
    private const double SafetyRampMaxBpmPerSecond  = 60.0;
    private readonly DeviceSpeedRamp _safetyRamp;

    // Debounces persistence of SelectedRhythm/MaxBpm: the cap slider fires many
    // changes per drag, so we coalesce writes to one ~400 ms after the last change
    // rather than hitting disk on every tick.
    private readonly DispatcherTimer _persistTimer;

    // Set while applying loaded preferences in the ctor so the property-change
    // handlers don't immediately schedule a redundant write-back.
    private bool _suppressPersist;

    // Resets BeatTick to false ~120 ms after each beat so DataTriggers that
    // bind to BeatTick can observe the false→true transition on the next beat.
    // 120 ms is well below the min inter-beat gap at the 300 BPM detection cap
    // (200 ms), guaranteeing at least 80 ms of "false" time between beats.
    private readonly DispatcherTimer _beatTickTimer;

    // Bridges the silent gaps between clicks of a sparse source (slow metronome).
    // The capture service reports NoSignal during these gaps (RMS dips), but a
    // recent beat means music IS playing. The hold is rearmed on every detected beat
    // and, on expiry, falls back to the live RMS state (HasAudio = state == Running),
    // so the device stops only once the hold lapses AND the capture is RMS-silent.
    //
    // The window is scaled to the detected tempo (HoldMsForBpm): a stop "stands out"
    // within a few missed beats, so a fast source releases HasAudio quickly while a
    // slow source keeps the long bridge. Without this, a fixed 4000 ms hold made a
    // 120 BPM source take ~4 s to stop (OpenPoints item 2 follow-up). The hold is
    // DropoutBeats beat periods, clamped to [AudioHoldMinMs, AudioHoldMaxMs]:
    //   • Ceiling 4000 ms ≈ one 15 BPM period — the detector's slowest tempo; at the
    //     ceiling the behaviour is identical to the previous fixed hold, so slow
    //     sources are unchanged.
    //   • Floor 1000 ms keeps the hold above the capture service's 500 ms silence-RMS
    //     window, so NoSignal is already latched by the time the hold expires (a
    //     shorter hold would lapse before silence is detectable and miss the stop).
    // Shortening is safe against missed onsets: a hold that lapses while audio is
    // still playing re-reads state == Running and keeps HasAudio true.
    private const int    AudioHoldMaxMs = 4000;
    private const int    AudioHoldMinMs = 1000;
    private const double DropoutBeats   = 3.0;
    private readonly DispatcherTimer _audioHoldTimer;

    // Tempo-scaled HasAudio hold (see _audioHoldTimer). bpm <= 0 (no lock yet) ⇒ the
    // full ceiling, since there is no period to scale to. internal for unit testing.
    internal static int HoldMsForBpm(int bpm)
        => bpm <= 0
            ? AudioHoldMaxMs
            : (int)Math.Clamp(DropoutBeats * 60000.0 / bpm, AudioHoldMinMs, AudioHoldMaxMs);

    // The visual beat pulse (ring + live dot) fires purely on the detected onset (OnBeatDetected),
    // so the flash lands *on* the beat — the onset is derived from the same audio frames as the
    // spectrum, so it is aligned to the audio for free, with no prediction and therefore no lag.
    // There is no BPM-paced fallback heartbeat: a timer firing near the beat period drops extra,
    // slightly-misaligned pulses at high BPM whenever an onset runs marginally late. LiveBpm is used
    // only for the refractory gate below, never to time the flash.
    //
    // Refractory gate: ignore onsets that arrive less than PulseGateFraction of a beat after the last
    // pulse, so the many transients per beat on dense music (and any double-trigger) collapse to one
    // flash per beat rather than a flicker. 0.7 leaves room for onset timing jitter while still
    // rejecting clearly intra-beat hits. The gate only *suppresses* onsets; it never adds a pulse.
    private const double PulseGateFraction = 0.7;

    // Monotonic clock for the refractory gate. A Stopwatch, not DateTimeOffset, so wall-clock
    // adjustments can't disturb pulse timing. _lastPulseMs is the clock time of the last fired pulse
    // (-inf so the first onset after activation always passes the gate). _periodMs is the beat
    // period (60000/LiveBpm), refreshed when LiveBpm changes. _pulseActive tracks whether the gate
    // is live, so _lastPulseMs is reset only on the rising edge of "actively pulsing".
    private readonly Stopwatch _pulseClock  = Stopwatch.StartNew();
    private double             _lastPulseMs = double.NegativeInfinity;
    private double             _periodMs;
    private bool               _pulseActive;

    // Fired on the UI thread on each beat while driving the device, for the
    // code-behind to trigger imperative animations (ring scale + opacity) that
    // cannot be driven cleanly by DataTrigger alone when beats arrive rapidly.
    public event Action? BeatPulse;

    // True when the audio service reports Running and signal is above silence threshold.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActivelyDriving))]
    [NotifyPropertyChangedFor(nameof(IsCapActive))]
    private bool _hasAudio;

    // User-controlled gate for sending detected beats to the device. Reset to
    // false on every tab activation so the user must opt in explicitly — avoids
    // startling them with device activity. Disabling it does NOT stop capture or
    // beat detection: the visualizer and BPM readout keep updating regardless.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActivelyDriving))]
    [NotifyPropertyChangedFor(nameof(IsCapActive))]
    private bool _isDrivingDevice;

    // Current music BPM from the beat detector; updated on every detected beat
    // regardless of IsDrivingDevice so the readout is always current.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCapActive))]
    private int _liveBpm;

    // Thrust rhythm: how many detected beats make up one device stroke. Divides the
    // music BPM down to the device BPM (see BeatToDeviceMapper). Defaults to EveryBeat.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRatioBadgeVisible))]
    [NotifyPropertyChangedFor(nameof(RatioBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsCapActive))]
    private ThrustRhythm _selectedRhythm = ThrustRhythm.EveryBeat;

    // Flips true on each beat while actively driving; reset to false after ~120 ms
    // by _beatTickTimer. Drives the live-dot DataTrigger in the view and keeps the
    // bool cycling (false→true) so DataTriggers always see the edge.
    [ObservableProperty]
    private bool _beatTick;

    // True when the device is actually being driven from live audio: there is a
    // signal AND the user has enabled device driving. Gates the device-side stats
    // (Device/Speed) and the BPM-paced beat pulse.
    public bool IsActivelyDriving => HasAudio && IsDrivingDevice;

    // Full-scale BPM reference. The design slider runs 0–240 and treats 240 as
    // "uncapped"; speed percentages are expressed against this same scale.
    private const int FullScaleBpm = 240;

    // Device BPM the mapper would apply: music BPM ÷ rhythm ratio, capped at MaxBpm.
    // 0 unless actively driving — matches the design, where the device columns read 0
    // while paused/silent. This is the ramp *target*; the value actually commanded (and
    // shown) is DeviceBpm, which the safety ramp moves toward this on the write loop.
    private int TargetDeviceBpm => IsActivelyDriving ? BeatToDeviceMapper.Map(LiveBpm, SelectedRhythm, MaxBpm) : 0;

    // The device BPM actually commanded right now: the safety ramp's output toward
    // TargetDeviceBpm (OpenPoints §6). Updated by PushDeviceBpm on the write loop, so the
    // on-screen Device stat follows the ramp rather than jumping to the target.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceSpeedPercent))]
    private int _deviceBpm;

    // Device speed as a percentage (§3.3). Uses the connected device's own BpmToPercent
    // so the readout matches what the hardware actually receives (e.g. a 100-BPM-max
    // Mini reports 100 % at 100 BPM, not 42 %). Falls back to the design's fixed 240
    // full-scale when no device is connected (mock-less preview / paused-no-device).
    public int DeviceSpeedPercent =>
        DeviceBpm <= 0 ? 0
        : _connectedDevice.CurrentDevice is { } device ? device.BpmToPercent(DeviceBpm)
        : (int)Math.Round(DeviceBpm / (double)FullScaleBpm * 100);

    // User-set ceiling on the device BPM (post-ratio). 240 = uncapped (slider maximum).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxBpmPercent))]
    [NotifyPropertyChangedFor(nameof(IsCapped))]
    [NotifyPropertyChangedFor(nameof(IsCapActive))]
    private int _maxBpm = FullScaleBpm;

    // The cap value as a percentage of full scale, for the readout next to the slider.
    public int MaxBpmPercent => (int)Math.Round(MaxBpm / (double)FullScaleBpm * 100);

    // A cap is in effect (below full scale) → drives the "Capped" pill in the slider header.
    public bool IsCapped => MaxBpm < FullScaleBpm;

    // The cap is actually limiting the output right now: capped, driving, and the
    // post-ratio music tempo has reached the ceiling (design's `postRatio >= maxBpm - 0.5`).
    // Drives the gold "Capped" badge on the Device stat.
    public bool IsCapActive =>
        IsActivelyDriving && IsCapped &&
        LiveBpm / (double)(int)SelectedRhythm >= MaxBpm - 0.5;

    // The "÷N" rhythm badge (shown centered between the Music and Device stats) is
    // visible whenever a non-1 rhythm is selected — independent of the driving state,
    // so the user can see the active divider even while paused. Deviates from the
    // design, which gated it on driving and placed it next to the Device number.
    public bool IsRatioBadgeVisible => SelectedRhythm != ThrustRhythm.EveryBeat;

    public string RatioBadgeText => $"÷{(int)SelectedRhythm}";

    // The three thrust-rhythm tiles, built once. Labels/descriptions match design §6.3.
    public ObservableCollection<ThrustRhythmOption> RhythmOptions { get; } =
    [
        new(ThrustRhythm.EveryBeat,     "Every beat",    "Thrust on every beat"),
        new(ThrustRhythm.EveryTwoBeats, "Every 2 beats", "Forward on 1, back on 2 — fuller stroke"),
        new(ThrustRhythm.EveryFourBeats,"Every 4 beats", "Two beats forward, two back — drawn-out"),
    ];

    // 56 logarithmic frequency bins, each clamped to [0, 1].
    // SpectrumBin is a reference type so {Binding Value} on the bar Border
    // resolves as a named-property binding; this propagates PropertyChanged
    // reliably through WPF's Freezable DataContext inheritance. The collection
    // itself never changes — only Value inside each bin changes — so ItemsControl
    // never recreates containers.
    public ObservableCollection<SpectrumBin> SpectrumBins { get; } =
        new(Enumerable.Range(0, 56).Select(_ => new SpectrumBin()));

    public SoundModeViewModel(
        IAudioCaptureService    audioService,
        SpectrumAnalyzer        spectrumAnalyzer,
        IBeatDetector           beatDetector,
        UserPreferencesStore    prefsStore,
        IConnectedDeviceService connectedDevice)
    {
        _audioService     = audioService;
        _spectrumAnalyzer = spectrumAnalyzer;
        _beatDetector     = beatDetector;
        _prefsStore       = prefsStore;
        _connectedDevice  = connectedDevice;

        _audioService.StateChanged         += OnCaptureStateChanged;
        _spectrumAnalyzer.SpectrumUpdated  += OnSpectrumUpdated;
        _beatDetector.BeatDetected         += OnBeatDetected;

        _bleWriteTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BleWriteIntervalMs) };
        _bleWriteTimer.Tick += OnBleWriteTimerTick;

        _safetyRamp = new DeviceSpeedRamp(SafetyRampJumpThresholdBpm, SafetyRampMaxBpmPerSecond, BleWriteIntervalMs);

        _beatTickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _beatTickTimer.Tick += OnBeatTickTimerTick;

        _audioHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AudioHoldMaxMs) };
        _audioHoldTimer.Tick += OnAudioHoldTimerTick;

        _persistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _persistTimer.Tick += OnPersistTimerTick;

        LoadPreferences();
        UpdateRhythmSelection();
    }

    public async Task InitializeAsync()
    {
        IsDrivingDevice = false;
        _safetyRamp.Reset();   // fresh tab entry starts the device at 0, no in-flight ramp
        await _audioService.StartAsync();
    }

    public async Task DeactivateAsync()
    {
        FlushPendingPreferences();  // persist any pending rhythm/cap change before leaving the tab
        IsDrivingDevice = false;   // triggers OnIsDrivingDeviceChanged → stops timer + clears BeatTick
        await _audioService.StopAsync();
        // Stop the hold timer so it cannot fire a HasAudio change after tab exit.
        _audioHoldTimer.Stop();
        // Reset HasAudio synchronously so the idle overlay appears immediately on re-entry.
        HasAudio = false;
    }

    [RelayCommand]
    private void ToggleDrivingDevice()
    {
        IsDrivingDevice = !IsDrivingDevice;
    }

    [RelayCommand]
    private void SelectRhythm(ThrustRhythmOption option)
    {
        if (option is null) return;
        SelectedRhythm = option.Rhythm;
    }

    // Keeps each tile's IsSelected flag in sync with SelectedRhythm so the active-tile
    // highlight (a DataTrigger on IsSelected) tracks the current choice.
    private void UpdateRhythmSelection()
    {
        foreach (var option in RhythmOptions)
            option.IsSelected = option.Rhythm == SelectedRhythm;
    }

    partial void OnSelectedRhythmChanged(ThrustRhythm value)
    {
        UpdateRhythmSelection();
        SchedulePersist();
    }

    partial void OnMaxBpmChanged(int value) => SchedulePersist();

    // ── Preference persistence ─────────────────────────────────────────────────

    private void LoadPreferences()
    {
        var prefs = _prefsStore.Load();
        _suppressPersist = true;   // applying loaded values must not trigger a write-back
        SelectedRhythm = prefs.SelectedRhythm;
        MaxBpm = prefs.MaxBpm;
        _suppressPersist = false;
    }

    // Restart the debounce so a burst of changes (e.g. a slider drag) collapses to a
    // single write shortly after the user stops adjusting.
    private void SchedulePersist()
    {
        if (_suppressPersist) return;
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private void OnPersistTimerTick(object? sender, EventArgs e)
    {
        _persistTimer.Stop();
        SavePreferences();
    }

    // Write immediately, cancelling any pending debounce. Called on tab deactivation
    // and app exit so an in-flight change isn't lost.
    public void FlushPendingPreferences()
    {
        if (!_persistTimer.IsEnabled) return;
        _persistTimer.Stop();
        SavePreferences();
    }

    // Update only this mode's fields via load-modify-save so the Settings screen's Theme
    // (a separate writer of the same file) isn't clobbered by a full-object Save.
    private void SavePreferences()
        => _prefsStore.Update(p => { p.SelectedRhythm = SelectedRhythm; p.MaxBpm = MaxBpm; });

    // Called by the global emergency stop. Disables device driving so no further
    // BPM is sent until the user opts back in; the bound play/pause button flips
    // back to its "off" state and OnIsDrivingDeviceChanged stops the pulse + tick.
    // Capture and beat detection keep running (same as a normal toggle-off).
    public void ForceStop() => IsDrivingDevice = false;

    // ── Property-change side effects ───────────────────────────────────────────

    partial void OnIsDrivingDeviceChanged(bool value)
    {
        if (!value)
        {
            // Stop the timer and clear the tick immediately so no residual
            // flashes appear after the user pauses or the tab is deactivated.
            _beatTickTimer.Stop();
            BeatTick = false;
        }

        UpdatePulseTimer();
        UpdateDeviceDriving();
    }

    // LiveBpm changed → re-pace the pulse so the ring/dot keep tracking the readout.
    partial void OnLiveBpmChanged(int value) => UpdatePulseTimer();

    // Audio came or went → start/stop the pulse and the device-send loop alongside
    // the driving gate (HasAudio is half of IsActivelyDriving).
    partial void OnHasAudioChanged(bool value)
    {
        UpdatePulseTimer();
        UpdateDeviceDriving();
    }

    // ── Device driving (§3.1 / §3.2) ───────────────────────────────────────────

    // Starts or stops the 50 ms BLE write loop to match IsActivelyDriving. On the
    // rising edge it pushes the first value immediately (no 50 ms wait); on the
    // falling edge it releases the device with an immediate 0 (PushDeviceBpm sends
    // DeviceBpm, which is 0 once not actively driving) and stops the loop.
    private void UpdateDeviceDriving()
    {
        if (IsActivelyDriving)
        {
            if (!_bleWriteTimer.IsEnabled)
            {
                _bleWriteTimer.Start();
                PushDeviceBpm();
            }
        }
        else
        {
            _bleWriteTimer.Stop();
            PushDeviceBpm();   // DeviceBpm == 0 here → immediate stop command
        }
    }

    private void OnBleWriteTimerTick(object? sender, EventArgs e) => PushDeviceBpm();

    // Steps the safety ramp one tick toward the current target and commands the result,
    // writing to the device only when the commanded value changed (so a steady tempo
    // produces no redundant BLE traffic). The ramp gates large upward jumps in the device
    // BPM (OpenPoints §6); downward/small changes pass straight through. Note it must run
    // every tick even when the target is steady, because an in-flight ramp keeps stepping.
    // The cap to the device's physical max happens inside SetTargetBpmAsync. This is a
    // device-side limit, separate from TempoSmoother, which gates music-BPM overshoot upstream.
    private void PushDeviceBpm()
    {
        int commanded = _safetyRamp.Advance(TargetDeviceBpm);   // 0 whenever !IsActivelyDriving
        if (commanded != DeviceBpm) DeviceBpm = commanded;      // UI stat + % follow the ramp

        if (_connectedDevice.CurrentDevice is not { } device) return;
        if (commanded == _lastSentBpm) return;

        _lastSentBpm = commanded;
        _ = device.SetTargetBpmAsync(commanded);
    }

    // Monotonic millisecond clock for the refractory gate. Not DateTimeOffset: wall-clock
    // adjustments must not disturb pulse timing.
    private double NowMs => _pulseClock.Elapsed.TotalMilliseconds;

    // Tracks the current beat period for the refractory gate and arms/disarms the onset-driven
    // pulse. Pulses only while actively driving (device-driving enabled + audio) and a tempo is
    // known. On the rising edge of that condition, reset _lastPulseMs so the first onset fires
    // immediately instead of being gated against a stale time. The flash itself is fired by the
    // onsets in OnBeatDetected — there is no timer here.
    private void UpdatePulseTimer()
    {
        if (IsActivelyDriving && LiveBpm > 0)
        {
            _periodMs = 60000.0 / LiveBpm;
            if (!_pulseActive)
            {
                _pulseActive = true;
                _lastPulseMs = double.NegativeInfinity;
            }
        }
        else
        {
            _pulseActive = false;
        }
    }

    // Fires one visual pulse. Drives both the BeatTick DataTrigger (live dot) and the BeatPulse
    // animation (ring) from the onset that triggered it.
    private void FirePulse()
    {
        _lastPulseMs = NowMs;

        // BeatTick: force a false→true edge even if the previous pulse never had time to reset
        // (high BPM). Stop the reset timer first so OnBeatTickTimerTick cannot fire between the sets.
        _beatTickTimer.Stop();
        BeatTick = false;   // ensure the DataTrigger sees the rising edge
        BeatTick = true;
        _beatTickTimer.Start();

        // Separate event for the imperative ring animation that restarts cleanly at any beat rate.
        BeatPulse?.Invoke();
    }

    // ── Audio thread callbacks ─────────────────────────────────────────────────

    // Runs on the NAudio/Task.Run audio thread; marshals HasAudio update to the UI thread.
    private void OnCaptureStateChanged(object? sender, AudioCaptureState state)
    {
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (state == AudioCaptureState.Running)
                HasAudio = true;
            else if (!_audioHoldTimer.IsEnabled)
                HasAudio = false;   // no recent beat holding us up → reflect reality
            // else: a recent beat is holding HasAudio=true; ignore the transient NoSignal.
        });
    }

    // Runs on the audio thread at ~30 fps; marshals 56 Value updates to the UI thread.
    // Writing SpectrumBin.Value fires PropertyChanged on the existing objects —
    // no CollectionChanged, so ItemsControl containers are never recreated.
    private void OnSpectrumUpdated(object? sender, double[] bins)
    {
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            for (int i = 0; i < bins.Length; i++)
                SpectrumBins[i].Value = Math.Clamp(bins[i], 0.0, 1.0);
        });
    }

    // Runs on the NAudio audio thread; marshals all beat-related UI updates to
    // the UI dispatcher so DispatcherTimer and ObservableProperty writes are safe.
    private void OnBeatDetected(object? sender, BeatEventArgs e)
    {
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            // Always track the current BPM so the readout is up-to-date the
            // instant the user presses Play, even if they were watching paused.
            LiveBpm = _beatDetector.CurrentBpm;

            // A detected beat means music is playing even if the instant is silent
            // (sparse/slow source). Keep the overlay hidden and rearm the hold window.
            HasAudio = true;
            // Rearm the dropout window scaled to the current tempo, so a fast source
            // releases HasAudio within a few missed beats instead of a fixed 4 s.
            _audioHoldTimer.Stop();
            _audioHoldTimer.Interval = TimeSpan.FromMilliseconds(HoldMsForBpm(LiveBpm));
            _audioHoldTimer.Start();

            // Fire the visual pulse on the onset itself so the flash lands on the beat (the onset
            // shares the spectrum's audio path, so it is already aligned to the audio). The gate
            // collapses the many transients per beat on dense music to one flash: ignore onsets that
            // arrive within PulseGateFraction of a beat after the last pulse. HasAudio is set above,
            // so IsActivelyDriving reflects this beat. Period is known here once LiveBpm > 0.
            if (IsActivelyDriving && _periodMs > 0 && NowMs - _lastPulseMs >= PulseGateFraction * _periodMs)
                FirePulse();
        });
    }

    // ── UI thread ─────────────────────────────────────────────────────────────

    private void OnBeatTickTimerTick(object? sender, EventArgs e)
    {
        BeatTick = false;
        _beatTickTimer.Stop();
    }

    // Hold window expired with no new beat: fall back to the live capture state.
    private void OnAudioHoldTimerTick(object? sender, EventArgs e)
    {
        _audioHoldTimer.Stop();
        HasAudio = _audioService.State == AudioCaptureState.Running;
    }
}
