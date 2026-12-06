using System.Windows;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private LibrarySupervisor? _supervisor;
    private TrayLifetime? _tray;
    private AudioInboxWindow? _audioInboxWindow;
    private bool _refreshOnShow;

    internal void ConfigureAudioInbox(LibrarySupervisor supervisor, TrayLifetime tray)
    {
        _supervisor = supervisor;
        _tray = tray;
        supervisor.AudioInboxChanged += NotifyAudioInboxChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _audioInboxWindow?.Close();
                return;
            }
        };
        Closed += (_, _) => supervisor.AudioInboxChanged -= NotifyAudioInboxChanged;
        NotifyAudioInboxChanged();
    }

    internal bool MarkTrayHintShown()
    {
        if (_preferences.TrayHintShown) return false;
        _preferences = _preferences with { TrayHintShown = true };
        SavePreferences();
        return true;
    }

    internal void ShowAudioInbox()
    {
        if (_audioInboxWindow is null)
        {
            var window = new AudioInboxWindow(this, _store, RequestAudioSourceScan, NotifyAudioInboxChanged, _privacyMode);
            window.Closed += (_, _) => _audioInboxWindow = null;
            _audioInboxWindow = window;
            window.Show();
        }
        else if (_audioInboxWindow.WindowState == WindowState.Minimized) _audioInboxWindow.WindowState = WindowState.Normal;
        if (_audioInboxWindow?.ShowActivated == true) _audioInboxWindow.Activate();
    }

    private void RequestAudioSourceScan(string id)
    {
        if (_supervisor != null) _supervisor.RequestScan(id);
        else _ = ScanSourcesAsync(_store.GetSources().Where(source => source.Id == id));
    }

    internal void ToggleAudioPause()
    {
        try
        {
            bool pause = !_store.AudioInboxPaused;
            _store.SetAudioInboxPaused(pause);
            if (!pause)
                foreach (var source in _store.GetAudioInboxSources().Where(rule => rule.IsEnabled))
                    RequestAudioSourceScan(source.Source.Id);
            NotifyAudioInboxChanged();
        }
        catch (Exception ex) { Error(ex); }
    }

    private void NotifyAudioInboxChanged()
    {
        if (_main is { } main)
        {
            main.NotifyAudioInboxChanged();
            return;
        }
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(NotifyAudioInboxChanged));
            return;
        }
        _tray?.Refresh(_store.AudioInboxPaused, _store.CountAudioInbox());
        foreach (var window in _secondaryWindows.Prepend(this).ToArray()) window.RefreshLocalAudioInbox();
    }

    private void RefreshLocalAudioInbox() => _audioInboxWindow?.Refresh();

    private async void AddExistingAudio(IReadOnlyList<FileItem> selected)
    {
        var audio = selected.Where(file => file.Kind == "audio").ToArray();
        if (audio.Length == 0 || MessageBox.Show(this,
                $"检查所选 {audio.Length:N0} 个音频，并将已启用收取来源中的历史项加入待整理？",
                "加入音频待整理", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            int count = await Task.Run(() => _store.AddExistingAudioToInbox(audio.Select(file => file.Id)));
            _status.Text = count > 0 ? $"已加入 {count:N0} 项，等待检查。" : "所选音频没有符合条件的历史项。";
            NotifyAudioInboxChanged();
        }
        catch (Exception ex) { Error(ex); }
    }
}
