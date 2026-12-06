using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FileLibrary.Core;

public sealed class AiSuggestionService : IAiSuggestionService, IDisposable
{
    private readonly AiServiceOptions _options;
    private readonly HttpClient _client;
    private readonly Uri _baseUri;

    public AiSuggestionService(AiServiceOptions options, string? apiKey = null)
    {
        ValidateOptions(options);
        if (!options.LocalMode && string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("外部 AI 服务需要 API Key。", nameof(apiKey));
        _options = options;
        _baseUri = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = options.UseProxy };
        if (options.UseProxy) handler.Proxy = new WebProxy(options.ProxyUri);
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(options.LocalMode ? options.LocalTimeoutSeconds : 30) };
        if (!string.IsNullOrWhiteSpace(apiKey)) _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public static void ValidateOptions(AiServiceOptions options, bool requireModel = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            (options.LocalMode ? uri.Scheme != Uri.UriSchemeHttp || !IPAddress.TryParse(uri.Host, out var ip) || !IPAddress.IsLoopback(ip)
                : uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(options.LocalMode
                ? "LM Studio 地址须为本机回环 IP 的 HTTP 地址（如 http://127.0.0.1:1234/v1）。"
                : "外部 AI 地址须为无凭据的 HTTPS 地址。", nameof(options));
        if (requireModel && string.IsNullOrWhiteSpace(options.Model))
            throw new ArgumentException("请先选择 AI 模型。", nameof(options));
        if (options.Model.Length > 128) throw new ArgumentException("AI 模型名称过长。", nameof(options));
        if (options.LocalMode && (options.LocalMaxOutputTokens is not (2048 or 4096 or 8192) || options.LocalTimeoutSeconds is not (120 or 300 or 600)))
            throw new ArgumentException("本地总输出上限须为2048、4096或8192，单文件超时须为120、300或600秒。", nameof(options));
        if (options.UseProxy && (!Uri.TryCreate(options.ProxyUri, UriKind.Absolute, out var proxy) ||
            proxy.Scheme is not ("http" or "https" or "socks5") || string.IsNullOrEmpty(proxy.Host) ||
            proxy.IsDefaultPort || !string.IsNullOrEmpty(proxy.UserInfo) ||
            !string.IsNullOrEmpty(proxy.Query) || !string.IsNullOrEmpty(proxy.Fragment)))
            throw new ArgumentException("代理地址须为 http、https 或 socks5 URL，并包含主机与端口。", nameof(options));
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken)
    {
        using var document = await SendAsync(HttpMethod.Get, "models", null, cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("AI 模型列表缺少 data 数组。");
        return data.EnumerateArray().Select(x => x.GetProperty("id").GetString() ?? "")
            .Where(x => x.Length is > 0 and <= 128).Take(100).ToArray();
    }

    public async Task<IReadOnlyList<AiSuggestion>> SuggestAsync(AiSuggestionMode mode, AiVocabulary vocabulary,
        IReadOnlyList<string> commonTags, IReadOnlyList<AiEvidence> evidence, CancellationToken cancellationToken)
    {
        ValidateOptions(_options, true);
        AiVocabularyStore.Validate(vocabulary);
        if (!Enum.IsDefined(mode) || evidence is null || evidence.Count is < 1 or > 100)
            throw new ArgumentException("AI 建议每批须包含 1–100 个文件。", nameof(evidence));
        ArgumentNullException.ThrowIfNull(commonTags);
        var localDimensions = _options.LocalMode && mode == AiSuggestionMode.TagsAndGroup;
        var vocabularyDimensions = vocabulary.Dimensions.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.SelectMany(x => x.Terms)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        // A valid 20 x 100 vocabulary must never lose terms to a common-tag budget.
        var allowed = vocabulary.Dimensions.SelectMany(x => x.Terms).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Match the job editor's common-tag limit without letting a large vocabulary crowd out this slot.
        var capacity = localDimensions ? allowed.Count + 50 : Math.Max(500, allowed.Count);
        var extraCommonTags = new List<string>();
        foreach (var tag in commonTags.Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 40))
        {
            if (allowed.Count >= capacity) break;
            if (allowed.Add(tag)) extraCommonTags.Add(tag);
        }
        var canonicalTags = allowed.ToDictionary(tag => tag, StringComparer.OrdinalIgnoreCase);
        const string videoDimension = "视频题材";
        var videoTopics = (vocabularyDimensions.TryGetValue(videoDimension, out var topics) ? topics : [])
            .Append("MV").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var imageTerms = vocabularyDimensions.Where(d => d.Key != videoDimension).SelectMany(d => d.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extraDimension = "补充常用标签";
        for (int suffix = 2; vocabularyDimensions.ContainsKey(extraDimension); suffix++)
            extraDimension = $"补充常用标签（{suffix}）";
        if (_options.Visual && evidence.Sum(x => x.ThumbnailDataUrl?.Length ?? 0) > 1_000_000)
            throw new ArgumentException("本批 AI 缩略图总量超过 1 MB。", nameof(evidence));
        var session = Guid.NewGuid().ToString("N");
        var images = evidence.Select(x => _options.Visual ? Image(x.ThumbnailDataUrl) : null).ToArray();
        var items = evidence.Select((x, i) => new
        {
            id = $"E{i + 1}", name = Limit(x.Name, 260), directoryName = Limit(x.DirectoryName, 120),
            currentTags = Limit(x.CurrentTags, 500), mediaKind = Limit(x.MediaKind, 16), mediaSummary = Limit(x.MediaSummary, 500),
            embeddedParameters = _options.LocalMode ? Limit(x.EmbeddedParameters, 400) : null,
            hasThumbnail = images[i] is not null, visualEvidenceDegraded = x.VisualEvidenceDegraded
        }).ToArray();
        string description = JsonSerializer.Serialize(new
        {
            sessionId = session, mode = mode.ToString(), allowedTags = allowed.Order().ToArray(), vocabularyDimensions, items
        });
        object content = description;
        if (images.Any(x => x is not null))
        {
            var parts = new List<object> { new { type = "text", text = description } };
            for (int i = 0; i < images.Length; i++)
            {
                if (images[i] is not { } url) continue;
                parts.Add(new { type = "text", text = $"Thumbnail for E{i + 1}:" });
                parts.Add(new { type = "image_url", image_url = new { url } });
            }
            content = parts;
        }
        const string protocol = """
            Echo sessionId exactly. Use only listed IDs once, with no extra keys or actions. Tags must be from allowedTags.
            Use vocabularyDimensions to interpret tags. For still images (mediaKind=image), omit video-only tags, including the 视频题材 dimension.
            For videos (mediaKind=video), a visual evidence summary identifies whether the image is a chronological multi-frame storyboard contact sheet sampled across the video's duration or a fallback single cover.
            Inspect all storyboard cells for subjects, scene transitions and stage lighting; include appropriate tags from 视频题材 and other dimensions. Sparse still frames cannot prove camera movement or unseen events; do not invent them.
            厚涂半写实 describes a painted illustration. 真人实拍 describes camera footage or photography.
            Do not guess art style or scene without visual evidence or relevant metadata. Do not infer other facts without evidence.
            Rename must be a filename only, without paths. Insufficient evidence requires needsReview=true.
            """;
        var formatInstruction = localDimensions
            ? "Return only JSON: {\"sessionId\":string,\"suggestions\":[{\"id\":\"E1\",\"reason\":string,\"tagsByDimension\":{},\"group\":null,\"newName\":null,\"needsReview\":boolean}]}. Describe evidence in reason first. Fill every required dimension using zero to three terms from its own candidate list; use [] when no term is supported."
            : """Return only JSON: {"sessionId":string,"suggestions":[{"id":"E1","tags":[],"group":null,"newName":null,"reason":string,"needsReview":boolean}]}.""";
        object responseFormat = new { type = "json_object" };
        if (_options.LocalMode)
        {
            object groupRule = mode == AiSuggestionMode.Rename
                ? new { type = "null" }
                : new { type = new[] { "string", "null" }, maxLength = 80 };
            object nameRule = mode == AiSuggestionMode.TagsAndGroup
                ? new { type = "null" }
                : new { type = new[] { "string", "null" }, maxLength = 260 };
            object ItemRule(IEnumerable<string> ids, bool stillImage)
            {
                var tagField = localDimensions ? "tagsByDimension" : "tags";
                object tagRule = new { type = "array", maxItems = 0, items = new { type = "string" } };
                if (localDimensions)
                {
                    var dimensions = vocabularyDimensions.Where(d => !stillImage || d.Key != videoDimension)
                        .ToDictionary(d => d.Key, d => (object)new { type = "array", maxItems = 3,
                            items = new { type = "string", @enum = d.Value } });
                    var required = dimensions.Keys.ToArray();
                    var extras = extraCommonTags.Where(tag => !stillImage || !videoTopics.Contains(tag)).ToArray();
                    if (extras.Length > 0)
                        dimensions.Add(extraDimension, new { type = "array", maxItems = 3, items = new { type = "string", @enum = extras } });
                    tagRule = new { type = "object", additionalProperties = false, required, properties = dimensions };
                }
                return new
                {
                    type = "object", additionalProperties = false,
                    required = new[] { "id", "reason", tagField, "group", "newName", "needsReview" },
                    properties = new Dictionary<string, object>
                    {
                        ["id"] = new { type = "string", @enum = ids.ToArray() },
                        ["reason"] = new { type = "string", maxLength = 500 },
                        [tagField] = tagRule,
                        ["group"] = groupRule,
                        ["newName"] = nameRule,
                        ["needsReview"] = new { type = "boolean" }
                    }
                };
            }
            var imageIds = items.Where(item => IsStillImage(item.mediaKind)).Select(item => item.id).ToArray();
            var otherIds = items.Where(item => !IsStillImage(item.mediaKind)).Select(item => item.id).ToArray();
            object itemRule = !localDimensions ? ItemRule(items.Select(item => item.id), false)
                : imageIds.Length == 0 ? ItemRule(otherIds, false)
                : otherIds.Length == 0 ? ItemRule(imageIds, true)
                : new { anyOf = new[] { ItemRule(imageIds, true), ItemRule(otherIds, false) } };
            // LM Studio accepts JSON Schema, not OpenAI's older json_object mode.
            responseFormat = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "file_library_suggestions", strict = true,
                    schema = new
                    {
                        type = "object", additionalProperties = false,
                        required = new[] { "sessionId", "suggestions" },
                        properties = new
                        {
                            sessionId = new { type = "string", @const = session },
                            suggestions = new
                            {
                                type = "array", minItems = evidence.Count, maxItems = evidence.Count,
                                items = itemRule
                            }
                        }
                    }
                }
            };
        }
        var request = new
        {
            model = _options.Model, temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = formatInstruction + "\n" + protocol + "\n" + (mode == AiSuggestionMode.Rename
                    ? "Current mode is Rename: tags must be [], group must be null; only newName may propose a filename."
                    : "Current mode is TagsAndGroup: newName must be null; do not propose a rename.") + "\n" + vocabulary.Prompt },
                new { role = "user", content }
            },
            response_format = responseFormat
        };
        var requestFields = JsonSerializer.SerializeToNode(request)!;
        if (_options.LocalMode)
        {
            requestFields["max_tokens"] = _options.LocalMaxOutputTokens;
            if (_options.LocalFastMode) requestFields["reasoning_effort"] = "none";
        }
        using var response = await SendAsync(HttpMethod.Post, "chat/completions", requestFields.ToJsonString(), cancellationToken);
        var choice = response.RootElement.GetProperty("choices")[0];
        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String && finish.GetString() == "length")
            throw new InvalidDataException("AI 输出达到总 token 上限，建议未完整返回；可提高上限或改用快速模式后重试。");
        var answer = choice.GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(answer)) throw new InvalidDataException("AI 响应内容为空。");
        using var result = JsonDocument.Parse(answer);
        var root = result.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(x => x.Name is not ("sessionId" or "suggestions")) ||
            root.GetProperty("sessionId").GetString() != session)
            throw new InvalidDataException("AI 响应的会话编号不匹配。");
        var suggestions = root.GetProperty("suggestions");
        if (suggestions.ValueKind != JsonValueKind.Array || suggestions.GetArrayLength() > evidence.Count)
            throw new InvalidDataException("AI 建议数量超出请求范围。");
        var seen = new HashSet<int>();
        var output = new List<AiSuggestion>();
        foreach (var suggestion in suggestions.EnumerateArray())
        {
            if (suggestion.ValueKind != JsonValueKind.Object || suggestion.EnumerateObject().Any(x =>
                x.Name is not ("id" or "tags" or "group" or "newName" or "reason" or "needsReview") &&
                !(localDimensions && x.Name == "tagsByDimension")))
                throw new InvalidDataException("AI 响应包含未约定的操作字段。");
            var id = suggestion.GetProperty("id").GetString();
            if (id is null || !id.StartsWith('E') || !int.TryParse(id.AsSpan(1), out var index) ||
                index < 1 || index > evidence.Count || id != $"E{index}" || !seen.Add(index))
                throw new InvalidDataException("AI 响应包含重复、无效或越界的文件编号。");
            var hasFlatTags = suggestion.TryGetProperty("tags", out var flatTags);
            var hasDimensionTags = suggestion.TryGetProperty("tagsByDimension", out var dimensionTags);
            if (hasFlatTags == hasDimensionTags)
                throw new InvalidDataException("AI 响应须使用一种标签格式。");
            var supplied = items[index - 1];
            bool stillImage = IsStillImage(supplied.mediaKind);
            bool filteredTags = false;
            var tags = new List<string>();
            void ReadTagArray(JsonElement values, int maxItems, IEnumerable<string>? slotTerms = null)
            {
                if (values.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("AI 标签须为数组。");
                if (mode == AiSuggestionMode.Rename && values.GetArrayLength() != 0)
                    throw new InvalidDataException("AI 响应字段与当前模式不符。");
                var slotTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var value in values.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("AI 标签须为文本。");
                    var rawTag = value.GetString()!.Trim().TrimStart('#').TrimStart();
                    var separator = rawTag.IndexOfAny(['：', ':']);
                    if (!canonicalTags.ContainsKey(rawTag) && separator > 0)
                    {
                        var prefix = rawTag[..separator].Trim();
                        if (vocabularyDimensions.ContainsKey(prefix) || string.Equals(prefix, extraDimension, StringComparison.OrdinalIgnoreCase))
                            rawTag = rawTag[(separator + 1)..].Trim().TrimStart('#').TrimStart();
                    }
                    if (!canonicalTags.TryGetValue(rawTag, out var tag) ||
                        (slotTerms is not null && !slotTerms.Contains(tag, StringComparer.OrdinalIgnoreCase)) ||
                        (stillImage && videoTopics.Contains(tag) && !imageTerms.Contains(tag)))
                    {
                        filteredTags = true;
                        continue;
                    }
                    if (!slotTags.Add(tag)) continue;
                    if (slotTags.Count <= maxItems) tags.Add(tag);
                    else filteredTags = true;
                }
            }
            if (hasFlatTags)
                ReadTagArray(flatTags, 12);
            else
            {
                if (dimensionTags.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("AI 分维度标签须为对象。");
                var seenDimensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dimension in dimensionTags.EnumerateObject())
                {
                    if (!seenDimensions.Add(dimension.Name) || (stillImage && dimension.Name == videoDimension))
                    {
                        filteredTags = true;
                        continue;
                    }
                    if (vocabularyDimensions.TryGetValue(dimension.Name, out var slotTerms))
                        ReadTagArray(dimension.Value, 3, slotTerms);
                    else if (string.Equals(dimension.Name, extraDimension, StringComparison.OrdinalIgnoreCase) && extraCommonTags.Count > 0)
                        ReadTagArray(dimension.Value, 3, extraCommonTags);
                    else
                        filteredTags = true;
                }
                filteredTags |= vocabularyDimensions.Keys.Any(key => (!stillImage || key != videoDimension) && !seenDimensions.Contains(key));
            }
            var distinctTags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var group = NullableText(suggestion, "group", 80);
            var newName = NullableText(suggestion, "newName", 260);
            var reason = NullableText(suggestion, "reason", 500) ?? "";
            if (group is not null && (group.Contains('/') || group.Contains('\\') || group.Contains("..")) ||
                newName is not null && (newName is "." or ".." || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || newName.Contains('/') || newName.Contains('\\')))
                throw new InvalidDataException("AI 响应包含路径或无效文件名。");
            if (mode == AiSuggestionMode.Rename ? group is not null : newName is not null)
                throw new InvalidDataException("AI 响应字段与当前模式不符。");
            var sparse = string.IsNullOrWhiteSpace(supplied.currentTags) &&
                string.IsNullOrWhiteSpace(supplied.mediaSummary) &&
                string.IsNullOrWhiteSpace(supplied.embeddedParameters) &&
                !supplied.hasThumbnail;
            // A genre-only answer does not demonstrate that the storyboard was understood.
            var topicOnlyVideo = mode == AiSuggestionMode.TagsAndGroup && _options.Visual &&
                string.Equals(supplied.mediaKind, "video", StringComparison.OrdinalIgnoreCase) && distinctTags.All(videoTopics.Contains);
            output.Add(new(index, distinctTags, group, newName, reason,
                suggestion.GetProperty("needsReview").GetBoolean() || filteredTags || sparse || reason.Length == 0 ||
                evidence[index - 1].VisualEvidenceDegraded || (_options.Visual && !supplied.hasThumbnail) || topicOnlyVideo));
        }
        return output.OrderBy(x => x.ItemIndex).ToArray();
    }

    private static bool IsStillImage(string? mediaKind) => string.Equals(mediaKind, "image", StringComparison.OrdinalIgnoreCase);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string route, string? json, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.LocalMode ? _options.LocalTimeoutSeconds : 30));
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, route));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new HttpRequestException("AI 服务返回重定向，已拒绝跟随。");
            if (!response.IsSuccessStatusCode)
            {
                // Keep actionable provider errors (for example a text-only model receiving images)
                // bounded, without logging the request or authorization headers.
                await using var errorStream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var bytes = new byte[4096]; int length = 0;
                while (length < bytes.Length)
                {
                    int count = await errorStream.ReadAsync(bytes.AsMemory(length), deadline.Token);
                    if (count == 0) break;
                    length += count;
                }
                string detail = "";
                try
                {
                    using var error = JsonDocument.Parse(bytes.AsMemory(0, length));
                    if (error.RootElement.TryGetProperty("error", out var value))
                    {
                        if (value.ValueKind == JsonValueKind.String) detail = Limit(value.GetString(), 800) ?? "";
                        else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                            detail = Limit(message.GetString(), 800) ?? "";
                    }
                }
                catch (JsonException) { }
                throw new HttpRequestException($"AI 服务返回 {(int)response.StatusCode}（{response.ReasonPhrase}）" +
                    (detail.Length == 0 ? "。" : $"：{detail}"), null, response.StatusCode);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var block = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(block, deadline.Token)) != 0)
            {
                if (buffer.Length + read > 1_000_000) throw new InvalidDataException("AI 响应超过 1 MB 限制。");
                buffer.Write(block, 0, read);
            }
            buffer.Position = 0;
            return await JsonDocument.ParseAsync(buffer, cancellationToken: deadline.Token);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(_options.UseProxy
                ? "AI 代理请求超时，请检查代理或模型服务。"
                : "AI 请求超时，请检查模型服务。", ex);
        }
        catch (HttpRequestException ex) when (_options.UseProxy)
        {
            throw new HttpRequestException($"AI 代理请求失败（{_options.ProxyUri}）：{ex.Message}", ex);
        }
    }

    private static string? Limit(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];
    private static string? Image(string? value)
    {
        if (value is null) return null;
        if (value.Length > 200_000 || !(value.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) ||
            value.StartsWith("data:image/png;base64,", StringComparison.Ordinal)))
            throw new ArgumentException("AI 缩略图须为不超过 200 KB 的 JPEG 或 PNG data URL。");
        return value;
    }
    private static string? NullableText(JsonElement item, string name, int max)
    {
        var value = item.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > max)
            throw new InvalidDataException($"AI 响应字段 {name} 无效或过长。");
        return value.GetString();
    }
    public void Dispose() => _client.Dispose();
}
