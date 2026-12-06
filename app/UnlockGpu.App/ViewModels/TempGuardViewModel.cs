using System.Globalization;
using UnlockGpu.App.Mvvm;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Services;

namespace UnlockGpu.App.ViewModels;

/// <summary>"Temperature protection" card (Tuning tab): switch, pause temperature and resume-after-cooling.</summary>
public sealed class TempGuardViewModel : ObservableObject
{
    readonly Localizer _l;
    readonly ISettingsStore _settings;
    string _limitText;
    bool _limitInvalid;
    bool _paused;

    /// <summary>Creates the card.</summary>
    public TempGuardViewModel(Localizer localizer, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(settings);
        _l = localizer;
        _settings = settings;
        _limitText = settings.Current.TempGuardLimitC.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Protection on.</summary>
    public bool Enabled
    {
        get => _settings.Current.TempGuardEnabled;
        set { if (value != _settings.Current.TempGuardEnabled) { _settings.Save(_settings.Current with { TempGuardEnabled = value }); OnPropertiesChanged(nameof(Enabled), nameof(StatusText)); } }
    }

    /// <summary>Put the paused tuning back after cooling down.</summary>
    public bool Resume
    {
        get => _settings.Current.TempGuardResume;
        set { if (value != _settings.Current.TempGuardResume) { _settings.Save(_settings.Current with { TempGuardResume = value }); OnPropertyChanged(); } }
    }

    /// <summary>Pause temperature as typed (validated on change; Enter or focus loss commits).</summary>
    public string LimitText
    {
        get => _limitText;
        set
        {
            if (!SetProperty(ref _limitText, value)) return;
            bool ok = uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint c)
                      && c >= TemperatureGuard.MinLimitC && c <= TemperatureGuard.MaxLimitC;
            LimitInvalid = !ok;
            if (ok && c != _settings.Current.TempGuardLimitC)
            {
                _settings.Save(_settings.Current with { TempGuardLimitC = c });
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>The typed temperature is outside 50..95.</summary>
    public bool LimitInvalid { get => _limitInvalid; private set => SetProperty(ref _limitInvalid, value); }

    /// <summary>"50–95 °C" range text.</summary>
    public string RangeText => _l.T("ui.tempGuard.range",
        ("min", TemperatureGuard.MinLimitC), ("max", TemperatureGuard.MaxLimitC));

    /// <summary>Current state.</summary>
    public string StatusText => !Enabled ? _l.T("ui.tempGuard.off")
        : _paused ? _l.T("ui.tempGuard.statusPaused", ("resume", Limit - TemperatureGuard.ResumeMarginC))
        : _l.T("ui.tempGuard.statusWatching", ("limit", Limit));

    uint Limit => Math.Clamp(_settings.Current.TempGuardLimitC, TemperatureGuard.MinLimitC, TemperatureGuard.MaxLimitC);

    /// <summary>True while tuning is paused.</summary>
    public bool Paused => _paused;

    /// <summary>Tuning was paused, or is being watched again.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        OnPropertiesChanged(nameof(Paused), nameof(StatusText));
    }

    /// <summary>Settings saved elsewhere / language changed.</summary>
    public void Refresh()
    {
        string t = _settings.Current.TempGuardLimitC.ToString(CultureInfo.InvariantCulture);
        if (!_limitInvalid && t != _limitText) { _limitText = t; OnPropertyChanged(nameof(LimitText)); }
        OnPropertiesChanged(nameof(Enabled), nameof(Resume), nameof(StatusText), nameof(RangeText));
    }
}
