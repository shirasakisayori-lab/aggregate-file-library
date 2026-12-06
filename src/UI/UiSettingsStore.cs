using System.Text.Json;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal sealed record UiPreferences(string ThemeId = "light", string ViewMode = "auto", bool NavigationVisible = true, bool InspectorVisible = true,
    bool CropThumbnails = false, bool TrayHintShown = false, string NavigationMode = "sources",
    int ImageCacheMegabytes = 512, int? VideoCacheMegabytes = null, AiConnectionSettings? Ai = null, bool HideDotfiles = true,
    bool HideDiscStructure = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public AiConnectionSettings AiConnection => Ai ?? new(new AiServiceOptions());
}

internal sealed class UiSettingsStore
{
    private readonly string directory;
    private string FilePath => Path.Combine(directory, "ui-settings.json");
    public string? Warning { get; private set; }
    public UiSettingsStore(string dataDirectory) => directory = Path.GetFullPath(dataDirectory);

    public static UiPreferences Normalize(UiPreferences value) => value with
    {
        ThemeId = UiTheme.NormalizeId(value.ThemeId),
        ViewMode = value.ViewMode is "auto" or "large" or "compact" or "list" ? value.ViewMode : "auto",
        NavigationMode = value.NavigationMode is "sources" or "groups" ? value.NavigationMode : "sources",
        ImageCacheMegabytes = value.ImageCacheMegabytes is 256 or 512 or 1024 or 2048 ? value.ImageCacheMegabytes : 512,
        VideoCacheMegabytes = value.VideoCacheMegabytes is 64 or 256 or 1024 ? value.VideoCacheMegabytes : null
    };

    public UiPreferences Load()
    {
        if (!File.Exists(FilePath)) return new();
        try
        {
            if (new FileInfo(FilePath).Length > 32768) throw new InvalidDataException("界面设置文件过大。");
            var value = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(FilePath)) ?? throw new InvalidDataException("界面设置为空。");
            return Normalize(value);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Warning = "界面设置未能读取，使用默认明亮外观；原设置文件已保留。";
            return new();
        }
    }

    public void Save(UiPreferences value)
    {
        value = Normalize(value);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "ui-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(FilePath))
            {
                var backups = Path.Combine(directory, "ui-settings-backups");
                Directory.CreateDirectory(backups);
                var backup = Path.Combine(backups, $"ui-settings-{DateTime.UtcNow:yyyyMMdd-HHmmss-ffff}-{Guid.NewGuid():N}.json");
                File.Replace(temporary, FilePath, backup);
            }
            else File.Move(temporary, FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
