using System;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileLibrary.UI;

internal sealed partial class OnnxPersonRecognition
{
    private sealed record Pixels(int Width, int Height, byte[] Bgr);
    private const int MaxDecodeSide = 2048;
    private const int MaxJpegBytes = 128 * 1024;

    private static Pixels Decode(Stream stream, CancellationToken token)
    {
        try
        {
            return DecodeBitmap(stream, token);
        }
        catch (Exception ex) when (ex is FileFormatException or NotSupportedException)
        {
            throw new IOException("无法解码用于人物识别的图片。", ex);
        }
    }

    private static Pixels DecodeBitmap(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stream.Length is <= 0 or > 128L * 1024 * 1024)
            throw new IOException("图片文件大小超出人物识别范围。");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count == 0) throw new IOException("图片没有可识别的画面。");
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || width > 32768 || height > 32768 || (long)width * height > 100_000_000)
            throw new IOException("图片尺寸超出人物识别范围。");
        token.ThrowIfCancellationRequested();

        BitmapSource bitmap = frame;
        if (Math.Max(width, height) > MaxDecodeSide)
        {
            stream.Position = 0;
            var scaled = new BitmapImage();
            scaled.BeginInit();
            scaled.CacheOption = BitmapCacheOption.OnLoad;
            scaled.StreamSource = stream;
            if (width >= height) scaled.DecodePixelWidth = MaxDecodeSide;
            else scaled.DecodePixelHeight = MaxDecodeSide;
            scaled.EndInit();
            bitmap = scaled;
        }
        token.ThrowIfCancellationRequested();
        width = bitmap.PixelWidth;
        height = bitmap.PixelHeight;
        var bgr = new byte[checked(width * height * 3)];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0).CopyPixels(bgr, width * 3, 0);
        token.ThrowIfCancellationRequested();
        return new(width, height, bgr);
    }

    private static Pixels Resample(Pixels source, int width, int height, Region region, CancellationToken token)
    {
        var bytes = new byte[width * height * 3];
        double scaleX = region.Width / width, scaleY = region.Height / height;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            double sy = region.Top + (y + 0.5) * scaleY - 0.5;
            for (int x = 0; x < width; x++)
            {
                double sx = region.Left + (x + 0.5) * scaleX - 0.5;
                Sample(source, sx, sy, bytes, (y * width + x) * 3, zeroBorder: false);
            }
        }
        return new(width, height, bytes);
    }

    private static void Sample(Pixels source, double x, double y, byte[] target, int offset, bool zeroBorder)
    {
        if (zeroBorder && (x <= -1 || y <= -1 || x >= source.Width || y >= source.Height)) return;
        if (!zeroBorder)
        {
            x = Math.Clamp(x, 0, source.Width - 1);
            y = Math.Clamp(y, 0, source.Height - 1);
        }
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = x0 + 1, y1 = y0 + 1;
        double rx = x - x0, ry = y - y0;
        if (!zeroBorder)
        {
            x1 = Math.Min(x1, source.Width - 1);
            y1 = Math.Min(y1, source.Height - 1);
        }
        int i00 = PixelIndex(source, x0, y0), i01 = PixelIndex(source, x1, y0);
        int i10 = PixelIndex(source, x0, y1), i11 = PixelIndex(source, x1, y1);
        double w00 = (1 - rx) * (1 - ry), w01 = rx * (1 - ry), w10 = (1 - rx) * ry, w11 = rx * ry;
        for (int c = 0; c < 3; c++)
        {
            double value = (i00 < 0 ? 0 : source.Bgr[i00 + c] * w00) + (i01 < 0 ? 0 : source.Bgr[i01 + c] * w01) +
                (i10 < 0 ? 0 : source.Bgr[i10 + c] * w10) + (i11 < 0 ? 0 : source.Bgr[i11 + c] * w11);
            target[offset + c] = (byte)Math.Clamp((int)(value + 0.5), 0, 255);
        }
    }

    private static int PixelIndex(Pixels p, int x, int y) =>
        (uint)x < (uint)p.Width && (uint)y < (uint)p.Height ? (y * p.Width + x) * 3 : -1;

    private static float[] ToTensor(Pixels image, float center, float divisor, CancellationToken token)
    {
        int count = image.Width * image.Height;
        var tensor = new float[count * 3];
        for (int i = 0; i < count; i++)
        {
            if (i % 2048 == 0) token.ThrowIfCancellationRequested();
            tensor[i] = (image.Bgr[i * 3 + 2] - center) / divisor;
            tensor[count + i] = (image.Bgr[i * 3 + 1] - center) / divisor;
            tensor[2 * count + i] = (image.Bgr[i * 3] - center) / divisor;
        }
        return tensor;
    }

    private static float[] ToCcipTensor(Pixels image, CancellationToken token)
    {
        int count = image.Width * image.Height;
        var tensor = new float[3 * count];
        for (int i = 0; i < count; i++)
        {
            if (i % 2048 == 0) token.ThrowIfCancellationRequested();
            tensor[i] = (image.Bgr[i * 3 + 2] / 255f - 0.48145466f) / 0.26862954f;
            tensor[count + i] = (image.Bgr[i * 3 + 1] / 255f - 0.4578275f) / 0.26130258f;
            tensor[2 * count + i] = (image.Bgr[i * 3] / 255f - 0.40821073f) / 0.27577711f;
        }
        return tensor;
    }

    private static double Sharpness(Pixels crop, CancellationToken token)
    {
        // Compare at the same scale for both engines. Map Laplacian RMS to [0, 1].
        const int size = 96;
        var resized = Resample(crop, size, size, new(0, 0, crop.Width, crop.Height), token);
        var gray = new double[size * size];
        for (int i = 0; i < gray.Length; i++)
            gray[i] = 0.114 * resized.Bgr[i * 3] + 0.587 * resized.Bgr[i * 3 + 1] + 0.299 * resized.Bgr[i * 3 + 2];
        double energy = 0;
        for (int y = 1; y < size - 1; y++)
        {
            for (int x = 1; x < size - 1; x++)
            {
                int i = y * size + x;
                double lap = 4 * gray[i] - gray[i - 1] - gray[i + 1] - gray[i - size] - gray[i + size];
                energy += lap * lap;
            }
        }
        return Math.Clamp(Math.Sqrt(energy) / (size - 2) / 64, 0, 1);
    }

    private static double HeadSymmetry(Pixels crop, CancellationToken token)
    {
        // The anime detector supplies head boxes only. Estimate visual symmetry in the central crop.
        double difference = 0;
        int count = 0;
        for (int y = crop.Height / 4; y < crop.Height * 4 / 5; y += 6)
        {
            token.ThrowIfCancellationRequested();
            for (int x = crop.Width / 5; x < crop.Width / 2; x += 6)
            {
                int left = (y * crop.Width + x) * 3;
                int right = (y * crop.Width + crop.Width - 1 - x) * 3;
                for (int channel = 0; channel < 3; channel++)
                    difference += Math.Abs(crop.Bgr[left + channel] - crop.Bgr[right + channel]);
                count += 3;
            }
        }
        return Math.Clamp(1 - difference / (128 * count), 0, 1);
    }

    private static byte[] EncodeCrop(Pixels crop, CancellationToken token)
    {
        int size = Math.Min(crop.Width, 192);
        var pixels = crop.Width == size && crop.Height == size
            ? crop : Resample(crop, size, size, new(0, 0, crop.Width, crop.Height), token);
        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgr24, null, pixels.Bgr, size * 3);
        foreach (int quality in new[] { 84, 65, 45 })
        {
            token.ThrowIfCancellationRequested();
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            if (stream.Length < MaxJpegBytes)
            {
                token.ThrowIfCancellationRequested();
                return stream.ToArray();
            }
        }
        throw new IOException("人物头像超出允许的 JPEG 大小。");
    }
}
