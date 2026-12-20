using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Synth.Services;
using Forms = System.Windows.Forms;

namespace Synth.UI;

public partial class MainWindow
{
    private readonly Updates _updates = new();
    private readonly SemaphoreSlim _updateCheck = new(1, 1);
    private readonly SemaphoreSlim _updateDownload = new(1, 1);
    private SynthRelease? _availableUpdate;
    private string? _downloadedUpdate;
    private Version? _downloadedVersion;
    private bool _downloadingUpdate, _indeterminateUpdate;

    private async Task UpdateLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await CheckUpdatesAsync(false);
                await Task.Delay(TimeSpan.FromHours(6), _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string> CheckUpdatesFromSettingsAsync() => await CheckUpdatesAsync(true);

    private async Task<string> CheckUpdatesAsync(bool manual)
    {
        await _updateCheck.WaitAsync(_lifetime.Token);
        try
        {
            var result = await _updates.FindAsync(_lifetime.Token);
            if (_quitting) return "";
            _availableUpdate = result;
            _updateMenu.Visible = result != null;
            UpdateButton.Visibility = result == null ? Visibility.Collapsed : Visibility.Visible;
            if (!_downloadingUpdate)
                ShowUpdateProgress(result != null && _downloadedVersion == result.Version &&
                    _downloadedUpdate != null && System.IO.File.Exists(_downloadedUpdate) ? 1 : 0, false);
            if (result == null) return $"Synth {Updates.Current} is up to date.";
            _updateMenu.Text = Updates.Installed
                ? $"Update to {result.Version} and restart"
                : $"Download Synth {result.Version}";
            string message = $"Synth {result.Version} is available." +
                (Updates.Installed ? "" : " Portable copies must be updated manually.");
            if (!manual)
                _tray.ShowBalloonTip(5000, "Synth update", message + " Use the tray menu to update.", Forms.ToolTipIcon.Info);
            if (_prefs.AutoInstallUpdates && Updates.Installed) _ = PrepareAutomaticUpdateAsync(result);
            return message;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return ""; }
        catch (Exception ex)
        {
            if (!manual) return "";
            return "Couldn't check for updates: " + ex.Message;
        }
        finally { _updateCheck.Release(); }
    }

    private async Task<string> GetUpdateFileAsync(SynthRelease release)
    {
        await _updateDownload.WaitAsync(_lifetime.Token);
        try
        {
            if (_downloadedVersion == release.Version && _downloadedUpdate != null && System.IO.File.Exists(_downloadedUpdate))
                return _downloadedUpdate;
            _downloadingUpdate = true;
            bool completed = false;
            ShowUpdateProgress(0, true);
            try
            {
                var progress = new Progress<double?>(value =>
                {
                    if (!_quitting && _downloadingUpdate && _availableUpdate?.Version == release.Version)
                        ShowUpdateProgress(value, true);
                });
                string path = await _updates.DownloadAsync(release, _lifetime.Token, progress);
                _downloadedVersion = release.Version;
                _downloadedUpdate = path;
                completed = true;
                return path;
            }
            finally
            {
                _downloadingUpdate = false;
                if (!_quitting) ShowUpdateProgress(completed ? 1 : 0, false);
            }
        }
        finally { _updateDownload.Release(); }
    }

    private async Task PrepareAutomaticUpdateAsync(SynthRelease release)
    {
        try
        {
            string path = await GetUpdateFileAsync(release);
            while (!_quitting && _prefs.AutoInstallUpdates && _availableUpdate?.Version == release.Version)
            {
                if (CanInstallAutomatically())
                {
                    Updates.LaunchInstaller(path);
                    Quit();
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(15), _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_quitting) Notify("Couldn't prepare the update: " + ex.Message, true); }
    }

    private async Task InstallUpdateAsync()
    {
        var release = _availableUpdate;
        if (release == null || _quitting) return;
        if (!Updates.Installed)
        {
            try { Process.Start(new ProcessStartInfo(release.Page.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) { Notify("Couldn't open the release page: " + ex.Message, true); }
            return;
        }
        if (!CanNavigate || _voiceRecording || _speaking || _snipping)
        {
            Notify("Finish or stop the current activity before updating.", true);
            return;
        }
        var owner = (Window?)_settings ?? this;
        if (MessageBox.Show(owner, $"Download Synth {release.Version} and restart? Unsaved drafts will be lost.",
            "Update Synth", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            Notify("Downloading the Synth update…");
            string path = await GetUpdateFileAsync(release);
            if (_quitting) return;
            if (!CanNavigate || _voiceRecording || _speaking || _snipping)
            {
                Notify("Update downloaded. Finish the current activity, then choose Update and restart.", true);
                return;
            }
            Updates.LaunchInstaller(path);
            Quit();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_quitting) MessageBox.Show(owner, ex.Message, "Update failed", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await InstallUpdateAsync();

    private void ShowUpdateProgress(double? progress, bool downloading)
    {
        bool indeterminate = downloading && !progress.HasValue;
        double fraction = indeterminate ? 0.25 : Math.Clamp(progress ?? 0, 0, 1);
        if (fraction >= 1)
            UpdateRing.Data = new EllipseGeometry(new Point(18, 18), 14, 14);
        else if (fraction <= 0)
            UpdateRing.Data = Geometry.Empty;
        else
        {
            double angle = fraction * Math.PI * 2 - Math.PI / 2;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(18, 4), false, false);
                context.ArcTo(new Point(18 + 14 * Math.Cos(angle), 18 + 14 * Math.Sin(angle)),
                    new Size(14, 14), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();
            UpdateRing.Data = geometry;
        }
        if (indeterminate != _indeterminateUpdate)
        {
            _indeterminateUpdate = indeterminate;
            UpdateRingRotation.BeginAnimation(RotateTransform.AngleProperty, indeterminate
                ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever }
                : null);
        }
        string text = downloading
            ? indeterminate ? "Downloading update…" : $"Downloading update… {fraction:P0}"
            : fraction >= 1 ? "Update downloaded. Click to install and restart."
            : Updates.Installed ? "Update available. Click to download and restart." : "Update available. Open the release page.";
        UpdateButton.ToolTip = text;
        System.Windows.Automation.AutomationProperties.SetName(UpdateButton, text);
    }

    private bool CanInstallAutomatically() =>
        !_quitting && _settings == null && CanNavigate && !_voiceRecording && !_speaking && !_snipping &&
        _pendingVoicePaste is null &&
        !IsActive && string.IsNullOrWhiteSpace(Draft.Text) && AttachmentRow.Visibility != Visibility.Visible &&
        SystemIdleMilliseconds() >= 120000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }
    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static uint SystemIdleMilliseconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Time) : 0;
    }
}
