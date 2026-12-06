using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FileLibrary.Core;

internal static class ResultDeleteAcceptance
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Confirmation = "移到回收站";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint handle, uint message, nint key, nint details);

    internal static int Run(string appRoot, string output, string fixtureVideo)
    {
        var checks = new List<string>();
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            checks.Add(name);
        }

        var fixture = Directory.CreateDirectory(Path.Combine(output, "fixture"));
        var sourcePath = Path.Combine(fixture.FullName, "video.mp4");
        File.Copy(fixtureVideo, sourcePath);
        var tools = new InvalidTools();
        using var store = new LibraryStore(Path.Combine(output, "profile"), tools);
        var source = store.AddSource(store.AddNode("Synthetic Delete fixture").Id, fixture.FullName);
        store.ScanSourceAsync(source.Id).GetAwaiter().GetResult();

        var assembly = Assembly.LoadFrom(Path.Combine(appRoot, "AggregateFileLibrary.dll"));
        var main = assembly.GetType("FileLibrary.UI.MainWindow", true)!;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(async () =>
        {
            Window? window = null;
            string? error = null;
            double? confirmationMs = null;
            try
            {
                window = (Window)Activator.CreateInstance(main, store, true)!;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.ShowInTaskbar = false;
                window.Left = -20000;
                window.Top = -20000;
                window.Width = 1380;
                window.Height = 850;
                var results = Field<ListView>(window, "_results");
                var query = Field<TextBox>(window, "_query");
                main.GetMethod("SetViewMode", Private)!.Invoke(window, new object[] { "large" });
                window.Show();
                window.Activate();
                await Until(() => window.IsActive && results.Items.Count == 1 && Container(results) is not null, "result realized");
                results.SelectedIndex = 0;
                Keyboard.Focus(Container(results)!);
                Check(ReferenceEquals(Keyboard.FocusedElement, Container(results)), "selected video owns the keyboard focus");
                main.GetMethod("SetViewMode", Private)!.Invoke(window, new object[] { "compact" });
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await Until(() => Container(results) is { } container && ReferenceEquals(Keyboard.FocusedElement, container),
                    "focus returned to the realized selected video after switching views");
                Check(results.SelectedItems.Count == 1, "the selected video remains selected through the view switch");

                var timer = Stopwatch.StartNew();
                SendDelete(window);
                await Until(() => Dialog(window) is not null, "one native Delete key opened the recycle confirmation");
                confirmationMs = timer.Elapsed.TotalMilliseconds;
                Check(confirmationMs < 1500, "the single Delete opens an immediate WPF confirmation");
                Dialog(window)!.Close();
                await Until(() => window.IsActive && Dialog(window) is null, "confirmation closed without accepting");
                Check(File.Exists(sourcePath), "closing confirmation preserves the synthetic video");

                Keyboard.Focus(query);
                query.Text = "abc";
                query.Select(1, 0);
                Check(ReferenceEquals(Keyboard.FocusedElement, query), "search box owns the keyboard focus");
                SendDelete(window);
                await Until(() => query.Text == "ac", "Delete removes only the character at the caret");
                await Task.Delay(250);
                Check(Dialog(window) is null, "Delete in the search box cannot open a recycle confirmation");
                await Task.Delay(1600);
                Check(Volatile.Read(ref tools.CoverCalls) == 0, "known invalid video does not enter cover generation or retry");
                Check(Field<IEnumerable>(window, "_rows") is not null && File.Exists(sourcePath), "the fixture remains isolated and intact");
            }
            catch (Exception ex) { error = ex.GetBaseException().ToString(); }
            finally
            {
                if (window is not null)
                {
                    foreach (Window open in window.OwnedWindows.Cast<Window>().ToArray()) open.Close();
                    window.Close();
                }
                File.WriteAllText(Path.Combine(output, "DELETE.json"), JsonSerializer.Serialize(
                    new { status = error is null ? "pass" : "fail", assertions = checks.Count, checks, confirmationMs, error },
                    new JsonSerializerOptions { WriteIndented = true }));
                app.Shutdown(error is null ? 0 : 1);
            }
        });
        return app.Run();
    }

    private static ListViewItem? Container(ListView list) => list.ItemContainerGenerator.ContainerFromIndex(0) as ListViewItem;
    private static Window? Dialog(Window owner) => owner.OwnedWindows.Cast<Window>().FirstOrDefault(window => window.IsVisible && window.Title == Confirmation);
    private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, Private)!.GetValue(value)!;

    private static void SendDelete(Window window)
    {
        if (!window.IsActive) throw new InvalidOperationException("The isolated test window must own the keyboard.");
        var handle = new WindowInteropHelper(window).Handle;
        if (!PostMessageW(handle, 0x0100, 0x2E, 0x01530001) ||
            !PostMessageW(handle, 0x0101, 0x2E, unchecked((int)0xC1530001)))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static async Task Until(Func<bool> condition, string label)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(label);
            await Task.Delay(15);
        }
    }

    private sealed class InvalidTools : IVideoTools
    {
        public int CoverCalls;
        public Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VideoProbeResult("Invalid"));
        public Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CoverCalls);
            return Task.FromResult(false);
        }
        public Task<byte[]?> ReadCoverAsync(FileItem file, double? manualSeconds = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CoverCalls);
            return Task.FromResult<byte[]?>(null);
        }
    }
}
