namespace FileLibrary.Core;

public sealed record LibraryNode(string Id, string? ParentId, string Name, bool IsPrivate = false);
public sealed record SourceRoot(string Id, string NodeId, string Name, string RootPath, bool Recursive, string Status, DateTime? LastScanUtc, int FileCount, string? Error, string? ParentSourceId = null,
    [property: System.Text.Json.Serialization.JsonIgnore] bool AllowRecycle = false, bool IsPrivate = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RetainedSubfolders { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IndexExcluded { get; init; }
}
public sealed record SourceFolder(string Name, string RelativePath, bool HasChildren);
public sealed record FileItem(long Id, string Name, string FullPath, string RelativePath, string Extension, string Kind, long Size, DateTime ModifiedUtc, string SourceId, string SourceName, string NodeId, string CategoryPath, string Status, string Title, string Artist, string Album, string Tags, VideoMetadata? Video = null, string VideoStatus = "Pending", bool Favorite = false, string WatchState = "Unmarked", double? CoverSeconds = null, string Identity = "")
{
    private readonly DateTime? _createdUtc;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime CreatedUtc
    {
        get => _createdUtc ?? ModifiedUtc;
        init => _createdUtc = value;
    }

    public bool IsPrivate { get; init; }
}
public sealed record SearchRequest(string Query = "", string? NodeId = null, string? SourceId = null, string? FolderRelativePath = null, string? Kind = null, string? Extension = null, bool OnlineOnly = false, string Sort = "relevance", int Limit = 200, int Offset = 0, double? MinDuration = null, double? MaxDuration = null, int? MinHeight = null, int? MaxHeight = null, bool UnknownVideo = false, bool FavoritesOnly = false, string? WatchState = null, bool? SortDescending = null, string? GroupId = null, string? TagFilter = null, bool UntaggedOnly = false, bool IncludeSubfolders = true, bool PrivacyMode = false, bool HideDotfiles = false, bool HideDiscStructure = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UnavailableScope { get; init; }
}
public sealed record SearchPage(IReadOnlyList<FileItem> Items, int Total);
public sealed record ScanProgress(string SourceId, int Visited, string Message);
public sealed record ScanReport(string SourceId, int Added, int Updated, int Removed, int Count, string Status, IReadOnlyList<string> Errors)
{
    public bool VideoMetadataCancelled { get; init; }
    public bool VideoMetadataChanged { get; init; }
}
public sealed record SavedSearch(string Id, string Name, SearchRequest Request);
public sealed record FileGroup(string Id, string Name, int FileCount = 0, bool IsPrivate = false);
public sealed record GroupMembership(string GroupId, string FullPath);
public sealed record LibraryConfig(int SchemaVersion, IReadOnlyList<LibraryNode> Nodes, IReadOnlyList<SourceRoot> Sources, IReadOnlyList<SavedSearch> SavedSearches,
    IReadOnlyList<FileGroup>? FileGroups = null, IReadOnlyList<GroupMembership>? GroupMemberships = null);
