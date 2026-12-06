using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private readonly MainWindow? _main;
    private readonly List<MainWindow> _secondaryWindows = [];
    private Scope? _initialWindowScope;
    internal Action<bool>? SwitchLibrary { get; set; }

    private void OpenSecondaryWindow(Scope scope)
    {
        var main = _main ?? this;
        var window = new MainWindow(_store, _demo, main) { _initialWindowScope = scope, ShowActivated = ShowActivated };
        window.Title += " · 新窗口";
        if (!ShowActivated)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Left + 32;
            window.Top = Top + 32;
        }
        if (_privacyMode) window.SetPrivacyModeCore(true);
        main._secondaryWindows.Add(window);
        window.Closed += (_, _) => main._secondaryWindows.Remove(window);
        window.Show();
    }

    internal void CloseSecondaryWindows()
    {
        foreach (var window in _secondaryWindows.ToArray()) window.Close();
    }

    internal void NotifyAllWindowsOfScan(ScanReport report)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => NotifyAllWindowsOfScan(report));
            return;
        }
        NotifyBackgroundScan(report);
        foreach (var window in _secondaryWindows.ToArray()) window.NotifyBackgroundScan(report);
    }

    private async Task RefreshAfterFileEdit(bool preserveStatus = false)
    {
        var main = _main ?? this;
        main.NotifyAudioInboxChanged();
        var searches = new List<Task>();
        foreach (var window in main._secondaryWindows.Prepend(main).ToArray())
        {
            if (!window.IsLoaded) continue;
            window._commonTags = null;
            if (!window.IsVisible) { window._refreshOnShow = true; continue; }
            var status = window._status.Text;
            window.RebuildTree();
            if (preserveStatus && ReferenceEquals(window, this)) window._status.Text = status;
            searches.Add(window.SearchAsync());
        }
        await Task.WhenAll(searches);
    }

    private void ShowSettings()
    {
        var window = new SettingsWindow(_preferences, _thumbs, BackupVisibleProfileAsync, ApplySettings,
            _privacyLock.Enabled, (owner, enabled) => AskPrivacyPassword(owner, enabled), CanBackupProfile());
        ConfigureDialog(window);
        window.ShowDialog();
    }

    private void ApplySettings(UiPreferences draft)
    {
        var stored = _settings.Load();
        stored = stored with
        {
            ThemeId = draft.ThemeId, CropThumbnails = draft.CropThumbnails, ImageCacheMegabytes = draft.ImageCacheMegabytes,
            VideoCacheMegabytes = draft.VideoCacheMegabytes, Ai = draft.Ai
        };
        _settings.Save(stored);
        UiTheme.Apply(stored.ThemeId);
        _thumbs.ApplyLimits(stored.ImageCacheMegabytes, stored.VideoCacheMegabytes);
        var main = _main ?? this;
        foreach (var window in main._secondaryWindows.Prepend(main))
        {
            bool changed = window._preferences.CropThumbnails != stored.CropThumbnails;
            window._preferences = window._preferences with
            {
                ThemeId = stored.ThemeId, CropThumbnails = stored.CropThumbnails, ImageCacheMegabytes = stored.ImageCacheMegabytes,
                VideoCacheMegabytes = stored.VideoCacheMegabytes, Ai = stored.Ai
            };
            if (!changed) continue;
            var anchor = window.CaptureScrollAnchor();
            window._tileTemplates.Clear();
            window._activeView = "";
            window.ApplyView();
            if (anchor is not null) window.RestoreScrollAnchor(anchor);
        }
    }

    private void FinishRefresh(CancellationTokenSource source)
    {
        if (!ReferenceEquals(_scanCancel, source)) return;
        _scanCancel = null;
        _cancelRefresh.Visibility = Visibility.Collapsed;
    }

    private static TextBlock FilterLabel(string value)
    {
        var label = Text(value, 12, Muted);
        label.Width = 44;
        label.VerticalAlignment = VerticalAlignment.Center;
        return label;
    }
}
