using System.Text;

namespace FileLibrary.Core;

public sealed class MediaPlaylist
{
    private readonly string destination;
    private readonly string[] lines;
    public int AbsolutePathCount { get; }

    public MediaPlaylist(string destination, IEnumerable<string> paths)
    {
        this.destination = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(this.destination)!;
        var root = GetRoot(directory);
        var entries = new List<string>();
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || path.AsSpan().IndexOfAny('\r','\n','\0') >= 0)
                throw new ArgumentException("播放列表含无法安全表示的文件路径。");
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, this.destination, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("播放列表不能覆盖其中的文件。");
            if (string.Equals(root, GetRoot(fullPath), StringComparison.OrdinalIgnoreCase))
            {
                var relative = Path.GetRelativePath(directory, fullPath);
                entries.Add(relative[0] == '#' || char.IsWhiteSpace(relative[0]) ? "." + Path.DirectorySeparatorChar + relative : relative);
            }
            else
            {
                entries.Add(fullPath);
                AbsolutePathCount++;
            }
        }
        if (entries.Count == 0) throw new ArgumentException("没有可导出的音视频。");
        lines = entries.ToArray();
    }

    private static string GetRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!);

    public void Write(bool overwrite = false)
    {
        var directory = Path.GetDirectoryName(destination)!;
        SafePath.EnsureNoReparsePoints(directory);
        if (File.Exists(destination)) SafePath.EnsureNoReparsePoints(destination);
        var temporary = Path.Combine(directory, ".playlist-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false, true)) { NewLine = "\r\n" })
            {
                writer.WriteLine("#EXTM3U");
                foreach (var line in lines) writer.WriteLine(line);
            }
            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
