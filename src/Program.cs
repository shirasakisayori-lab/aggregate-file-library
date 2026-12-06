using System.Windows;
using FileLibrary.Core;
using FileLibrary.UI;

namespace FileLibrary;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool demo = args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
        string? dataDir = null;
        string? smokeOutput = null;
        string? restoreBackup = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--data-dir" && i + 1 < args.Length) dataDir = args[++i];
            if (args[i] == "--smoke" && i + 1 < args.Length) smokeOutput = args[++i];
            if (args[i] == "--restore-backup" && i + 1 < args.Length) restoreBackup = args[++i];
        }
        if(restoreBackup is not null)
        {
            try
            {
                if(dataDir is null)throw new ArgumentException("恢复须指定 --data-dir，目标必须是新空目录。");
                LibraryStore.RestoreBackup(restoreBackup,dataDir);
            }
            catch(Exception ex){Environment.ExitCode=1;MessageBox.Show(ex.Message,"资料库恢复失败",MessageBoxButton.OK,MessageBoxImage.Error);}
            return;
        }
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AggregateFileLibrary");
        if (smokeOutput is not null) { demo = true; dataDir ??= Path.Combine(Path.GetFullPath(smokeOutput), "data"); }
        if(File.Exists(Path.Combine(AppContext.BaseDirectory,"portable.flag")))baseDir=Path.Combine(AppContext.BaseDirectory,"data");
        bool useDefaultLibrary = dataDir is null;
        dataDir ??= demo ? Path.Combine(baseDir, "demo") : baseDir;
        void Phase(string phase) { if(smokeOutput is not null) { Directory.CreateDirectory(smokeOutput); File.AppendAllText(Path.Combine(smokeOutput,"STARTUP.txt"),phase+Environment.NewLine); } }
        try
        {
            if (RunWindow() is { } targetDemo)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
                {
                    Arguments = targetDemo ? "--demo" : "",
                    UseShellExecute = true
                });
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            if (smokeOutput is not null) { Directory.CreateDirectory(smokeOutput); File.WriteAllText(Path.Combine(smokeOutput, "STARTUP-ERROR.txt"), ex.ToString()); }
            else MessageBox.Show(ex.Message, "聚合文件库启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        bool? RunWindow()
        {
            using var instance = smokeOutput is null ?
                (!useDefaultLibrary || File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag"))
                    ? LibraryInstance.TryOpenForDataDirectory(dataDir) : LibraryInstance.TryOpen()) : null;
            if (smokeOutput is null && instance is null) return null;
            Phase("starting store");
            using var store = new LibraryStore(dataDir);
            Phase("store ready");
            if (demo) DemoLibrary.Ensure(store);
            Phase("demo ready");
            using var supervisor = smokeOutput is null ? new LibrarySupervisor(store) : null;
            var app = new Application { ShutdownMode = smokeOutput is null ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose };
            Phase("application ready");
            var window = new MainWindow(store, demo);
            Phase("window ready");
            using var tray = supervisor is null ? null : new TrayLifetime(window, Path.Combine(AppContext.BaseDirectory,"assets","app-icon.ico"),
                window.MarkTrayHintShown, window.ShowAudioInbox, window.ToggleAudioPause, app.Shutdown);
            bool? switchToDemo = null;
            if (supervisor is not null && tray is not null)
            {
                supervisor.Scanned += window.NotifyAllWindowsOfScan;
                window.ConfigureAudioInbox(supervisor, tray);
                if (useDefaultLibrary) window.SwitchLibrary = target =>
                {
                    switchToDemo = target;
                    tray.RequestExit();
                };
                app.SessionEnding += (_, _) => tray.AllowExit();
                instance!.Listen(() =>
                {
                    if (!app.Dispatcher.HasShutdownStarted) app.Dispatcher.BeginInvoke(new Action(tray.ShowWindow));
                });
            }
            if (smokeOutput is not null) SmokeRunner.Schedule(window, store, smokeOutput);
            Phase("run window");
            app.Run(window);
            return switchToDemo;
        }
    }
}
