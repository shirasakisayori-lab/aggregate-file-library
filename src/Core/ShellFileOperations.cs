using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FileLibrary.Core;

[SupportedOSPlatform("windows")]
internal static class ShellFileOperations
{
    private const uint Silent = 0x0004, RenameOnCollision = 0x0008, NoConfirmation = 0x0010,
        AllowUndo = 0x0040, NoErrorUi = 0x0400, NoConnectedElements = 0x2000,
        RecycleOnDelete = 0x00080000, NoCopyHooks = 0x00800000;
    private const uint DeleteRecycleIfPossible = 0x80, FileSystemPath = 0x80058000;
    private const int UserCancelled = unchecked((int)0x80270000);
    private static readonly Guid OperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid ShellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    internal static Task<T> RunAsync<T>(Func<T> run)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(run()); }
            catch (OperationCanceledException ex) { completion.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Library Shell operations" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    internal static FileWriteResult Execute(ShellWritePlan plan, CancellationToken token, IDictionary<string, long>? recycleLimits = null)
    {
        var path = plan.File.Path;
        IShellItem? item = null, folder = null;
        IFileOperation? operation = null;
        var receipt = new ProgressSink(plan, token);
        bool performing = false;
        try
        {
            if (receipt.Verify() < 0) return receipt.Result!;
            if (plan.Mode == ShellWriteMode.Recycle)
            {
                var volume = Path.GetPathRoot(path)!;
                if (recycleLimits is null || !recycleLimits.TryGetValue(volume, out var maxSize))
                {
                    maxSize = RecycleLimit(volume);
                    if (recycleLimits is not null) recycleLimits.Add(volume, maxSize);
                }
                if (maxSize == 0)
                    return new(path, FileWriteStatus.Skipped, null, "此位置的回收站不可用。");
                if (plan.File.Size > maxSize)
                    return new(path, FileWriteStatus.Skipped, null, "文件超过此磁盘的回收站容量。");
            }
            item = Item(path);
            operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(OperationClass, throwOnError: true)!)!;
            uint flags = Silent | NoErrorUi | NoConnectedElements | NoCopyHooks;
            flags |= plan.Mode == ShellWriteMode.Recycle
                ? AllowUndo | RecycleOnDelete | NoConfirmation
                : plan.StrictTarget ? 0 : RenameOnCollision;
            operation.SetOperationFlags(flags);
            if (plan.Mode == ShellWriteMode.Recycle) operation.DeleteItem(item, receipt);
            else
            {
                var destination = plan.Destination!;
                folder = Item(Path.GetDirectoryName(destination)!);
                var name = Path.GetFileName(destination);
                if (plan.Mode == ShellWriteMode.Move) operation.MoveItem(item, folder, name, receipt);
                else operation.CopyItem(item, folder, name, receipt);
            }
            performing = true;
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            return receipt.Result ?? new(path, FileWriteStatus.Unconfirmed, null,
                aborted ? "Windows 中止了操作，未返回逐项回执。" : "Windows 未返回逐项回执，请先核对文件位置。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException)
        {
            return receipt.Result ?? new(path, performing ? FileWriteStatus.Unconfirmed : FileWriteStatus.Skipped, null, ex.Message);
        }
        finally
        {
            if (operation is not null) Marshal.ReleaseComObject(operation);
            if (folder is not null) Marshal.ReleaseComObject(folder);
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    private static long RecycleLimit(string root)
    {
        const string policy = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        if (Registry.GetValue(policy, "NoRecycleFiles", 0) is int bypass && bypass != 0) return 0;
        var drive = new DriveInfo(root);
        var recycle = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
        if (drive.DriveType != DriveType.Fixed || SHQueryRecycleBinW(root, ref recycle) < 0) return 0;
        var volume = new System.Text.StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(root, volume, (uint)volume.Capacity)) return 0;
        var name = volume.ToString();
        int start = name.IndexOf('{'), end = name.IndexOf('}');
        if (start < 0 || end <= start) return 0;
        var id = name[start..(end + 1)];
        using var settings = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + id);
        if (settings?.GetValue("NukeOnDelete") is int disabled && disabled != 0) return 0;
        if (settings?.GetValue("MaxCapacity") is int configured && configured >= 0)
            return (long)configured * 1024 * 1024;
        return long.MaxValue;
    }

    private static IShellItem Item(string path)
    {
        SHCreateItemFromParsingName(path, IntPtr.Zero, in ShellItemId, out var item);
        return item;
    }

    private static string GetPath(IShellItem item)
    {
        item.GetDisplayName(FileSystemPath, out var value);
        try { return Marshal.PtrToStringUni(value)!; }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    internal static bool HasExactEntry(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!)
                .Any(entry => StringComparer.Ordinal.Equals(Path.GetFileName(entry), Path.GetFileName(path)));
        }
        catch (DirectoryNotFoundException) { return false; }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ProgressSink(ShellWritePlan plan, CancellationToken token) : IFileOperationProgressSink
    {
        internal FileWriteResult? Result { get; private set; }
        private bool CaseOnlyRename => plan.StrictTarget && plan.Mode == ShellWriteMode.Move &&
            plan.Destination is { } target &&
            StringComparer.OrdinalIgnoreCase.Equals(target, plan.File.Path) &&
            !StringComparer.Ordinal.Equals(target, plan.File.Path);

        internal int Verify()
        {
            try
            {
                if (token.IsCancellationRequested) return Skip("操作已取消。");
                if (SafePath.Capture(plan.File.Path) != plan.File) return Skip("文件已变化，请刷新后重新选择。");
                if (plan.Destination is { } target)
                {
                    SafePath.EnsureNoReparsePoints(Path.GetDirectoryName(target)!);
                    if (CaseOnlyRename)
                    {
                        if (!HasExactEntry(plan.File.Path) || HasExactEntry(target))
                            return Skip("目标位置已有同名文件或文件夹，或原文件已变化。");
                        if (!SafePath.IsMissing(target) && SafePath.Capture(target) != plan.File with { Path = target })
                            return Skip("目标位置已有其他文件或文件身份已变化。");
                    }
                    else if (!SafePath.IsMissing(target)) return Skip("目标位置已有同名文件或文件夹。");
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { return Skip(ex.Message); }
        }

        private int Skip(string message)
        {
            Result = new(plan.File.Path, FileWriteStatus.Skipped, null, message);
            return UserCancelled;
        }

        private int Pre(ShellWriteMode mode, IShellItem item, IShellItem? folder = null, string? name = null)
        {
            try
            {
                if (mode != plan.Mode || !(plan.StrictTarget ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
                    .Equals(GetPath(item), plan.File.Path))
                    return Skip("Windows 请求的文件与确认项不一致。");
                if (folder is not null && !(plan.StrictTarget ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).Equals(
                    Path.Combine(GetPath(folder), name ?? Path.GetFileName(plan.File.Path)), plan.Destination))
                    return Skip("Windows 请求的目标与确认位置不一致。");
                return Verify();
            }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException)
            { return Skip(ex.Message); }
        }

        private int Post(int hr, IShellItem? created)
        {
            if (Result?.Status == FileWriteStatus.Skipped) return 0;
            string? actual = null;
            try
            {
                if (hr >= 0 && CaseOnlyRename && HasExactEntry(plan.Destination!) &&
                    !HasExactEntry(plan.File.Path) &&
                    SafePath.Capture(plan.Destination!) == plan.File with { Path = plan.Destination! })
                {
                    Result = new(plan.File.Path, FileWriteStatus.Succeeded, plan.Destination, null);
                    return 0;
                }
                if (hr >= 0 && created is not null)
                {
                    if (plan.Mode != ShellWriteMode.Recycle) actual = GetPath(created);
                    if ((plan.Mode == ShellWriteMode.Copy || CaseOnlyRename || SafePath.IsMissing(plan.File.Path)) &&
                        (actual is null ? plan.Mode == ShellWriteMode.Recycle :
                            (plan.StrictTarget ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).Equals(actual, plan.Destination) &&
                            (!CaseOnlyRename || HasExactEntry(actual)) &&
                            (plan.StrictTarget ? SafePath.Capture(actual) == plan.File with { Path = actual }
                                : SafePath.Capture(actual).Size == plan.File.Size)))
                    {
                        Result = new(plan.File.Path, FileWriteStatus.Succeeded, actual, null);
                        return 0;
                    }
                }
                Result = new(plan.File.Path, FileWriteStatus.Unconfirmed, actual, hr < 0
                    ? $"Windows 操作回执 0x{hr:X8}，请核对文件位置。"
                    : "Windows 未确认预期结果，请核对文件位置。");
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException)
            { Result = new(plan.File.Path, FileWriteStatus.Unconfirmed, actual, ex.Message); }
            return 0;
        }

        public int PreDeleteItem(uint flags, IShellItem item) => (flags & DeleteRecycleIfPossible) == 0
            ? Skip("Windows 未确认可移入回收站，已取消。") : Pre(ShellWriteMode.Recycle, item);
        public int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem? created) => Post(hr, created);
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? name) => Pre(ShellWriteMode.Move, item, folder, name);
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? name, int hr, IShellItem? created) => Post(hr, created);
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? name) => Pre(ShellWriteMode.Copy, item, folder, name);
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? name, int hr, IShellItem? created) => Post(hr, created);
        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string? name)
        {
            if (!CaseOnlyRename || !StringComparer.Ordinal.Equals(name, Path.GetFileName(plan.Destination)))
                return Skip("Windows 请求了未确认的重命名。");
            try
            {
                if (!StringComparer.Ordinal.Equals(GetPath(item), plan.File.Path))
                    return Skip("Windows 请求的文件与确认项不一致。");
                return Verify();
            }
            catch (Exception ex) when (ex is COMException or IOException or ArgumentException)
            { return Skip(ex.Message); }
        }
        public int PostRenameItem(uint flags, IShellItem item, string? name, int hr, IShellItem? created)
        {
            if (CaseOnlyRename) return Post(hr, created);
            return 0;
        }
        public int PreNewItem(uint flags, IShellItem folder, string? name) => Skip("Windows 请求了未确认的新建操作。");
        public int PostNewItem(uint flags, IShellItem folder, string? name, string? template, uint attributes, int hr, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo { public int Size; public long Bytes, Items; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW([MarshalAs(UnmanagedType.LPWStr)] string root, ref RecycleBinInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, System.Text.StringBuilder name, uint capacity);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr bindContext, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid iid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void MoveItems(IntPtr items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void CopyItems(IntPtr items, IShellItem folder);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(IntPtr items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int hr, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int hr, IShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int hr, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
