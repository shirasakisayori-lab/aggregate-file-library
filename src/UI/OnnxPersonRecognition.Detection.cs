using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed partial class OnnxPersonRecognition
{
    private readonly record struct Point(double X, double Y);
    private readonly record struct Region(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;
        public double Area => Width * Height;
    }
    private sealed record Detection(Region Region, double Score, Point[]? Landmarks);
    private static readonly Point[] ArcFaceTemplate =
        [new(38.2946, 51.6963), new(73.5318, 51.5014), new(56.0252, 71.7366),
         new(41.5493, 92.3655), new(70.7299, 92.2041)];

    private void AnalyzeFrame(Pixels source, double? seconds, List<PersonFeature> features, CancellationToken token)
    {
        var candidates = Real ? DetectFaces(source, token) : DetectAnimeHeads(source, token);
        var kept = new List<Detection>();
        foreach (var detection in candidates.OrderByDescending(d => d.Score))
        {
            token.ThrowIfCancellationRequested();
            if (kept.Any(other => IntersectionOverUnion(detection.Region, other.Region) > (Real ? 0.4 : 0.7)))
                continue;
            kept.Add(detection);
        }

        foreach (var detection in kept)
        {
            token.ThrowIfCancellationRequested();
            var b = detection.Region;
            Pixels crop;
            double symmetry;
            if (detection.Landmarks is { } landmarks)
            {
                if (!TryAlign(source, landmarks, token, out var aligned)) continue;
                crop = aligned!;
                symmetry = FaceSymmetry(landmarks);
            }
            else
            {
                crop = Resample(source, CcipSize, CcipSize, b, token);
                symmetry = HeadSymmetry(crop, token);
            }

            var input = Real ? ToTensor(crop, 127.5f, 127.5f, token) : ToCcipTensor(crop, token);
            var embedding = Infer(_embedder, input, crop.Width, crop.Height, token)[0];
            if (embedding.Length != (Real ? 512 : 768))
                throw WrongShape(Real ? "w600k_r50.onnx" : "ccip-caformer-24-randaug-pruned.onnx");
            if (embedding.Any(value => !float.IsFinite(value)) || !embedding.Any(value => value != 0))
                throw new System.IO.IOException("人物识别模型返回了无效特征。");
            var box = new PersonBox(b.Left / source.Width, b.Top / source.Height, b.Width / source.Width, b.Height / source.Height);
            features.Add(new PersonFeature(box, embedding, detection.Score, Sharpness(crop, token), symmetry,
                box.Width * box.Height, EncodeCrop(crop, token), seconds));
        }
    }

    private List<Detection> DetectFaces(Pixels source, CancellationToken token)
    {
        // InsightFace SCRFD: resize into the upper-left of a zero-filled square.
        var ratio = Math.Min((double)DetectorSize / source.Width, (double)DetectorSize / source.Height);
        int width = Math.Clamp((int)(source.Width * ratio), 1, DetectorSize);
        int height = Math.Clamp((int)(source.Height * ratio), 1, DetectorSize);
        var resized = Resample(source, width, height, new(0, 0, source.Width, source.Height), token);
        var canvas = new Pixels(DetectorSize, DetectorSize, new byte[3 * DetectorSize * DetectorSize]);
        for (int y = 0; y < height; y++)
            resized.Bgr.AsSpan(y * width * 3, width * 3).CopyTo(canvas.Bgr.AsSpan(y * DetectorSize * 3));
        var result = Infer(_detector, ToTensor(canvas, 127.5f, 128f, token), DetectorSize, DetectorSize, token);
        var candidates = new List<Detection>();
        double sx = (double)source.Width / width, sy = (double)source.Height / height;
        for (int level = 0; level < ScrfdStrides.Length; level++)
        {
            int step = ScrfdStrides[level], grid = DetectorSize / step, count = 2 * grid * grid;
            var scores = result[level];
            var boxes = result[level + 3];
            var keys = result[level + 6];
            if (scores.Length != count || boxes.Length != count * 4 || keys.Length != count * 10)
                throw WrongShape("det_10g.onnx");
            for (int i = 0; i < count; i++)
            {
                if (i % 1024 == 0) token.ThrowIfCancellationRequested();
                var score = scores[i];
                if (!float.IsFinite(score) || score < 0.5f) continue;
                double cx = i / 2 % grid * step, cy = i / 2 / grid * step;
                int p = i * 4;
                if (!TryRegion(source, (cx - boxes[p] * step) * sx, (cy - boxes[p + 1] * step) * sy,
                    (cx + boxes[p + 2] * step) * sx, (cy + boxes[p + 3] * step) * sy, out var region))
                    continue;
                var marks = new Point[5];
                for (int k = 0; k < marks.Length; k++)
                    marks[k] = new((cx + keys[i * 10 + k * 2] * step) * sx, (cy + keys[i * 10 + k * 2 + 1] * step) * sy);
                if (marks.All(m => double.IsFinite(m.X) && double.IsFinite(m.Y)))
                    candidates.Add(new(region, Math.Min(score, 1), marks));
            }
        }
        return candidates;
    }

    private List<Detection> DetectAnimeHeads(Pixels source, CancellationToken token)
    {
        // DeepGHS's fixed-size path resizes directly, with no padding or letterboxing.
        var resized = Resample(source, DetectorSize, DetectorSize, new(0, 0, source.Width, source.Height), token);
        var output = Infer(_detector, ToTensor(resized, 0f, 255f, token), DetectorSize, DetectorSize, token)[0];
        var candidates = new List<Detection>();
        double sx = (double)source.Width / DetectorSize, sy = (double)source.Height / DetectorSize;
        int n = YoloCount;
        if (output.Length != 5 * n) throw WrongShape("head_detect_v2.0_s.onnx");
        for (int i = 0; i < n; i++)
        {
            if (i % 1024 == 0) token.ThrowIfCancellationRequested();
            var score = output[4 * n + i];
            if (!float.IsFinite(score) || score <= 0.4f) continue;
            double cx = output[i], cy = output[n + i], halfW = output[2 * n + i] / 2.0, halfH = output[3 * n + i] / 2.0;
            if (TryRegion(source, (cx - halfW) * sx, (cy - halfH) * sy, (cx + halfW) * sx, (cy + halfH) * sy, out var region))
                candidates.Add(new(region, Math.Min(score, 1), null));
        }
        return candidates;
    }

    private static bool TryRegion(Pixels source, double x0, double y0, double x1, double y1, out Region box)
    {
        box = new(Math.Clamp(x0, 0, source.Width), Math.Clamp(y0, 0, source.Height),
            Math.Clamp(x1, 0, source.Width), Math.Clamp(y1, 0, source.Height));
        return double.IsFinite(x0) && double.IsFinite(y0) && double.IsFinite(x1) && double.IsFinite(y1) &&
            box.Width >= 2 && box.Height >= 2;
    }

    private static double IntersectionOverUnion(Region a, Region b)
    {
        double w = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        double h = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return w * h / (a.Area + b.Area - w * h);
    }

    private static bool TryAlign(Pixels source, Point[] points, CancellationToken token, out Pixels? aligned)
    {
        // Fit the inverse similarity transform (template pixel -> source pixel)
        // by least squares across the five landmarks, with no reflection.
        var templateCenter = new Point(ArcFaceTemplate.Average(p => p.X), ArcFaceTemplate.Average(p => p.Y));
        var pointCenter = new Point(points.Average(p => p.X), points.Average(p => p.Y));
        double u = 0, v = 0, denominator = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double x = ArcFaceTemplate[i].X - templateCenter.X, y = ArcFaceTemplate[i].Y - templateCenter.Y;
            double px = points[i].X - pointCenter.X, py = points[i].Y - pointCenter.Y;
            u += x * px + y * py;
            v += x * py - y * px;
            denominator += x * x + y * y;
        }
        if (u * u + v * v < 1)
        {
            aligned = null;
            return false;
        }
        double a = u / denominator, b = v / denominator;
        var pixels = new byte[ArcFaceSize * ArcFaceSize * 3];
        for (int y = 0; y < ArcFaceSize; y++)
        {
            token.ThrowIfCancellationRequested();
            double ty = y - templateCenter.Y;
            for (int x = 0; x < ArcFaceSize; x++)
            {
                double tx = x - templateCenter.X;
                Sample(source, pointCenter.X + a * tx - b * ty, pointCenter.Y + b * tx + a * ty,
                    pixels, (y * ArcFaceSize + x) * 3, zeroBorder: true);
            }
        }
        aligned = new(ArcFaceSize, ArcFaceSize, pixels);
        return true;
    }

    private static double FaceSymmetry(Point[] p)
    {
        double dx = p[1].X - p[0].X, dy = p[1].Y - p[0].Y;
        double eyeDistanceSquared = dx * dx + dy * dy;
        if (eyeDistanceSquared < 1) return 0;
        double noseX = p[2].X - (p[0].X + p[1].X) / 2, noseY = p[2].Y - (p[0].Y + p[1].Y) / 2;
        double yaw = Math.Abs(noseX * dx + noseY * dy) / eyeDistanceSquared;
        double roll = Math.Abs(dy) / Math.Sqrt(eyeDistanceSquared);
        return Math.Clamp((1 - 2 * yaw) * (1 - roll), 0, 1);
    }
}
