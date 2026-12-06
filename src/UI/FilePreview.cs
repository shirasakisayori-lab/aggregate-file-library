using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal enum PreviewStatus { Unsupported, Ready, Unavailable, Invalid, Missing }

internal sealed record FilePreview(
    PreviewStatus TextStatus = PreviewStatus.Unsupported,
    string? Text = null,
    bool Truncated = false,
    int? PixelWidth = null,
    int? PixelHeight = null,
    PreviewStatus ParameterStatus = PreviewStatus.Unsupported,
    string? Parameters = null)
{
    private const int TextLimit = 16 * 1024;
    private const int MetadataLimit = 64 * 1024;
    private const int ChunkLimit = 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".log", ".ini",
        ".yaml", ".yml", ".toml", ".cfg", ".conf", ".srt", ".vtt", ".lrc", ".html", ".htm"
    };

    public static Task<FilePreview> ReadAsync(FileItem file, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(file, cancellationToken), cancellationToken);

    private static FilePreview Read(FileItem file, CancellationToken token)
    {
        var extension = file.Extension.ToLowerInvariant();
        bool text = TextExtensions.Contains(extension);
        bool parameters = extension is ".png" or ".jpg" or ".jpeg" or ".webp";
        if (!text && !parameters && file.Kind != "image") return new();
        if (file.Status is not ("Online" or "Partial")) return Unavailable(text, parameters);
        try
        {
            token.ThrowIfCancellationRequested();
            SafePath.EnsureNoReparsePoints(file.FullPath);
            using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (text) return ReadText(input, token);
            return extension switch
            {
                ".png" => ReadPng(input, token),
                ".jpg" or ".jpeg" => ReadJpeg(input, token),
                ".webp" => ReadWebP(input, token),
                ".gif" or ".bmp" or ".tif" or ".tiff" or ".avif" or ".heic" or ".heif" => ReadDimensions(input, token),
                _ => new()
            };
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or DecoderFallbackException)
        {
            return new(TextStatus: text ? PreviewStatus.Invalid : PreviewStatus.Unsupported,
                ParameterStatus: parameters ? PreviewStatus.Invalid : PreviewStatus.Unsupported);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unavailable(text, parameters);
        }
    }

    private static FilePreview Unavailable(bool text, bool parameters) =>
        new(TextStatus: text ? PreviewStatus.Unavailable : PreviewStatus.Unsupported,
            ParameterStatus: parameters ? PreviewStatus.Unavailable : PreviewStatus.Unsupported);

    private static FilePreview ReadText(Stream input, CancellationToken token)
    {
        var bytes = new byte[TextLimit];
        int count = input.ReadAtLeast(bytes, TextLimit, throwOnEndOfStream: false);
        bool truncated = input.Length > count;
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> data = bytes.AsSpan(0, count);
        Encoding encoding = Utf8;
        int bom = 0;
        if (data.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 })) { encoding = new UTF32Encoding(false, false, true); bom = 4; }
        else if (data.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF })) { encoding = new UTF32Encoding(true, false, true); bom = 4; }
        else if (data.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bom = 3;
        else if (data.StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = new UnicodeEncoding(false, false, true); bom = 2; }
        else if (data.StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = new UnicodeEncoding(true, false, true); bom = 2; }
        var chars = new char[encoding.GetMaxCharCount(count - bom)];
        int written = encoding.GetDecoder().GetChars(data[bom..], chars, flush: !truncated);
        var preview = new string(chars, 0, written);
        if (preview.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t' or '\f')))
            return new(TextStatus: PreviewStatus.Invalid);
        return new(TextStatus: PreviewStatus.Ready, Text: preview, Truncated: truncated);
    }

    private static FilePreview ReadDimensions(Stream input, CancellationToken token)
    {
        try
        {
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
            token.ThrowIfCancellationRequested();
            return new(PixelWidth: frame.PixelWidth, PixelHeight: frame.PixelHeight);
        }
        catch (Exception ex) when (ex is FileFormatException or NotSupportedException or ArgumentException or
            InvalidOperationException or System.Runtime.InteropServices.COMException) { return new(); }
    }

    private static FilePreview ReadPng(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        input.ReadExactly(header);
        if (!header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException();
        input.ReadExactly(header);
        if (Big32(header) != 13 || !header[4..].SequenceEqual("IHDR"u8)) throw new InvalidDataException();
        Span<byte> dimensions = stackalloc byte[8];
        input.ReadExactly(dimensions);
        int width = Dimension(Big32(dimensions)), height = Dimension(Big32(dimensions[4..]));
        Skip(input, 9); // Remaining IHDR fields and CRC.
        string? prompt = null;
        bool invalid = false;
        int budget = MetadataLimit * 4;
        Span<byte> keyword = stackalloc byte[80];
        Span<byte> checksum = stackalloc byte[4];
        try
        {
            for (int i = 0; i < ChunkLimit; i++)
            {
                token.ThrowIfCancellationRequested();
                input.ReadExactly(header);
                uint length = Big32(header);
                if (header[4..].SequenceEqual("IEND"u8) && length == 0)
                {
                    Skip(input, 4);
                    return Metadata(width, height, prompt, invalid);
                }
                var international = header[4..].SequenceEqual("iTXt"u8);
                if (international || header[4..].SequenceEqual("tEXt"u8))
                {
                    if (length > MetadataLimit || length > budget)
                    {
                        // Inspect only the maximum PNG keyword to classify an oversized target entry.
                        int prefix = (int)Math.Min(length, 80);
                        input.ReadExactly(keyword[..prefix]);
                        int zero = keyword[..prefix].IndexOf((byte)0);
                        if (zero >= 0 && IsPngKeyword(keyword[..zero])) invalid = true;
                        Skip(input, length - prefix + 4L);
                        continue;
                    }
                    var data = ReadPayload(input, (int)length);
                    budget -= data.Length;
                    input.ReadExactly(checksum);
                    int separator = data.AsSpan().IndexOf((byte)0);
                    if (separator < 0 || !IsPngKeyword(data.AsSpan(0, separator))) continue;
                    if (!ValidPngChecksum(header[4..], data, Big32(checksum)))
                    {
                        invalid = true;
                        continue;
                    }
                    try
                    {
                        string value = international ? ReadInternationalText(data.AsSpan(separator + 1), token)
                            : Encoding.Latin1.GetString(data.AsSpan(separator + 1));
                        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0')) { invalid = true; continue; }
                        if (data.AsSpan(0, separator).SequenceEqual("parameters"u8))
                            return Metadata(width, height, value, invalid);
                        prompt ??= value;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { invalid = true; }
                }
                else Skip(input, length + 4L);
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { }
        return Metadata(width, height, prompt, true);
    }

    private static bool IsPngKeyword(ReadOnlySpan<byte> keyword) =>
        keyword.SequenceEqual("parameters"u8) || keyword.SequenceEqual("prompt"u8);

    private static bool ValidPngChecksum(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload, uint expected)
    {
        static uint Update(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte value in bytes)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            return crc;
        }
        return ~Update(Update(uint.MaxValue, type), payload) == expected;
    }

    private static string ReadInternationalText(ReadOnlySpan<byte> payload, CancellationToken token)
    {
        if (payload.Length < 4 || payload[0] > 1 || payload[1] != 0) throw new InvalidDataException();
        bool compressed = payload[0] == 1;
        payload = payload[2..];
        for (int i = 0; i < 2; i++)
        {
            int separator = payload.IndexOf((byte)0);
            if (separator < 0) throw new InvalidDataException();
            payload = payload[(separator + 1)..];
        }
        if (!compressed) return Utf8.GetString(payload);
        using var source = new MemoryStream(payload.ToArray(), writable: false);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        var bytes = new byte[MetadataLimit + 1];
        int total = 0;
        while (total < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int read = zlib.Read(bytes, total, bytes.Length - total);
            if (read == 0) return Utf8.GetString(bytes.AsSpan(0, total));
            total += read;
        }
        throw new InvalidDataException();
    }

    private static FilePreview ReadWebP(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WEBP"u8))
            throw new InvalidDataException();
        long end = Little32(header[4..]) + 8L;
        if (end < 12 || end > input.Length) throw new InvalidDataException();
        int? width = null, height = null;
        string? parameters = null;
        bool invalid = false;
        try
        {
            int budget = MetadataLimit * 4;
            for (int i = 0; i < ChunkLimit && input.Position < end; i++)
            {
                token.ThrowIfCancellationRequested();
                if (end - input.Position < 8) throw new InvalidDataException();
                input.ReadExactly(header[..8]);
                uint length = Little32(header[4..]);
                long next = input.Position + length + (length & 1u);
                if (next > end) throw new InvalidDataException();
                if (header[..4].SequenceEqual("EXIF"u8) && parameters is null)
                {
                    if (length > MetadataLimit || length > budget) invalid = true;
                    else
                    {
                        budget -= (int)length;
                        parameters = ReadExif(ReadPayload(input, (int)length), ref invalid);
                    }
                }
                else if (width is null)
                {
                    if (header[..4].SequenceEqual("VP8X"u8) && length >= 10)
                    {
                        input.ReadExactly(header[..10]);
                        width = 1 + (header[4] | header[5] << 8 | header[6] << 16);
                        height = 1 + (header[7] | header[8] << 8 | header[9] << 16);
                    }
                    else if (header[..4].SequenceEqual("VP8L"u8) && length >= 5)
                    {
                        input.ReadExactly(header[..5]);
                        if (header[0] != 0x2F) throw new InvalidDataException();
                        uint bits = Little32(header[1..]);
                        width = 1 + (int)(bits & 0x3fff);
                        height = 1 + (int)((bits >> 14) & 0x3fff);
                    }
                    else if (header[..4].SequenceEqual("VP8 "u8) && length >= 10)
                    {
                        input.ReadExactly(header[..10]);
                        if (!header[3..6].SequenceEqual(new byte[] { 0x9D, 0x01, 0x2A })) throw new InvalidDataException();
                        width = Dimension((uint)(BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) & 0x3fff));
                        height = Dimension((uint)(BinaryPrimitives.ReadUInt16LittleEndian(header[8..]) & 0x3fff));
                    }
                }
                input.Position = next;
            }
            invalid |= input.Position != end || width is null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { invalid = true; }
        return Metadata(width, height, parameters, invalid);
    }

    private static FilePreview ReadJpeg(Stream input, CancellationToken token)
    {
        if (input.ReadByte() != 0xff || input.ReadByte() != 0xd8) throw new InvalidDataException();
        Span<byte> header = stackalloc byte[5];
        int? width = null, height = null;
        string? parameters = null;
        bool invalid = false;
        int budget = MetadataLimit * 4;
        try
        {
            for (int i = 0; i < ChunkLimit; i++)
            {
                token.ThrowIfCancellationRequested();
                if (input.ReadByte() != 0xff) throw new InvalidDataException();
                int marker = input.ReadByte();
                if (marker == 0xff) { input.Position--; continue; } // Fill byte.
                if (marker is 0xda or 0xd9) return Metadata(width, height, parameters, invalid || width is null);
                if (marker is <= 0 or 0xd8 or >= 0xd0 and <= 0xd7) throw new InvalidDataException();
                if (marker == 0x01) continue;
                input.ReadExactly(header[..2]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(header) - 2;
                if (length < 0 || length > input.Length - input.Position) throw new InvalidDataException();
                long next = input.Position + length;
                if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc) && length >= 6)
                {
                    input.ReadExactly(header);
                    height = Dimension(BinaryPrimitives.ReadUInt16BigEndian(header[1..]));
                    width = Dimension(BinaryPrimitives.ReadUInt16BigEndian(header[3..]));
                }
                else if (marker == 0xe1 && parameters is null && length >= 6)
                {
                    input.ReadExactly(header);
                    int sixth = input.ReadByte();
                    if (header.SequenceEqual("Exif\0"u8) && sixth == 0)
                    {
                        if (length > budget) invalid = true;
                        else
                        {
                            budget -= length;
                            parameters = ReadExif(ReadPayload(input, length - 6), ref invalid);
                        }
                    }
                }
                else if (marker == 0xfe && parameters is null && length <= budget)
                {
                    budget -= length;
                    var bytes = ReadPayload(input, length);
                    try { parameters = RecognizedSummary(Utf8.GetString(bytes)); }
                    catch (DecoderFallbackException) { } // Ordinary JPEG comments can use other encodings.
                }
                input.Position = next;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { }
        return Metadata(width, height, parameters, true);
    }

    private static string? ReadExif(ReadOnlySpan<byte> bytes, ref bool invalid)
    {
        if (bytes.StartsWith("Exif\0\0"u8)) bytes = bytes[6..];
        try
        {
            bool big = bytes.StartsWith("MM"u8);
            if (bytes.Length < 8 || (!big && !bytes.StartsWith("II"u8)) || Exif16(bytes[2..], big) != 42)
                throw new InvalidDataException();
            uint offset = Exif32(bytes[4..], big);
            uint subIfd = 0;
            for (int directory = 0; directory < 2; directory++)
            {
                if (offset < 8 || offset > bytes.Length - 2) throw new InvalidDataException();
                var entries = bytes[(int)offset..];
                int count = Exif16(entries, big);
                if (count > 512 || entries.Length < 2 + count * 12) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    var entry = entries.Slice(2 + i * 12, 12);
                    ushort tag = Exif16(entry, big);
                    ushort type = Exif16(entry[2..], big);
                    uint length = Exif32(entry[4..], big);
                    if (tag == 0x8769 && type == 4 && length == 1 && directory == 0)
                    {
                        subIfd = Exif32(entry[8..], big);
                        continue;
                    }
                    // ComfyUI WebP stores explicit prompt text in the Make or Model field.
                    if (tag is not (0x9286 or 0x010e or 0x010f or 0x0110 or 0x9c9c)) continue;
                    if (type is not (1 or 2 or 7) || length > MetadataLimit) throw new InvalidDataException();
                    uint start = length <= 4 ? (uint)(offset + 2 + i * 12 + 8) : Exif32(entry[8..], big);
                    if ((ulong)start + length > (uint)bytes.Length) throw new InvalidDataException();
                    var value = bytes.Slice((int)start, (int)length);
                    string content;
                    if (tag == 0x9c9c)
                        content = new UnicodeEncoding(false, false, true).GetString(value);
                    else if (tag == 0x9286 && value.StartsWith("ASCII\0\0\0"u8))
                        content = Utf8.GetString(value[8..]);
                    else if (tag == 0x9286 && value.StartsWith("UNICODE\0"u8))
                    {
                        value = value[8..];
                        bool textBig = big;
                        if (value.StartsWith(new byte[] { 0xfe, 0xff })) { textBig = true; value = value[2..]; }
                        else if (value.StartsWith(new byte[] { 0xff, 0xfe })) { textBig = false; value = value[2..]; }
                        content = new UnicodeEncoding(textBig, false, true).GetString(value);
                    }
                    else if (tag == 0x9286 && value.StartsWith("JIS\0\0\0\0\0"u8)) continue;
                    else
                        content = Utf8.GetString(tag == 0x9286 && value.StartsWith(new byte[8]) ? value[8..] : value);
                    if (tag is 0x010f or 0x0110 && !content.StartsWith("prompt:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (RecognizedSummary(content) is { } summary) return summary;
                }
                if (subIfd == 0) break;
                offset = subIfd;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { invalid = true; }
        return null;
    }

    private static string? RecognizedSummary(string text)
    {
        var value = text.TrimEnd('\0').Trim();
        if (value.Length == 0 || value.Contains('\0')) return null;
        return value.StartsWith("parameters:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("prompt:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Negative prompt:", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Steps:", StringComparison.OrdinalIgnoreCase) && value.Contains("Sampler:", StringComparison.OrdinalIgnoreCase)
            ? value : null;
    }

    private static FilePreview Metadata(int? width, int? height, string? value, bool invalid) =>
        new(PixelWidth: width, PixelHeight: height, Parameters: value,
            ParameterStatus: value is not null ? PreviewStatus.Ready : invalid ? PreviewStatus.Invalid : PreviewStatus.Missing);

    private static byte[] ReadPayload(Stream input, int count)
    {
        var bytes = new byte[count];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static void Skip(Stream input, long count)
    {
        if (count < 0 || count > input.Length - input.Position) throw new InvalidDataException();
        input.Position += count;
    }

    private static int Dimension(uint value) => value is > 0 and <= int.MaxValue ? (int)value : throw new InvalidDataException();
    private static uint Big32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static uint Little32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static ushort Exif16(ReadOnlySpan<byte> bytes, bool big) =>
        big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint Exif32(ReadOnlySpan<byte> bytes, bool big) =>
        big ? Big32(bytes) : Little32(bytes);
}
