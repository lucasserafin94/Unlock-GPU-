using System.Reflection;
using UnlockGpu.App.Hosting;
using UnlockGpu.App.Mvvm;
using UnlockGpu.App.Services;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Services;

namespace UnlockGpu.App.ViewModels;

/// <summary>
/// Shell view-model: owns the tabs, marshals monitor/stability/settings events to the UI thread, keeps the header,
/// health light and main banner, and reapplies the startup/last profile after a driver reset.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    static readonly TimeSpan AverageWindow = TimeSpan.FromSeconds(30);

    readonly AppServices _s;
    readonly IUiDispatcher _ui;
    readonly ThemeManager _theme;
    readonly Localizer _l;
    readonly TabViewModel[] _tabs;
    GpuSample? _latest;
    // Ultima info nao nula lida fora da thread de UI (StartAsync ou thread do monitor); o header so usa este cache.
    GpuInfo? _info;
    bool _infoChecked;
    string _gpuName = "";
    string _headerDetail = "";
    string _trayText = "";
    Health _health = Health.Good;
    string _healthText = "";
    bool _disposed;
    // A driver reset seen while the auto-tuner or a power measurement runs: the profile is reapplied only after the run
    // has ended (and the tuner restored or applied its offset), so the two never write over each other.
    bool _reapplyWhenFree;
    // The GPU cooled down while busy: the paused tuning goes back when the run ends.
    bool _resumeWhenFree;
    bool _resuming;
    long _firmwareReadAt = Environment.TickCount64;
    /// <summary>How old the firmware snapshot may get while the active profile is compared with it (ms).</summary>
    const long FirmwareMaxAgeMs = 60_000;

    /// <summary>Creates the shell and all tabs.</summary>
    public MainViewModel(AppServices services, Localizer localizer, IUiDispatcher ui, IDialogService dialogs, ThemeManager theme)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(theme);
        _s = services;
        _l = localizer;
        _ui = ui;
        _theme = theme;

        Monitor = new MonitorViewModel(localizer, services.Settings, services.Gpu);
        Tuning = new TuningViewModel(localizer, services.Gpu, services.Offsets, services.Vram, services.Power, services.Settings, Banner);
        AutoTune = new AutoTuneViewModel(localizer, services.Tuner, services.Offsets, services.Stability, Banner);
        Sessions = new SessionsViewModel(localizer, services.Recorder, dialogs, services.Paths, Banner);
        Profiles = new ProfilesViewModel(localizer, services.Profiles, services.Applier, services.Backup,
            services.Settings, dialogs, services.UiState, Banner);
        Oem = new OemViewModel(localizer, services.Oem, services.Settings, services.Tgp, services.PowerCheck);
        Startup = new StartupViewModel(localizer, services.Startup, services.Profiles, services.Settings, Banner);
        Drift = new DriftViewModel(localizer, services.Profiles, services.Settings, services.UiState,
            name => Profiles.ApplyByNameAsync(name), Profiles.ResetToDefaultsAsync);
        // Fechar para atualizar no meio de um ajuste automatico perderia o teste ou o resultado ainda nao decidido.
        Update = new UpdateViewModel(localizer, services.Updates, services.Settings, Banner, services.Log,
            () => !services.WriteGate.TunerActive && !AutoTune.HasResult);
        CoreLimit = new CoreLimitViewModel(localizer, services.CoreLimit, Banner);
        TempGuard = new TempGuardViewModel(localizer, services.Settings);
        Settings = new SettingsViewModel(localizer, services.Settings, theme, services.Monitor, Startup, Update);
        _tabs = [Monitor, Tuning, AutoTune, Sessions, Profiles, Oem, Settings];

        VersionText = "v" + AppVersion();
        _s.Monitor.SampleArrived += OnSampleArrived;
        _s.Monitor.DriverReset += OnDriverResetBackground;
        _s.Stability.Changed += OnHealthChanged;
        _s.Settings.Changed += OnSettingsSaved;
        _l.Changed += OnLanguageChanged;
        Profiles.Applied += OnHardwareChanged;
        CoreLimit.Applied += OnHardwareChanged;
        CoreLimit.ActiveChanged += OnCoreLimitRead;
        Profiles.Applied += OnUserApplied;
        Profiles.Applied += OnProfileApplied;
        Oem.StateRead += OnFirmwareRead;
        Tuning.Applied += OnUserApplied;
        AutoTune.Applied += OnUserApplied;
        Profiles.ProfilesChanged += OnProfilesChanged;
        AutoTune.OffsetsChanged += OnHardwareChanged;
        UpdateHealth(_s.Stability.Current);
        UpdateHeader();
    }

    /// <summary>An auto-tune or a power measurement runs: writes would be refused.</summary>
    bool GpuBusy => AutoTune.IsRunning || _s.WriteGate.TunerActive;

    /// <summary>Main message strip.</summary>
    public BannerViewModel Banner { get; } = new();
    /// <summary>Status bar: hardware versus the active profile, with Apply / Reset.</summary>
    public DriftViewModel Drift { get; }
    /// <summary>Monitor tab.</summary>
    public MonitorViewModel Monitor { get; }
    /// <summary>Tuning tab.</summary>
    public TuningViewModel Tuning { get; }
    /// <summary>Auto-tune tab.</summary>
    public AutoTuneViewModel AutoTune { get; }
    /// <summary>Sessions tab.</summary>
    public SessionsViewModel Sessions { get; }
    /// <summary>Profiles tab.</summary>
    public ProfilesViewModel Profiles { get; }
    /// <summary>OEM tab.</summary>
    public OemViewModel Oem { get; }
    /// <summary>Settings tab.</summary>
    public SettingsViewModel Settings { get; }
    /// <summary>Start with Windows card (shown in the Settings tab).</summary>
    public StartupViewModel Startup { get; }
    /// <summary>Updates card and background check (shown in the Settings tab).</summary>
    public UpdateViewModel Update { get; }
    /// <summary>Core clock cap card (Tuning tab).</summary>
    public CoreLimitViewModel CoreLimit { get; }
    /// <summary>Temperature protection card (Tuning tab).</summary>
    public TempGuardViewModel TempGuard { get; }

    /// <summary>"v4.0.0".</summary>
    public string VersionText { get; }
    /// <summary>GPU name.</summary>
    public string GpuName { get => _gpuName; private set => SetProperty(ref _gpuName, value); }
    /// <summary>Driver, vBIOS and P-state.</summary>
    public string HeaderDetail { get => _headerDetail; private set => SetProperty(ref _headerDetail, value); }
    /// <summary>Tray tooltip (power and temperature).</summary>
    public string TrayText { get => _trayText; private set => SetProperty(ref _trayText, value); }
    /// <summary>Health light level.</summary>
    public Health HealthLevel { get => _health; private set => SetProperty(ref _health, value); }
    /// <summary>Health tooltip (translated reasons).</summary>
    public string HealthText { get => _healthText; private set => SetProperty(ref _healthText, value); }

    /// <summary>Starts monitoring and reads the slow things (offsets, power support, startup task, OEM) in the background.</summary>
    public async Task StartAsync()
    {
        int secs = _s.Settings.Current.RefreshSeconds;
        _s.Monitor.Interval = TimeSpan.FromSeconds(SettingsViewModel.RefreshChoices.Contains(secs) ? secs : 2);
        bool available = await Task.Run(() => _s.Gpu.IsAvailable).ConfigureAwait(true);
        _s.Monitor.Start();
        if (!available)
            Banner.Show(_l.T("ui.error.gpuUnavailable", ("error", _s.Gpu.LastError)), BannerKind.Error);
        var info = await Task.Run(() => _s.Gpu.Info).ConfigureAwait(true);
        if (info != null) _info = info;
        _infoChecked = true;
        UpdateHeader();
        if (available) await Tuning.InitializeAsync().ConfigureAwait(true);
        if (available) await CoreLimit.InitializeAsync().ConfigureAwait(true);
        await Startup.InitializeAsync().ConfigureAwait(true);
        Update.Start();
        await Oem.RefreshCommand.ExecuteAsync().ConfigureAwait(true);
    }

    /// <summary>Applies a profile by name (tray menu).</summary>
    public Task ApplyProfileAsync(string name) => Profiles.ApplyByNameAsync(name);

    /// <summary>Back to driver defaults (tray menu).</summary>
    public Task ResetToDefaultsAsync() => Profiles.ResetToDefaultsAsync();

    // ---------------- background → UI ----------------

    void OnSampleArrived(object? sender, GpuSample sample)
    {
        // Monitor thread: do the per-sample work here so the UI thread only formats text.
        VramLockState? lockState = null;
        GpuInfo? info = null;
        try
        {
            // IGpu.Info pode rodar nvmlInit e esperar o lock do NVML: le aqui, nunca na thread de UI.
            info = _s.Gpu.Info;
            if (sample.Ok) lockState = _s.Vram.Evaluate(sample);
            _s.Recorder.Add(sample);
            _s.Stability.Feed(sample);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _s.Log.Error("UI sample processing", ex);
        }
        var history = _s.Monitor.History;
        var ctx = new SampleContext(sample, lockState, Average(history, sample.Time), history, info);
        _ui.Post(() => Dispatch(ctx));

        // Protecao por temperatura: decide aqui (thread do monitor) e age na thread da interface. Durante o ajuste
        // automatico ou uma medicao de potencia ela espera: os dois tem a propria parada por temperatura e seguram a
        // escrita na GPU.
        if (GpuBusy) return;
        var st = _s.Settings.Current;
        var action = _tempGuard.Feed(sample, st.TempGuardEnabled, st.TempGuardLimitC, st.TempGuardResume);
        if (action != TempGuardAction.None)
        {
            uint temp = sample.TempC;
            _ui.Post(() => _ = OnTempGuardAsync(action, temp));
        }
    }

    readonly TemperatureGuard _tempGuard = new();
    // O que estava na GPU quando a protecao pausou (lido do hardware, nao o nome de um perfil). Null = sem pausa.
    Profile? _pausedTuning;

    async Task OnTempGuardAsync(TempGuardAction action, uint tempC)
    {
        if (_disposed) return;
        try
        {
            if (action == TempGuardAction.Trip) await PauseTuningAsync(tempC).ConfigureAwait(true);
            else await ResumeTuningAsync(action == TempGuardAction.Resume, tempC).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (action == TempGuardAction.Trip) _tempGuard.Rearm();
            _s.Log.Error("UI temperature guard", ex);
            Banner.Show(ResultText.Exception(_l, ex), BannerKind.Error);
        }
    }

    async Task PauseTuningAsync(uint tempC)
    {
        // Um ajuste automatico ou uma medicao comecou entre a leitura e aqui (os dois tem a propria parada por temperatura),
        // ou os ajustes ainda estao voltando: vigia de novo depois.
        if (GpuBusy || _resuming) { _tempGuard.Rearm(); return; }

        // Numa nova tentativa vale a primeira captura; a pausa anterior pode ter sido aplicada pela metade.
        var tuning = _pausedTuning ?? await Task.Run(() => _s.Applier.Capture("pause", includeFirmware: false)).ConfigureAwait(true);
        if (tuning is not ({ CoreOffsetMHz: > 0 } or { MemOffsetMHz: > 0 } or { VramLockMHz: > 0 }))
        {
            _tempGuard.Rearm();   // nada que esquente a GPU foi aplicado: nao ha o que pausar
            return;
        }
        _pausedTuning = tuning;
        var results = await Task.Run(_s.Applier.PauseTuning).ConfigureAwait(true);
        RefreshHardwareViews();
        uint limit = _s.Settings.Current.TempGuardLimitC;
        if (results.All(r => r.Ok))
        {
            _s.Log.Warn($"TEMP GUARD {tempC} C >= {limit} C: tuning paused");
            TempGuard.SetPaused(true);
            Banner.Show(_l.T("ui.tempGuard.tripped", ("temp", tempC), ("limit", limit)), BannerKind.Warning);
            return;
        }
        _s.Log.Warn($"TEMP GUARD {tempC} C >= {limit} C: pause FAILED, will retry");
        _tempGuard.Rearm();
        Banner.Show(_l.T("ui.tempGuard.pauseFailed", ("temp", tempC)) + Environment.NewLine + ResultText.Describe(_l, results), BannerKind.Error);
    }

    async Task ResumeTuningAsync(bool reapply, uint tempC)
    {
        var tuning = _pausedTuning;
        if (tuning == null || !reapply) { ClearPause(); return; }
        // Ocupada: a pausa continua valendo e a retomada acontece quando a GPU ficar livre.
        if (GpuBusy) { _resumeWhenFree = true; return; }
        // So o que a pausa tirou: limite do nucleo e potencia (driver e firmware) nao foram mexidos.
        var back = tuning with { PowerLimitW = null, CoreClockMaxMHz = null, OemCtgpEnabled = null, OemCtgpW = null, OemDynamicBoostW = null };
        IReadOnlyList<ApplyResult> results;
        _resuming = true;
        try { results = await Task.Run(() => _s.Applier.Apply(back)).ConfigureAwait(true); }
        finally { _resuming = false; }
        if (ResultText.IsBusyRefusal(results)) { _resumeWhenFree = true; return; }
        ClearPause();
        RefreshHardwareViews();
        _s.Log.Info($"TEMP GUARD cooled to {tempC} C: tuning restored");
        Banner.Show(_l.T("ui.tempGuard.resumed", ("temp", tempC)) + Environment.NewLine + ResultText.Describe(_l, results),
            results.All(r => r.Ok) ? BannerKind.Success : BannerKind.Error);
    }

    /// <summary>The user applied something: it replaces the paused tuning and is watched from now on.</summary>
    void OnUserApplied(object? sender, EventArgs e) => EndPause();

    void EndPause()
    {
        if (_pausedTuning == null && !TempGuard.Paused) return;
        _tempGuard.Rearm();
        ClearPause();
    }

    void ClearPause()
    {
        _pausedTuning = null;
        _resumeWhenFree = false;
        TempGuard.SetPaused(false);
    }

    /// <summary>Runs what had to wait for the GPU to be free. Called on every sample, so nothing deferred is ever lost.</summary>
    void RunDeferred()
    {
        if (GpuBusy || _resuming) return;
        if (_reapplyWhenFree)
        {
            _reapplyWhenFree = false;
            _ = OnDriverResetAsync();
        }
        else if (_resumeWhenFree)
        {
            _resumeWhenFree = false;
            _ = OnTempGuardAsync(TempGuardAction.Resume, _latest?.TempC ?? 0);
        }
    }

    /// <summary>
    /// The mode key, the vendor's panel or a resume from sleep can change the firmware behind the app: while the active
    /// profile sets the GPU power, the snapshot the status bar compares with is renewed about once a minute.
    /// </summary>
    void RefreshFirmwareIfOld()
    {
        long now = Environment.TickCount64;
        if (now - _firmwareReadAt < FirmwareMaxAgeMs || !Drift.ComparesFirmware || !Oem.HasState || Oem.IsBusy || GpuBusy) return;
        _firmwareReadAt = now;
        _ = PollFirmwareAsync();
    }

    async Task PollFirmwareAsync()
    {
        try { await Oem.PollAsync().ConfigureAwait(true); }
        catch (Exception ex) { _s.Log.Error("UI firmware poll", ex); }
    }

    /// <summary>A profile may have changed the firmware: read it again.</summary>
    void OnProfileApplied(object? sender, EventArgs e) { if (Oem.HasState) _ = Oem.RefreshCommand.ExecuteAsync(); }

    void OnFirmwareRead(object? sender, EventArgs e)
    {
        _firmwareReadAt = Environment.TickCount64;
        Drift.SetFirmware(Oem.State);
    }

    void OnCoreLimitRead(object? sender, EventArgs e) => Drift.SetCoreLimit(CoreLimit.ActiveMaxMHz);

    void Dispatch(SampleContext ctx)
    {
        if (_disposed) return;
        _latest = ctx.Sample;
        if (ctx.Info != null) _info = ctx.Info;
        _infoChecked = true;
        foreach (var tab in _tabs) tab.OnSample(ctx);
        Drift.OnSample(ctx);
        RunDeferred();
        RefreshFirmwareIfOld();
        UpdateHeader();
        var s = ctx.Sample;
        TrayText = s.Ok
            ? _l.T("ui.tray.tooltip", ("power", Format.WattsWhole(s.PowerW, _l.Culture)), ("temp", s.TempC))
            : _l.T("app.name");
    }

    void OnHealthChanged(object? sender, HealthReport report) => _ui.Post(() => UpdateHealth(report));

    void OnSettingsSaved(object? sender, AppSettings settings) => _ui.Post(() => ApplySettings(settings));

    void OnDriverResetBackground(object? sender, EventArgs e) => _ui.Post(() => _ = OnDriverResetAsync());

    async Task OnDriverResetAsync()
    {
        if (_disposed) return;
        try
        {
            await Tuning.ReloadOffsetsAsync().ConfigureAwait(true);
            var st = _s.Settings.Current;
            if (GpuBusy)
            {
                _reapplyWhenFree = true;
                _s.Log.Info("UI driver reset during an auto-tune or a measurement: profile reapply deferred until it ends");
                Banner.Show(_l.T("ui.reset.detected"), BannerKind.Warning);
                return;
            }
            var cap = await Task.Run(() => _s.CoreLimit.Reconcile(st.ReapplyAfterDriverReset)).ConfigureAwait(true);
            if (cap != null && ResultText.IsBusyRefusal([cap]))
            {
                // Uma medicao comecou agora: refaz tudo quando ela terminar.
                _reapplyWhenFree = true;
                Banner.Show(_l.T("ui.reset.detected"), BannerKind.Warning);
                return;
            }
            if (cap is { Ok: false }) _s.Log.Warn("UI driver reset: core clock cap not restored: " + cap.ErrorText);
            await CoreLimit.ReloadAsync().ConfigureAwait(true);
            // Em pausa por temperatura nada e reaplicado numa GPU quente; a retomada devolve os ajustes quando esfriar.
            if (!st.ReapplyAfterDriverReset || _tempGuard.Paused)
            {
                Banner.Show(_l.T("ui.reset.detected"), BannerKind.Warning);
                return;
            }
            string? name = (st.ApplyProfileAtStartup ? st.StartupProfile : null) ?? _s.UiState.Current.LastProfile;
            if (string.IsNullOrWhiteSpace(name))
            {
                Banner.Show(_l.T("ui.reset.nothingToReapply"), BannerKind.Warning);
                return;
            }
            var results = await Profiles.ApplyByNameAsync(name).ConfigureAwait(true);
            if (results == null) return;
            if (ResultText.IsBusyRefusal(results)) { _reapplyWhenFree = true; return; }
            bool ok = results.All(r => r.Ok);
            Banner.Show(_l.T("ui.reset.reapplied", ("name", name)) + Environment.NewLine + ResultText.Describe(_l, results),
                ok ? BannerKind.Warning : BannerKind.Error);
        }
        catch (Exception ex)
        {
            _s.Log.Error("UI driver reset reapply", ex);
            Banner.Show(ResultText.Exception(_l, ex), BannerKind.Error);
        }
    }

    void OnHardwareChanged(object? sender, EventArgs e)
    {
        if (_reapplyWhenFree && !GpuBusy && !_disposed)
        {
            _reapplyWhenFree = false;
            _ = OnDriverResetAsync();
            return;
        }
        RefreshHardwareViews();
    }

    void RefreshHardwareViews()
    {
        Drift.ReloadProfile();
        _ = CoreLimit.ReloadAsync();
        _ = ReloadOffsetsSafeAsync();
    }

    async Task ReloadOffsetsSafeAsync()
    {
        try { await Tuning.ReloadOffsetsAsync().ConfigureAwait(true); }
        catch (Exception ex) { _s.Log.Error("UI reload offsets", ex); }
    }

    void OnProfilesChanged(object? sender, EventArgs e)
    {
        Startup.RefreshProfiles();
        Drift.ReloadProfile();
    }

    void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (var tab in _tabs) tab.OnLanguageChanged();
        Drift.OnLanguageChanged();
        Update.OnLanguageChanged();
        CoreLimit.OnLanguageChanged();
        TempGuard.Refresh();
        UpdateHealth(_s.Stability.Current);
        UpdateHeader();
    }

    void ApplySettings(AppSettings settings)
    {
        if (_disposed) return;
        if (!string.IsNullOrEmpty(settings.Language) && settings.Language != _l.Code) _l.SetLanguage(settings.Language);
        if (!string.Equals(settings.Accent, _theme.Current, StringComparison.OrdinalIgnoreCase)) _theme.Apply(settings.Accent);
        if (SettingsViewModel.RefreshChoices.Contains(settings.RefreshSeconds)
            && _s.Monitor.Interval != TimeSpan.FromSeconds(settings.RefreshSeconds))
            _s.Monitor.Interval = TimeSpan.FromSeconds(settings.RefreshSeconds);
        foreach (var tab in _tabs) tab.OnSettingsChanged(settings);
        TempGuard.Refresh();
        if (!settings.TempGuardEnabled) EndPause();
        Drift.ReloadProfile();
    }

    void UpdateHealth(HealthReport report)
    {
        HealthLevel = report.Level;
        HealthText = report.ReasonKeys.Count == 0
            ? _l.T("ui.health.good")
            : _l.T(report.Level == Health.Critical ? "ui.health.critical" : "ui.health.warning") + Environment.NewLine
              + string.Join(Environment.NewLine, report.ReasonKeys.Select(k => "• " + _l.T(k)));
    }

    void UpdateHeader()
    {
        // So usa o cache: nada de IGpu.Info aqui (thread de UI). Antes da primeira leitura mostra um placeholder.
        var info = _info;
        GpuName = info?.Name ?? (_infoChecked ? _l.T("ui.header.noGpu") : Format.Unknown);
        HeaderDetail = info == null ? "" : _l.T("ui.header.detail", ("driver", info.Driver), ("vbios", info.Vbios),
            ("pstate", _latest is { Ok: true } s ? s.PState : Format.Unknown));
    }

    static double Average(IReadOnlyList<GpuSample> history, DateTime now)
    {
        double sum = 0;
        int n = 0;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var h = history[i];
            if (now - h.Time > AverageWindow) break;
            if (!h.Ok || double.IsNaN(h.PowerW)) continue;
            sum += h.PowerW;
            n++;
        }
        return n == 0 ? double.NaN : sum / n;
    }

    static string AppVersion()
    {
        var asm = typeof(MainViewModel).Assembly;
        string? v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(v)) return asm.GetName().Version?.ToString(3) ?? "?";
        int plus = v.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? v[..plus] : v;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Exit during an auto-tune run: let the tuner put the original offset back before the GPU is released.
        if (!AutoTune.CancelAndWait(TimeSpan.FromSeconds(10))) _s.Log.Warn("UI exit: auto-tune did not finish restoring in time");
        // Uma medicao para na hora; um perfil ou uma gravacao no firmware em andamento termina antes de a GPU ser solta.
        Oem.Target.CancelMeasurement();
        if (!SpinWait.SpinUntil(() => _s.WriteGate.InFlightWrites == 0 && !_s.WriteGate.TunerActive, TimeSpan.FromSeconds(5)))
            _s.Log.Warn("UI exit: a GPU write did not finish in time");
        _s.Monitor.SampleArrived -= OnSampleArrived;
        _s.Monitor.DriverReset -= OnDriverResetBackground;
        _s.Stability.Changed -= OnHealthChanged;
        _s.Settings.Changed -= OnSettingsSaved;
        _l.Changed -= OnLanguageChanged;
        Update.Dispose();
        Profiles.Applied -= OnHardwareChanged;
        CoreLimit.Applied -= OnHardwareChanged;
        CoreLimit.ActiveChanged -= OnCoreLimitRead;
        Profiles.Applied -= OnUserApplied;
        Profiles.Applied -= OnProfileApplied;
        Oem.StateRead -= OnFirmwareRead;
        Tuning.Applied -= OnUserApplied;
        AutoTune.Applied -= OnUserApplied;
        Profiles.ProfilesChanged -= OnProfilesChanged;
        AutoTune.OffsetsChanged -= OnHardwareChanged;
        _s.Monitor.Stop();
    }
}
