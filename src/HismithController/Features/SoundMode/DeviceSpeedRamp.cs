namespace HismithController.SoundMode;

// Safety ramp for sound-mode device output (OpenPoints §6). A large *upward* jump in the
// commanded device BPM (≥ jumpThresholdBpm) is approached gradually at a fixed maximum rate
// (maxBpmPerSecond) instead of being applied instantly, so the device never lurches from
// slow to fast in a single step — e.g. a genuine large tempo increase, or resuming from
// pause onto a fast track. Downward changes and small upward changes are applied immediately
// (slowing is never delayed, and emergency stop stays instant).
//
// Pure and stateful: call Advance once per output tick with the latest target; it returns
// the BPM to command this tick. Kept free of any timer/dispatcher so it is unit-testable
// (mirrors TempoSmoother). The caller (SoundModeViewModel's 50 ms write loop) supplies the
// cadence via tickMs.
public sealed class DeviceSpeedRamp
{
    private readonly int    _jumpThresholdBpm;
    private readonly double _maxBpmPerTick;

    // _current is kept as a double so a non-integer per-tick step accumulates without drift;
    // the commanded value is the rounded view (Current). _ramping latches an in-flight ramp.
    private double _current;
    private bool   _ramping;

    public DeviceSpeedRamp(int jumpThresholdBpm, double maxBpmPerSecond, int tickMs)
    {
        _jumpThresholdBpm = jumpThresholdBpm;
        _maxBpmPerTick    = maxBpmPerSecond * tickMs / 1000.0;
    }

    public int Current => (int)Math.Round(_current);

    // Advance one tick toward target and return the BPM to command now.
    public int Advance(int target)
    {
        if (target <= _current)
        {
            // Downward or equal: apply immediately — slowing is never delayed.
            _current = target;
            _ramping = false;
            return Current;
        }

        // Upward. Start ramping only when the jump is large; but once a ramp is in flight,
        // keep ramping until the target is reached even as the remaining gap drops below the
        // threshold — otherwise a started ramp would be finished in one jump. This latch also
        // makes the second-change edge cases fall out: a higher target keeps stepping here, a
        // downward target takes the snap branch above.
        if (!_ramping && target - _current < _jumpThresholdBpm)
        {
            _current = target;   // small up-step: apply immediately
            return Current;
        }

        _ramping = true;
        _current = Math.Min(_current + _maxBpmPerTick, target);
        if (_current >= target) _ramping = false;
        return Current;
    }

    // Snap to a known value without ramping (tab init / teardown).
    public void Reset(int value = 0)
    {
        _current = value;
        _ramping = false;
    }
}
