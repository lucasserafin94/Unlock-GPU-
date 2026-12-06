using UnlockGpu.Core.Model;

namespace UnlockGpu.Core.Services;

/// <summary>What the temperature guard decided for one sample.</summary>
public enum TempGuardAction
{
    /// <summary>Nothing to do.</summary>
    None,
    /// <summary>The GPU stayed at or above the limit: pause the tuning (back to driver defaults).</summary>
    Trip,
    /// <summary>The GPU cooled down for long enough: put the paused tuning back.</summary>
    Resume,
    /// <summary>The GPU cooled down and resuming is off: only the state changes.</summary>
    Rearmed,
}

/// <summary>
/// Temperature protection and pause. Trips after <see cref="TripSamples"/> consecutive valid samples at or above the
/// limit (one hot reading does not count). While paused it waits until the GPU stays <see cref="ResumeMarginC"/>
/// below the limit for <see cref="ResumeHold"/>, then resumes (or just re-arms when resuming is off).
/// Pure logic: the caller performs the reset and the reapply. Thread-safe.
/// </summary>
public sealed class TemperatureGuard
{
    /// <summary>Consecutive hot samples needed to trip.</summary>
    public const int TripSamples = 3;
    /// <summary>How far below the limit the GPU must cool before resuming (C).</summary>
    public const uint ResumeMarginC = 10;
    /// <summary>Lowest selectable limit (C).</summary>
    public const uint MinLimitC = 50;
    /// <summary>Highest selectable limit (C).</summary>
    public const uint MaxLimitC = 95;
    /// <summary>How long the GPU must stay cool before resuming.</summary>
    public static readonly TimeSpan ResumeHold = TimeSpan.FromSeconds(60);

    readonly Lock _gate = new();
    bool _paused;
    int _hot;
    DateTime? _coolSince;

    /// <summary>True while tuning is paused by the guard.</summary>
    public bool Paused { get { lock (_gate) return _paused; } }

    /// <summary>Feeds one sample and returns what to do.</summary>
    /// <param name="sample">Monitor sample.</param>
    /// <param name="enabled">Protection switched on.</param>
    /// <param name="limitC">Pause temperature (clamped to <see cref="MinLimitC"/>..<see cref="MaxLimitC"/>).</param>
    /// <param name="resume">Reapply the profile after cooling down.</param>
    public TempGuardAction Feed(GpuSample sample, bool enabled, uint limitC, bool resume)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_gate)
        {
            if (!enabled)
            {
                _paused = false;
                _hot = 0;
                _coolSince = null;
                return TempGuardAction.None;
            }
            if (!sample.Ok || sample.TempC == 0) return TempGuardAction.None;
            uint limit = Math.Clamp(limitC, MinLimitC, MaxLimitC);

            if (!_paused)
            {
                _hot = sample.TempC >= limit ? _hot + 1 : 0;
                if (_hot < TripSamples) return TempGuardAction.None;
                _paused = true;
                _hot = 0;
                _coolSince = null;
                return TempGuardAction.Trip;
            }

            if (sample.TempC > limit - ResumeMarginC)
            {
                _coolSince = null;
                return TempGuardAction.None;
            }
            _coolSince ??= sample.Time;
            if (sample.Time - _coolSince.Value < ResumeHold) return TempGuardAction.None;
            _paused = false;
            _coolSince = null;
            return resume ? TempGuardAction.Resume : TempGuardAction.Rearmed;
        }
    }

    /// <summary>Back to watching: the pause could not be applied, or the user applied something new while paused.</summary>
    public void Rearm()
    {
        lock (_gate)
        {
            _paused = false;
            _hot = 0;
            _coolSince = null;
        }
    }
}
