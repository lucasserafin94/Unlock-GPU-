using UnlockGpu.App.Mvvm;
using UnlockGpu.App.Services;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Model;
using UnlockGpu.Core.Services;

namespace UnlockGpu.App.ViewModels;

/// <summary>"Limit core clock" card (Tuning tab): cap the core clock within the driver's supported range.</summary>
public sealed class CoreLimitViewModel : ObservableObject
{
    readonly Localizer _l;
    readonly CoreClockLimitService _service;
    readonly BannerViewModel _banner;
    uint _min;
    uint _max;
    double _value;
    uint? _active;
    bool _available;

    /// <summary>Creates the card.</summary>
    public CoreLimitViewModel(Localizer localizer, CoreClockLimitService service, BannerViewModel banner)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(banner);
        _l = localizer;
        _service = service;
        _banner = banner;
        void OnError(Exception ex) => _banner.Show(ResultText.Exception(_l, ex), BannerKind.Error);
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => _available, OnError);
        RemoveCommand = new AsyncRelayCommand(RemoveAsync, () => _available, OnError);
    }

    /// <summary>Raised after the limit changed (other tabs re-read the hardware).</summary>
    public event EventHandler? Applied;

    /// <summary>Raised whenever <see cref="ActiveMaxMHz"/> was read again.</summary>
    public event EventHandler? ActiveChanged;

    /// <summary>Cap applied by the app, or null.</summary>
    public uint? ActiveMaxMHz => _active;
    /// <summary>True when the driver reported a range.</summary>
    public bool Available { get => _available; private set => SetProperty(ref _available, value); }
    /// <summary>Lowest selectable cap.</summary>
    public double Minimum => _min;
    /// <summary>Highest selectable cap (= no practical limit).</summary>
    public double Maximum => _max;
    /// <summary>Slider value (MHz, steps of 15).</summary>
    public double Value
    {
        get => _value;
        set { if (SetProperty(ref _value, Math.Round(value / 15) * 15)) OnPropertyChanged(nameof(ValueText)); }
    }
    /// <summary>"2.400 MHz".</summary>
    public string ValueText => Format.Number(_value, _l.Culture) + " MHz";
    /// <summary>Range and current state.</summary>
    public string StateText => !_available ? _l.T("ui.coreLimit.unavailable")
        : _l.T(_active != null ? "ui.coreLimit.active" : "ui.coreLimit.none",
            ("min", Format.Number(_min, _l.Culture)), ("max", Format.Number(_max, _l.Culture)),
            ("value", _active is uint v ? Format.Number(v, _l.Culture) : ""));

    /// <summary>Applies the cap.</summary>
    public AsyncRelayCommand ApplyCommand { get; }
    /// <summary>Removes the cap.</summary>
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>Reads the range and the active cap in the background.</summary>
    public async Task InitializeAsync()
    {
        var (range, active) = await Task.Run(() => (_service.Range, _service.ActiveMaxMHz)).ConfigureAwait(true);
        if (range is { } r && r.Max > r.Min)
        {
            _min = Math.Max(r.Min, 300);
            _max = r.Max;
            Available = true;
        }
        _active = active;
        OnPropertiesChanged(nameof(Minimum), nameof(Maximum));
        Value = active ?? _max;
        Refresh();
    }

    /// <summary>Language changed.</summary>
    public void OnLanguageChanged() => OnPropertiesChanged(nameof(ValueText), nameof(StateText));

    /// <summary>Profile applied or reset elsewhere: re-read what is active.</summary>
    public async Task ReloadAsync()
    {
        uint? active = await Task.Run(() => _service.ActiveMaxMHz).ConfigureAwait(true);
        // O slider acompanha um limite mudado por perfil ou reset, sem apagar o que o usuario esta arrastando.
        bool changed = active != _active;
        _active = active;
        if (changed && _available) Value = active ?? _max;
        Refresh();
    }

    async Task ApplyAsync()
    {
        uint cap = (uint)Math.Clamp(_value, _min, _max);
        var r = await Task.Run(() => _service.Limit(cap)).ConfigureAwait(true);
        Report(r);
    }

    async Task RemoveAsync()
    {
        var r = await Task.Run(_service.Remove).ConfigureAwait(true);
        Report(r);
    }

    void Report(ApplyResult r)
    {
        _active = _service.ActiveMaxMHz;
        Refresh();
        _banner.Show(ResultText.Describe(_l, r),r.Ok ? BannerKind.Success : BannerKind.Error);
        Applied?.Invoke(this, EventArgs.Empty);
    }

    void Refresh()
    {
        OnPropertiesChanged(nameof(StateText), nameof(ValueText));
        ApplyCommand.RaiseCanExecuteChanged();
        RemoveCommand.RaiseCanExecuteChanged();
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }
}
