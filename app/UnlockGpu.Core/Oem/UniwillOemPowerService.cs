using System.Diagnostics;
using System.Globalization;
using UnlockGpu.Core.Infrastructure;

namespace UnlockGpu.Core.Oem;

/// <summary>
/// <see cref="IOemPowerService"/> for Uniwill laptops. Every EC access is serialised and spaced by at least
/// <see cref="MinCallSpacing"/>, and EC errors (0xFEFEFEFE) are retried once before the register is reported as
/// failed. Reads use op 0x0100; <see cref="Apply"/> writes with op 0x0000 only the registers that actually change.
/// </summary>
public sealed class UniwillOemPowerService : IOemPowerService, IDisposable
{
    /// <summary>Minimum delay between two GetSetULong calls (EC is slow; firmware tools use similar pacing).</summary>
    public static readonly TimeSpan MinCallSpacing = TimeSpan.FromMilliseconds(6);

    /// <summary>Highest cTGP offset the UI/service accepts, in W above base TGP.</summary>
    public const int CtgpOffsetMaxW = 160;
    /// <summary>Highest Dynamic Boost offset the firmware accepts (register MXDB), in W.</summary>
    public const int DbOffsetMaxW = 25;

    const int Attempts = 2;
    /// <summary>How long <see cref="Dispose"/> waits for an apply (and its rollback) to finish.</summary>
    static readonly TimeSpan ApplyDrain = TimeSpan.FromSeconds(3);
    /// <summary>How long <see cref="Dispose"/> waits for a single EC call.</summary>
    static readonly TimeSpan ReadDrain = TimeSpan.FromSeconds(1);

    readonly ISystemIdentitySource _identity;
    readonly IUniwillEcChannel _channel;
    readonly ILog? _log;
    readonly bool _ownsChannel;
    readonly Lock _gate = new();
    readonly Lock _applyGate = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    TimeSpan _lastCall = TimeSpan.MinValue;
    volatile bool _closing;
    volatile bool _disposed;

    /// <summary>Creates the service.</summary>
    /// <param name="identity">SMBIOS identity reader.</param>
    /// <param name="channel">EC channel.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="ownsChannel">When true, <see cref="Dispose"/> disposes <paramref name="channel"/>.</param>
    public UniwillOemPowerService(ISystemIdentitySource identity, IUniwillEcChannel channel, ILog? log = null, bool ownsChannel = false)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(channel);
        _identity = identity;
        _channel = channel;
        _log = log;
        _ownsChannel = ownsChannel;
    }

    /// <summary>Service wired to the real WMI identity source and EC channel (owned).</summary>
    public static UniwillOemPowerService CreateDefault(ILog? log = null) =>
        new(new WmiSystemIdentitySource(), new WmiUniwillEcChannel(), log, ownsChannel: true);

    /// <inheritdoc />
    public OemDetection Detect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var id = _identity.Read();
        bool verified = UniwillBoards.IsVerified(id);
        if (!UniwillBoards.LooksLikeUniwill(id) && !verified)
            return new OemDetection(OemStatus.NotUniwill, id, false, "oem.status.notUniwill");

        OemStatus status;
        lock (_gate) status = _channel.Probe();
        _log?.Info($"OEM detect: {id.SystemVendor}/{id.BoardVendor} {id.BoardProduct} -> {status} (verified={verified})");
        string key = status switch
        {
            OemStatus.Available => verified ? "oem.status.available" : "oem.status.unverifiedBoard",
            OemStatus.WmiClassMissing => "oem.status.classMissing",
            OemStatus.AccessDenied => "oem.status.accessDenied",
            OemStatus.NotUniwill => "oem.status.notUniwill",
            _ => "oem.status.error",
        };
        return new OemDetection(status, id, verified, key);
    }

    /// <inheritdoc />
    public OemPowerState ReadState(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var failed = new List<ushort>();
        byte? R(ushort reg) => ReadRegister(reg, failed, ct);

        byte? mode = R(UniwillEc.Reg.PerformanceMode);
        byte? ctrl = R(UniwillEc.Reg.GpuControl);
        byte? ctgp = R(UniwillEc.Reg.CtgpOffset);
        byte? tpp = R(UniwillEc.Reg.TppOffset);
        byte? db = R(UniwillEc.Reg.DynamicBoostOffset);
        byte? flags = R(UniwillEc.Reg.ProfileFlags);
        byte? pl1 = R(UniwillEc.Reg.CpuPl1);
        byte? pl2 = R(UniwillEc.Reg.CpuPl2);
        byte? pl4 = R(UniwillEc.Reg.CpuPl4);

        bool? pl4Doubled = Bit(flags, 7);
        var state = new OemPowerState
        {
            TimeUtc = DateTime.UtcNow,
            PerformanceModeRaw = mode,
            PerformanceMode = mode is byte m ? UniwillEc.DecodePerformanceMode(m) : OemPerformanceMode.Unknown,
            ControlRaw = ctrl,
            GeneralEnabled = Bit(ctrl, 0),
            DynamicBoostEnabled = Bit(ctrl, 1),
            CtgpEnabled = Bit(ctrl, 2),
            CtgpOffsetW = ctgp,
            TppOffsetW = tpp,
            DynamicBoostOffsetW = db,
            ProfileFlagsRaw = flags,
            CustomProfileMode = Bit(flags, 6),
            Pl4Doubled = pl4Doubled,
            CpuPl1W = pl1,
            CpuPl2W = pl2,
            CpuPl4W = pl4 is byte p4 ? (pl4Doubled == true ? p4 * 2 : p4) : null,
            FailedRegisters = failed,
        };
        if (failed.Count > 0)
            _log?.Warn("OEM EC read failed for " + string.Join(", ", failed.Select(r => "0x" + r.ToString("X4", CultureInfo.InvariantCulture))));
        return state;
    }

    /// <inheritdoc />
    public OemApplyResult Apply(OemPowerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Accepting the risk covers an untested Uniwill board, never a machine that is not a Uniwill design at all.
        var id = _identity.Read();
        bool verified = UniwillBoards.IsVerified(id);
        if (!verified && !UniwillBoards.LooksLikeUniwill(id)) return new OemApplyResult(false, null, OemTextKeys.NotUniwill);
        if (!verified && !request.AcceptUnverifiedBoard) return new OemApplyResult(false, null, OemTextKeys.BoardNotVerified);
        // One apply at a time: read, write, verify and rollback belong together.
        lock (_applyGate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            return ApplyLocked(request);
        }
    }

    OemApplyResult ApplyLocked(OemPowerRequest request)
    {
        if (request.CtgpOffsetW is < 0 or > CtgpOffsetMaxW || request.DynamicBoostOffsetW is < 0 or > DbOffsetMaxW)
            return new OemApplyResult(false, null, "oem.applyRange");
        var state = ReadState();
        // Only the registers this method can write (and would have to restore) must be readable.
        if (state.FailedRegisters.Any(UniwillEc.IsWritable))
            return new OemApplyResult(false, state, "oem.applyReadFailed");

        var writes = Plan(state, request);
        var done = new List<(ushort Register, byte Value)>();
        string? error = null;
        try
        {
            foreach (var write in writes)
            {
                // Counted before the call: a write that reports an error may still have reached the EC.
                done.Add(write);
                if (WriteRegister(write.Register, write.Value)) continue;
                error = OemTextKeys.WriteFailed;
                break;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException)
        {
            _log?.Error("OEM apply interrupted", e);
            error = OemTextKeys.WriteFailed;
        }

        // Verify with a fresh full read: every written register must come back identical.
        OemPowerState? readBack = null;
        if (error == null)
        {
            try
            {
                readBack = ReadState();
                if (!Matches(readBack, writes)) error = OemTextKeys.VerifyFailed;
            }
            catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException)
            {
                // Not verified counts as not applied: the values are restored below.
                _log?.Error("OEM apply verification", e);
                error = OemTextKeys.VerifyFailed;
            }
        }
        if (error == null)
        {
            _log?.Info("OEM apply: wrote " + Describe(writes) + ".");
            return new OemApplyResult(true, readBack, null);
        }

        _log?.Warn($"OEM apply failed ({error}) after {Describe(done)}; restoring the previous values.");
        var (now, confirmed) = Rollback(state, done);
        return new OemApplyResult(false, now, confirmed ? error : OemTextKeys.RollbackFailed);
    }

    /// <summary>
    /// The registers that must change, in a safe order: features that go off are switched off first, then the offsets
    /// are stored, and only then are features switched on, so the firmware never acts on a stale offset in between.
    /// The control register may appear twice (off, then on).
    /// </summary>
    static List<(ushort Register, byte Value)> Plan(OemPowerState state, OemPowerRequest request)
    {
        var writes = new List<(ushort Register, byte Value)>();
        // Performance mode: canonical values with the bits outside the mode mask preserved.
        if (request.PerformanceMode is OemPerformanceMode mode && mode != OemPerformanceMode.Unknown)
        {
            byte current = Original(state, UniwillEc.Reg.PerformanceMode);
            byte target = UniwillEc.EncodePerformanceMode(current, mode);
            if (target != current) writes.Add((UniwillEc.Reg.PerformanceMode, target));
        }

        byte before = Original(state, UniwillEc.Reg.GpuControl), control = before;
        // An explicit offset implies the feature is wanted on; an explicit enable always wins.
        if ((request.CtgpEnabled ?? (request.CtgpOffsetW.HasValue ? true : null)) is bool ctgpOn) control = SetBit(control, 2, ctgpOn);
        if ((request.DynamicBoostEnabled ?? (request.DynamicBoostOffsetW.HasValue ? true : null)) is bool dbOn) control = SetBit(control, 1, dbOn);
        bool touched = request.CtgpEnabled.HasValue || request.CtgpOffsetW.HasValue || request.DynamicBoostEnabled.HasValue || request.DynamicBoostOffsetW.HasValue;
        if (touched && (control & 0x06) != 0) control |= 0x01; // general gate: the offsets do nothing without it

        byte off = (byte)(before & (control | 0xF9));   // only the two feature bits can be cleared here
        if (off != before) writes.Add((UniwillEc.Reg.GpuControl, off));
        if (request.CtgpOffsetW is int ctgp && state.CtgpOffsetW != ctgp) writes.Add((UniwillEc.Reg.CtgpOffset, (byte)ctgp));
        if (request.DynamicBoostOffsetW is int db && state.DynamicBoostOffsetW != db) writes.Add((UniwillEc.Reg.DynamicBoostOffset, (byte)db));
        if (control != off) writes.Add((UniwillEc.Reg.GpuControl, control));
        return writes;
    }

    /// <summary>
    /// Puts back what <paramref name="done"/> changed, last write first. Returns what the EC holds afterwards (null when it
    /// cannot be read) and whether every register is confirmed to be back.
    /// </summary>
    (OemPowerState? Now, bool Confirmed) Rollback(OemPowerState original, List<(ushort Register, byte Value)> done)
    {
        var undo = done.AsEnumerable().Reverse().Select(w => (w.Register, Value: Original(original, w.Register))).ToList();
        foreach (var (register, value) in undo)
        {
            // Every register gets its chance: one failure must not leave the others changed. The read below decides.
            try { WriteRegister(register, value); }
            catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException) { _log?.Error("OEM rollback write", e); }
        }
        OemPowerState? now = null;
        try
        {
            now = ReadState();
            if (Matches(now, undo)) return (now, true);
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException) { _log?.Error("OEM rollback", e); }
        _log?.Warn("OEM rollback could not be confirmed.");
        return (now, false);
    }

    /// <summary>Raw byte of a writable register in a snapshot (the caller made sure it was read).</summary>
    static byte Original(OemPowerState s, ushort register) => register switch
    {
        UniwillEc.Reg.PerformanceMode => s.PerformanceModeRaw!.Value,
        UniwillEc.Reg.GpuControl => s.ControlRaw!.Value,
        UniwillEc.Reg.CtgpOffset => (byte)s.CtgpOffsetW!.Value,
        UniwillEc.Reg.DynamicBoostOffset => (byte)s.DynamicBoostOffsetW!.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(register)),
    };

    /// <summary>Every register in <paramref name="expected"/> was read and holds the last value written to it.</summary>
    static bool Matches(OemPowerState s, List<(ushort Register, byte Value)> expected) =>
        expected.GroupBy(w => w.Register).All(g => !s.FailedRegisters.Contains(g.Key) && Original(s, g.Key) == g.Last().Value);

    static string Describe(List<(ushort Register, byte Value)> writes) => writes.Count == 0 ? "nothing (already set)"
        : string.Join(", ", writes.Select(w => string.Create(CultureInfo.InvariantCulture, $"0x{w.Register:X4}={w.Value:X2}")));

    /// <summary>Writes one register with pacing and a single retry on EC error.</summary>
    bool WriteRegister(ushort register, byte value)
    {
        ulong data = UniwillEc.EncodeWrite(register, value);
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            uint result;
            lock (_gate)
            {
                Pace(default);
                try { result = _channel.Invoke(data); }
                finally { _lastCall = _clock.Elapsed; }
            }
            if (result != UniwillEc.EcError) return true;
        }
        _log?.Warn("OEM EC write failed for 0x" + register.ToString("X4", CultureInfo.InvariantCulture));
        return false;
    }

    byte? ReadRegister(ushort register, List<ushort> failed, CancellationToken ct)
    {
        ulong data = UniwillEc.EncodeRead(register);
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            uint result;
            lock (_gate)
            {
                Pace(ct);
                try { result = _channel.Invoke(data); }
                finally { _lastCall = _clock.Elapsed; }
            }
            if (UniwillEc.TryDecodeReadResult(result, out byte value)) return value;
        }
        failed.Add(register);
        return null;
    }

    /// <summary>Waits until <see cref="MinCallSpacing"/> has passed since the previous call. Caller holds the gate.</summary>
    void Pace(CancellationToken ct)
    {
        if (_lastCall == TimeSpan.MinValue) return;
        var wait = _lastCall + MinCallSpacing - _clock.Elapsed;
        if (wait > TimeSpan.Zero && ct.WaitHandle.WaitOne(wait)) ct.ThrowIfCancellationRequested();
    }

    static bool? Bit(byte? value, int bit) => value is byte v ? (v & (1 << bit)) != 0 : null;

    static byte SetBit(byte value, int bit, bool on) => on ? (byte)(value | (1 << bit)) : (byte)(value & ~(1 << bit));

    /// <summary>
    /// Closes the EC channel. An apply in progress finishes first (including its rollback), so the app never exits with
    /// half of the values written; new applies are refused from here on.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _closing = true;
        if (!_applyGate.TryEnter(ApplyDrain))
        {
            // The process is ending: leaving the channel open is better than cutting a write sequence in half.
            _log?.Warn("OEM dispose: an apply is still running; the EC channel was left open.");
            return;
        }
        try
        {
            _disposed = true;
            if (!_ownsChannel) return;
            // Bounded as well: a WMI read that hangs must not hang the app's exit.
            if (!_gate.TryEnter(ReadDrain))
            {
                _log?.Warn("OEM dispose: an EC call is still running; the channel was left open.");
                return;
            }
            try { _channel.Dispose(); }
            finally { _gate.Exit(); }
        }
        finally { _applyGate.Exit(); }
    }
}
