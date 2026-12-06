namespace FileLibrary.Core;

public enum RecognitionDomain { RealPerson = 0, AnimeCharacter = 1 }
public enum PersonMatch { Unassigned, High, Suggested, Noise, Ignored }
public enum PersonQualityFilter { All, BestCloseUp, Blurry }

public abstract record PersonSelection(bool PrivacyMode, bool HideDotfiles);
public sealed record PersonFolder(string SourceId, string RelativePath, bool IncludeSubfolders,
    bool PrivacyMode, bool HideDotfiles = false) : PersonSelection(PrivacyMode, HideDotfiles);
public sealed record PersonFiles(IReadOnlyList<FileItem> Files, bool PrivacyMode, bool HideDotfiles = false)
    : PersonSelection(PrivacyMode, HideDotfiles);

public sealed record PersonBox(double X, double Y, double Width, double Height);
public sealed record PersonFeature(PersonBox Box, float[] Embedding, double DetectionScore, double Sharpness,
    double PoseSymmetry, double AreaRatio, byte[] CropJpeg, double? FrameSeconds = null);
public sealed record PersonVideoFrame(byte[] Bitmap, double Seconds);

public interface IPersonRecognitionEngine : IDisposable
{
    RecognitionDomain Domain { get; }
    string ModelKey { get; }
    Task<IReadOnlyList<PersonFeature>> AnalyzeAsync(FileItem file, CancellationToken cancellationToken);
}

public sealed record PersonScanProgress(int Done, int Total, string FileName);
public sealed record PersonScanReport(int Total, int Reused, int Processed, int NoFace, int Failed);
public sealed record PersonOccurrence(string Id, FileItem File, string? ClusterId, string ClusterName,
    PersonMatch Match, double? FrameSeconds, double Sharpness, double PoseSymmetry, double AreaRatio);
