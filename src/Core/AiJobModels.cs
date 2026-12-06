namespace FileLibrary.Core;

public sealed record AiJobSnapshot(AiServiceOptions Options, AiVocabulary Vocabulary, IReadOnlyList<string> CommonTags, string PrivacyFingerprint = "");
public sealed record AiJobSummary(string Id, DateTime CreatedUtc, AiSuggestionMode Mode, bool Visual, bool PrivacyMode,
    int Total, string Status, int Pending, int Completed, int Failed, int Applied, int Skipped);
public sealed record AiJobItem(string JobId, int Ordinal, AiTarget Target, string State, IReadOnlyList<string> Tags,
    string? SuggestedGroup, string? SuggestedName, string Reason, bool NeedsReview, string? Error, DateTime UpdatedUtc);
public sealed record AiJobProgress(AiJobSummary Job, int? ChangedOrdinal = null, string? Error = null);
public sealed record AiJobApplyResult(string? BatchId, int Applied, IReadOnlyList<string> Conflicts, bool Cancelled = false, int Skipped = 0);
