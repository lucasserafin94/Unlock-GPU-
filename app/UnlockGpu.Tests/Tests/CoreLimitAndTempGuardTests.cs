using UnlockGpu.Core.Model;
using UnlockGpu.Core.Services;

namespace UnlockGpu.Tests;

/// <summary>Core clock cap (range from the driver, state per boot, profiles, reset) and the temperature guard.</summary>
public sealed class CoreLimitTests : TempDirTest
{
    readonly FakeGpu _gpu = new();
    static readonly DateTime Boot = new(2026, 11, 24, 8, 0, 0, DateTimeKind.Utc);

    CoreClockLimitService Create(WriteGate? gate = null) => new(_gpu, Paths, Log, gate, () => Boot);

    [Test]
    public void Limit_UsesDriverRange_AndIsRemembered()
    {
        var svc = Create();
        Check.Equal((210u, 3090u), svc.Range!.Value);
        var r = svc.Limit(2400);
        Check.True(r.Ok, r.ErrorText);
        Check.Equal((210u, 2400u), _gpu.CoreLock!.Value);
        Check.Equal(2400u, svc.ActiveMaxMHz);
        Check.Equal(2400u, Create().ActiveMaxMHz);   // another instance in the same boot sees it

        Check.True(svc.Remove().Ok);
        Check.Equal((uint?)null, svc.ActiveMaxMHz);
        Check.Equal(((uint, uint)?)null, _gpu.CoreLock);
    }

    [Test]
    public void Limit_OutsideRange_IsRejectedWithoutCallingDriver()
    {
        var svc = Create();
        var r = svc.Limit(5000);
        Check.False(r.Ok);
        Check.Equal(ServiceTextKeys.CoreLimitOutOfRange, ApplyError.Split(r.ErrorText).Key);
        Check.Equal(0, _gpu.CoreLockCalls);
    }

    [Test]
    public void Limit_DriverRefusal_IsReported_AndNotRemembered()
    {
        _gpu.CoreLockRc = 3;
        var svc = Create();
        var r = svc.Limit(2400);
        Check.False(r.Ok);
        Check.Equal(ServiceTextKeys.CoreLimitDriver, ApplyError.Split(r.ErrorText).Key);
        Check.Equal((uint?)null, svc.ActiveMaxMHz);
    }

    [Test]
    public void State_FromPreviousBoot_IsIgnored()
    {
        Check.True(Create().Limit(2400).Ok);
        var nextBoot = new CoreClockLimitService(_gpu, Paths, Log, null, () => Boot.AddHours(5));
        Check.Equal((uint?)null, nextBoot.ActiveMaxMHz);
    }

    [Test]
    public void Limit_IsRefused_WhileTunerHoldsGate()
    {
        var gate = new WriteGate();
        var svc = Create(gate);
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var tuner = Task.Run(() => { using (gate.EnterTuner()) { ready.Set(); release.Wait(TimeSpan.FromSeconds(5)); } });
        Check.True(ready.Wait(TimeSpan.FromSeconds(5)));
        var r = svc.Limit(2400);
        release.Set();
        tuner.Wait(TimeSpan.FromSeconds(5));
        Check.False(r.Ok);
        Check.Equal(ServiceTextKeys.TunerBusy, ApplyError.Split(r.ErrorText).Key);
        Check.Equal(0, _gpu.CoreLockCalls);
    }

    [Test]
    public void Profile_AppliesCapturesAndResetsTheLimit()
    {
        var core = Create();
        var applier = new ProfileApplier(_gpu, new OffsetService(_gpu, Log), new VramLockService(_gpu, Paths, Log),
            new PowerService(_gpu, Paths, Log), Log, core);
        var results = applier.Apply(new Profile { Name = "uv", CoreOffsetMHz = 150, CoreClockMaxMHz = 2400 });
        Check.True(results.All(r => r.Ok));
        Check.Equal(2400u, core.ActiveMaxMHz);
        Check.Equal(2400u, applier.Capture("now").CoreClockMaxMHz);

        var reset = applier.ResetToDefaults();
        Check.True(reset.All(r => r.Ok));
        Check.Equal((uint?)null, core.ActiveMaxMHz);
        Check.Equal(1, _gpu.CoreResetCalls);
    }

    ProfileApplier Applier(CoreClockLimitService core) => new(_gpu, new OffsetService(_gpu, Log), new VramLockService(_gpu, Paths, Log),
        new PowerService(_gpu, Paths, Log), Log, core);

    [Test]
    public void Reset_AlwaysAsksTheDriver_ButReportsOnlyARecordedLimit()
    {
        // The state can be lost while the cap is still in the driver; a laptop without support must not show an error.
        Check.Equal(2, Applier(Create()).ResetToDefaults().Count);
        Check.Equal(1, _gpu.CoreResetCalls);
    }

    [Test]
    public void ProfileSavedWithoutLimit_RemovesTheLimitOfAnotherProfile()
    {
        var core = Create();
        var applier = Applier(core);
        var plain = applier.Capture("plain");
        Check.Equal(0u, plain.CoreClockMaxMHz);
        Check.True(core.Limit(2400).Ok);
        Check.True(applier.Apply(plain).All(r => r.Ok));
        Check.Equal((uint?)null, core.ActiveMaxMHz);
    }

    [Test]
    public void FailedLimit_KeepsThePositiveOffsetOut()
    {
        _gpu.CoreLockRc = 3;
        var results = Applier(Create()).Apply(new Profile { Name = "uv", CoreOffsetMHz = 200, MemOffsetMHz = 500, CoreClockMaxMHz = 2400 });
        Check.False(results.All(r => r.Ok));
        Check.Equal(0, _gpu.GetOffset(ClockDomain.Core)!.CurrentMHz);
        Check.Equal(500, _gpu.GetOffset(ClockDomain.Memory)!.CurrentMHz);
    }

    [Test]
    public void Pause_RemovesWhatHeats_AndKeepsWhatCools()
    {
        var core = Create();
        Check.True(core.Limit(2400).Ok);
        _gpu.ForceOffset(ClockDomain.Core, -100);
        _gpu.ForceOffset(ClockDomain.Memory, 1500);
        Check.True(Applier(core).PauseTuning().All(r => r.Ok));
        Check.Equal(-100, _gpu.GetOffset(ClockDomain.Core)!.CurrentMHz);
        Check.Equal(0, _gpu.GetOffset(ClockDomain.Memory)!.CurrentMHz);
        Check.Equal(1, _gpu.ResetCalls);
        Check.Equal(2400u, core.ActiveMaxMHz);
    }

    [Test]
    public void DriverReset_ReappliesOrForgetsTheLimit()
    {
        var core = Create();
        Check.True(core.Reconcile(reapply: true) == null, "nothing to reconcile");
        Check.True(core.Limit(2400).Ok);
        Check.True(core.Reconcile(reapply: true)!.Ok);
        Check.Equal(2, _gpu.CoreLockCalls);
        _gpu.CoreLockRc = 3;
        Check.False(core.Reconcile(reapply: true)!.Ok);
        Check.Equal((uint?)null, core.ActiveMaxMHz);   // refused: no longer shown as active
    }
}

/// <summary>Temperature protection and pause.</summary>
public sealed class TemperatureGuardTests
{
    static readonly DateTime T0 = new(2026, 11, 24, 20, 0, 0, DateTimeKind.Local);

    static GpuSample At(double seconds, uint temp) =>
        FakeGpu.Load(150, 2400, 14001, temp: temp) with { Time = T0.AddSeconds(seconds) };

    [Test]
    public void Trips_OnlyAfterThreeHotSamplesInARow()
    {
        var g = new TemperatureGuard();
        Check.Equal(TempGuardAction.None, g.Feed(At(0, 86), true, 85, true));
        Check.Equal(TempGuardAction.None, g.Feed(At(2, 84), true, 85, true));   // streak broken
        Check.Equal(TempGuardAction.None, g.Feed(At(4, 85), true, 85, true));
        Check.Equal(TempGuardAction.None, g.Feed(At(6, 88), true, 85, true));
        Check.Equal(TempGuardAction.Trip, g.Feed(At(8, 90), true, 85, true));
        Check.True(g.Paused);
        Check.Equal(TempGuardAction.None, g.Feed(At(10, 95), true, 85, true));  // already paused: no second trip
    }

    [Test]
    public void Resumes_AfterOneMinuteTenDegreesBelowTheLimit()
    {
        var g = new TemperatureGuard();
        for (int i = 0; i < 3; i++) g.Feed(At(i * 2, 90), true, 85, true);
        Check.True(g.Paused);
        Check.Equal(TempGuardAction.None, g.Feed(At(10, 76), true, 85, true));   // 76 > 75: not cool enough
        Check.Equal(TempGuardAction.None, g.Feed(At(12, 75), true, 85, true));   // cool from 12 s
        Check.Equal(TempGuardAction.None, g.Feed(At(40, 74), true, 85, true));
        Check.Equal(TempGuardAction.None, g.Feed(At(50, 80), true, 85, true));   // warmed up again: timer restarts
        Check.Equal(TempGuardAction.None, g.Feed(At(52, 70), true, 85, true));
        Check.Equal(TempGuardAction.Resume, g.Feed(At(112, 70), true, 85, true));
        Check.False(g.Paused);
    }

    [Test]
    public void WithoutResume_OnlyRearms_AndDisablingClearsPause()
    {
        var g = new TemperatureGuard();
        for (int i = 0; i < 3; i++) g.Feed(At(i * 2, 90), true, 85, false);
        Check.Equal(TempGuardAction.None, g.Feed(At(10, 60), true, 85, false));
        Check.Equal(TempGuardAction.Rearmed, g.Feed(At(80, 60), true, 85, false));
        Check.False(g.Paused);

        for (int i = 0; i < 3; i++) g.Feed(At(100 + i * 2, 90), true, 85, true);
        Check.True(g.Paused);
        Check.Equal(TempGuardAction.None, g.Feed(At(110, 90), false, 85, true));
        Check.False(g.Paused);
    }

    [Test]
    public void Rearm_LetsAHotGpuTripAgain()
    {
        var g = new TemperatureGuard();
        for (int i = 0; i < 3; i++) g.Feed(At(i * 2, 90), true, 85, true);
        g.Rearm();
        Check.False(g.Paused);
        g.Feed(At(10, 90), true, 85, true);
        g.Feed(At(12, 90), true, 85, true);
        Check.Equal(TempGuardAction.Trip, g.Feed(At(14, 90), true, 85, true));
    }

    [Test]
    public void InvalidSamples_AndClampedLimit()
    {
        var g = new TemperatureGuard();
        var bad = FakeGpu.Load(150, 2400, 14001, temp: 99) with { Ok = false };
        for (int i = 0; i < 5; i++) Check.Equal(TempGuardAction.None, g.Feed(bad, true, 85, true));
        // A limit above 95 is clamped to 95.
        for (int i = 0; i < 2; i++) g.Feed(At(i, 96), true, 200, true);
        Check.Equal(TempGuardAction.Trip, g.Feed(At(3, 96), true, 200, true));
    }
}
