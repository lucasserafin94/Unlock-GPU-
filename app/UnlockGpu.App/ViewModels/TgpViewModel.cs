using UnlockGpu.App.Mvvm;
using UnlockGpu.App.Services;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Oem;
using UnlockGpu.Core.Services;

namespace UnlockGpu.App.ViewModels;

/// <summary>
/// "GPU power" card (OEM tab): one target in watts instead of raw firmware offsets, and a measurement that tells
/// whether the GPU really draws it. The firmware state comes from <see cref="OemViewModel"/>, which owns the reads.
/// </summary>
public sealed class TgpViewModel : ObservableObject
{
    /// <summary>Slider step (W).</summary>
    public const int StepW = 5;

    readonly Localizer _l;
    readonly GpuTgpService _tgp;
    readonly PowerDeliveryCheck _check;
    readonly Func<Task> _reload;
    readonly Func<Task> _poll;
    CancellationTokenSource? _measuring;
    (int BaseW, int CeilingW)? _range;
    OemPowerState? _state;
    // Ultima potencia lida do firmware; uma leitura que falhou nao conta como mudanca.
    TgpSetting? _known;
    DeliveryReport? _report;
    ApplyResult? _applied;
    string _statusText = "";
    bool _isWarning;
    double _targetW;
    bool _canWrite;
    bool _busy;
    bool _targetChosen;

    /// <summary>Creates the card.</summary>
    /// <param name="localizer">Texts.</param>
    /// <param name="tgp">Power target service.</param>
    /// <param name="check">Power measurement.</param>
    /// <param name="reload">Reads the firmware again after a write.</param>
    /// <param name="poll">Refreshes the firmware snapshot before a measurement.</param>
    public TgpViewModel(Localizer localizer, GpuTgpService tgp, PowerDeliveryCheck check, Func<Task> reload, Func<Task> poll)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(tgp);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(reload);
        ArgumentNullException.ThrowIfNull(poll);
        _l = localizer;
        _tgp = tgp;
        _check = check;
        _reload = reload;
        _poll = poll;
        void OnError(Exception ex) => Show(ResultText.Exception(_l, ex), warning: true);
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => CanWrite && !_busy, OnError);
        MeasureCommand = new AsyncRelayCommand(MeasureAsync, () => HasRange && !_busy, OnError);
    }

    /// <summary>A write or a measurement is running.</summary>
    public bool IsBusy => _busy;
    /// <summary>The driver reports a base TGP and a ceiling.</summary>
    public bool HasRange => _range != null;
    /// <summary>The target can be written to the firmware.</summary>
    public bool CanWrite => _canWrite && HasRange;
    /// <summary>Lowest target (base TGP).</summary>
    public double Minimum => _range?.BaseW ?? 0;
    /// <summary>Highest target (the card's own ceiling).</summary>
    public double Maximum => _range?.CeilingW ?? 0;

    /// <summary>Requested power (W): steps of <see cref="StepW"/>, and the exact ceiling at the end of the slider.</summary>
    public double TargetW
    {
        get => _targetW;
        set
        {
            if (_range is not { } r) return;
            double snapped = value >= r.CeilingW - StepW / 2.0 ? r.CeilingW : Math.Max(r.BaseW, Math.Round(value / StepW) * StepW);
            _targetChosen = true;
            if (SetProperty(ref _targetW, snapped)) OnPropertyChanged(nameof(TargetText));
        }
    }

    /// <summary>"175 W".</summary>
    public string TargetText => Format.WattsWhole(_targetW, _l.Culture) + " W";
    /// <summary>Range explanation.</summary>
    public string RangeText => _range is { } r ? _l.T("ui.tgp.range", ("min", r.BaseW), ("max", r.CeilingW)) : _l.T(OemTextKeys.TgpUnavailable);

    /// <summary>What the firmware has now.</summary>
    public string NowText
    {
        get
        {
            if (_state == null || _range is not { } r) return "";
            if (GpuTgpService.SettingOf(_state) is not { } s) return "";
            if (GpuTgpService.TotalOf(s, r) is not int total) return _l.T("ui.tgp.nowOff");
            return _l.T("ui.tgp.now", ("total", total), ("ctgp", s.CtgpOffsetW), ("db", s.DynamicBoostW));
        }
    }

    /// <summary>The laptop is in power-save mode, which usually holds the GPU back.</summary>
    public bool PowerSaveMode => _state?.PerformanceMode == OemPerformanceMode.PowerSave;
    /// <summary>Show the hint that points to the mode selector (only there while the firmware can be written).</summary>
    public bool PowerSaveHint => PowerSaveMode && CanWrite;
    /// <summary>Result of the last apply or measurement.</summary>
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    /// <summary>The status needs attention.</summary>
    public bool IsWarning { get => _isWarning; private set => SetProperty(ref _isWarning, value); }

    /// <summary>Writes the target to the firmware.</summary>
    public AsyncRelayCommand ApplyCommand { get; }
    /// <summary>Loads the GPU and measures the power it draws.</summary>
    public AsyncRelayCommand MeasureCommand { get; }

    /// <summary>New GPU limits (from a monitor sample; never read here, NVML may block).</summary>
    public void SetInfo(GpuInfo? info)
    {
        var range = GpuTgpService.RangeOf(info);
        if (range == _range) return;
        _range = range;
        Sync();
    }

    /// <summary>New firmware snapshot.</summary>
    public void SetState(OemPowerState? state, bool canWrite)
    {
        // Um perfil ou o painel do notebook mudou a potencia: o slider volta a acompanhar o firmware.
        if (GpuTgpService.SettingOf(state) is { } now)
        {
            if (_known != null && now != _known) _targetChosen = false;
            _known = now;
        }
        _state = state;
        _canWrite = canWrite;
        Sync();
    }

    /// <summary>Language changed.</summary>
    public void OnLanguageChanged()
    {
        OnPropertiesChanged(nameof(TargetText), nameof(RangeText), nameof(NowText));
        if (_report != null) ShowReport(_report);
        else if (_applied != null) ShowApplied(_applied);
    }

    void Sync()
    {
        if (_range is { } r)
        {
            // Mostra o que esta no firmware; sem nada configurado sugere o teto. Nao passa por cima da escolha do usuario.
            if (!_targetChosen || _targetW < r.BaseW || _targetW > r.CeilingW)
            {
                int now = GpuTgpService.TotalOf(GpuTgpService.SettingOf(_state), r) ?? r.CeilingW;
                _targetW = Math.Clamp(now, r.BaseW, r.CeilingW);
            }
        }
        OnPropertiesChanged(nameof(HasRange), nameof(CanWrite), nameof(Minimum), nameof(Maximum), nameof(TargetW), nameof(TargetText),
            nameof(RangeText), nameof(NowText), nameof(PowerSaveMode), nameof(PowerSaveHint));
        RaiseCommands();
    }

    async Task ApplyAsync()
    {
        int target = (int)_targetW;
        SetBusy(true);
        try
        {
            var result = await Task.Run(() => _tgp.ApplyTarget(target)).ConfigureAwait(true);
            _targetChosen = false;   // dai em diante o slider acompanha o firmware
            await _reload().ConfigureAwait(true);
            _report = null;
            _applied = result;
            ShowApplied(result);
        }
        finally { SetBusy(false); }
    }

    async Task MeasureAsync()
    {
        SetBusy(true);
        Show(_l.T("ui.tgp.measuring", ("s", (int)PowerDeliveryCheck.Duration.TotalSeconds)), warning: false);
        using var cts = new CancellationTokenSource();
        _measuring = cts;
        try
        {
            // Compara com o que esta no firmware agora, nunca com a posicao do slider: ele pode nao ter sido aplicado.
            await _poll().ConfigureAwait(true);
            double? target = GpuTgpService.TotalOf(GpuTgpService.SettingOf(_state), _range);
            // Fora da thread de UI: entrar na medicao pode esperar uma gravacao terminar.
            _report = await Task.Run(() => _check.RunAsync(target, cts.Token), CancellationToken.None).ConfigureAwait(true);
            ShowReport(_report);
        }
        finally
        {
            _measuring = null;
            SetBusy(false);
        }
    }

    /// <summary>Stops a running measurement (app exit).</summary>
    public void CancelMeasurement() => _measuring?.Cancel();

    void ShowApplied(ApplyResult r) =>
        Show(ResultText.Describe(_l, r) + (r.Ok ? Environment.NewLine + _l.T("ui.tgp.measureHint") : ""), !r.Ok);

    void ShowReport(DeliveryReport r)
    {
        string key = r.Verdict switch
        {
            DeliveryVerdict.Reached => "ui.tgp.result.reached",
            DeliveryVerdict.AboveTarget => "ui.tgp.result.above",
            DeliveryVerdict.NoTarget => "ui.tgp.result.noTarget",
            DeliveryVerdict.ClockLimited => "ui.tgp.result.clock",
            DeliveryVerdict.Unknown => "ui.tgp.result.unknown",
            DeliveryVerdict.PowerLimited => "ui.tgp.result.power",
            DeliveryVerdict.HeatLimited => "ui.tgp.result.heat",
            DeliveryVerdict.HardwareLimited => "ui.tgp.result.hardware",
            DeliveryVerdict.LoadTooLight => "ui.tgp.result.light",
            DeliveryVerdict.StoppedHot => "ui.tgp.result.hot",
            _ => "ui.tgp.result.failed",
        };
        string text = _l.T(key);
        if (!double.IsNaN(r.AverageW))
        {
            string avg = Format.WattsWhole(r.AverageW, _l.Culture), peak = Format.WattsWhole(r.PeakW, _l.Culture);
            text = (double.IsNaN(r.TargetW)
                ? _l.T("ui.tgp.result.numbersOnly", ("avg", avg), ("peak", peak), ("temp", r.MaxTempC))
                : _l.T("ui.tgp.result.numbers", ("avg", avg), ("target", Format.WattsWhole(r.TargetW, _l.Culture)), ("peak", peak), ("temp", r.MaxTempC)))
                + " " + text;
        }
        if (r.ErrorKey != null) text += Environment.NewLine + _l.T(r.ErrorKey);
        Show(text, r.Verdict is not (DeliveryVerdict.Reached or DeliveryVerdict.NoTarget));
    }

    void Show(string text, bool warning)
    {
        StatusText = text;
        IsWarning = warning;
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        RaiseCommands();
    }

    void RaiseCommands()
    {
        ApplyCommand.RaiseCanExecuteChanged();
        MeasureCommand.RaiseCanExecuteChanged();
    }
}
