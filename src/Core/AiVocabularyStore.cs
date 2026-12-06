using System.Text.Json;

namespace FileLibrary.Core;

public sealed class AiVocabularyStore(string dataDirectory)
{
    private readonly string _path = Path.Combine(dataDirectory, "ai-vocabulary.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly AiVocabularyDimension VideoTopics = new("视频题材",
        ["演唱会Live", "MV", "舞蹈直拍", "3D动画MMD", "直播切片", "花絮访谈", "教程录屏", "VLOG", "影视片段"]);
    private static readonly AiVocabularyDimension Framing = new("景别与视角",
        ["头像", "半身像", "全身像", "面部特写", "中景", "远景", "俯视", "仰视", "背影", "侧脸", "竖屏", "横屏"]);

    public static AiVocabulary Defaults { get; } = new(
    [
        new("媒介与画风", ["二次元插画", "厚涂半写实", "赛璐璐平涂", "3D渲染", "水彩手绘", "像素风", "线稿草图", "真人实拍", "黑白摄影", "胶片摄影"]),
        VideoTopics,
        new("服装与造型", ["日常私服", "JK制服", "偶像演出服", "礼服", "女仆装", "泳装", "西装", "古装汉服", "运动服", "机能风"]),
        new("人物身份与职业", ["单人", "双人", "多人", "偶像", "虚拟主播VTuber", "歌手", "乐手", "舞者", "学生", "奇幻角色", "Coser"]),
        Framing,
        new("场景与地点", ["舞台现场", "练习室", "室内房间", "教室", "咖啡厅", "城市街道", "自然森林", "海边沙滩", "山地", "星空"]),
        new("时间与光影", ["白天", "黄昏日落", "夜景", "逆光", "柔光", "舞台聚光灯", "霓虹赛博", "暖色调", "冷色调"])
    ], "只根据提供的证据给出候选标签。证据不足时标记 needsReview，不推断来源或身份。只返回约定的 JSON。");

    public static IReadOnlyDictionary<string, IReadOnlyList<AiVocabularyDimension>> Presets { get; } =
        new Dictionary<string, IReadOnlyList<AiVocabularyDimension>>
        {
            ["综合默认"] = Defaults.Dimensions,
            ["插画与二次元"] =
            [
                new("媒介与画风", ["二次元插画", "厚涂半写实", "赛璐璐平涂", "3D渲染", "水彩手绘", "像素风", "线稿草图"]),
                new("服装与造型", ["日常私服", "JK制服", "偶像演出服", "女仆装", "古装汉服", "机能风", "奇幻服装"]),
                new("人物身份与职业", ["单人", "双人", "多人", "学生", "奇幻角色", "虚拟主播VTuber"]),
                Framing,
                new("场景与地点", ["室内房间", "教室", "咖啡厅", "城市街道", "自然森林", "海边沙滩", "幻想世界", "星空"]),
                new("时间与光影", ["白天", "黄昏日落", "夜景", "逆光", "柔光", "霓虹赛博", "暖色调", "冷色调"])
            ],
            ["视频与舞台演出"] =
            [
                new("媒介与画风", ["真人实拍", "3D渲染"]),
                VideoTopics,
                new("服装与造型", ["偶像演出服", "礼服", "西装", "运动服", "日常私服"]),
                new("人物身份与职业", ["单人", "双人", "多人", "偶像", "歌手", "乐手", "舞者", "虚拟主播VTuber"]),
                Framing,
                new("场景与地点", ["舞台现场", "练习室", "演出后台", "直播间"]),
                new("时间与光影", ["舞台聚光灯", "逆光", "霓虹赛博", "暖色调", "冷色调"])
            ],
            ["摄影与实拍"] =
            [
                new("媒介与画风", ["真人实拍", "黑白摄影", "胶片摄影"]),
                new("服装与造型", ["日常私服", "礼服", "西装", "古装汉服", "运动服", "泳装"]),
                new("人物身份与职业", ["单人", "双人", "多人", "学生", "歌手", "舞者", "Coser"]),
                Framing,
                new("场景与地点", ["室内房间", "摄影棚", "咖啡厅", "城市街道", "自然森林", "海边沙滩", "山地", "星空"]),
                new("时间与光影", ["白天", "黄昏日落", "夜景", "逆光", "柔光", "暖色调", "冷色调"])
            ]
        };

    public AiVocabulary Load()
    {
        if (!File.Exists(_path))
        {
            Save(Defaults);
            return Defaults;
        }
        var vocabulary = JsonSerializer.Deserialize<AiVocabulary>(File.ReadAllText(_path))
            ?? throw new InvalidDataException("AI 词表内容为空。请检查 ai-vocabulary.json。");
        Validate(vocabulary);
        return vocabulary;
    }

    public void Save(AiVocabulary vocabulary)
    {
        Validate(vocabulary);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(vocabulary, JsonOptions));
        File.Move(temporary, _path, true);
    }

    internal static void Validate(AiVocabulary vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);
        if (vocabulary.Dimensions is null || vocabulary.Dimensions.Count is < 1 or > 20 ||
            vocabulary.Prompt is null || vocabulary.Prompt.Length > 4000)
            throw new ArgumentException("AI 词表须包含 1–20 个维度，提示词不超过 4000 字。", nameof(vocabulary));
        foreach (var dimension in vocabulary.Dimensions)
        {
            if (dimension is null || string.IsNullOrWhiteSpace(dimension.Name) || dimension.Name.Length > 40 ||
                dimension.Terms is null || dimension.Terms.Count is < 1 or > 100 ||
                dimension.Terms.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 40))
                throw new ArgumentException("AI 词表维度或候选词无效（名称和词语最多 40 字，每维最多 100 词）。", nameof(vocabulary));
        }
    }
}
