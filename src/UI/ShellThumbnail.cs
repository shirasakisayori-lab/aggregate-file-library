using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace FileLibrary.UI;

internal static class ShellThumbnail
{
    private const uint BiggerSizeOk = 0x1;
    private const uint IconOnly = 0x4;
    private const uint ThumbnailOnly = 0x8;
    private const uint InCacheOnly = 0x10;

    internal static BitmapSource? ReadTypeIcon(string extension)
    {
        const uint useFileAttributes = 0x10, getIcon = 0x100;
        int initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0) return null;
        try
        {
            // Provide synthetic file metadata so the type icon never opens a source document.
            if (CreateBindCtx(0, out var bindContext) >= 0)
            {
                try
                {
                    var name = "AggregateFileLibrary-FileType" + extension;
                    bindContext.RegisterObjectParam("File System Bind Data", new FileSystemBindData(name));
                    var path = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, name);
                    if (ReadImage(path, bindContext, thumbnail: false, cacheOnly: false) is { } highDpi) return highDpi;
                }
                catch (COMException) { } // An extension may expose only a generic icon.
                finally { Marshal.ReleaseComObject(bindContext); }
            }
            var info = new ShellFileInfo();
            SHGetFileInfoW("file" + extension, (uint)FileAttributes.Normal, ref info,
                (uint)Marshal.SizeOf<ShellFileInfo>(), useFileAttributes | getIcon);
            if (info.Icon == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally { DestroyIcon(info.Icon); }
        }
        finally { CoUninitialize(); }
    }

    internal static BitmapSource? Read(string path, bool thumbnail, bool cacheOnly = false)
    {
        // The caller runs this off the UI thread. Match every successful COM initialization.
        int initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0) return null;
        try { return ReadImage(path, null, thumbnail, cacheOnly); }
        finally { CoUninitialize(); }
    }

    private static BitmapSource? ReadImage(string path, IBindCtx? bindContext, bool thumbnail, bool cacheOnly)
    {
        var iid = typeof(IImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, bindContext, in iid, out var factory) < 0 || factory is null)
            return null;
        try
        {
            var flags = thumbnail ? ThumbnailOnly | BiggerSizeOk | (cacheOnly ? InCacheOnly : 0u) : IconOnly;
            var hr = factory.GetImage(new NativeSize(thumbnail ? 240 : 96, thumbnail ? 180 : 96), flags, out var handle);
            try
            {
                if (hr < 0 || handle == IntPtr.Zero) return null;
                var image = Imaging.CreateBitmapSourceFromHBitmap(handle, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                if (image.PixelWidth > 512 || image.PixelHeight > 512) return null;
                image.Freeze();
                return image;
            }
            finally { if (handle != IntPtr.Zero) DeleteObject(handle); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int width, int height)
    {
        public readonly int Width = width;
        public readonly int Height = height;
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }

    [ComImport, Guid("01E18D10-4D8B-11D2-855D-006008059367"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileSystemBindData
    {
        void SetFindData(in FindData data);
        void GetFindData(out FindData data);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class FileSystemBindData(string name) : IFileSystemBindData
    {
        private FindData _data = new() { Attributes = (uint)FileAttributes.Normal, Name = name, AlternateName = "" };
        public void SetFindData(in FindData data) => _data = data;
        public void GetFindData(out FindData data) => data = _data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public FILETIME Created, Accessed, Modified;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IBindCtx? bindContext, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IImageFactory? factory);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(uint reserved, out IBindCtx bindContext);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
