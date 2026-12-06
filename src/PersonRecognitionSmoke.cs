using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class PersonRecognitionSmoke
{
    private static T Field<T>(Window window, string name) =>
        (T)window.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    internal static async Task Run(MainWindow owner, LibraryStore store, string output, Action<bool, string> check)
    {
        var media = Path.Combine(output, "person-ui-fixture");
        Directory.CreateDirectory(media);
        File.WriteAllBytes(Path.Combine(media, "Synthetic.jpg"), [0xff, 0xd8, 0xff, 0xd9]);
        var source = store.AddSource(store.AddNode("人物识别验收").Id, media, recursive: true);
        await store.ScanSourceAsync(source.Id);
        var selection = new PersonFolder(source.Id, "", false, false);
        var window = new PersonRecognitionWindow(store, selection, "合成人物识别范围", () => Task.CompletedTask)
        {
            Owner = owner, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000
        };
        var start = Field<Button>(window, "_start");
        var cancel = Field<Button>(window, "_cancel");
        var status = Field<TextBlock>(window, "_status");
        var rows = Field<ListBox>(window, "_results");
        var crop = Field<Image>(window, "_crop");
        async Task WaitFor(Func<bool> condition)
        {
            for (int i = 0; i < 80 && !condition(); i++) await Task.Delay(25);
        }
        try
        {
            window.Show();
            await WaitFor(() => start.IsEnabled);
            check(start.IsEnabled && !cancel.IsEnabled && rows.Items.Count == 0,
                "person recognition opens its scoped empty view without starting inference");
            check(Field<Image>(window, "_emptyArtwork").IsVisible, "empty person recognition results display the generated illustration");
            Field<ComboBox>(window, "_domain").SelectedIndex = 1;
            await WaitFor(() => start.IsEnabled);
            check(Field<TextBox>(window, "_modelPath").Text.EndsWith(Path.Combine("models", "anime")),
                "anime mode shows the independent local model path");
            start.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitFor(() => start.IsEnabled && status.Text.Contains("head_detect_v2.0_s.onnx", StringComparison.Ordinal));
            check(status.Text.Contains("head_detect_v2.0_s.onnx", StringComparison.Ordinal) && rows.Items.Count == 0,
                "explicit recognition shows actionable missing-model status without creating results");
        }
        finally { window.Close(); }
        check(rows.ItemsSource is null && crop.Source is null && window.Content is null,
            "closing recognition releases the results and preview from the window");
    }
}
