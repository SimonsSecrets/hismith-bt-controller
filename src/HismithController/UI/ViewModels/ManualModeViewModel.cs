using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HismithController.Devices;

namespace HismithController.ViewModels;

public enum ManualTimerState
{
    Idle,       // enabled but not counting — machine held at 0, time fields editable
    Running,    // counting down — machine driven live
    Paused      // frozen mid-countdown — machine held at 0
}

public partial class ManualModeViewModel : ObservableObject
{
    private readonly IConnectedDeviceService _connectedDevice;

    private DispatcherTimer? _rampTimer;
    private DispatcherTimer? _bleWriteDebounce;
    private DispatcherTimer? _beatPulseTimer;
    private DispatcherTimer? _countdownTimer;

    // Countdown bookkeeping (UI thread only). _initialTotalSeconds is captured at Start so
    // Reset/finish can restore the value the countdown began from.
    private int _remainingSeconds;
    private int _initialTotalSeconds;

    public event Action? BeatPulse;

    private double _rampPosition;
    private double _rampStep;
    private int _rampStart;
    private int _rampTarget;
    private int _rampDirection;

    private int _targetBpm;
    private bool _settingFromRamp;
    private bool _isDragging;
    private bool _bpmFieldFocused;
    private bool _percentFieldFocused;

    private int _lastBleSentBpm = -1;
    private int _lastBleSentTickMs;

    private const int UiTickMs = 16;
    private const int BleMinIntervalMs = 50;
    private const int RampMsPerBpm = 12;  // constant rate: ~83 BPM/sec

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedSpeedPercent))]
    private int _displayedBpm;

    [ObservableProperty]
    private int _maxBpm = 100;

    [ObservableProperty]
    private string _bpmFieldText = "0";

    [ObservableProperty]
    private string _percentFieldText = "0";

    // ---- Countdown Timer (Manual mode) ----
    // Backed by a string ("On"/"Off") so it binds directly to the SegButton pill via
    // StringEqualConverter, matching the theme toggle in Settings.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimerEnabled))]
    [NotifyCanExecuteChangedFor(nameof(StartOrPauseTimerCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetTimerCommand))]
    private string _timerEnableChoice = "Off";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TransportLabel))]
    [NotifyPropertyChangedFor(nameof(CanEditTime))]
    [NotifyCanExecuteChangedFor(nameof(StartOrPauseTimerCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetTimerCommand))]
    private ManualTimerState _timerState = ManualTimerState.Idle;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOrPauseTimerCommand))]
    private int _timerHours;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOrPauseTimerCommand))]
    private int _timerMinutes = 5;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartOrPauseTimerCommand))]
    private int _timerSeconds;

    public bool TimerEnabled => TimerEnableChoice == "On";

    // The configured countdown length from the editable fields (used before Start).
    private int TotalConfiguredSeconds => TimerHours * 3600 + TimerMinutes * 60 + TimerSeconds;

    public string TransportLabel => TimerState switch
    {
        ManualTimerState.Running => "Pause",
        ManualTimerState.Paused => "Resume",
        _ => "Start"
    };

    // Time fields may only be edited while idle; during a countdown they are a read-only readout.
    public bool CanEditTime => TimerState == ManualTimerState.Idle;

    public ObservableCollection<PresetItem> Presets { get; } = [];

    public int DisplayedSpeedPercent => Device?.BpmToPercent(DisplayedBpm) ?? 0;

    private IDevice? Device => _connectedDevice.CurrentDevice;

    public ManualModeViewModel(IConnectedDeviceService connectedDevice)
    {
        _connectedDevice = connectedDevice;
        _connectedDevice.DeviceChanged += (_, device) => ApplyDevice(device);
        ApplyDevice(_connectedDevice.CurrentDevice);
    }

    private void ApplyDevice(IDevice? device)
    {
        Presets.Clear();
        if (device is not null)
        {
            MaxBpm = device.MaxBpm;
            foreach (var preset in device.Presets)
                Presets.Add(new PresetItem(preset.Name, preset.Bpm));
        }
        else
        {
            MaxBpm = 100;
        }
        UpdatePresetActiveStates();
        OnPropertyChanged(nameof(DisplayedSpeedPercent));
        RefreshFieldText();
    }

    partial void OnDisplayedBpmChanged(int oldValue, int newValue)
    {
        if (!_bpmFieldFocused)
            BpmFieldText = newValue.ToString();
        if (!_percentFieldFocused)
            PercentFieldText = DisplayedSpeedPercent.ToString();

        if (_settingFromRamp) return;

        if (_isDragging)
        {
            // Thumb drag — direct drive, no ramp.
            StopRamp();
            _targetBpm = newValue;
            UpdatePresetActiveStates();
            RestartBleDebounce();
        }
        else
        {
            // Slider track click (IsMoveToPointEnabled jump) — revert and ramp from old to new.
            _settingFromRamp = true;
            DisplayedBpm = oldValue;
            _settingFromRamp = false;
            _targetBpm = newValue;
            UpdatePresetActiveStates();
            BeginRamp(_targetBpm);
        }
    }

    public void NotifyDragging(bool dragging)
    {
        if (dragging)
        {
            // Cancel any in-flight ramp (e.g. from a preceding track click) so the drag drives directly.
            StopRamp();
            StopBeatPulse();
            _isDragging = true;
        }
        else
        {
            _isDragging = false;
            // Drag ended; if we're at-target (no ramp in flight, non-zero), resume pulsing.
            if (_rampTimer is null && DisplayedBpm > 0)
                StartBeatPulse();
        }
    }

    public void SetTargetFromPercent(int percent)
    {
        if (Device is null) return;
        _targetBpm = Math.Clamp(Device.PercentToBpm(percent), 0, MaxBpm);
        UpdatePresetActiveStates();
        BeginRamp(_targetBpm);
    }

    public void SetTargetBpm(int bpm)
    {
        _targetBpm = Math.Clamp(bpm, 0, MaxBpm);
        UpdatePresetActiveStates();
        BeginRamp(_targetBpm);
    }

    [RelayCommand]
    private void SetPreset(PresetItem preset)
    {
        if (preset is null) return;
        _targetBpm = preset.Bpm;
        UpdatePresetActiveStates();
        BeginRamp(_targetBpm);
    }

    public void NotifyBpmFieldFocus(bool focused)
    {
        _bpmFieldFocused = focused;
        if (!focused)
            BpmFieldText = DisplayedBpm.ToString();
    }

    public void NotifyPercentFieldFocus(bool focused)
    {
        _percentFieldFocused = focused;
        if (!focused)
            PercentFieldText = DisplayedSpeedPercent.ToString();
    }

    public Task InitializeAsync()
    {
        StopRamp();
        StopBeatPulse();
        StopCountdown();
        TimerState = ManualTimerState.Idle;
        _targetBpm = 0;
        _settingFromRamp = true;
        DisplayedBpm = 0;
        _settingFromRamp = false;
        _lastBleSentBpm = -1;
        ApplyDevice(Device);
        return Task.CompletedTask;
    }

    public void ForceStop()
    {
        StopRamp();
        StopBeatPulse();
        // Cancel any countdown (covers footer Stop, disconnect, mode-switch — all call here).
        // TimerEnableChoice is left as the user set it; only the countdown is halted.
        StopCountdown();
        TimerState = ManualTimerState.Idle;
        _targetBpm = 0;
        _settingFromRamp = true;
        DisplayedBpm = 0;
        _settingFromRamp = false;
        _lastBleSentBpm = 0;
        _lastBleSentTickMs = Environment.TickCount;
        UpdatePresetActiveStates();
    }

    private void RefreshFieldText()
    {
        if (!_bpmFieldFocused)
            BpmFieldText = DisplayedBpm.ToString();
        if (!_percentFieldFocused)
            PercentFieldText = DisplayedSpeedPercent.ToString();
    }

    private void UpdatePresetActiveStates()
    {
        foreach (var preset in Presets)
            preset.IsActive = preset.Bpm == _targetBpm;
    }

    private void RestartBleDebounce()
    {
        if (_bleWriteDebounce == null)
        {
            _bleWriteDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _bleWriteDebounce.Tick += (_, _) =>
            {
                _bleWriteDebounce.Stop();
                if (Device is { } device)
                    _ = device.SetTargetBpmAsync(Gate(DisplayedBpm));
            };
        }
        _bleWriteDebounce.Stop();
        _bleWriteDebounce.Start();
    }

    private void BeginRamp(int newTarget)
    {
        newTarget = Math.Clamp(newTarget, 0, MaxBpm);
        StopRamp();
        StopBeatPulse();

        _rampStart = DisplayedBpm;
        _rampTarget = newTarget;
        int delta = Math.Abs(newTarget - _rampStart);

        if (delta == 0)
        {
            StartBeatPulse();
            return;
        }

        _rampDirection = Math.Sign(newTarget - _rampStart);
        _rampPosition = 0;

        // Constant rate: duration is proportional to delta.
        int durationMs = delta * RampMsPerBpm;
        int ticksNeeded = Math.Max(durationMs / UiTickMs, 1);
        _rampStep = (double)delta / ticksNeeded;

        _rampTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(UiTickMs) };
        _rampTimer.Tick += OnRampTick;
        _rampTimer.Start();
    }

    private void OnRampTick(object? sender, EventArgs e)
    {
        _rampPosition += _rampStep;
        int newSpeed = _rampStart + (int)Math.Round(_rampPosition) * _rampDirection;
        newSpeed = Math.Clamp(newSpeed,
            Math.Min(_rampStart, _rampTarget),
            Math.Max(_rampStart, _rampTarget));

        _settingFromRamp = true;
        DisplayedBpm = newSpeed;
        _settingFromRamp = false;

        bool atTarget = newSpeed == _rampTarget;
        int nowMs = Environment.TickCount;
        bool dueByTime = nowMs - _lastBleSentTickMs >= BleMinIntervalMs;
        // Dedupe on the *gated* value so a gated ramp (timer armed but not counting) emits a
        // single 0 rather than a stream of them as the UI value animates.
        int commanded = Gate(newSpeed);
        if (commanded != _lastBleSentBpm && (atTarget || dueByTime))
        {
            _lastBleSentBpm = commanded;
            _lastBleSentTickMs = nowMs;
            if (Device is { } device)
                _ = device.SetTargetBpmAsync(commanded);
        }

        if (atTarget)
        {
            StopRamp();
            StartBeatPulse();
        }
    }

    private void StartBeatPulse()
    {
        StopBeatPulse();
        if (DisplayedBpm <= 0) return;

        // First beat fires immediately so the user gets feedback the moment
        // the ramp settles (and also covers the delta==0 already-at-target case).
        BeatPulse?.Invoke();

        int intervalMs = Math.Max(60_000 / DisplayedBpm, 120);
        _beatPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        _beatPulseTimer.Tick += (_, _) => BeatPulse?.Invoke();
        _beatPulseTimer.Start();
    }

    private void StopBeatPulse()
    {
        _beatPulseTimer?.Stop();
        _beatPulseTimer = null;
    }

    private void StopRamp()
    {
        _rampTimer?.Stop();
        _rampTimer = null;
    }

    // ================= Countdown Timer =================

    // The machine is driven only when the timer is off entirely, or on and actively counting.
    // In every other timer state (armed-idle, paused, finished) the device is held at 0.
    private bool TimerGating => TimerEnabled && TimerState != ManualTimerState.Running;

    private int Gate(int bpm) => TimerGating ? 0 : bpm;

    // Pushes the current speed to the device immediately, honoring the gate. Called on every
    // timer transition so the machine starts/stops the instant the state changes.
    private void ReconcileDevice()
    {
        int commanded = Gate(DisplayedBpm);
        _lastBleSentBpm = commanded;
        _lastBleSentTickMs = Environment.TickCount;
        if (Device is { } device)
            _ = device.SetTargetBpmAsync(commanded);
    }

    partial void OnTimerEnableChoiceChanged(string value)
    {
        if (TimerEnabled)
        {
            // Arm: stop any live motion and hold at 0 until the countdown starts.
            StopCountdown();
            TimerState = ManualTimerState.Idle;
        }
        else
        {
            // Disabled: back to plain live manual mode; resume whatever the slider shows.
            StopCountdown();
            TimerState = ManualTimerState.Idle;
        }
        ReconcileDevice();
    }

    partial void OnTimerHoursChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 99);
        if (clamped != value) TimerHours = clamped;
    }

    partial void OnTimerMinutesChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 59);
        if (clamped != value) TimerMinutes = clamped;
    }

    partial void OnTimerSecondsChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 59);
        if (clamped != value) TimerSeconds = clamped;
    }

    private bool CanStartOrPauseTimer() => TimerEnabled && TimerState switch
    {
        ManualTimerState.Running => true,
        ManualTimerState.Paused => _remainingSeconds > 0,
        _ => TotalConfiguredSeconds > 0
    };

    [RelayCommand(CanExecute = nameof(CanStartOrPauseTimer))]
    private void StartOrPauseTimer()
    {
        switch (TimerState)
        {
            case ManualTimerState.Idle:
                _initialTotalSeconds = TotalConfiguredSeconds;
                if (_initialTotalSeconds <= 0) return;
                _remainingSeconds = _initialTotalSeconds;
                TimerState = ManualTimerState.Running;
                StartCountdown();
                ReconcileDevice();      // begins driving the machine at the armed speed
                break;

            case ManualTimerState.Running:
                TimerState = ManualTimerState.Paused;
                StopCountdown();
                ReconcileDevice();      // gated → 0: machine pauses
                break;

            case ManualTimerState.Paused:
                TimerState = ManualTimerState.Running;
                StartCountdown();
                ReconcileDevice();      // resumes driving from where it left off
                break;
        }
    }

    private bool CanResetTimer() => TimerState != ManualTimerState.Idle;

    [RelayCommand(CanExecute = nameof(CanResetTimer))]
    private void ResetTimer()
    {
        StopCountdown();
        TimerState = ManualTimerState.Idle;
        _remainingSeconds = _initialTotalSeconds;
        WriteRemainingToFields();
        ReconcileDevice();              // gated → 0: machine stops until Start
    }

    private void StartCountdown()
    {
        StopCountdown();
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += OnCountdownTick;
        _countdownTimer.Start();
    }

    private void StopCountdown()
    {
        _countdownTimer?.Stop();
        _countdownTimer = null;
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            // Reached zero: stop the machine and re-arm at the initial value for an easy restart.
            StopCountdown();
            TimerState = ManualTimerState.Idle;
            _remainingSeconds = _initialTotalSeconds;
            WriteRemainingToFields();
            ReconcileDevice();          // gated → 0
            return;
        }
        WriteRemainingToFields();
    }

    // Mirrors _remainingSeconds into the H/M/S fields so they double as the live readout.
    private void WriteRemainingToFields()
    {
        TimerHours = _remainingSeconds / 3600;
        TimerMinutes = _remainingSeconds % 3600 / 60;
        TimerSeconds = _remainingSeconds % 60;
    }
}
