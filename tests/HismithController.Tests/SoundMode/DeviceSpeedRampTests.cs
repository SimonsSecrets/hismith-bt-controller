using HismithController.SoundMode;

namespace HismithController.Tests.SoundMode;

// DeviceSpeedRamp is the pure device-side safety ramp (OpenPoints §6): a large *upward*
// jump in the commanded device BPM (≥ 80) is approached at a fixed rate (40 BPM/s) instead
// of instantly, while downward and small upward changes pass straight through. The
// production cadence is one Advance per 50 ms BLE write tick, so 60 BPM/s = 3 BPM/tick.
public class DeviceSpeedRampTests
{
    // Same parameters SoundModeViewModel uses: ≥ 80 BPM up-jump ramps; 60 BPM/s; 50 ms tick.
    private static DeviceSpeedRamp NewRamp() => new(jumpThresholdBpm: 80, maxBpmPerSecond: 60, tickMs: 50);

    [Fact]
    public void DownwardChange_SnapsImmediately()
    {
        var r = NewRamp();
        r.Advance(200);                       // start somewhere (large jump from 0 ramps...)
        r.Reset(200);                         // place at 200 without ramping for a clean down test
        Assert.Equal(50, r.Advance(50));      // slowing is never delayed
    }

    [Fact]
    public void SmallUpwardChange_SnapsImmediately()
    {
        var r = NewRamp();
        r.Reset(100);
        // +79 is under the 80 threshold → applied at once.
        Assert.Equal(179, r.Advance(179));
    }

    [Fact]
    public void Boundary_Plus79Snaps_Plus80Ramps()
    {
        var snap = NewRamp();
        snap.Reset(100);
        Assert.Equal(179, snap.Advance(179)); // +79 snaps

        var ramp = NewRamp();
        ramp.Reset(100);
        Assert.Equal(103, ramp.Advance(180)); // +80 ramps: first 3 BPM step
    }

    [Fact]
    public void LargeUpwardJump_RampsAtRateAndReachesTarget()
    {
        var r = NewRamp();
        int target = 200;                     // +200 from 0 → ramp
        int prev = 0;
        int ticks = 0;
        int value;
        do
        {
            value = r.Advance(target);
            Assert.True(value - prev <= 3, $"step {value - prev} exceeded 3 BPM/tick");
            prev = value;
            ticks++;
        }
        while (value != target && ticks < 1000);

        Assert.Equal(target, value);
        // 200 BPM at 3 BPM/tick = 67 ticks (ceil; ≈ 3.3 s at 50 ms) — confirms ~60 BPM/s.
        Assert.Equal(67, ticks);
    }

    [Fact]
    public void FromZero_TargetAtOrAboveThreshold_Ramps()   // paused → live onto a fast track
    {
        var r = NewRamp();
        Assert.Equal(3, r.Advance(120));      // first step, not an instant jump to 120
    }

    [Fact]
    public void FromZero_TargetBelowThreshold_Snaps()        // paused → live onto a slow track
    {
        var r = NewRamp();
        Assert.Equal(60, r.Advance(60));      // +60 from 0 is under 80 → instant
    }

    [Fact]
    public void SecondHigherTarget_MidRamp_ContinuesTowardNewTarget()
    {
        var r = NewRamp();
        r.Advance(150);                       // start ramping toward 150 → 3
        r.Advance(150);                       // now at 6
        Assert.Equal(9, r.Advance(300));      // raise target mid-ramp: keeps stepping, no jump
        Assert.Equal(12, r.Advance(300));     // continues toward the new, higher target
    }

    [Fact]
    public void SecondLowerTarget_MidRamp_SnapsDown()
    {
        var r = NewRamp();
        for (int i = 0; i < 10; i++) r.Advance(240); // ramp up to 30
        Assert.Equal(30, r.Current);
        Assert.Equal(10, r.Advance(10));      // target drops below current → snap down at once
    }

    [Fact]
    public void RampShrinkingGapBelowThreshold_KeepsRamping()
    {
        // Once a ramp is in flight it must not finish in one jump when the remaining gap
        // drops below the 80 threshold.
        var r = NewRamp();
        for (int i = 0; i < 50; i++) r.Advance(200); // at 100, gap to 200 now 100... keep going
        // Drive until within < 80 of target, then assert it still steps by 2, not a snap.
        while (200 - r.Current >= 80) r.Advance(200);
        int before = r.Current;
        Assert.Equal(before + 3, r.Advance(200));
    }

    [Fact]
    public void Reset_SnapsAndClearsRamping()
    {
        var r = NewRamp();
        r.Advance(200);                       // ramping
        r.Reset(0);
        Assert.Equal(0, r.Current);
        // A fresh large jump after reset starts a new ramp (not treated as in-flight).
        Assert.Equal(3, r.Advance(120));
    }
}
