using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Nvml;

namespace UnlockGpu.Core.Services;

/// <summary>
/// Applies whole profiles in a fixed order: core clock cap, offsets, VRAM lock, power limit. Items that are null in the profile are
/// left untouched; one <see cref="ApplyResult"/> per item that was applied.
/// </summary>
public sealed class ProfileApplier : IProfileApplier
{
    readonly IGpu _gpu;
    readonly IOffsetService _offsets;
    readonly IVramLockService _vram;
    readonly IPowerService _power;
    readonly ILog _log;
    readonly CoreClockLimitService? _coreLimit;

    /// <summary>Creates the applier over the individual services (<paramref name="coreLimit"/> optional).</summary>
    public ProfileApplier(IGpu gpu, IOffsetService offsets, IVramLockService vram, IPowerService power, ILog log,
        CoreClockLimitService? coreLimit = null)
    {
        _coreLimit = coreLimit;
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(vram);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentNullException.ThrowIfNull(log);
        _gpu = gpu;
        _offsets = offsets;
        _vram = vram;
        _power = power;
        _log = log;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ApplyResult> Apply(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var results = new List<ApplyResult>();
        // O limite entra antes do offset: um offset positivo pode ter sido testado so com o clock limitado. Se o
        // limite falhar, o nucleo nao sobe.
        bool capFailed = false;
        if (profile.CoreClockMaxMHz is uint cap and > 0 && _coreLimit != null)
        {
            var limited = _coreLimit.Limit(cap);
            capFailed = !limited.Ok;
            results.Add(limited);
        }
        if (profile.CoreOffsetMHz is not null || profile.MemOffsetMHz is not null)
        {
            int core = profile.CoreOffsetMHz ?? _offsets.Get(ClockDomain.Core)?.CurrentMHz ?? 0;
            int mem = profile.MemOffsetMHz ?? _offsets.Get(ClockDomain.Memory)?.CurrentMHz ?? 0;
            if (capFailed && core > 0) core = 0;
            results.Add(_offsets.Apply(core, mem));
        }
        if (profile.CoreClockMaxMHz == 0) RemoveCoreLimit(results);
        if (profile.VramLockMHz is uint level)
            results.Add(level == 0 ? _vram.Unlock() : _vram.Lock(level));
        if (profile.PowerLimitW is double watts)
            results.Add(_power.Apply(watts));

        int failed = results.Count(r => !r.Ok);
        _log.Info($"PROFILE '{profile.Name}' applied: {results.Count - failed} ok, {failed} failed");
        return results;
    }

    /// <inheritdoc/>
    public Profile Capture(string name)
    {
        var core = _offsets.Get(ClockDomain.Core);
        var mem = _offsets.Get(ClockDomain.Memory);
        var sample = _gpu.Sample();
        // Sem trava ativa o perfil nao guarda nada para a VRAM (null = nao mexer): aplicar o perfil depois nao
        // deve resetar o clock de memoria nem desfazer uma trava feita por outra ferramenta.
        uint? lockMHz = null;
        if (sample.Ok)
        {
            var st = _vram.Evaluate(sample);
            if (st.Locked) lockMHz = st.LevelMHz;
        }
        double? limit = null;
        if (_power.Support == PowerSupport.Adjustable)
        {
            // O limite configurado, nao o aplicado: o aplicado pode estar temporariamente mais baixo (termico,
            // bateria) e salvar esse valor baixaria o limite ao reaplicar o perfil.
            double w = _gpu.ConfiguredLimitW();
            if (!double.IsNaN(w)) limit = Math.Round(w, 1);
        }
        return new Profile
        {
            Name = name,
            CoreOffsetMHz = core?.CurrentMHz,
            MemOffsetMHz = mem?.CurrentMHz,
            VramLockMHz = lockMHz,
            PowerLimitW = limit,
            // Sem limite ativo guarda 0 (tirar), para que trocar de um perfil com limite para este realmente o tire.
            CoreClockMaxMHz = _coreLimit?.Range == null ? null : _coreLimit.ActiveMaxMHz ?? 0,
            Saved = DateTime.Now,
        };
    }

    /// <inheritdoc/>
    public IReadOnlyList<ApplyResult> ResetToDefaults()
    {
        var results = new List<ApplyResult> { _offsets.Apply(0, 0), _vram.Unlock() };
        RemoveCoreLimit(results);
        _log.Info($"RESET to defaults: {results.Count(r => r.Ok)}/{results.Count} ok");
        return results;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ApplyResult> PauseTuning()
    {
        int core = Math.Min(_offsets.Get(ClockDomain.Core)?.CurrentMHz ?? 0, 0);
        int mem = Math.Min(_offsets.Get(ClockDomain.Memory)?.CurrentMHz ?? 0, 0);
        var results = new List<ApplyResult> { _offsets.Apply(core, mem), _vram.Unlock() };
        _log.Info($"PAUSE tuning: {results.Count(r => r.Ok)}/{results.Count} ok");
        return results;
    }

    /// <summary>
    /// Always asks the driver, because the recorded state can be lost (clock change, unwritable file) while the cap is
    /// still there. Without a recorded cap a refusal is not an error: many laptops do not support the call.
    /// </summary>
    void RemoveCoreLimit(List<ApplyResult> results)
    {
        if (_coreLimit == null) return;
        bool recorded = _coreLimit.ActiveMaxMHz != null;
        var r = _coreLimit.Remove();
        if (recorded) results.Add(r);
    }
}
