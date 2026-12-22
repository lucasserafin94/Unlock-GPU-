using System.Globalization;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Nvml;

namespace UnlockGpu.Core.Services;

/// <summary>
/// Caps the core clock through the public NVML call nvmlDeviceSetGpuLockedClocks (range lowest supported clock ..
/// chosen maximum). Combined with a positive core offset this is the usual "flat curve" undervolt: the GPU reaches the
/// same clock at a lower point of its voltage curve and stops boosting beyond the cap. The range comes from the
/// driver's supported clocks. NVML has no call to read the lock back, so what the app applied is kept in a state file
/// valid for the current boot (a driver reset clears the lock; the monitor's reapply restores it with the profile).
/// </summary>
public sealed class CoreClockLimitService
{
    readonly IGpu _gpu;
    readonly ILog _log;
    readonly WriteGate? _gate;
    readonly string _stateFile;
    readonly Func<DateTime> _bootTimeUtc;
    readonly Lock _lock = new();

    /// <summary>Creates the service.</summary>
    /// <param name="gpu">GPU access.</param>
    /// <param name="paths">App folders (state file <c>core-limit.json</c>).</param>
    /// <param name="log">Log.</param>
    /// <param name="gate">Refuses writes while the auto-tuner runs (optional).</param>
    /// <param name="bootTimeUtc">Boot identity (tests); defaults to <see cref="BootClock.BootTimeUtc"/>.</param>
    public CoreClockLimitService(IGpu gpu, AppPaths paths, ILog log, WriteGate? gate = null, Func<DateTime>? bootTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(log);
        _gpu = gpu;
        _log = log;
        _gate = gate;
        _stateFile = Path.Combine(paths.DataDir, "core-limit.json");
        _bootTimeUtc = bootTimeUtc ?? BootClock.BootTimeUtc;
    }

    /// <summary>Range the driver allows (lowest..highest supported core clock), or null when it cannot be read.</summary>
    public (uint Min, uint Max)? Range
    {
        get
        {
            var clocks = _gpu.SupportedCoreClocks();
            if (clocks.Count > 0) return (clocks.Min(), clocks.Max());
            uint max = _gpu.Info?.MaxCoreMHz ?? 0;
            return max > 0 ? (0u, max) : null;
        }
    }

    /// <summary>Cap applied by the app in this boot, or null when there is none.</summary>
    public uint? ActiveMaxMHz
    {
        get
        {
            var st = JsonStore.Load<StateFile>(_stateFile);
            return st != null && BootClock.SameBoot(st.BootUtc, _bootTimeUtc()) ? st.MaxMHz : null;
        }
    }

    /// <summary>Caps the core clock at <paramref name="maxMHz"/>.</summary>
    public ApplyResult Limit(uint maxMHz)
    {
        string requested = Mhz(maxMHz);
        var range = Range;
        if (range is not { } r) return ApplyError.Fail(requested, ServiceTextKeys.CoreLimitUnavailable, _gpu.LastError);
        if (maxMHz < r.Min || maxMHz > r.Max || maxMHz == 0)
            return ApplyError.Fail(requested, ServiceTextKeys.CoreLimitOutOfRange,
                string.Create(CultureInfo.InvariantCulture, $"{r.Min}..{r.Max} MHz"));
        if (_gate?.TryBeginWrite() == false) return ApplyError.Fail(requested, ServiceTextKeys.TunerBusy);
        try
        {
            lock (_lock)
            {
                int rc = _gpu.LockCoreClock(r.Min, maxMHz);
                if (rc != 0)
                {
                    string err = _gpu.ErrorText(rc);
                    _log.Warn($"CORE LIMIT {requested} refused: {err}");
                    return ApplyError.Fail(requested, ServiceTextKeys.CoreLimitDriver, err);
                }
                Save(maxMHz);
                var s = _gpu.Sample();
                string now = s.Ok ? string.Create(CultureInfo.InvariantCulture, $"core now {s.CoreMHz} MHz") : "?";
                _log.Info($"CORE LIMIT {requested} ok ({now})");
                return new ApplyResult(true, requested, string.Create(CultureInfo.InvariantCulture, $"<= {maxMHz} MHz; {now}"));
            }
        }
        finally { _gate?.EndWrite(); }
    }

    /// <summary>Removes the cap (driver default boost behaviour).</summary>
    public ApplyResult Remove()
    {
        const string requested = "auto";
        if (_gate?.TryBeginWrite() == false) return ApplyError.Fail(requested, ServiceTextKeys.TunerBusy);
        try
        {
            lock (_lock)
            {
                int rc = _gpu.ResetCoreClock();
                if (rc != 0)
                {
                    string err = _gpu.ErrorText(rc);
                    _log.Warn($"CORE LIMIT reset refused: {err}");
                    return ApplyError.Fail(requested, ServiceTextKeys.CoreLimitDriver, err);
                }
                Save(null);
                _log.Info("CORE LIMIT removed");
                return new ApplyResult(true, requested, "auto");
            }
        }
        finally { _gate?.EndWrite(); }
    }

    /// <summary>
    /// After a driver reset the cap may or may not still be in the driver and NVML cannot tell: puts it back, or removes it
    /// when reapplying is off. Either way the recorded state matches the hardware again. Null when there was no cap.
    /// </summary>
    public ApplyResult? Reconcile(bool reapply)
    {
        if (ActiveMaxMHz is not uint active) return null;
        var r = reapply ? Limit(active) : Remove();
        // Refused only because the GPU is busy: nothing was sent to the driver, so the record is still the best knowledge.
        if (!r.Ok && ApplyError.Split(r.ErrorText).Key != ServiceTextKeys.TunerBusy) Save(null);
        return r;
    }

    void Save(uint? max)
    {
        try { JsonStore.Save(_stateFile, new StateFile(max, _bootTimeUtc())); }
        catch (IOException e) { _log.Error("CORE LIMIT state file", e); }
        catch (UnauthorizedAccessException e) { _log.Error("CORE LIMIT state file", e); }
    }

    static string Mhz(uint v) => v.ToString(CultureInfo.InvariantCulture) + " MHz";

    /// <summary>What the app applied, valid for one boot.</summary>
    internal sealed record StateFile(uint? MaxMHz, DateTime BootUtc);
}
