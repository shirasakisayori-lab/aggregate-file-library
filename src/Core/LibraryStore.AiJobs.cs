using System.Text.Json;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private static void RelinkAiJobPath(Microsoft.Data.Sqlite.SqliteConnection db,Microsoft.Data.Sqlite.SqliteTransaction tx,string oldPath,string newPath)
    {
        using var update=Cmd(db,"""
            UPDATE ai_job_items SET path_key=$next,full_path=$path,
              error=CASE WHEN state IN ('Pending','Completed') THEN '文件位置已变化，请重新加入队列。' ELSE error END,
              state=CASE WHEN state IN ('Pending','Completed') THEN 'Skipped' ELSE state END,
              updated=$now WHERE path_key=$old
            """,tx,("$next",Key(newPath)),("$path",newPath),("$old",Key(oldPath)),("$now",Stamp(DateTime.UtcNow)));
        update.ExecuteNonQuery();
    }
    public AiJobRunner AiJobs { get; }

    public AiJobSummary CreateAiJob(IReadOnlyList<FileItem> files, AiSuggestionMode mode, AiServiceOptions options,
        AiVocabulary vocabulary, IReadOnlyList<string> commonTags, bool privacyMode = false, CancellationToken token = default)
    {
        if (files.Count is < 1 or > 50_000 || !Enum.IsDefined(mode)) throw new ArgumentException("队列须包含 1～50,000 个文件。");
        AiSuggestionService.ValidateOptions(options, true);
        if (!options.Enabled) throw new ArgumentException("请先启用 AI 建议。");
        AiVocabularyStore.Validate(vocabulary);
        var targets = PrepareAiTargets(files, token);
        string id = Guid.NewGuid().ToString("N");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using (var job = Cmd(db, """
            INSERT INTO ai_jobs(id,created,mode,visual,total_count,status,privacy_mode,snapshot_json)
            VALUES($id,$created,$mode,$visual,$count,'Paused',$priv,$snapshot)
            """, tx, ("$id", id), ("$created", Stamp(DateTime.UtcNow)), ("$mode", (int)mode),
            ("$visual", options.Visual), ("$count", targets.Count), ("$priv", privacyMode),
            ("$snapshot", JsonSerializer.Serialize(new AiJobSnapshot(options, vocabulary, commonTags.ToArray(), PrivacyFingerprint()))))) job.ExecuteNonQuery();
        using var insert = Cmd(db, """
            INSERT INTO ai_job_items(job_id,ordinal,path_key,full_path,file_stamp_json,state,updated)
            VALUES($job,$ordinal,$key,$path,$target,'Pending',$updated)
            """, tx, ("$job", id), ("$ordinal", 0), ("$key", ""), ("$path", ""), ("$target", ""), ("$updated", Stamp(DateTime.UtcNow)));
        int ordinal = 0;
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (!IsPathInPrivacyScope(db, tx, target.File.FullPath, privacyMode))
                throw new IOException("所选文件的隐私范围已变化，请重新选择。");
            insert.Parameters["$ordinal"].Value = ++ordinal;
            insert.Parameters["$key"].Value = Key(target.File.FullPath);
            insert.Parameters["$path"].Value = target.File.FullPath;
            insert.Parameters["$target"].Value = JsonSerializer.Serialize(target);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return GetAiJob(id, privacyMode)!;
    }

    public IReadOnlyList<AiJobSummary> GetAiJobs(bool privacyMode = false)
    {
        using var db = Open();
        using var query = Cmd(db, "SELECT id FROM ai_jobs WHERE privacy_mode=$priv ORDER BY created DESC LIMIT 100", null, ("$priv", privacyMode));
        var ids = new List<string>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) ids.Add(reader.GetString(0));
        return ids.Select(id => GetAiJob(id, privacyMode)).OfType<AiJobSummary>().ToArray();
    }

    public AiJobSummary? GetAiJob(string id, bool privacyMode = false)
    {
        using var db = Open();
        using var query = Cmd(db, $"""
            SELECT j.id,j.created,j.mode,j.visual,j.privacy_mode,j.status,count(i.ordinal),
              sum(i.state='Pending'),sum(i.state='Completed'),sum(i.state='Failed'),sum(i.state='Applied'),sum(i.state='Skipped')
            FROM ai_jobs j JOIN ai_job_items i ON i.job_id=j.id
            WHERE j.id=$id AND j.privacy_mode=$priv AND ({PrivacyScopeSql("i.path_key")}) GROUP BY j.id
            """, null, ("$id", id), ("$priv", privacyMode));
        using var r = query.ExecuteReader();
        return !r.Read() ? null : new(r.GetString(0), Time(r.GetString(1)), (AiSuggestionMode)r.GetInt32(2), r.GetBoolean(3),
            r.GetBoolean(4), r.GetInt32(6), r.GetString(5), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11));
    }

    public AiJobSnapshot GetAiJobSnapshot(string id, bool privacyMode = false)
    {
        using var db = Open();
        using var query = Cmd(db, "SELECT snapshot_json FROM ai_jobs WHERE id=$id AND privacy_mode=$priv", null,
            ("$id", id), ("$priv", privacyMode));
        var snapshot = JsonSerializer.Deserialize<AiJobSnapshot>(query.ExecuteScalar() as string ?? throw new ArgumentException("任务不存在或不属于当前空间。"))!;
        if (snapshot.PrivacyFingerprint == PrivacyFingerprint()) return snapshot;
        // Redact historical source-derived tags after scope changes; configured vocabulary remains the user's explicit dictionary.
        var visible = GetCommonTags(500, privacyMode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return snapshot with { CommonTags = snapshot.CommonTags.Where(visible.Contains).ToArray() };
    }

    public IReadOnlyList<AiJobItem> GetAiJobItems(string id, bool privacyMode = false, string? state = null,
        int? ordinal = null, int limit = 50_000)
    {
        using var db = Open();
        using var query = Cmd(db, $"""
            SELECT i.job_id,i.ordinal,i.file_stamp_json,i.state,i.tags_json,i.suggested_group,i.suggested_name,
              i.reason,i.needs_review,i.error,i.updated
            FROM ai_job_items i JOIN ai_jobs j ON j.id=i.job_id
            WHERE j.id=$id AND j.privacy_mode=$priv AND ($state IS NULL OR i.state=$state)
              AND ($ordinal IS NULL OR i.ordinal=$ordinal) AND ({PrivacyScopeSql("i.path_key")}) ORDER BY i.ordinal LIMIT $limit
            """, null, ("$id", id), ("$priv", privacyMode), ("$state", state), ("$ordinal", ordinal), ("$limit", Math.Clamp(limit, 1, 50_000)));
        using var r = query.ExecuteReader();
        var items = new List<AiJobItem>();
        while (r.Read())
        {
            var target = JsonSerializer.Deserialize<AiTarget>(r.GetString(2))!;
            target = target with { File = target.File with { IsPrivate = privacyMode } };
            items.Add(new(r.GetString(0), r.GetInt32(1), target,
                r.GetString(3), r.IsDBNull(4) ? [] : JsonSerializer.Deserialize<string[]>(r.GetString(4))!,
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? "" : r.GetString(7),
                r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetString(9), Time(r.GetString(10))));
        }
        return items;
    }

    public bool DeleteAiJob(string id, bool privacyMode = false)
    {
        using var db = Open();
        using var delete = Cmd(db, $"""
            DELETE FROM ai_jobs WHERE id=$id AND privacy_mode=$priv AND status<>'Running'
              AND EXISTS(SELECT 1 FROM ai_job_items i
                WHERE i.job_id=ai_jobs.id AND ({PrivacyScopeSql("i.path_key")}))
            """, null, ("$id", id), ("$priv", privacyMode));
        if (delete.ExecuteNonQuery() == 0) return false;
        AiJobs.PublishState();
        return true;
    }

    internal bool SetAiJobStatus(string id, string status)
    {
        using var db = Open();
        using var command = Cmd(db, "UPDATE ai_jobs SET status=$status WHERE id=$id", null, ("$status", status), ("$id", id));
        return command.ExecuteNonQuery() != 0;
    }

    public int RetryFailedAiJobItems(string id, bool privacyMode = false)
    {
        if (AiJobs.IsRunning) throw new InvalidOperationException("请先暂停当前任务。");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var retry = Cmd(db, $"""
            UPDATE ai_job_items SET state='Pending',error=NULL,updated=$now WHERE job_id=$id AND state='Failed'
              AND EXISTS(SELECT 1 FROM ai_jobs WHERE id=$id AND privacy_mode=$priv AND status<>'Running')
              AND ({PrivacyScopeSql("ai_job_items.path_key")})
            """, tx, ("$id", id), ("$priv", privacyMode), ("$now", Stamp(DateTime.UtcNow)));
        int count = retry.ExecuteNonQuery();
        if (count > 0)
        {
            using var pause = Cmd(db, "UPDATE ai_jobs SET status='Paused' WHERE id=$id", tx, ("$id", id));
            pause.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    public void ValidateAiJobTarget(AiJobItem item, bool privacyMode)
    {
        var selected = item.Target.WriteItem.File;
        if (IsIndexPathExcluded(selected.Path)) throw new IOException("此文件已从索引排除。");
        if (selected.Identity.Length == 0 || SafePath.Capture(selected.Path) != selected) throw new IOException("文件身份或内容已变化，请重新加入队列。");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        if (!IsPathInPrivacyScope(db, tx, selected.Path, privacyMode)) throw new IOException("文件已离开当前隐私范围。");
        ValidateIndexedFile(db, tx, selected);
        var state = ReadAiState(db, tx, selected);
        if (state.Tags != item.Target.File.Tags || !state.Groups.SequenceEqual(item.Target.GroupIds)) throw new IOException("文件标签或分组已变化，请重新加入队列。");
    }

    internal void CompleteAiJobItem(AiJobItem item, AiSuggestion? suggestion, string? error, bool privacyMode)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        if (!IsPathInPrivacyScope(db, tx, item.Target.File.FullPath, privacyMode)) return;
        using var update = Cmd(db, """
            UPDATE ai_job_items SET state=$state,tags_json=$tags,suggested_group=$group,suggested_name=$name,
              reason=$reason,needs_review=$review,error=$error,updated=$now
            WHERE job_id=$id AND ordinal=$ordinal AND state='Pending'
            """, tx, ("$state", error is null ? "Completed" : "Failed"), ("$tags", suggestion is null ? null : JsonSerializer.Serialize(suggestion.Tags)),
            ("$group", suggestion?.Group), ("$name", suggestion?.NewName), ("$reason", suggestion?.Reason), ("$review", suggestion?.NeedsReview ?? true),
            ("$error", error), ("$now", Stamp(DateTime.UtcNow)), ("$id", item.JobId), ("$ordinal", item.Ordinal));
        update.ExecuteNonQuery(); tx.Commit();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<AiJobApplyResult> ApplyAiJobItemsAsync(string id, IReadOnlyCollection<int> ordinals, bool privacyMode = false,
        CancellationToken token = default)
    {
        var job = GetAiJob(id, privacyMode) ?? throw new ArgumentException("任务不属于当前空间。");
        if (AiJobs.IsRunning) throw new InvalidOperationException("请先暂停任务后再应用。");
        var selected = ordinals.ToHashSet();
        var items = GetAiJobItems(id, privacyMode, "Completed").Where(item => selected.Contains(item.Ordinal)).ToArray();
        var conflicts = new List<string>(); string? batchId = null; int applied = 0, skipped = 0;
        foreach (var chunk in items.Chunk(200))
        {
            if (token.IsCancellationRequested) return new(batchId, applied, conflicts, true, skipped);
            var valid = new List<AiJobItem>();
            foreach (var item in chunk)
            {
                try { ValidateAiJobTarget(item, privacyMode); valid.Add(item); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { conflicts.Add($"{item.Target.File.Name}：{ex.Message}"); }
            }
            if (valid.Count == 0) continue;
            try
            {
                var batch = await ApplyAiBatchChunkAsync(job.Mode, valid.Select(item => new AiReviewedEdit(item.Target,
                    item.Tags, item.SuggestedGroup, item.SuggestedName)).ToArray(), token, batchId, id, valid.Select(item => item.Ordinal).ToArray(), privacyMode).ConfigureAwait(false);
                batchId = batch.Batch?.Id ?? batchId; applied += batch.Applied; skipped += batch.Skipped;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(batchId, applied, conflicts, true, skipped); }
            catch (Exception ex) { conflicts.Add($"本组 {valid.Count} 项未应用：{ex.Message}"); }
        }
        return new(batchId, applied, conflicts, Skipped: skipped);
    }
}
