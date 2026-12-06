namespace FileLibrary.Core;

public enum AudioInboxState { Baseline, Waiting, NeedsReview, Ready, Processed, Ignored }
public enum AudioInboxAction { Confirm, Complete, Ignore, Reopen }

public sealed record AudioInboxSource(SourceRoot Source, bool IsEnabled, bool IsFolderSync, bool HasBaseline);

public sealed record AudioInboxEntry(long Id, string Identity, string SourceId, string SourceName, string Name, string FullPath,
    long Size, DateTime ModifiedUtc, DateTime FoundUtc, AudioInboxState State, bool Available, string Note);
