using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using UnlockGpu.App.Mvvm;
using UnlockGpu.App.Services;
using UnlockGpu.Core.Infrastructure;
using UnlockGpu.Core.Services;
using UnlockGpu.Core.Update;

namespace UnlockGpu.App.ViewModels;

/// <summary>
/// "Updates" card (Options tab) and the background check: looks for a newer GitHub release a minute after start and
/// every 12 hours, announces it in the banner (a tray balloon when the window is hidden), and downloads + installs it
/// on request, or by itself when "install automatically" is on. Installing closes the app; the installer reopens it.
/// </summary>
public sealed class UpdateViewModel : ObservableObject, IDisposable
{
    static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(60);
    static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    readonly Localizer _l;
    readonly IUpdateService _updates;
    readonly ISettingsStore _settings;
    readonly BannerViewModel _banner;
    readonly ILog _log;
    readonly CancellationTokenSource _cts = new();
    UpdateInfo? _available;
    string _status = "";
    double _progress;
    bool _busy;
    bool _disposed;

    /// <summary>Creates the card.</summary>
    public UpdateViewModel(Localizer localizer, IUpdateService updates, ISettingsStore settings, BannerViewModel banner, ILog log)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(banner);
        ArgumentNullException.ThrowIfNull(log);
        _l = localizer;
        _updates = updates;
        _settings = settings;
        _banner = banner;
        _log = log;
        CheckCommand = new AsyncRelayCommand(() => CheckAsync(manual: true), () => !_busy, OnError);
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => !_busy && _available is { CanInstall: true }, OnError);
        OpenPageCommand = new RelayCommand(OpenPage, () => _available != null);
        _status = _l.T("ui.update.idle");
    }

    /// <summary>Raised on the UI thread when the installer was started: the app must exit now.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>"v4.1.0".</summary>
    public string CurrentVersionText => "v" + _updates.CurrentVersion.ToString(3);
    /// <summary>What the updater is doing / found.</summary>
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    /// <summary>Download progress 0..1.</summary>
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    /// <summary>True while checking or downloading.</summary>
    public bool Busy
    {
        get => _busy;
        private set
        {
            if (!SetProperty(ref _busy, value)) return;
            CheckCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
        }
    }
    /// <summary>True when a newer version was found.</summary>
    public bool HasUpdate => _available != null;
    /// <summary>Text of the install button ("Update to v4.2.0").</summary>
    public string InstallText => _available == null ? "" : _l.T("ui.update.install", ("version", "v" + _available.Version.ToString(3)));

    /// <summary>Check for updates automatically.</summary>
    public bool CheckForUpdates
    {
        get => _settings.Current.CheckForUpdates;
        set { if (value != _settings.Current.CheckForUpdates) { _settings.Save(_settings.Current with { CheckForUpdates = value }); OnPropertyChanged(); } }
    }

    /// <summary>Install automatically when a newer version is found.</summary>
    public bool AutoInstallUpdates
    {
        get => _settings.Current.AutoInstallUpdates;
        set { if (value != _settings.Current.AutoInstallUpdates) { _settings.Save(_settings.Current with { AutoInstallUpdates = value }); OnPropertyChanged(); } }
    }

    /// <summary>Checks now.</summary>
    public AsyncRelayCommand CheckCommand { get; }
    /// <summary>Downloads and installs the found version.</summary>
    public AsyncRelayCommand InstallCommand { get; }
    /// <summary>Opens the release page.</summary>
    public RelayCommand OpenPageCommand { get; }

    /// <summary>Starts the periodic background check (UI thread; returns immediately).</summary>
    public void Start() => _ = LoopAsync(_cts.Token);

    /// <summary>Settings were saved elsewhere: refresh the switches.</summary>
    public void OnSettingsChanged() => OnPropertiesChanged(nameof(CheckForUpdates), nameof(AutoInstallUpdates));

    /// <summary>Language changed.</summary>
    public void OnLanguageChanged()
    {
        if (!_busy) Status = _available != null ? FoundText(_available) : _l.T("ui.update.idle");
        OnPropertiesChanged(nameof(InstallText));
    }

    async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, ct).ConfigureAwait(true);
            while (!ct.IsCancellationRequested)
            {
                if (_settings.Current.CheckForUpdates && !_busy)
                {
                    try { await CheckAsync(manual: false).ConfigureAwait(true); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { _log.Warn("UPDATE background check failed: " + ex.Message); }
                }
                await Task.Delay(CheckInterval, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task CheckAsync(bool manual)
    {
        Busy = true;
        Status = _l.T("ui.update.checking");
        UpdateInfo? found;
        try { found = await _updates.CheckAsync(_cts.Token).ConfigureAwait(true); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Status = _l.T("ui.update.failed", ("error", ex.Message));
            if (manual) _banner.Show(Status, BannerKind.Warning);
            return;
        }
        finally { Busy = false; }

        bool isNew = found != null && found.Version != _available?.Version;
        _available = found;
        OnPropertiesChanged(nameof(HasUpdate), nameof(InstallText));
        InstallCommand.RaiseCanExecuteChanged();
        OpenPageCommand.RaiseCanExecuteChanged();

        if (found == null)
        {
            Status = _l.T("ui.update.upToDate", ("version", CurrentVersionText));
            if (manual) _banner.Show(Status, BannerKind.Success);
            return;
        }
        Status = FoundText(found);
        if (!manual && _settings.Current.AutoInstallUpdates && found.CanInstall)
        {
            await InstallAsync().ConfigureAwait(true);
            return;
        }
        if (manual || isNew) _banner.Show(Status, BannerKind.Info);
    }

    string FoundText(UpdateInfo u) => u.CanInstall
        ? _l.T("ui.update.found", ("version", "v" + u.Version.ToString(3)))
        : _l.T("ui.update.foundNoInstaller", ("version", "v" + u.Version.ToString(3)));

    async Task InstallAsync()
    {
        var update = _available;
        if (update is not { CanInstall: true }) return;
        Busy = true;
        Progress = 0;
        try
        {
            var progress = new Progress<double>(p =>
            {
                Progress = p;
                Status = _l.T("ui.update.downloading", ("percent", (p * 100).ToString("0", CultureInfo.CurrentCulture)));
            });
            string file = await _updates.DownloadAsync(update, progress, _cts.Token).ConfigureAwait(true);
            Status = _l.T("ui.update.installing", ("version", "v" + update.Version.ToString(3)));
            _banner.Show(Status, BannerKind.Info);
            await Task.Run(() => _updates.LaunchInstaller(file)).ConfigureAwait(true);
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            _log.Warn("UPDATE install failed: " + ex.Message);
            Status = _l.T("ui.update.failed", ("error", ex.Message));
            _banner.Show(Status, BannerKind.Error);
        }
        finally { Busy = false; }
    }

    void OpenPage()
    {
        if (_available == null) return;
        try { Process.Start(new ProcessStartInfo(_available.PageUrl.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception ex) { _banner.Show(ex.Message, BannerKind.Error); }
    }

    void OnError(Exception ex)
    {
        _log.Warn("UPDATE: " + ex.Message);
        Status = _l.T("ui.update.failed", ("error", ex.Message));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        if (_updates is IDisposable d) d.Dispose();
    }
}
