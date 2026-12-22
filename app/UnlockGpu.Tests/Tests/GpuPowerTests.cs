using UnlockGpu.Core.Model;
using UnlockGpu.Core.Oem;
using UnlockGpu.Core.Services;

namespace UnlockGpu.Tests;

/// <summary>In-memory embedded controller: registers, a write log and scripted failures.</summary>
public sealed class FakeEc : IUniwillEcChannel, ISystemIdentitySource
{
    public Dictionary<ushort, byte> Registers { get; } = new()
    {
        [UniwillEc.Reg.PerformanceMode] = 0x40, [UniwillEc.Reg.GpuControl] = 0x00, [UniwillEc.Reg.CtgpOffset] = 10,
        [UniwillEc.Reg.TppOffset] = 0, [UniwillEc.Reg.DynamicBoostOffset] = 5, [UniwillEc.Reg.ProfileFlags] = 0,
        [UniwillEc.Reg.CpuPl1] = 60, [UniwillEc.Reg.CpuPl2] = 120, [UniwillEc.Reg.CpuPl4] = 200,
    };

    public List<(ushort Register, byte Value)> Writes { get; } = [];
    /// <summary>Writes to this register return an EC error while the predicate holds.</summary>
    public Func<ushort, byte, bool> Refuses { get; set; } = (_, _) => false;
    /// <summary>Writes to this register are accepted but not stored.</summary>
    public Func<ushort, byte, bool> Ignores { get; set; } = (_, _) => false;
    public string Board { get; set; } = "X6AF559Y";
    public string Vendor { get; set; } = "AiStone";
    public string System { get; set; } = "PCSpecialist";
    /// <summary>Reads of this register return an EC error while the predicate holds.</summary>
    public Func<ushort, bool> ReadFails { get; set; } = _ => false;
    /// <summary>Runs before every call (may throw or block).</summary>
    public Action<ulong> Before { get; set; } = _ => { };
    public bool Disposed { get; private set; }

    public OemStatus Probe() => OemStatus.Available;
    public SystemIdentity Read() => new(System, "Test", Vendor, Board);

    public uint Invoke(ulong data)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        Before(data);
        var (address, value, _) = UniwillEc.Decode(data);
        if (UniwillEc.IsRead(data)) return ReadFails(address) ? UniwillEc.EcError : Registers[address];
        if (!UniwillEc.IsWrite(data)) throw new NotSupportedException("oem.writeDisabled");
        Writes.Add((address, (byte)value));
        if (Refuses(address, (byte)value)) return UniwillEc.EcError;
        if (!Ignores(address, (byte)value)) Registers[address] = (byte)value;
        return 0;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Firmware writes: register allow-list, order, rollback, untested boards; the watt target; profiles.</summary>
public sealed class GpuPowerTests : TempDirTest
{
    readonly FakeEc _ec = new();
    readonly FakeGpu _gpu = new();   // base 95 W, ceiling 175 W

    UniwillOemPowerService Oem() => new(_ec, _ec, Log);
    GpuTgpService Tgp(bool accept = false, WriteGate? gate = null) => new(Oem(), _gpu, gate, () => accept);
    static string Key(ApplyResult r) => ApplyError.Split(r.ErrorText).Key;

    [Test]
    public void OnlyKnownRegisters_CanBeWritten()
    {
        var writable = Enumerable.Range(0, 0x10000).Select(a => (ushort)a).Where(a => UniwillEc.IsWrite(UniwillEc.EncodeWrite(a, 1))).ToArray();
        Check.Equal("1859,1860,1862,1873", string.Join(",", writable));   // 0x0743, 0x0744, 0x0746, 0x0751
        Check.False(UniwillEc.IsWrite(UniwillEc.Encode(UniwillEc.Reg.CtgpOffset, 0x100, UniwillEc.OpWrite)), "value wider than a byte");
        Check.False(UniwillEc.IsWrite(UniwillEc.EncodeRead(UniwillEc.Reg.CtgpOffset)), "read is not a write");
    }

    [Test]
    public void Target_AsksForExactlyTheWatts_AndForEverythingAtTheCeiling()
    {
        Check.Equal((95, 175), GpuTgpService.RangeOf(_gpu.Info)!.Value);
        Check.Equal(new TgpSetting(55, 0), GpuTgpService.Plan(150, 95, 175));
        Check.Equal(new TgpSetting(80, 25), GpuTgpService.Plan(175, 95, 175));
        Check.Equal(new TgpSetting(0, 0), GpuTgpService.Plan(95, 95, 175));
        Check.True(GpuTgpService.RangeOf(null) == null);
        Check.True(GpuTgpService.RangeOf(_gpu.Info! with { MaxLimitW = double.NaN }) == null);
    }

    [Test]
    public void Target_IsWritten_OffsetsBeforeTheSwitch_AndReadBack()
    {
        var r = Tgp().ApplyTarget(175);
        Check.True(r.Ok, r.ErrorText);
        Check.Equal(UniwillEc.Reg.GpuControl, _ec.Writes[^1].Register);
        Check.Equal((byte)0x07, _ec.Registers[UniwillEc.Reg.GpuControl]);
        Check.Equal((byte)80, _ec.Registers[UniwillEc.Reg.CtgpOffset]);
        Check.Equal((byte)25, _ec.Registers[UniwillEc.Reg.DynamicBoostOffset]);

        _ec.Writes.Clear();
        Check.True(Tgp().ApplyTarget(175).Ok);
        Check.Equal(0, _ec.Writes.Count);        // already set: nothing written

        Check.True(Tgp().ApplyTarget(150).Ok);   // Boost goes off first, then the offsets change
        Check.Equal((UniwillEc.Reg.GpuControl, (byte)0x05), _ec.Writes[0]);
        Check.Equal((byte)55, _ec.Registers[UniwillEc.Reg.CtgpOffset]);
    }

    [Test]
    public void AboveTheCeiling_IsRefusedWithoutWriting()
    {
        foreach (int watts in new[] { 94, 176, 300 }) Check.Equal(OemTextKeys.TgpOutOfRange, Key(Tgp().ApplyTarget(watts)));
        Check.Equal(OemTextKeys.TgpOutOfRange, Key(Tgp().Apply(new TgpSetting(81, 0))));
        Check.Equal(OemTextKeys.TgpOutOfRange, Key(Tgp().Apply(new TgpSetting(10, 26))));
        _gpu.Info = null;
        Check.Equal(OemTextKeys.TgpUnavailable, Key(Tgp().ApplyTarget(150)));
        Check.Equal(0, _ec.Writes.Count);
    }

    [Test]
    public void RefusedOrLostWrite_RestoresEverything()
    {
        var before = _ec.Registers.ToDictionary();
        _ec.Refuses = (reg, value) => reg == UniwillEc.Reg.GpuControl && value != 0;
        Check.Equal(OemTextKeys.WriteFailed, Key(Tgp().ApplyTarget(175)));
        Check.True(before.All(p => _ec.Registers[p.Key] == p.Value), "after a refused write");

        _ec.Refuses = (_, _) => false;
        _ec.Ignores = (reg, value) => reg == UniwillEc.Reg.DynamicBoostOffset && value == 25;
        Check.Equal(OemTextKeys.VerifyFailed, Key(Tgp().ApplyTarget(175)));
        Check.True(before.All(p => _ec.Registers[p.Key] == p.Value), "after a value that did not stick");
    }

    [Test]
    public void FailedRollback_IsReportedAsSuch()
    {
        // cTGP is stored, then the EC refuses everything, including putting it back.
        bool stored = false;
        _ec.Refuses = (reg, _) => { if (reg == UniwillEc.Reg.CtgpOffset && !stored) { stored = true; return false; } return true; };
        var r = Oem().Apply(new OemPowerRequest { CtgpOffsetW = 80 });
        Check.Equal(OemTextKeys.RollbackFailed, r.ErrorKey);
        Check.Equal(80, r.ReadBack!.CtgpOffsetW);   // the caller sees what the EC really holds
    }

    [Test]
    public void UntestedBoard_NeedsAcceptance()
    {
        _ec.Board = "SOMETHING";
        Check.Equal(OemTextKeys.BoardNotVerified, Key(Tgp().ApplyTarget(150)));
        Check.Equal(0, _ec.Writes.Count);
        Check.True(Tgp(accept: true).ApplyTarget(150).Ok);
        Check.True(Tgp().Read() == null, "not captured into a profile that could not be applied");
        Check.Equal(new TgpSetting(55, 0), Tgp(accept: true).Read()!.Value);
    }

    [Test]
    public void ModeChange_KeepsUnrelatedBits()
    {
        Check.True(Oem().Apply(new OemPowerRequest { PerformanceMode = OemPerformanceMode.Overboost }).Ok);
        Check.Equal((byte)0x50, _ec.Registers[UniwillEc.Reg.PerformanceMode]);   // bit6 (fan boost) preserved
        Check.Equal(1, _ec.Writes.Count);
    }

    [Test]
    public void Profile_CapturesAndAppliesThePower()
    {
        ProfileApplier Applier() => new(_gpu, new OffsetService(_gpu, Log), new VramLockService(_gpu, Paths, Log), new PowerService(_gpu, Paths, Log), Log, null, Tgp());
        var off = Applier().Capture("off");
        Check.Equal(false, off.OemCtgpEnabled);
        Check.Equal((int?)null, off.OemCtgpW);
        Check.Equal((bool?)null, Applier().Capture("pause", includeFirmware: false).OemCtgpEnabled);
        Check.True(Tgp().ApplyTarget(175).Ok);
        var saved = Applier().Capture("max");
        Check.Equal(80, saved.OemCtgpW);
        Check.Equal(25, saved.OemDynamicBoostW);
        Check.True(Tgp().ApplyTarget(120).Ok);
        Check.True(Applier().Apply(saved).All(r => r.Ok));
        Check.Equal(new TgpSetting(80, 25), Tgp().Read()!.Value);

        // Going back to the profile saved with cTGP off really switches it off, and the offset stays harmless.
        Check.True(Applier().Apply(off).All(r => r.Ok));
        Check.Equal(TgpSetting.Off(0), Tgp().Read()!.Value);
        // A profile without firmware values (older ones) leaves it alone.
        _ec.Writes.Clear();
        Check.True(Applier().Apply(new Profile { Name = "old", CoreOffsetMHz = 0 }).All(r => r.Ok));
        Check.Equal(0, _ec.Writes.Count);
    }

    [Test]
    public void NotAUniwillMachine_IsRefusedEvenWithTheRiskAccepted()
    {
        (_ec.Board, _ec.Vendor, _ec.System) = ("Z790", "ASUSTeK", "ASUS");
        Check.Equal(OemTextKeys.NotUniwill, Key(Tgp(accept: true).ApplyTarget(150)));
        Check.Equal(0, _ec.Writes.Count);
    }

    [Test]
    public void SwappingFeatures_NeverSwitchesOnAStaleOffset()
    {
        // Boost on, cTGP off but with an old +160 W still stored.
        _ec.Registers[UniwillEc.Reg.GpuControl] = 0x03;
        _ec.Registers[UniwillEc.Reg.CtgpOffset] = 160;
        Check.True(Tgp().ApplyTarget(150).Ok);
        foreach (var (register, value) in _ec.Writes.TakeWhile(w => w.Register != UniwillEc.Reg.CtgpOffset))
            Check.True(register != UniwillEc.Reg.GpuControl || (value & 0x04) == 0, "cTGP on before its offset");
        Check.Equal((UniwillEc.Reg.GpuControl, (byte)0x05), _ec.Writes[^1]);
        Check.Equal((byte)55, _ec.Registers[UniwillEc.Reg.CtgpOffset]);
    }

    [Test]
    public void VerificationThatThrows_RestoresTheValues()
    {
        var before = _ec.Registers.ToDictionary();
        bool failed = false;
        _ec.Before = data =>
        {
            // First read after the last write: WMI drops once.
            if (failed || _ec.Writes.Count < 3 || !UniwillEc.IsRead(data)) return;
            failed = true;
            throw new InvalidOperationException("GetSetULong failed");
        };
        Check.Equal(OemTextKeys.VerifyFailed, Key(Tgp().ApplyTarget(175)));
        Check.True(failed);
        Check.True(before.All(p => _ec.Registers[p.Key] == p.Value), "restored");
    }

    [Test]
    public void UnreadableCpuRegister_DoesNotUndoAGoodWrite()
    {
        _ec.ReadFails = reg => reg == UniwillEc.Reg.CpuPl4;
        Check.True(Tgp().ApplyTarget(175).Ok);
        Check.Equal((byte)80, _ec.Registers[UniwillEc.Reg.CtgpOffset]);
        _ec.ReadFails = reg => reg == UniwillEc.Reg.CtgpOffset;
        _ec.Writes.Clear();
        Check.Equal("oem.applyReadFailed", Key(Tgp().ApplyTarget(150)));
        Check.Equal(0, _ec.Writes.Count);
    }

    [Test]
    public void Dispose_WaitsForTheApply_AndRefusesNewOnes()
    {
        var oem = new UniwillOemPowerService(_ec, _ec, Log, ownsChannel: true);
        var tgp = new GpuTgpService(oem, _gpu);
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _ec.Before = data => { if (UniwillEc.IsWrite(data)) { writing.Set(); release.Wait(TimeSpan.FromSeconds(2)); } };
        var apply = Task.Run(() => tgp.ApplyTarget(175));
        Check.True(writing.Wait(TimeSpan.FromSeconds(5)));
        var dispose = Task.Run(oem.Dispose);
        Thread.Sleep(50);
        Check.False(_ec.Disposed, "channel closed in the middle of a write");
        release.Set();
        Check.True(Task.WaitAll([apply, dispose], TimeSpan.FromSeconds(10)));
        Check.True(apply.Result.Ok, apply.Result.ErrorText);
        Check.True(_ec.Disposed);
        Check.Equal(OemTextKeys.TgpUnavailable, Key(tgp.ApplyTarget(150)));
    }

    [Test]
    public void FullRequest_UsesTheGateAndTheCeiling()
    {
        var gate = new WriteGate();
        var tgp = Tgp(gate: gate);
        Check.Equal(OemTextKeys.TgpOutOfRange, tgp.Apply(new OemPowerRequest { CtgpEnabled = true, CtgpOffsetW = 81 }).ErrorKey);
        Check.True(tgp.Apply(new OemPowerRequest { PerformanceMode = OemPerformanceMode.Overboost }).Ok);
        _ec.Writes.Clear();
        OemApplyResult? r = null;
        using (gate.EnterTuner())
        using (ExecutionContext.SuppressFlow())
            Task.Run(() => r = tgp.Apply(new OemPowerRequest { PerformanceMode = OemPerformanceMode.Enthusiast })).Wait(TimeSpan.FromSeconds(5));
        Check.Equal(ServiceTextKeys.TunerBusy, r!.ErrorKey);
        Check.Equal(0, _ec.Writes.Count);

        // Without a known ceiling cTGP cannot be raised, but the mode can still change.
        _gpu.Info = null;
        Check.Equal(OemTextKeys.TgpUnavailable, tgp.Apply(new OemPowerRequest { CtgpEnabled = true, CtgpOffsetW = 5 }).ErrorKey);
        _ec.Registers[UniwillEc.Reg.GpuControl] = 0x05;
        Check.True(tgp.Apply(new OemPowerRequest { PerformanceMode = OemPerformanceMode.PowerSave, CtgpEnabled = true, CtgpOffsetW = 10 }).Ok, "cTGP unchanged");
        Check.True(tgp.Apply(new OemPowerRequest { PerformanceMode = OemPerformanceMode.Enthusiast, CtgpEnabled = false }).Ok);
    }

    [Test]
    public void Profile_IsAppliedWholeOrNotAtAll()
    {
        var gate = new WriteGate();
        ProfileApplier applier = new(_gpu, new OffsetService(_gpu, Log, null, gate), new VramLockService(_gpu, Paths, Log, gate: gate),
            new PowerService(_gpu, Paths, Log, gate), Log, null, Tgp(gate: gate), gate);
        var profile = new Profile { Name = "p", CoreOffsetMHz = 60, MemOffsetMHz = 0, OemCtgpEnabled = true, OemCtgpW = 55, OemDynamicBoostW = 0 };

        // A tuner that starts in the middle waits for the whole profile.
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _ec.Before = data => { if (UniwillEc.IsWrite(data)) { writing.Set(); release.Wait(TimeSpan.FromSeconds(3)); } };
        var apply = Task.Run(() => applier.Apply(profile));
        Check.True(writing.Wait(TimeSpan.FromSeconds(5)));
        bool entered = false;
        var tuner = Task.Run(() => { using (gate.EnterTuner()) Volatile.Write(ref entered, true); });
        SpinWait.SpinUntil(() => gate.TunerActive, TimeSpan.FromSeconds(5));
        Check.False(Volatile.Read(ref entered), "the tuner must wait for the profile");
        release.Set();
        Check.True(Task.WaitAll([apply, tuner], TimeSpan.FromSeconds(10)));
        Check.True(apply.Result.All(r => r.Ok), string.Join("; ", apply.Result.Select(r => r.ErrorText)));

        // Refused as a whole while the gate is held.
        IReadOnlyList<ApplyResult>? refused = null;
        int calls = _gpu.SetOffsetCalls;
        using (gate.EnterTuner())
        using (ExecutionContext.SuppressFlow())
            Task.Run(() => refused = applier.Apply(profile)).Wait(TimeSpan.FromSeconds(5));
        Check.Equal(1, refused!.Count);
        Check.Equal(ServiceTextKeys.TunerBusy, Key(refused[0]));
        Check.Equal(calls, _gpu.SetOffsetCalls);
    }

    [Test]
    public void OffsetAboveTheCeiling_IsCapturedAsWhatTheCardCanUse()
    {
        _ec.Registers[UniwillEc.Reg.GpuControl] = 0x05;
        _ec.Registers[UniwillEc.Reg.CtgpOffset] = 120;   // left by another tool; the card stops at +80
        var captured = Tgp().Read()!.Value;
        Check.Equal(new TgpSetting(80, 0), captured);
        Check.True(Tgp().Apply(captured).Ok);
    }

    [Test]
    public void BusyGate_KeepsTheRecordedCoreLimit()
    {
        var gate = new WriteGate();
        var limit = new CoreClockLimitService(_gpu, Paths, Log, gate);
        Check.True(limit.Limit(2400).Ok);
        using (gate.EnterTuner())
        using (ExecutionContext.SuppressFlow())
            Task.Run(() => limit.Reconcile(reapply: true)).Wait(TimeSpan.FromSeconds(5));
        Check.Equal(2400u, limit.ActiveMaxMHz);
    }

    [Test]
    public void Gate_BlocksWritesDuringAMeasurement()
    {
        var gate = new WriteGate();
        ApplyResult? r = null;
        using (gate.EnterTuner())
        using (ExecutionContext.SuppressFlow())
            Task.Run(() => r = Tgp(gate: gate).ApplyTarget(150)).Wait(TimeSpan.FromSeconds(5));
        Check.Equal(ServiceTextKeys.TunerBusy, Key(r!));
        Check.Equal(0, _ec.Writes.Count);
    }
}

/// <summary>Power measurement: the conclusion and the stop conditions.</summary>
public sealed class PowerDeliveryTests
{
    readonly MemoryLog _log = new();

    static GpuSample[] Run(double watts, ClockReasons reasons, uint temp = 75) =>
        Enumerable.Repeat(FakeGpu.Load(watts, 2000, 14001, reasons, temp: temp), 20).ToArray();

    sealed class Load(Func<CancellationToken, Task<BenchResult>> run) : IGpuBenchmark
    {
        public Task<BenchResult> RunAsync(TimeSpan duration, CancellationToken ct) => run(ct);
    }

    static Load Lasting(int ms) => new(async ct => { await Task.Delay(ms, ct).ConfigureAwait(false); return new BenchResult(1, TimeSpan.Zero, true, null); });

    PowerDeliveryCheck Create(FakeGpu gpu, IGpuBenchmark load, WriteGate? gate = null) =>
        new(gpu, load, _log, gate, TimeSpan.FromMilliseconds(400), TimeSpan.Zero, TimeSpan.FromMilliseconds(10));

    [Test]
    public void Conclusion_NamesTheCause()
    {
        Check.Equal(DeliveryVerdict.Reached, PowerDeliveryCheck.Evaluate(Run(171, ClockReasons.SwPowerCap), 175).Verdict);   // within 3 %
        Check.Equal(DeliveryVerdict.PowerLimited, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.SwPowerCap), 175).Verdict);
        Check.Equal(DeliveryVerdict.HeatLimited, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.SwThermalSlowdown | ClockReasons.SwPowerCap), 175).Verdict);
        Check.Equal(DeliveryVerdict.HardwareLimited, PowerDeliveryCheck.Evaluate(Run(90, ClockReasons.HwPowerBrakeSlowdown | ClockReasons.HwSlowdown), 175).Verdict);
        Check.Equal(DeliveryVerdict.LoadTooLight, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.None), 175).Verdict);
        Check.Equal(DeliveryVerdict.Failed, PowerDeliveryCheck.Evaluate([], 175).Verdict);
        Check.Equal(DeliveryVerdict.AboveTarget, PowerDeliveryCheck.Evaluate(Run(172, ClockReasons.None), 140).Verdict);
        Check.Equal(DeliveryVerdict.NoTarget, PowerDeliveryCheck.Evaluate(Run(172, ClockReasons.None), double.NaN).Verdict);
        Check.Equal(DeliveryVerdict.ClockLimited, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.None), 175, coreCapped: true).Verdict);
        Check.Equal(DeliveryVerdict.PowerLimited, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.SwPowerCap), 175, coreCapped: true).Verdict);
        Check.Equal(DeliveryVerdict.ClockLimited, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.ApplicationsClocksSetting), 175).Verdict);
        Check.Equal(DeliveryVerdict.Unknown, PowerDeliveryCheck.Evaluate(Run(140, ClockReasons.None).Select(s => s with { ReasonsKnown = false }).ToArray(), 175).Verdict);
        // Limits that take turns are not "nothing".
        Check.Equal(DeliveryVerdict.PowerLimited, PowerDeliveryCheck.Evaluate(
            [.. Run(140, ClockReasons.None), .. Run(140, ClockReasons.SwPowerCap)[..8], .. Run(140, ClockReasons.SwThermalSlowdown)[..6]], 175).Verdict);
        // One brief limit in a long run is not the cause.
        Check.Equal(DeliveryVerdict.LoadTooLight, PowerDeliveryCheck.Evaluate([.. Run(140, ClockReasons.None), .. Run(140, ClockReasons.SwPowerCap)[..3]], 175).Verdict);
    }

    [Test]
    public void Measurement_AveragesUnderLoad_AndReleasesTheGate()
    {
        var gate = new WriteGate();
        using var gpu = new FakeGpu { NextSample = FakeGpu.Load(174, 2000, 14001, ClockReasons.SwPowerCap) };
        var r = Create(gpu, Lasting(200), gate).RunAsync(175, CancellationToken.None).GetAwaiter().GetResult();
        Check.Equal(DeliveryVerdict.Reached, r.Verdict);
        Check.Equal(174.0, r.AverageW);
        Check.False(gate.TunerActive);
        Check.Equal(0, gpu.SetOffsetCalls + gpu.SetPowerCalls + gpu.CoreLockCalls);
    }

    [Test]
    public void Measurement_StopsWhenHot_AndReportsAFailedLoad()
    {
        using var hot = new FakeGpu { NextSample = FakeGpu.Load(170, 2000, 14001, temp: 91) };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Check.Equal(DeliveryVerdict.StoppedHot, Create(hot, Lasting(30_000)).RunAsync(175, CancellationToken.None).GetAwaiter().GetResult().Verdict);
        Check.True(sw.Elapsed < TimeSpan.FromSeconds(10), "the load must be cancelled");

        // The user's own, lower limit wins.
        using var warm = new FakeGpu { NextSample = FakeGpu.Load(170, 2000, 14001, temp: 76) };
        var guarded = new PowerDeliveryCheck(warm, Lasting(30_000), _log, null, TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromMilliseconds(10), () => 75);
        Check.Equal(DeliveryVerdict.StoppedHot, guarded.RunAsync(175, CancellationToken.None).GetAwaiter().GetResult().Verdict);

        // Never runs blind: without a temperature the load stops.
        using var unread = new FakeGpu { NextSample = FakeGpu.Load(170, 2000, 14001, temp: 0) };
        Check.Equal(DeliveryVerdict.Failed, Create(unread, Lasting(30_000)).RunAsync(175, CancellationToken.None).GetAwaiter().GetResult().Verdict);
        Check.True(sw.Elapsed < TimeSpan.FromSeconds(20), "both loads must be cancelled");

        using var gpu = new FakeGpu();
        var failed = new Load(_ => Task.FromResult(new BenchResult(0, TimeSpan.Zero, false, "bench.failed")));
        var r = Create(gpu, failed).RunAsync(175, CancellationToken.None).GetAwaiter().GetResult();
        Check.Equal(DeliveryVerdict.Failed, r.Verdict);
        Check.Equal("bench.failed", r.ErrorKey);
    }
}
