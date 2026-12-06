namespace FileLibrary.Core;

public sealed record FileStamp(string Path, long Size, DateTime ModifiedUtc, string Identity);

public sealed record FileWriteSource(string Id, string Name, string RootPath, bool AllowRecycle, bool IsFolderSync);

public sealed record FileWriteItem(FileStamp File, IReadOnlyList<FileWriteSource> Sources);

public enum FileWriteStatus { Succeeded, Skipped, Unconfirmed }

public sealed record FileWriteResult(string Path, FileWriteStatus Status, string? NewPath, string? Message);

internal enum ShellWriteMode { Recycle, Move, Copy }

internal sealed record ShellWritePlan(ShellWriteMode Mode, FileStamp File, string? Destination = null,
    bool StrictTarget = false);
