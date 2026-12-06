using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using FileLibrary.Core;

namespace FileLibrary.UI;

public sealed partial class MainWindow
{
    private PersonFolder PersonFolderFor(Scope scope) => new(scope.SourceId!, scope.Folder ?? "",
        scope.SourceId == TreeSourceId && scope.Folder == _scope.Folder ? _includeSubfolders.IsChecked == true : true,
        _privacyMode, _preferences.HideDotfiles);

    private void OpenPersonFolder(Scope scope) => OpenPersonWindow(PersonFolderFor(scope), scope.Name);

    private void OpenPersonFiles(IReadOnlyList<FileItem> files)
    {
        var media = files.Where(f => f.Kind is "image" or "video").ToArray();
        if (media.Length > 0)
            OpenPersonWindow(new PersonFiles(media, _privacyMode, _preferences.HideDotfiles), $"选中的 {media.Length:N0} 个文件");
    }

    private void OpenPersonWindow(PersonSelection selection, string label)
    {
        var window = new PersonRecognitionWindow(_store, selection, label, () => RefreshAfterFileEdit());
        ConfigureDialog(window);
        window.ShowDialog();
    }

    private async Task ClearPersonFolder(Scope scope)
    {
        var selection = PersonFolderFor(scope);
        if (MessageBox.Show(this, $"清除“{scope.Name}”及其子文件夹中的真人和二次元识别记录？已应用的标签和分组可在 AI 操作历史中撤销。",
            "清除人物/角色识别记录", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var generation = _privacyGeneration;
        try
        {
            int count = await Task.Run(() => _store.ClearPersonFolderAsync(selection));
            if (generation == _privacyGeneration && IsVisible) _status.Text = $"已清除 {count:N0} 条文件识别记录。";
        }
        catch (Exception ex) { if (generation == _privacyGeneration && IsVisible) Error(ex); }
    }

    private async Task CreateSourceFolder(Scope scope)
    {
        if (scope.SourceId is not { } source || scope.Saved is not null || scope.UnavailableLabel is not null) return;
        string relative = scope.Folder ?? "";
        bool privacy = _privacyMode;
        var generation = _privacyGeneration;
        try
        {
            var stamp = await Task.Run(() => _store.PrepareFolderCreation(source, relative, privacy));
            if (!IsVisible || generation != _privacyGeneration) return;
            var name = AskText("新建文件夹", $"在“{scope.Name}”中新建文件夹", "新建文件夹");
            if (name is null || generation != _privacyGeneration) return;
            await Task.Run(() => _store.CreateFolderAsync(source, relative, privacy, stamp, name));
            if (!IsVisible || generation != _privacyGeneration) return;
            _status.Text = $"已创建“{name}”。";
            await RefreshAfterFileEdit(preserveStatus: true);
        }
        catch (Exception ex) { if (generation == _privacyGeneration && IsVisible) Error(ex); }
    }
}
