using System.Collections;
using System.Text.Json;

namespace FileLibrary.Core;

public sealed record MediaTrack(int Index, string Codec, string Language, string Title, int? Channels = null);
public sealed record VideoMetadata(double? DurationSeconds, int? Width, int? Height, double? FrameRate, string Codec,
    int VideoStreamIndex, IReadOnlyList<MediaTrack> AudioTracks, IReadOnlyList<MediaTrack> SubtitleTracks)
{
    public bool Equals(VideoMetadata? other) =>
        ReferenceEquals(this, other) || other is not null && DurationSeconds.Equals(other.DurationSeconds) &&
        Width == other.Width && Height == other.Height && FrameRate.Equals(other.FrameRate) && Codec == other.Codec &&
        VideoStreamIndex == other.VideoStreamIndex && SameTracks(AudioTracks, other.AudioTracks) &&
        SameTracks(SubtitleTracks, other.SubtitleTracks);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(DurationSeconds);
        hash.Add(Width);
        hash.Add(Height);
        hash.Add(FrameRate);
        hash.Add(Codec, StringComparer.Ordinal);
        hash.Add(VideoStreamIndex);
        hash.Add(AudioTracks.Count);
        foreach (var track in AudioTracks) hash.Add(track);
        hash.Add(SubtitleTracks.Count);
        foreach (var track in SubtitleTracks) hash.Add(track);
        return hash.ToHashCode();
    }

    internal static VideoMetadata? ReadStored(string json, double? duration, int? height, int? width)
    {
        var fields = JsonSerializer.Deserialize<MetadataFields>(json);
        if (fields is null) return null;
        var tracks = new Lazy<StoredTracks>(() => JsonSerializer.Deserialize<StoredTracks>(json)!);
        return new(duration ?? fields.DurationSeconds, width ?? fields.Width, height ?? fields.Height, fields.FrameRate,
            fields.Codec, fields.VideoStreamIndex, new DeferredTracks(json, tracks, audio: true), new DeferredTracks(json, tracks, audio: false));
    }

    private static bool SameTracks(IReadOnlyList<MediaTrack> left, IReadOnlyList<MediaTrack> right) =>
        ReferenceEquals(left, right) || left is DeferredTracks deferred && right is DeferredTracks other &&
        deferred.HasSameJson(other) || left.SequenceEqual(right);

    private sealed record MetadataFields(double? DurationSeconds, int? Width, int? Height, double? FrameRate, string Codec, int VideoStreamIndex);
    private sealed record StoredTracks(IReadOnlyList<MediaTrack> AudioTracks, IReadOnlyList<MediaTrack> SubtitleTracks);

    private sealed class DeferredTracks(string json, Lazy<StoredTracks> tracks, bool audio) : IReadOnlyList<MediaTrack>
    {
        private string Json { get; } = json;
        private bool IsAudio { get; } = audio;
        private IReadOnlyList<MediaTrack> Items => IsAudio ? tracks.Value.AudioTracks : tracks.Value.SubtitleTracks;

        internal bool HasSameJson(DeferredTracks other) => IsAudio == other.IsAudio && Json == other.Json;
        public int Count => Items.Count;
        public MediaTrack this[int index] => Items[index];
        public IEnumerator<MediaTrack> GetEnumerator() => Items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
public sealed record VideoProbeResult(string Status, VideoMetadata? Metadata = null, string? Error = null);
public sealed record VideoToolOptions(string FfprobePath, string FfmpegPath, int TimeoutSeconds = 20, int Concurrency = 2,
    string? StoryboardCacheDirectory = null);

/// <summary>External tools receive local paths through ArgumentList. Implementations never invoke a shell.</summary>
public interface IVideoTools
{
    Task<VideoProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default);
    // Writes a bounded BMP into destination (application cache only), chooses up to 3 samples.
    // Returns false for missing tools, unusable frames or timeout. Cancellation propagates.
    Task<bool> CreateCoverAsync(FileItem file, string destination, double? manualSeconds = null, CancellationToken cancellationToken = default);
    Task<byte[]?> ReadCoverAsync(FileItem file, double? manualSeconds = null,
        CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
    Task<byte[]?> CreateStoryboardSheetAsync(FileItem file, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
    Task<IReadOnlyList<PersonVideoFrame>> ReadPersonFramesAsync(FileItem file, CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<PersonVideoFrame>>(new IOException("当前视频工具无法为人物识别抽取帧。"));
}

public sealed record RelocationMapping(string SourceId, string OldRoot, string NewRoot);
public sealed record RelocationEntry(long EntryId, string SourceId, string OldPath, string NewPath, long Size, DateTime ModifiedUtc, string ContentHash);
public sealed record RelocationPreview(IReadOnlyList<RelocationMapping> Mappings, IReadOnlyList<RelocationEntry> Entries, IReadOnlyList<string> Conflicts, string Snapshot);
public sealed record RelocationResult(int Sources, int Entries, string BackupPath);
