using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed class ExternalPreview
{
    private readonly SemaphoreSlim pipeGate = new(1, 1);
    private nint window;
    private int processId;
    private int selectionRevision;

    public bool IsActive => window != 0 && IsWindowVisible(window) &&
        GetWindowThreadProcessId(window, out uint owner) != 0 && owner == processId;

    public async Task<bool> ToggleAsync(FileItem file)
    {
        if (IsActive)
        {
            await CloseAsync();
            return true;
        }
        if (!CanPreview(file)) return false;
        var candidate = await Task.Run(FindQuickLook45);
        if (candidate == 0 || VisibleWindows(candidate).Count != 0) return false;
        var revision = ++selectionRevision;
        if (!await SendAsync(candidate, "Invoke", file.FullPath)) return false;
        for (int attempt = 0; attempt < 10 && revision == selectionRevision; attempt++)
        {
            await Task.Delay(50);
            if (VisibleWindows(candidate) is [var handle])
            {
                window = handle;
                processId = candidate;
                break;
            }
        }
        return true;
    }

    public async Task SwitchAsync(FileItem file)
    {
        if (!IsActive || !CanPreview(file)) return;
        var revision = ++selectionRevision;
        await pipeGate.WaitAsync();
        try
        {
            if (revision == selectionRevision && IsActive && VisibleWindows(processId) is [var handle] && handle == window)
                await SendAsync(processId, "Switch", file.FullPath);
        }
        finally { pipeGate.Release(); }
    }

    public async Task CloseAsync()
    {
        ++selectionRevision;
        await pipeGate.WaitAsync();
        try
        {
            if (IsActive && VisibleWindows(processId) is [var handle] && handle == window)
                await SendAsync(processId, "Close", "");
            window = 0;
        }
        finally { pipeGate.Release(); }
    }

    public void Forget()
    {
        window = 0;
        ++selectionRevision;
    }

    private static bool CanPreview(FileItem file)
    {
        if (file.Status is not ("Online" or "Partial") || file.FullPath.AsSpan().IndexOfAny("|\r\n\0") >= 0) return false;
        try { SafePath.EnsureNoReparsePoints(file.FullPath); return File.Exists(file.FullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // The single-user pipe below was checked against the 4.5.0 release source.
    // Unidentified versions and already-open QuickLook windows use the local inspector.
    private static int FindQuickLook45()
    {
        using var current = Process.GetCurrentProcess();
        var matches = new List<int>();
        foreach (var process in Process.GetProcessesByName("QuickLook"))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != current.SessionId || process.MainModule?.FileVersionInfo is not { } version) continue;
                    if (version.FileMajorPart == 4 && version.FileMinorPart == 5 && version.FileBuildPart == 0 && version.FilePrivatePart == 0)
                        matches.Add(process.Id);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { continue; }
            }
        }
        return matches is [var match] ? match : 0;
    }

    private static async Task<bool> SendAsync(int processId, string command, string path)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(320));
        try
        {
            using var pipe = new NamedPipeClientStream(".", "QuickLook.App.Pipe." + user.User?.Value, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != processId) return false;
            var message = Encoding.UTF8.GetBytes($"QuickLook.App.PipeMessages.{command}|{path}|\r\n");
            await pipe.WriteAsync(message, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { return false; }
    }

    private static List<nint> VisibleWindows(int processId)
    {
        var windows = new List<nint>();
        EnumWindows((handle, _) =>
        {
            if (IsWindowVisible(handle) && GetWindowThreadProcessId(handle, out uint owner) != 0 && owner == processId)
                windows.Add(handle);
            return true;
        }, 0);
        return windows;
    }

    private delegate bool WindowCallback(nint window, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
