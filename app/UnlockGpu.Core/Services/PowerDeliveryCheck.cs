using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Nvml;

namespace UnlockGpu.Core.Services;

/// <summary>What a power measurement found.</summary>
public enum DeliveryVerdict
{
    /// <summary>The average power reached the target.</summary>
    Reached,
    /// <summary>The average is clearly above the target: the laptop does not enforce that setting.</summary>
    AboveTarget,
    /// <summary>There is no configured power to compare with: only the numbers count.</summary>
    NoTarget,
    /// <summary>The GPU's own power limit held it back.</summary>
    PowerLimited,
    /// <summary>Temperature held it back.</summary>
    HeatLimited,
    /// <summary>The laptop pulled the power down in hardware (power brake: charger, battery, board).</summary>
    HardwareLimited,
    /// <summary>A clock cap (core clock limit) holds the GPU, so it needs less power.</summary>
    ClockLimited,
    /// <summary>Below the target, and the driver does not say why.</summary>
    Unknown,
    /// <summary>Nothing limited the GPU: the test load itself does not need more.</summary>
    LoadTooLight,
    /// <summary>The measurement was stopped because the GPU got too hot.</summary>
    StoppedHot,
    /// <summary>The load did not run or the GPU could not be read.</summary>
    Failed,
}

/// <summary>Result of a power measurement.</summary>
/// <param name="Verdict">Conclusion.</param>
/// <param name="TargetW">Power set in the firmware (NaN when there is none to compare with).</param>
/// <param name="AverageW">Average after the warm-up (NaN when nothing was read).</param>
/// <param name="PeakW">Highest reading after the warm-up.</param>
/// <param name="MaxTempC">Highest temperature.</param>
/// <param name="ErrorKey">Localizer key of the load's error, or null.</param>
public sealed record DeliveryReport(DeliveryVerdict Verdict, double TargetW, double AverageW, double PeakW, uint MaxTempC, string? ErrorKey = null);

/// <summary>
/// Measures whether the GPU really draws the configured power. A firmware register that reads back correctly only
/// proves the request was stored; this runs the built-in compute load, averages the power NVML reports after a
/// warm-up and names what held the GPU back. It changes no setting, and holds the write gate so nothing else does.
/// </summary>
public sealed class PowerDeliveryCheck
{
    /// <summary>Length of the load.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(15);
    /// <summary>Start of the load that is not counted (clocks and power still rising).</summary>
    public static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(5);
    /// <summary>The load stops at this temperature, or at the user's own protection limit when that is lower.</summary>
    public const uint StopTempC = 90;
    /// <summary>The average may miss the target by this fraction and still count as reached (sensor noise).</summary>
    public const double Tolerance = 0.03;
    /// <summary>A limit counts as the cause when it was active in at least this share of the samples.</summary>
    public const double CauseShare = 0.3;
    /// <summary>The load stops after this many readings in a row without a temperature: it never runs blind.</summary>
    public const int MaxBlindSamples = 8;

    static readonly TimeSpan SampleEvery = TimeSpan.FromMilliseconds(250);
    readonly IGpu _gpu;
    readonly IGpuBenchmark _load;
    readonly ILog _log;
    readonly WriteGate? _gate;
    readonly TimeSpan _duration, _warmUp, _sampleEvery;
    readonly Func<uint>? _userStopTempC;
    readonly Func<uint?>? _coreCapMHz;

    /// <summary>Creates the check. The durations are for tests.</summary>
    /// <param name="gpu">GPU to read.</param>
    /// <param name="load">Load to run.</param>
    /// <param name="log">Log.</param>
    /// <param name="gate">Held during the run so nothing else changes the GPU (optional).</param>
    /// <param name="duration">Length of the load.</param>
    /// <param name="warmUp">Start that is not counted.</param>
    /// <param name="sampleEvery">Time between readings.</param>
    /// <param name="userStopTempC">The user's temperature protection limit; used when lower than <see cref="StopTempC"/>.</param>
    /// <param name="coreCapMHz">Core clock cap applied by the app (null = none).</param>
    public PowerDeliveryCheck(IGpu gpu, IGpuBenchmark load, ILog log, WriteGate? gate = null,
        TimeSpan? duration = null, TimeSpan? warmUp = null, TimeSpan? sampleEvery = null,
        Func<uint>? userStopTempC = null, Func<uint?>? coreCapMHz = null)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(log);
        _gpu = gpu;
        _load = load;
        _log = log;
        _gate = gate;
        _duration = duration ?? Duration;
        _warmUp = warmUp ?? WarmUp;
        _sampleEvery = sampleEvery ?? SampleEvery;
        _userStopTempC = userStopTempC;
        _coreCapMHz = coreCapMHz;
    }

    /// <summary>
    /// Runs the load and measures. Throws <see cref="InvalidOperationException"/> while an auto-tune runs. May wait for a
    /// write in progress: call it off the UI thread.
    /// </summary>
    /// <param name="targetW">Power configured in the firmware, or null when there is none to compare with.</param>
    /// <param name="ct">Cancels the load.</param>
    public async Task<DeliveryReport> RunAsync(double? targetW, CancellationToken ct)
    {
        using var hold = _gate?.EnterTuner();
        double target = targetW ?? double.NaN;
        uint stopTemp = Math.Min(StopTempC, _userStopTempC?.Invoke() ?? StopTempC);
        bool capped = _coreCapMHz?.Invoke() != null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var samples = new List<GpuSample>();
        bool hot = false, blind = false;
        int unread = 0;
        string? error = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var load = _load.RunAsync(_duration, stop.Token);
        try
        {
            while (!load.IsCompleted)
            {
                await Task.WhenAny(load, Task.Delay(_sampleEvery, CancellationToken.None)).ConfigureAwait(false);
                if (load.IsCompleted) break;
                var s = await Task.Run(_gpu.Sample, CancellationToken.None).ConfigureAwait(false);
                if (!s.Ok || s.TempC == 0)
                {
                    if (++unread < MaxBlindSamples) continue;
                    blind = true;
                    await stop.CancelAsync().ConfigureAwait(false);
                    break;
                }
                unread = 0;
                if (s.TempC >= stopTemp)
                {
                    hot = true;
                    samples.Add(s);
                    await stop.CancelAsync().ConfigureAwait(false);
                    break;
                }
                if (clock.Elapsed >= _warmUp) samples.Add(s);
            }
            var result = await load.ConfigureAwait(false);
            if (!result.Completed) error = result.ErrorKey;
        }
        catch (OperationCanceledException) when ((hot || blind) && !ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();

        var report = Evaluate(samples, target, capped);
        if (hot) report = report with { Verdict = DeliveryVerdict.StoppedHot };
        else if (blind || error != null) report = report with { Verdict = DeliveryVerdict.Failed, ErrorKey = blind ? null : error };
        _log.Info(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"POWER CHECK target {target:0} W: average {report.AverageW:0.0} W, peak {report.PeakW:0.0} W, {report.MaxTempC} C, {samples.Count} samples -> {report.Verdict}"));
        return report;
    }

    /// <summary>Draws the conclusion from the samples. Pure (tests).</summary>
    /// <param name="samples">Readings under load.</param>
    /// <param name="targetW">Configured power (NaN = none).</param>
    /// <param name="coreCapped">The app limits the core clock.</param>
    public static DeliveryReport Evaluate(IReadOnlyList<GpuSample> samples, double targetW, bool coreCapped = false)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var valid = samples.Where(s => s.Ok && !double.IsNaN(s.PowerW)).ToArray();
        if (valid.Length == 0) return new DeliveryReport(DeliveryVerdict.Failed, targetW, double.NaN, double.NaN, 0);

        const ClockReasons heat = ClockReasons.HwThermalSlowdown | ClockReasons.SwThermalSlowdown;
        const ClockReasons hardware = ClockReasons.HwPowerBrakeSlowdown | ClockReasons.HwSlowdown;
        const ClockReasons power = ClockReasons.SwPowerCap | ClockReasons.BoardLimit;
        double average = valid.Average(s => s.PowerW);
        double Share(ClockReasons mask) => valid.Count(s => (s.Reasons & mask) != 0) / (double)valid.Length;

        DeliveryVerdict Cause()
        {
            if (Share(heat) >= CauseShare) return DeliveryVerdict.HeatLimited;
            if (Share(hardware) >= CauseShare) return DeliveryVerdict.HardwareLimited;
            if (Share(power) >= CauseShare) return DeliveryVerdict.PowerLimited;
            // A clock cap sets no reason bit of its own on every driver, so the app's own cap counts as well.
            if (coreCapped || Share(ClockReasons.ApplicationsClocksSetting) >= CauseShare) return DeliveryVerdict.ClockLimited;
            if (valid.Count(s => !s.ReasonsKnown) > valid.Length / 2) return DeliveryVerdict.Unknown;
            // Several limits taking turns: none dominates, but together they are not "nothing". Name the most frequent.
            if (Share(heat | hardware | power) >= CauseShare)
                return new[] { (Share(heat), DeliveryVerdict.HeatLimited), (Share(hardware), DeliveryVerdict.HardwareLimited), (Share(power), DeliveryVerdict.PowerLimited) }
                    .MaxBy(x => x.Item1).Item2;
            return DeliveryVerdict.LoadTooLight;
        }

        var verdict = double.IsNaN(targetW) ? DeliveryVerdict.NoTarget
            : average > targetW * (1 + Tolerance) ? DeliveryVerdict.AboveTarget
            : average >= targetW * (1 - Tolerance) ? DeliveryVerdict.Reached
            : Cause();
        return new DeliveryReport(verdict, targetW, average, valid.Max(s => s.PowerW), valid.Max(s => s.TempC));
    }
}
