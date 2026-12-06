namespace FileLibrary.Core;

public sealed record AiServiceOptions(
    bool Enabled = false,
    bool LocalMode = true,
    string BaseUrl = "http://127.0.0.1:1234/v1",
    string Model = "",
    bool Visual = false,
    bool UseProxy = false,
    string ProxyUri = "",
    bool LocalFastMode = true,
    int LocalMaxOutputTokens = 4096,
    int LocalTimeoutSeconds = 600);

public enum AiSuggestionMode { TagsAndGroup, Rename }

public sealed record AiEvidence(string Name, string DirectoryName, string CurrentTags, string MediaSummary,
    string? EmbeddedParameters = null, string? ThumbnailDataUrl = null)
{
    public string? MediaKind { get; init; }
    public bool VisualEvidenceDegraded { get; init; }
}

public sealed record AiSuggestion(int ItemIndex, IReadOnlyList<string> Tags, string? Group, string? NewName,
    string Reason, bool NeedsReview);

public sealed record AiVocabularyDimension(string Name, IReadOnlyList<string> Terms);

public sealed record AiVocabulary(IReadOnlyList<AiVocabularyDimension> Dimensions, string Prompt);

public sealed record AiTarget(FileItem File, FileWriteItem WriteItem, IReadOnlyList<string> GroupIds);

public sealed record AiReviewedEdit(AiTarget Target, IReadOnlyList<string> Tags, string? Group, string? NewName);

public sealed record AiBatchSummary(string Id, DateTime CreatedUtc, AiSuggestionMode Mode, int ItemCount);

public sealed record AiUndoResult(int Restored, IReadOnlyList<string> Conflicts);

public interface IAiSuggestionService
{
    Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary,
        IReadOnlyList<string> commonTags, IReadOnlyList<AiEvidence> evidence, CancellationToken cancellationToken);
}
