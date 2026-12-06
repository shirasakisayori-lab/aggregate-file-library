using System.Text;

namespace FileLibrary.Core;

public sealed record SearchTerm(string Text, bool Excluded);
public static class SearchLanguage
{
    public static string Normalize(string value) => value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    public static IReadOnlyList<SearchTerm> Parse(string query)
    {
        if (query.Length > 1024) throw new ArgumentException("搜索文字最多 1024 个字符。");
        var result = new List<SearchTerm>();
        int i = 0;
        while (i < query.Length)
        {
            while (i < query.Length && char.IsWhiteSpace(query[i])) i++;
            if (i == query.Length) break;
            bool excluded = query[i] == '-' && i + 1 < query.Length && !char.IsWhiteSpace(query[i + 1]);
            if (excluded) i++;
            bool quoted = query[i] == '"';
            if (quoted) i++;
            var word = new StringBuilder();
            bool closed = !quoted;
            while (i < query.Length)
            {
                if (quoted && query[i] == '"') { closed = true; i++; break; }
                if (!quoted && char.IsWhiteSpace(query[i])) break;
                word.Append(query[i++]);
            }
            if (!closed) throw new ArgumentException("引号尚未闭合，请补上右侧英文引号。");
            if (word.Length > 0) result.Add(new(Normalize(word.ToString()), excluded));
            if (result.Count > 24) throw new ArgumentException("一次搜索最多 24 个关键词。");
        }
        return result;
    }
    public static IEnumerable<string> ShortGrams(string text)
    {
        var chars = text.EnumerateRunes().Select(r => r.ToString()).ToArray();
        var grams = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < chars.Length; i++)
        {
            if (!char.IsWhiteSpace(chars[i][0])) grams.Add(chars[i]);
            if (i + 1 < chars.Length) grams.Add(chars[i] + chars[i + 1]);
        }
        return grams;
    }
    public static int RuneLength(string value) => value.EnumerateRunes().Count();
    public static string KindFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".avif" or ".heic" or ".svg" => "image",
        ".mp3" or ".flac" or ".wav" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wma" or ".aiff" or ".ape" => "audio",
        ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" or ".m4v" => "video",
        ".txt" or ".md" or ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".csv" or ".json" or ".html" or ".epub" => "document",
        _ => "other"
    };
}
