using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileLibrary.Core;

public static class SafePath
{
    public static void EnsureNoReparsePoints(string path)
    {
        var full=Path.GetFullPath(path);
        var root=Path.GetPathRoot(full)!;
        string current=root;
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("跳过重解析点。");
        foreach(var part in full[root.Length..].Split(new[]{Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar},StringSplitOptions.RemoveEmptyEntries))
        {
            current=Path.Combine(current,part);
            if(File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))throw new IOException("跳过重解析点。");
        }
    }
    public static string FileIdentity(string path)
    {
        if(!OperatingSystem.IsWindows())return "";
        using var file=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        return Identity(ReadInfo(file));
    }

    internal static DateTime ReadCreationTimeUtc(FileInfo file, DateTime modifiedUtc)
    {
        try
        {
            var created = file.CreationTimeUtc;
            return created.Year >= 1970 ? created : modifiedUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return modifiedUtc;
        }
    }

    internal static FileStamp Capture(string path) => Capture(path, out _);

    internal static FileStamp Capture(string path, out DateTime createdUtc)
    {
        EnsureNoReparsePoints(path);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var info = ReadInfo(file);
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("请选择常规文件。");
        long size = ((long)info.SizeHigh << 32) | info.SizeLow;
        long modified = ((long)info.Write.dwHighDateTime << 32) | (uint)info.Write.dwLowDateTime;
        var modifiedUtc = DateTime.FromFileTimeUtc(modified);
        long created = ((long)info.Creation.dwHighDateTime << 32) | (uint)info.Creation.dwLowDateTime;
        createdUtc = created >= DateTime.UnixEpoch.ToFileTimeUtc() && created <= DateTime.MaxValue.ToFileTimeUtc()
            ? DateTime.FromFileTimeUtc(created) : modifiedUtc;
        return new(path, size, modifiedUtc, Identity(info));
    }

    internal static SafeFileHandle OpenDirectory(string path, out FileStamp stamp)
    {
        EnsureNoReparsePoints(path);
        // Keep the destination directory open without delete sharing while the new child is created.
        var handle = CreateFileW(path, 0x80, 0x3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new IOException("无法打开目标文件夹。");
            var info = ReadInfo(handle);
            var attributes = (FileAttributes)info.Attributes;
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("请选择常规文件夹。");
            long modified = ((long)info.Write.dwHighDateTime << 32) | (uint)info.Write.dwLowDateTime;
            stamp = new(path, 0, DateTime.FromFileTimeUtc(modified), Identity(info));
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void CreateChildDirectory(string path)
    {
        if (CreateDirectoryW(path, IntPtr.Zero)) return;
        int error = Marshal.GetLastWin32Error();
        throw new IOException(error == 183 ? "此处已有同名文件或文件夹。" :
            $"无法新建文件夹：{new System.ComponentModel.Win32Exception(error).Message}");
    }

    private static FileInfoNative ReadInfo(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out var info)) throw new IOException("无法读取文件身份。");
        return info;
    }

    private static string Identity(FileInfoNative info) =>
        $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";

    internal static bool IsMissing(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;
        public uint VolumeSerialNumber,SizeHigh,SizeLow,Links,FileIndexHigh,FileIndexLow;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfoNative info);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}
