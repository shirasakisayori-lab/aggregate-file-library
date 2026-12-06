using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FileLibrary.Core;
using Microsoft.ML.OnnxRuntime;

namespace FileLibrary.UI;

internal sealed partial class OnnxPersonRecognition : IPersonRecognitionEngine
{
    private const int DetectorSize = 640;
    private const int ArcFaceSize = 112;
    private const int CcipSize = 384;
    private const int YoloCount = 8400; // 80² + 40² + 20², one candidate per stride cell.
    private static readonly int[] ScrfdStrides = [8, 16, 32];

    private readonly InferenceSession _detector;
    private readonly InferenceSession _embedder;
    private readonly IVideoTools? _videoTools;
    private bool Real => Domain == RecognitionDomain.RealPerson;
    public RecognitionDomain Domain { get; }
    public string ModelKey { get; }

    private OnnxPersonRecognition(RecognitionDomain domain, IVideoTools? videoTools,
        InferenceSession detector, InferenceSession embedder, string modelKey)
    {
        Domain = domain;
        _videoTools = videoTools;
        _detector = detector;
        _embedder = embedder;
        ModelKey = modelKey;
        var detectName = Real ? "det_10g.onnx" : "head_detect_v2.0_s.onnx";
        var embedName = Real ? "w600k_r50.onnx" : "ccip-caformer-24-randaug-pruned.onnx";
        if (Real)
        {
            ValidateInput(detector, DetectorSize, DetectorSize, true, detectName);
            var outputs = detector.OutputNames;
            if (outputs.Count != 9) throw WrongShape(detectName);
            for (int i = 0; i < outputs.Count; i++)
            {
                int stride = ScrfdStrides[i % 3];
                int count = 2 * (DetectorSize / stride) * (DetectorSize / stride);
                int fields = i < 3 ? 1 : i < 6 ? 4 : 10;
                var output = detector.OutputMetadata[outputs[i]];
                if (!output.IsTensor || output.ElementType != typeof(float)) throw WrongShape(detectName);
                var dims = output.Dimensions;
                if (!(dims.Length == 2 && Match(dims[0], count, true) && dims[1] == fields ||
                      dims.Length == 3 && Match(dims[0], 1, true) && Match(dims[1], count, true) && dims[2] == fields))
                    throw WrongShape(detectName);
            }
        }
        else
        {
            ValidateInput(detector, DetectorSize, DetectorSize, true, detectName);
            if (detector.InputNames[0] != "images" || detector.OutputNames.Count != 1 ||
                !detector.OutputMetadata.TryGetValue("output0", out var output) ||
                !output.IsTensor || output.ElementType != typeof(float) ||
                output.Dimensions is not [int batch, int fields, int count] ||
                !Match(batch, 1, true) || !Match(fields, 5, true) ||
                !Match(count, YoloCount, true))
                throw WrongShape(detectName);
        }

        int embedSize = Real ? ArcFaceSize : CcipSize;
        ValidateInput(embedder, embedSize, embedSize, false, embedName);
        if (embedder.OutputNames.Count != 1 ||
            (!Real && (embedder.InputNames[0] != "input" || embedder.OutputNames[0] != "output")))
            throw WrongShape(embedName);
        var embedding = embedder.OutputMetadata[embedder.OutputNames[0]];
        if (!embedding.IsTensor || embedding.ElementType != typeof(float) ||
            embedding.Dimensions is not [int n, int length] ||
            !Match(n, 1, true) || length != (Real ? 512 : 768))
            throw WrongShape(embedName);
    }

    private static bool Match(int dimension, int expected, bool allowDynamic) =>
        dimension == expected || (allowDynamic && dimension < 0);

    private static void ValidateInput(InferenceSession session, int width, int height, bool dynamicSpatial, string file)
    {
        if (session.InputNames.Count != 1) throw WrongShape(file);
        var input = session.InputMetadata[session.InputNames[0]];
        if (!input.IsTensor || input.ElementType != typeof(float) ||
            input.Dimensions is not [int batch, 3, int h, int w] || !Match(batch, 1, true) ||
            !Match(h, height, dynamicSpatial) || !Match(w, width, dynamicSpatial))
            throw WrongShape(file);
    }

    private static IOException WrongShape(string file) => new($"人物识别模型 {file} 的输入或输出与支持的版本不符。");

    internal static string LocalModelDirectory(RecognitionDomain domain, string dataDirectory) =>
        Path.GetFullPath(Path.Combine(dataDirectory, "models", ModeDirectory(domain)));

    private static string ModeDirectory(RecognitionDomain domain) => domain switch
    {
        RecognitionDomain.RealPerson => "real",
        RecognitionDomain.AnimeCharacter => "anime",
        _ => throw new ArgumentOutOfRangeException(nameof(domain))
    };

    internal static OnnxPersonRecognition Open(RecognitionDomain domain, string dataDirectory, IVideoTools? videoTools,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string preferred = LocalModelDirectory(domain, dataDirectory);
        string bundled = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "tools", "models", ModeDirectory(domain)));
        string directory = CheckPlainPath(preferred) ? preferred : bundled;
        string detector = domain == RecognitionDomain.RealPerson ? "det_10g.onnx" : "head_detect_v2.0_s.onnx";
        string embedder = domain == RecognitionDomain.RealPerson ? "w600k_r50.onnx" : "ccip-caformer-24-randaug-pruned.onnx";
        string detectorPath = Path.Combine(directory, detector), embedderPath = Path.Combine(directory, embedder);
        if (!CheckPlainPath(detectorPath) || !CheckPlainPath(embedderPath) ||
            !File.Exists(detectorPath) || !File.Exists(embedderPath))
            throw new FileNotFoundException($"请将 {detector} 和 {embedder} 一起放入“{preferred}”。" +
                $"仅当该目录不存在时，才会从“{bundled}”读取模型。");

        using var options = new SessionOptions
        {
            IntraOpNumThreads = 2,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false,
            EnableCpuMemArena = false
        };
        InferenceSession? detectSession = null, embedSession = null;
        try
        {
            detectSession = OpenModel(detectorPath, options, token, out string detectHash);
            embedSession = OpenModel(embedderPath, options, token, out string embedHash);
            var key = $"onnx-person-v1:{ModeDirectory(domain)}:{detectHash}:{embedHash}";
            var engine = new OnnxPersonRecognition(domain, videoTools, detectSession, embedSession, key);
            detectSession = embedSession = null;
            return engine;
        }
        finally
        {
            embedSession?.Dispose();
            detectSession?.Dispose();
        }
    }

    private static bool CheckPlainPath(string path)
    {
        // Check ancestors before accessing children so a junction is never followed.
        var parent = Path.GetDirectoryName(path);
        if (parent is not null && !CheckPlainPath(parent)) return false;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"人物识别模型路径不能使用链接或重解析点：“{path}”。");
        return true;
    }

    private static InferenceSession OpenModel(string path, SessionOptions options, CancellationToken token, out string hash)
    {
        // Load the exact bytes used for the identity. In-memory loading also forbids external weight files.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 256 * 1024 * 1024)
            throw new IOException($"人物识别模型 {Path.GetFileName(path)} 的文件大小无效。");
        byte[] model = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < model.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(1024 * 1024, model.Length - offset);
            stream.ReadExactly(model.AsSpan(offset, count));
            sha256.AppendData(model, offset, count);
            offset += count;
        }
        hash = Convert.ToHexString(sha256.GetHashAndReset());
        token.ThrowIfCancellationRequested();
        try
        {
            var session = new InferenceSession(model, options);
            if (!token.IsCancellationRequested) return session;
            session.Dispose();
            throw new OperationCanceledException(token);
        }
        catch (OnnxRuntimeException ex)
        {
            throw new IOException($"无法加载人物识别模型 {Path.GetFileName(path)}，请检查模型版本和文件完整性。", ex);
        }
    }

    public async Task<IReadOnlyList<PersonFeature>> AnalyzeAsync(FileItem file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var features = new List<PersonFeature>();
        if (file.Kind == "video")
        {
            var tools = _videoTools ?? throw new IOException("需要视频工具才能识别视频中的人物。");
            var frames = await tools.ReadPersonFramesAsync(file, cancellationToken).ConfigureAwait(false);
            foreach (var frame in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = new MemoryStream(frame.Bitmap, writable: false);
                AnalyzeFrame(Decode(stream, cancellationToken), frame.Seconds, features, cancellationToken);
            }
        }
        else if (file.Kind == "image")
        {
            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            AnalyzeFrame(Decode(stream, cancellationToken), null, features, cancellationToken);
        }
        return features;
    }

    private float[][] Infer(InferenceSession session, float[] data, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = OrtValue.CreateTensorValueFromMemory<float>(data, [1, 3, height, width]);
        using var options = new RunOptions();
        using var registration = token.Register(static state => ((RunOptions)state!).Terminate = true, options);
        try
        {
            using var output = session.Run(options, session.InputNames, [input], session.OutputNames);
            token.ThrowIfCancellationRequested();
            if (!Real && session == _detector && output.Single().GetTensorTypeAndShape().Shape is not [1, 5, YoloCount])
                throw WrongShape("head_detect_v2.0_s.onnx");
            return output.Select(value => value.GetTensorDataAsSpan<float>().ToArray()).ToArray();
        }
        catch (OnnxRuntimeException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    public void Dispose()
    {
        _embedder.Dispose();
        _detector.Dispose();
    }
}
