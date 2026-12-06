using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FileLibrary.Core;

internal static class AiProtocolAcceptance
{
    // Requests stay on the loopback HTTP stub; all persisted vocabulary is under the test root.
    public static async Task Run(string root)
    {
        var vocabulary = new AiVocabularyStore(Path.Combine(root, "ai-vocabulary"));
        var loaded = vocabulary.Load();
        Check(loaded.Dimensions.Select(dimension => dimension.Name).SequenceEqual(
            ["媒介与画风", "视频题材", "服装与造型", "人物身份与职业", "景别与视角", "场景与地点", "时间与光影"]),
            "seven default dimensions");
        Check(loaded.Dimensions[0].Terms.Contains("厚涂半写实") && loaded.Dimensions[0].Terms.Contains("真人实拍"),
            "painted illustration and camera capture have distinct terms");
        Check(AiVocabularyStore.Presets.Keys.ToHashSet().SetEquals(["综合默认", "插画与二次元", "视频与舞台演出", "摄影与实拍"]),
            "four built-in presets");
        Check(AiVocabularyStore.Presets["插画与二次元"].All(dimension => dimension.Name != "视频题材") &&
            AiVocabularyStore.Presets["视频与舞台演出"].Any(dimension => dimension.Name == "视频题材" && dimension.Terms.Contains("MV")) &&
            AiVocabularyStore.Presets["摄影与实拍"].Any(dimension => dimension.Terms.Contains("真人实拍")),
            "presets use their own scene terms");
        vocabulary.Save(new([new("画风", ["写实", "插画"])], "custom"));
        var saved = vocabulary.Load();
        Check(saved.Prompt == "custom" && saved.Dimensions.Single().Name == "画风" &&
            saved.Dimensions.Single().Terms.SequenceEqual(["写实", "插画"]), "legacy vocabulary and prompt round trip");
        CheckInvalid(() => vocabulary.Save(new([new("empty", [])], "")), "empty dimension rejected on save");
        CheckInvalid(() => vocabulary.Save(new([new("overflow", Enumerable.Range(0, 101).Select(i => $"term{i}").ToArray())], "")),
            "101 terms rejected on save");
        Check(JsonSerializer.Serialize(vocabulary.Load()) == JsonSerializer.Serialize(saved),
            "invalid vocabulary cannot replace saved vocabulary");
        CheckInvalid(() => AiSuggestionService.ValidateOptions(new(BaseUrl: "http://example.com/v1")), "local must be loopback");
        CheckInvalid(() => AiSuggestionService.ValidateOptions(new(LocalMode: false, BaseUrl: "http://example.com/v1")), "external must be HTTPS");
        AiSuggestionService.ValidateOptions(new(UseProxy: true, ProxyUri: "socks5://127.0.0.1:18080"));
        CheckInvalid(() => AiSuggestionService.ValidateOptions(new(UseProxy: true, ProxyUri: "ftp://127.0.0.1:18080")), "proxy scheme");
        CheckInvalid(() => AiSuggestionService.ValidateOptions(new(LocalMaxOutputTokens: 0)), "invalid local output cap");
        CheckInvalid(() => AiSuggestionService.ValidateOptions(new(LocalTimeoutSeconds: 0)), "invalid local timeout");

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var service = new AiSuggestionService(new(Model: "test-model", BaseUrl: $"http://127.0.0.1:{port}/v1", LocalFastMode: true));
        Check(JsonSerializer.Deserialize<AiServiceOptions>("{}")!.LocalFastMode,
            "older profiles use the measured fast default when the option is absent");
        var client = typeof(AiSuggestionService).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(HttpClient)).Select(field => (HttpClient)field.GetValue(service)!).Single();
        Check(client.Timeout == TimeSpan.FromSeconds(600), "local HTTP client allows ten minutes (configuration check, no timed wait)");
        var evidence = new[] { new AiEvidence("image.png", "images", "", "") { MediaKind = "image" } };
        using (var invalidDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            await CheckInvalidAsync(() => service.SuggestAsync(AiSuggestionMode.TagsAndGroup,
                new([new("empty", [])], ""), [], evidence, invalidDeadline.Token), "empty dimension rejected before HTTP request");
        }
        await CheckVocabularyCapacity(service, listener, evidence);
        await CheckDimensionSlots(service, listener);
        var described = loaded with
        {
            Dimensions = [.. loaded.Dimensions, new("视频题材", ["mv", "演出排练记录"])]
        };
        const string commonTag = "自定义公共标签";
        foreach (var (id, sessionMatches, shouldPass) in new[]
        {
            ("E1", true, true), ("E2", true, false), ("E1", false, false)
        })
        {
            var server = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream);
                using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
                var messages = body.RootElement.GetProperty("messages");
                var system = messages[0].GetProperty("content").GetString()!;
                var content = messages[1].GetProperty("content").GetString()!;
                using var payload = JsonDocument.Parse(content);
                var description = payload.RootElement;
                var session = description.GetProperty("sessionId").GetString()!;
                var answer = JsonSerializer.Serialize(new
                {
                    sessionId = sessionMatches ? session : "wrong",
                    suggestions = new[] { new { id, tags = Array.Empty<string>(), group = (string?)null,
                        newName = (string?)null, reason = "", needsReview = false } }
                });
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } }));
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
                var groups = description.GetProperty("vocabularyDimensions");
                var topics = groups.GetProperty("视频题材").EnumerateArray().Select(term => term.GetString()).ToArray();
                Check(groups.EnumerateObject().Count() == 7 &&
                    topics.Count(term => string.Equals(term, "MV", StringComparison.OrdinalIgnoreCase)) == 1 &&
                    topics.Contains("演出排练记录"), "dimension mapping merges repeated rows");
                var allowed = description.GetProperty("allowedTags").EnumerateArray().Select(term => term.GetString()).ToHashSet();
                Check(allowed.Contains(commonTag) && topics.All(allowed.Contains), "allowed tags still contain vocabulary and common tags");
                Check(description.GetProperty("items")[0].GetProperty("mediaKind").GetString() == "image" &&
                    system.Contains("mediaKind=image") && system.Contains("视频题材") &&
                    system.Contains("Do not guess art style or scene without visual evidence or relevant metadata"),
                    "file kind and evidence-based tag instructions reach the model");
            });
            try
            {
                var suggestions = await service.SuggestAsync(AiSuggestionMode.TagsAndGroup, described, [commonTag], evidence, CancellationToken.None);
                Check(shouldPass && suggestions.Count == 1 && suggestions[0].NeedsReview, "response validation and sparse evidence");
            }
            catch (InvalidDataException) when (!shouldPass) { }
            await server;
        }

        using var visualService = new AiSuggestionService(new(Model: "test-model", BaseUrl: $"http://127.0.0.1:{port}/v1", Visual: true, LocalFastMode: true));
        const string image = "data:image/png;base64,AA==";
        var receivedVisual = Task.Run(async () =>
        {
            var request = await listener.GetContextAsync();
            using var reader = new StreamReader(request.Request.InputStream);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            var parts = body.RootElement.GetProperty("messages")[1].GetProperty("content");
            Check(parts[1].GetProperty("text").GetString() == "Thumbnail for E1:", "multimodal identity anchor");
            Check(parts[2].GetProperty("type").GetString() == "image_url" &&
                parts[2].GetProperty("image_url").GetProperty("url").GetString() == image, "native image_url payload");
            using var payload = JsonDocument.Parse(parts[0].GetProperty("text").GetString()!);
            Check(payload.RootElement.GetProperty("items")[0].GetProperty("hasThumbnail").GetBoolean(), "image evidence flag");
            var session = payload.RootElement.GetProperty("sessionId").GetString();
            var response = JsonSerializer.Serialize(new { sessionId = session, suggestions = Array.Empty<object>() });
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = response } } } }));
            request.Response.ContentLength64 = bytes.Length;
            await request.Response.OutputStream.WriteAsync(bytes);
            request.Response.Close();
        });
        await visualService.SuggestAsync(AiSuggestionMode.TagsAndGroup, loaded, [],
            [evidence[0] with { ThumbnailDataUrl = image }], CancellationToken.None);
        await receivedVisual;

        const string jpegPrefix = "data:image/jpeg;base64,";
        var jpeg = jpegPrefix + Convert.ToBase64String(new byte[149_982]);
        Check(jpeg.Length <= 200_000 && jpeg.Length > 199_990, "JPEG fixture exercises complete data URL budget including prefix");
        await RequestAndInspect(visualService, listener, loaded, [],
            [new AiEvidence("sample.mp4", "videos", "", "") { MediaKind = "video", ThumbnailDataUrl = jpeg,
                MediaSummary = "chronological multi-frame storyboard contact sheet; 6 timestamped cells" }],
            (description, system, content) =>
            {
                Check(description.GetProperty("items").GetArrayLength() == 1 &&
                    description.GetProperty("items")[0].GetProperty("mediaKind").GetString() == "video" &&
                    description.GetProperty("items")[0].GetProperty("hasThumbnail").GetBoolean(), "single video retains media kind and visual evidence");
                Check(content[2].GetProperty("image_url").GetProperty("url").GetString() == jpeg,
                    "near-limit JPEG data URL reaches native image_url unchanged");
                Check(system.Contains("chronological multi-frame", StringComparison.OrdinalIgnoreCase) &&
                    system.Contains("all storyboard cells", StringComparison.OrdinalIgnoreCase) &&
                    system.Contains("Sparse still frames cannot prove camera movement", StringComparison.OrdinalIgnoreCase),
                    "storyboard protocol requires all frames and limits motion inference");
            });
        var weakVideo = await RequestAndInspect(visualService, listener, loaded, [],
            [new AiEvidence("sample.mp4", "videos", "", "storyboard") { MediaKind = "video", ThumbnailDataUrl = image }],
            (_, _, _) => { }, responseTags: ["MV"]);
        Check(weakVideo.Single().NeedsReview, "genre-only video label requires review despite provider claiming confidence");
        var visualVideo = await RequestAndInspect(visualService, listener, loaded, [],
            [new AiEvidence("sample.mp4", "videos", "", "storyboard") { MediaKind = "video", ThumbnailDataUrl = image }],
            (_, _, _) => { }, responseTags: ["MV", "3D渲染"]);
        Check(!visualVideo.Single().NeedsReview, "a substantive video label retains provider review state when evidence is intact");
        await RequestAndInspect(service, listener, loaded, [], evidence, (_, system, _) =>
            Check(system.Contains("tags must be []") && system.Contains("group must be null"), "rename mode is explicit in the protocol"),
            mode: AiSuggestionMode.Rename);
        bool rejectedRenameTags = false;
        try { await RequestAndInspect(service, listener, loaded, [], evidence, (_, _, _) => { }, ["词表外标签"], AiSuggestionMode.Rename); }
        catch (InvalidDataException) { rejectedRenameTags = true; }
        Check(rejectedRenameTags, "rename mode rejects even tags that would otherwise be filtered");
        bool rejectedUnrequestedRename = false;
        try { await RequestAndInspect(service, listener, loaded, [], evidence, (_, _, _) => { }, responseNewName: "unrequested.png"); }
        catch (InvalidDataException) { rejectedUnrequestedRename = true; }
        Check(rejectedUnrequestedRename, "tag mode still rejects a provider that violates the null-only rename constraint");
        using (var ordinaryThinking = new AiSuggestionService(new(Model: "test-model", BaseUrl: $"http://127.0.0.1:{port}/v1", LocalFastMode: false, LocalMaxOutputTokens: 8192, LocalTimeoutSeconds: 300)))
        {
            var ordinaryClient = (HttpClient)typeof(AiSuggestionService).GetField("_client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ordinaryThinking)!;
            Check(ordinaryClient.Timeout == TimeSpan.FromSeconds(300), "five-minute timeout is configurable without a real timed wait");
            await RequestAndInspect(ordinaryThinking, listener, loaded, [], evidence, (_, _, _) => { }, expectFastMode: false, expectOutputTokens: 8192);
        }
        bool cutoffRejected = false;
        try { await RequestAndInspect(service, listener, loaded, [], evidence, (_, _, _) => { }, truncated: true); }
        catch (InvalidDataException ex) { cutoffRejected = ex.Message.Contains("token 上限"); }
        Check(cutoffRejected, "even valid-looking JSON at a provider length cutoff is not accepted as complete");
        foreach (bool nested in new[] { false, true })
        {
            const string diagnosis = "local provider diagnostic";
            var errorServer = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(context.Request.InputStream); await reader.ReadToEndAsync();
                context.Response.StatusCode = 400;
                string response = nested ? "{\"error\":{\"message\":\"local provider diagnostic\"}}" : "{\"error\":\"local provider diagnostic\"}";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response)); context.Response.Close();
            });
            bool diagnosed = false;
            try { await service.SuggestAsync(AiSuggestionMode.TagsAndGroup, loaded, [], evidence, CancellationToken.None); }
            catch (HttpRequestException ex) { diagnosed = ex.StatusCode == HttpStatusCode.BadRequest && ex.Message.Contains(diagnosis); }
            await errorServer;
            Check(diagnosed, "provider error retains actionable message for string and object formats");
        }
        using (var invalidDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            await CheckInvalidAsync(() => visualService.SuggestAsync(AiSuggestionMode.TagsAndGroup, loaded, [],
                [evidence[0] with { MediaKind = "video", ThumbnailDataUrl = jpegPrefix + Convert.ToBase64String(new byte[149_985]) }],
                invalidDeadline.Token), "JPEG URL over 200000 characters rejected before HTTP request");
        }
    }

    private static async Task CheckVocabularyCapacity(AiSuggestionService service, HttpListener listener, AiEvidence[] evidence)
    {
        var maximum = new AiVocabulary(Enumerable.Range(0, 20).Select(d =>
            new AiVocabularyDimension($"dimension{d}", Enumerable.Range(0, 100).Select(t => $"v{d:D2}-{t:D3}").ToArray())).ToArray(), "");
        var allTerms = maximum.Dimensions.SelectMany(d => d.Terms).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await RequestAndInspect(service, listener, maximum, ["common-extra"], evidence, (description, _, _) =>
        {
            var allowed = description.GetProperty("allowedTags").EnumerateArray().Select(t => t.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(allTerms.Count == 2000 && allTerms.IsSubsetOf(allowed) && allowed.Contains("common-extra"),
                "full local vocabularies retain every term and still include extra common tags");
            Check(description.GetProperty("vocabularyDimensions").EnumerateObject().All(d => d.Value.GetArrayLength() == 100),
                "every large vocabulary dimension is intact");
        });
        var merged = new AiVocabulary([new("Style", ["Painted", "Photo"]), new("sTYLE", ["painted", "Sketch"])], "");
        var common = Enumerable.Range(0, 700).Select(i => $"common{i:D3}").ToArray();
        await RequestAndInspect(service, listener, merged, common, evidence, (description, _, _) =>
        {
            var groups = description.GetProperty("vocabularyDimensions").EnumerateObject().ToArray();
            Check(groups.Length == 1 && groups[0].Value.GetArrayLength() == 3, "ASCII case variants merge dimensions and deduplicate terms");
            var allowed = description.GetProperty("allowedTags").EnumerateArray().Select(t => t.GetString()!).ToArray();
            Check(allowed.Length == 53 && allowed.Distinct(StringComparer.OrdinalIgnoreCase).Count() == allowed.Length &&
                new[] { "Painted", "Photo", "Sketch" }.All(t => allowed.Contains(t, StringComparer.OrdinalIgnoreCase)),
                "when common tags exceed the local job editor's limit, the vocabulary and 50 distinct extras are retained");
        });
        var flat = await RequestAndInspect(service, listener, merged, [], [evidence[0] with { MediaSummary = "sample" }],
            (_, _, _) => { }, ["#PAINTED", "Style：painted"]);
        Check(flat.Single().Tags.SequenceEqual(["Painted"]) && !flat.Single().NeedsReview,
            "legacy flat tags still normalize and deduplicate without triggering review");
    }

    private static async Task CheckDimensionSlots(AiSuggestionService service, HttpListener listener)
    {
        var vocabulary = new AiVocabulary([new("Style", ["Painted", "Photo"]), new("视频题材", ["MV"]),
            new("自定义补充", ["自有词"]), new("Subject", ["Cat"])], "");
        var evidence = new[]
        {
            new AiEvidence("image.png", "images", "", "sample image") { MediaKind = "image" },
            new AiEvidence("video.mp4", "videos", "", "sample video") { MediaKind = "video" }
        };
        object[] response =
        [
            new { id = "E2", reason = "video fixture", tagsByDimension = new Dictionary<string, string[]>
                { ["Style"] = [], ["视频题材"] = ["#mv"], ["自定义补充"] = [], ["Subject"] = ["cat"] },
                group = (string?)null, newName = (string?)null, needsReview = false },
            new { id = "E1", reason = "image fixture", tagsByDimension = new Dictionary<string, string[]>
                { ["Style"] = ["Style：#PAINTED", "painted", "Cat", "outside"], ["视频题材"] = ["MV"],
                    ["Subject"] = [], ["自定义补充"] = ["自有词"], ["补充常用标签"] = ["#Extra"] },
                group = (string?)null, newName = (string?)null, needsReview = false }
        ];
        var results = await RequestAndInspect(service, listener, vocabulary, ["extra", "CAT"], evidence,
            (_, system, _) => Check(system.Contains("Fill every required dimension") && system.Contains("tagsByDimension"),
                "local request prompts for observation before dimensional answers"),
            responseSuggestions: response, inspectItemSchema: items =>
            {
                var rules = items.GetProperty("anyOf").EnumerateArray().ToArray();
                Check(rules.Length == 2, "mixed batches separate image and video schema branches");
                for (int i = 0; i < rules.Length; i++)
                {
                    var properties = rules[i].GetProperty("properties");
                    Check(properties.EnumerateObject().Select(p => p.Name).SequenceEqual(["id", "reason", "tagsByDimension", "group", "newName", "needsReview"]),
                        "local schema emits the observation before tags");
                    Check(properties.GetProperty("id").GetProperty("enum").EnumerateArray().Select(id => id.GetString()).SequenceEqual([$"E{i + 1}"]),
                        "each schema branch is restricted to the right evidence ID");
                    var slots = properties.GetProperty("tagsByDimension");
                    var dimensions = slots.GetProperty("properties");
                    Check(!slots.GetProperty("additionalProperties").GetBoolean(), "arbitrary dimensions are not allowed by the schema");
                    Check(slots.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToHashSet()
                        .SetEquals(i == 0 ? new[] { "Style", "自定义补充", "Subject" } : ["Style", "自定义补充", "Subject", "视频题材"]) &&
                        dimensions.TryGetProperty("视频题材", out _) == (i == 1), "image skips video dimension and custom dimensions are required");
                    var style = dimensions.GetProperty("Style");
                    Check(style.GetProperty("maxItems").GetInt32() == 3 &&
                        style.GetProperty("items").GetProperty("enum").EnumerateArray().Select(t => t.GetString()).SequenceEqual(["Painted", "Photo"]) &&
                        dimensions.GetProperty("补充常用标签").GetProperty("items").GetProperty("enum").EnumerateArray().Select(t => t.GetString()).SequenceEqual(["extra"]),
                        "each slot uses its own candidate pool and extra common terms form an optional slot");
                }
            });
        Check(results[0].Tags.SequenceEqual(["Painted", "自有词", "extra"]) && results[0].NeedsReview,
            "image rejects video-only, cross-dimension and outside candidates while retaining valid terms for review");
        Check(results[1].Tags.SequenceEqual(["MV", "Cat"]) && !results[1].NeedsReview,
            "valid video slots accept empty arrays, preserve canonical terms and need no extra review");

        bool rejectedBothTagFormats = false;
        try
        {
            await RequestAndInspect(service, listener, vocabulary, [], [evidence[0]], (_, _, _) => { }, responseSuggestions:
            [new { id = "E1", reason = "conflicting fixture", tags = new[] { "Painted" }, tagsByDimension = new { Style = new[] { "Photo" } },
                group = (string?)null, newName = (string?)null, needsReview = false }]);
        }
        catch (InvalidDataException) { rejectedBothTagFormats = true; }
        Check(rejectedBothTagFormats, "one suggestion cannot mix legacy and dimensional tag formats");
    }

    private static async Task<IReadOnlyList<AiSuggestion>> RequestAndInspect(AiSuggestionService service, HttpListener listener, AiVocabulary vocabulary,
        IReadOnlyList<string> common, IReadOnlyList<AiEvidence> evidence, Action<JsonElement, string, JsonElement> inspect,
        string[]? responseTags = null, AiSuggestionMode mode = AiSuggestionMode.TagsAndGroup, string? responseNewName = null,
        bool expectFastMode = true, int expectOutputTokens = 4096, bool truncated = false, object[]? responseSuggestions = null,
        Action<JsonElement>? inspectItemSchema = null)
    {
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(context.Request.InputStream);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            Check(expectFastMode ? body.RootElement.GetProperty("reasoning_effort").GetString() == "none"
                : !body.RootElement.TryGetProperty("reasoning_effort", out _), "local fast mode is explicit and can preserve the model default when disabled");
            Check(body.RootElement.GetProperty("max_tokens").GetInt32() == expectOutputTokens, "total output cap is sent independently of thinking mode");
            if (body.RootElement.GetProperty("response_format").GetProperty("type").GetString() != "json_schema")
            {
                context.Response.StatusCode = 400;
                var rejection = Encoding.UTF8.GetBytes("{\"error\":\"response_format.type must be json_schema or text\"}");
                await context.Response.OutputStream.WriteAsync(rejection); context.Response.Close(); return;
            }
            var messages = body.RootElement.GetProperty("messages");
            var content = messages[1].GetProperty("content");
            using var payload = JsonDocument.Parse(content.ValueKind == JsonValueKind.String
                ? content.GetString()! : content[0].GetProperty("text").GetString()!);
            var session = payload.RootElement.GetProperty("sessionId").GetString();
            var constraints = body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
            Check(constraints.GetProperty("properties").GetProperty("sessionId").GetProperty("const").GetString() == session &&
                !constraints.GetProperty("additionalProperties").GetBoolean(), "local schema binds the session and forbids extra actions");
            var array = constraints.GetProperty("properties").GetProperty("suggestions");
            Check(array.GetProperty("minItems").GetInt32() == evidence.Count && array.GetProperty("maxItems").GetInt32() == evidence.Count,
                "local schema requests exactly one suggestion per evidence item");
            var itemSchema = array.GetProperty("items");
            var rules = itemSchema.TryGetProperty("anyOf", out var branches) ? branches.EnumerateArray().ToArray() : [itemSchema];
            foreach (var rule in rules)
            {
                var fields = rule.GetProperty("properties");
                Check(mode == AiSuggestionMode.Rename
                    ? fields.GetProperty("tags").GetProperty("maxItems").GetInt32() == 0 && fields.GetProperty("group").GetProperty("type").GetString() == "null"
                    : fields.GetProperty("newName").GetProperty("type").GetString() == "null", "local schema prevents operations outside the selected mode");
            }
            var answer = JsonSerializer.Serialize(new { sessionId = session, suggestions = responseSuggestions ?? [new { id = "E1",
                tags = responseTags ?? [], group = (string?)null, newName = responseNewName ?? (mode == AiSuggestionMode.Rename ? "renamed.png" : null), reason = "local fixture", needsReview = false }] });
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer }, finish_reason = truncated ? "length" : "stop" } } }));
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
            inspectItemSchema?.Invoke(itemSchema);
            inspect(payload.RootElement, messages[0].GetProperty("content").GetString()!, content);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await service.SuggestAsync(mode, vocabulary, common, evidence, deadline.Token); }
        finally { await server; }
    }

    private static async Task CheckInvalidAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (ArgumentException) { return; }
        throw new Exception("AI protocol: " + message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("AI protocol: " + message);
    }
    private static void CheckInvalid(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception("AI protocol: " + message);
    }
}
