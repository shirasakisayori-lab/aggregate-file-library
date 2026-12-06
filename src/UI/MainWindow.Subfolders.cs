using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private readonly CheckBox _includeSubfolders = new()
    {
        Content = "含子目录", IsChecked = true, IsEnabled = false, VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "取消勾选后，仅显示当前目录本层的文件"
    };
    private readonly WrapPanel _subfolderPanel = new() { Margin = new Thickness(12, 0, 8, 0) };
    private readonly ScrollViewer _subfolderScroll = new()
    {
        MaxHeight = 68, Visibility = Visibility.Collapsed, Focusable = false,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private IReadOnlyList<SourceFolder> _shownSubfolders = [];
    private string? _shownSubfolderSource;
    private CancellationTokenSource? _subfolderCovers;
    private readonly SemaphoreSlim _subfolderCoverSlots = new(4);

    private void OnIncludeSubfoldersChanged(object sender, RoutedEventArgs e)
    {
        if (_applyingScope) return;
        UpdateScopeHint();
        DebounceSearch();
    }

    private void HideStaleSubfolders()
    {
        if (TreeSourceId is not { } sourceId || !string.IsNullOrWhiteSpace(_query.Text) ||
            UnavailableScopeLabel != null || _presentedLocation?.Request is not { } last ||
            sourceId != last.SourceId || _scope.Folder != last.FolderRelativePath)
            ClearSubfolderCards();
    }

    private void ClearSubfolderCards()
    {
        _subfolderCovers?.Cancel();
        _subfolderCovers = null;
        _subfolderPanel.Children.Clear();
        _shownSubfolderSource = null;
        _shownSubfolders = [];
        _subfolderScroll.Visibility = Visibility.Collapsed;
    }

    private void ShowSubfolders(string? sourceId, IReadOnlyList<SourceFolder> folders)
    {
        if (sourceId != _shownSubfolderSource || !_shownSubfolders.SequenceEqual(folders))
        {
            ClearSubfolderCards();
            _shownSubfolderSource = sourceId;
            _shownSubfolders = folders;
            var covers = new List<(SourceFolder Folder, Border Visual)>(folders.Count);
            foreach (var folder in folders)
            {
                var scope = new Scope(folder.Name, null, sourceId, folder.RelativePath);
                var card = Button(folder.Name);
                card.Margin = new Thickness(0);
                card.BorderThickness = new Thickness(0);
                card.Padding = new Thickness(8, 3, 8, 3);
                card.MaxWidth = 238;
                card.ToolTip = $"{folder.Name}\n双击或按 Enter 打开";
                var content = new DockPanel();
                var icon = UiIcons.View("folder", Muted, 15);
                var visual = new Border
                {
                    Width = 22, Height = 22, CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(0, 0, 6, 0), Child = icon
                };
                DockPanel.SetDock(visual, Dock.Left);
                content.Children.Add(visual);
                content.Children.Add(Text(folder.Name, 12));
                card.Content = content;
                covers.Add((folder, visual));
                card.PreviewMouseDoubleClick += (_, e) =>
                {
                    if (e.ChangedButton == MouseButton.Left) e.Handled = SelectTreeScope(scope);
                };
                card.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
                        e.Handled = SelectTreeScope(scope);
                };
                card.ContextMenu = new ContextMenu();
                AddFolderCommands(card.ContextMenu, scope);
                card.AllowDrop = true;
                card.PreviewDragOver += (_, e) =>
                {
                    e.Effects = LocalDragFiles(e) != null ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
                    e.Handled = true;
                };
                card.PreviewDrop += (_, e) =>
                {
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                    if (LocalDragFiles(e) is not { } files || (e.AllowedEffects & DragDropEffects.Copy) == 0 ||
                        DestinationFor(scope) is not { } destination) return;
                    e.Effects = DragDropEffects.Copy;
                    _ = TransferSelected(files, !e.KeyStates.HasFlag(DragDropKeyStates.ControlKey), destination);
                };
                _subfolderPanel.Children.Add(new Border
                {
                    Height = 30, Margin = new Thickness(0, 0, 4, 4), CornerRadius = new CornerRadius(6),
                    BorderBrush = UiTheme.Border, BorderThickness = new Thickness(1), Child = card
                });
            }
            _subfolderScroll.ScrollToTop();
            if (sourceId is not null && covers.Count > 0)
            {
                _subfolderCovers = CancellationTokenSource.CreateLinkedTokenSource(_thumbnailCancel.Token);
                _ = LoadSubfolderCoversAsync(sourceId, covers, _privacyMode, _preferences.HideDotfiles, _subfolderCovers);
            }
        }
        _subfolderScroll.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadSubfolderCoversAsync(string sourceId, IReadOnlyList<(SourceFolder Folder, Border Visual)> covers,
        bool privacyMode, bool hideDotfiles, CancellationTokenSource work)
    {
        using (work)
        {
            var token = work.Token;
            var privacyRevision = _store.PrivacyRevision;
            var slots = (_main ?? this)._subfolderCoverSlots;
            try
            {
                await Parallel.ForEachAsync(covers, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                    async (cover, cancellationToken) =>
                {
                    await slots.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var request = new SearchRequest(SourceId: sourceId, FolderRelativePath: cover.Folder.RelativePath,
                            Limit: 1, PrivacyMode: privacyMode, HideDotfiles: hideDotfiles);
                        FileItem? candidate = null;
                        foreach (var kind in new[] { "image", "video", "audio" })
                            if (_store.Search(request with { Kind = kind }, cancellationToken).Items is [var file])
                            {
                                candidate = file;
                                break;
                            }
                        if (candidate is null || await _thumbs.GetThumbnailForRowAsync(candidate, cancellationToken) is not { IsThumbnail: true } coverImage)
                            return;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested || !ReferenceEquals(_subfolderCovers, work) ||
                                _privacyMode != privacyMode || privacyRevision != _store.PrivacyRevision) return;
                            cover.Visual.Background = new ImageBrush(coverImage.Image) { Stretch = Stretch.UniformToFill };
                            cover.Visual.Child = null;
                        }, DispatcherPriority.Background, cancellationToken);
                    }
                    finally { slots.Release(); }
                });
            }
            catch (OperationCanceledException) { return; }
            catch (Microsoft.Data.Sqlite.SqliteException ex) { System.Diagnostics.Trace.TraceWarning("Folder cover query: {0}", ex.SqliteErrorCode); }
            finally
            {
                if (ReferenceEquals(_subfolderCovers, work)) _subfolderCovers = null;
            }
        }
    }
}
