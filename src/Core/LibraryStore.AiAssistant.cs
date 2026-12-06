using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string AiSchema = """
        CREATE TABLE IF NOT EXISTS ai_batches(
          id TEXT PRIMARY KEY,created TEXT NOT NULL,mode INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ai_batch_items(
          batch_id TEXT NOT NULL REFERENCES ai_batches(id) ON DELETE CASCADE,
          ordinal INTEGER NOT NULL, before_value TEXT NOT NULL, after_value TEXT NOT NULL, restored INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(batch_id,ordinal)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS ai_jobs(
          id TEXT PRIMARY KEY,created TEXT NOT NULL,mode INTEGER NOT NULL,visual INTEGER NOT NULL,
          total_count INTEGER NOT NULL,status TEXT NOT NULL,privacy_mode INTEGER NOT NULL DEFAULT 0,snapshot_json TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ai_job_items(
          job_id TEXT NOT NULL REFERENCES ai_jobs(id) ON DELETE CASCADE,ordinal INTEGER NOT NULL,
          path_key TEXT NOT NULL,full_path TEXT NOT NULL,file_stamp_json TEXT NOT NULL,state TEXT NOT NULL,
          tags_json TEXT,suggested_group TEXT,suggested_name TEXT,reason TEXT,needs_review INTEGER NOT NULL DEFAULT 0,
          error TEXT,updated TEXT NOT NULL,PRIMARY KEY(job_id,ordinal)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ai_job_items_state ON ai_job_items(job_id,state);
        CREATE INDEX IF NOT EXISTS ai_job_items_path ON ai_job_items(path_key);
        CREATE TABLE IF NOT EXISTS ai_batch_job_items(
          batch_id TEXT NOT NULL,ordinal INTEGER NOT NULL,job_id TEXT NOT NULL,job_ordinal INTEGER NOT NULL,
          PRIMARY KEY(batch_id,ordinal),
          FOREIGN KEY(batch_id,ordinal) REFERENCES ai_batch_items(batch_id,ordinal) ON DELETE CASCADE,
          FOREIGN KEY(job_id,job_ordinal) REFERENCES ai_job_items(job_id,ordinal) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ai_batch_job_items_job ON ai_batch_job_items(job_id,job_ordinal);
        CREATE TABLE IF NOT EXISTS ai_batch_created_groups(
          batch_id TEXT NOT NULL REFERENCES ai_batches(id) ON DELETE CASCADE,
          group_id TEXT NOT NULL REFERENCES file_groups(id) ON DELETE CASCADE,
          name TEXT NOT NULL,name_key TEXT NOT NULL,is_private INTEGER NOT NULL,touched INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(batch_id,group_id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ai_batch_created_groups_group ON ai_batch_created_groups(group_id);
        """;

    private sealed record AiFileState(FileStamp File, string Tags, string[] Groups);

    public IReadOnlyList<AiTarget> PrepareAiTargets(IReadOnlyList<FileItem> files, CancellationToken token = default)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        if (files.Any(file => IsIndexPathExcluded(file.FullPath)))
            throw new IOException("所选文件已从索引排除，请重新选择。");
        var map = files.DistinctBy(f => Key(f.FullPath)).ToDictionary(f => Key(f.FullPath));
        var prepared = PrepareRecycleBatch(map.Values, token);
        return prepared.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            var current = ReadAiState(db, tx, item.File);
            return new AiTarget(map[Key(item.File.Path)] with { Tags = current.Tags }, item, current.Groups);
        }).ToArray();
    }

    public IReadOnlyList<AiBatchSummary> GetAiBatches(bool privacyMode = false)
    {
        using var db = Open();
        using var command = Cmd(db, $"""
            SELECT b.id,b.created,b.mode,count(i.ordinal)
            FROM ai_batches b JOIN ai_batch_items i ON i.batch_id=b.id AND i.restored=0
            WHERE EXISTS(SELECT 1 FROM entries scope_file WHERE scope_file.full_path=json_extract(i.after_value,'$.File.Path')
                AND ({PrivacyScopeSql("scope_file.path_key")}))
            GROUP BY b.id ORDER BY b.created DESC,b.id LIMIT 100
            """, null, ("$priv", privacyMode));
        using var reader = command.ExecuteReader();
        var batches = new List<AiBatchSummary>();
        while (reader.Read()) batches.Add(new(reader.GetString(0), Time(reader.GetString(1)), (AiSuggestionMode)reader.GetInt32(2), reader.GetInt32(3)));
        return batches;
    }

    private sealed record AiBatchChunkResult(AiBatchSummary? Batch, int Applied, int Skipped);

    [SupportedOSPlatform("windows")]
    public async Task<AiBatchSummary> ApplyAiBatchAsync(AiSuggestionMode mode, IReadOnlyList<AiReviewedEdit> edits,
        CancellationToken cancellationToken = default) => (await ApplyAiBatchChunkAsync(mode, edits, cancellationToken).ConfigureAwait(false)).Batch
            ?? throw new ArgumentException("没有需要应用的变更。");

    [SupportedOSPlatform("windows")]
    private async Task<AiBatchChunkResult> ApplyAiBatchChunkAsync(AiSuggestionMode mode, IReadOnlyList<AiReviewedEdit> edits,
        CancellationToken cancellationToken, string? existingBatchId = null, string? jobId = null,
        IReadOnlyList<int>? jobOrdinals = null, bool? privacyMode = null)
    {
        if (edits.Count is < 1 or > 500 || edits.Select(e => Key(e.Target.File.FullPath)).Distinct().Count() != edits.Count
            || (jobId is not null && jobOrdinals?.Count != edits.Count))
            throw new ArgumentException("每组须为 1～500 个不同文件。");
        await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ShellFileOperations.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var db = Open();
                using var tx = db.BeginTransaction();
                var sources = ReadWriteSources(db, tx);
                var failover = new List<(FileStamp File, string Original)>();
                var destinationKeys = new HashSet<string>(StringComparer.Ordinal);
                var batchId = existingBatchId ?? Guid.NewGuid().ToString("N");
                var created = DateTime.UtcNow;
                bool header = false;
                void EnsureHeader()
                {
                    if (header) return;
                    using var insert = Cmd(db, "INSERT OR IGNORE INTO ai_batches VALUES($id,$created,$mode)", tx,
                        ("$id", batchId), ("$created", Stamp(created)), ("$mode", (int)mode));
                    insert.ExecuteNonQuery(); header = true;
                }
                var plans = new List<(AiReviewedEdit Edit, AiFileState Before, string? Destination, int? JobOrdinal, bool Private)>();
                var skipped = new List<int>();
                for (int index = 0; index < edits.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var edit = edits[index];
                    int? jobOrdinal = jobId is null ? null : jobOrdinals![index];
                    if (jobOrdinal is int selectedOrdinal)
                    {
                        using var pending = Cmd(db, "SELECT 1 FROM ai_job_items WHERE job_id=$id AND ordinal=$ordinal AND state='Completed'", tx,
                            ("$id", jobId), ("$ordinal", selectedOrdinal));
                        if (pending.ExecuteScalar() is null) throw new IOException("建议状态已变化，请刷新后重试。");
                    }
                    var selected = edit.Target.WriteItem.File;
                    bool scope = privacyMode ?? IsPathInPrivacyScope(db, tx, selected.Path, true);
                    if (!IsPathInPrivacyScope(db, tx, selected.Path, scope)) throw new IOException("文件已离开当前隐私范围。");
                    if (selected.Identity.Length == 0 || SafePath.Capture(selected.Path) != selected)
                        throw new IOException($"文件身份已变化：{Path.GetFileName(selected.Path)}");
                    ValidateIndexedFile(db, tx, selected);
                    var before = ReadAiState(db, tx, selected);
                    if (before.Tags != edit.Target.File.Tags || !before.Groups.SequenceEqual(edit.Target.GroupIds))
                        throw new IOException($"标签或分组已变化：{Path.GetFileName(selected.Path)}");
                    string? target = null;
                    if (mode == AiSuggestionMode.Rename)
                    {
                        var name = ValidateFileName(edit.NewName);
                        if (!string.Equals(Path.GetExtension(selected.Path), Path.GetExtension(name), StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException("重命名必须保留原扩展名。");
                        target = Path.Combine(Path.GetDirectoryName(selected.Path)!, name);
                        if (Key(target) == Key(selected.Path)) { if (jobOrdinal is int n) skipped.Add(n); continue; }
                        if (!destinationKeys.Add(Key(target))) throw new IOException("建议中存在重复的目标文件名。");
                        ValidateFileWrite(db, tx, sources, edit.Target.WriteItem, ShellWriteMode.Move, target);
                    }
                    plans.Add((edit, before, target, jobOrdinal, scope));
                }
                using var maxOrdinal = Cmd(db, "SELECT COALESCE(MAX(ordinal),0) FROM ai_batch_items WHERE batch_id=$id", tx, ("$id",batchId));
                int ordinal = Convert.ToInt32(maxOrdinal.ExecuteScalar()), firstOrdinal = ordinal;
                var changed = new List<int>();
                try
                {
                    foreach (var plan in plans)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var before = plan.Before;
                        AiFileState after;
                        if (plan.Destination is { } target)
                        {
                            EnsureHeader();
                            var receipt = ShellFileOperations.Execute(new(ShellWriteMode.Move, before.File, target), cancellationToken);
                            var moved = InspectRename(before.File, target, receipt);
                            if (moved is not null) failover.Add((moved, before.File.Path));
                            if (receipt.Status != FileWriteStatus.Succeeded || moved is null)
                                throw new IOException(receipt.Message ?? "重命名未确认成功。");
                            IndexTransfer(db, tx, sources, before.File, target, true);
                            after = ReadAiState(db, tx, moved);
                        }
                        else
                        {
                            var additions = plan.Edit.Tags.Select(tag => tag.Trim()).ToArray();
                            if (additions.Length > 24 || additions.Any(tag => tag.Length is < 1 or > 80 ||
                                SplitTags(tag) is not [var parsed] || parsed != tag || tag.Any(char.IsControl)))
                                throw new ArgumentException("建议标签格式无效。");
                            var previous = SplitTags(before.Tags);
                            var extra = additions.Except(previous, StringComparer.OrdinalIgnoreCase).ToArray();
                            string tags = extra.Length == 0 ? before.Tags : string.Join(", ", previous.Concat(extra));
                            if (tags.Length > 1000) throw new ArgumentException("标签最多 1000 个字符。");
                            string key = Key(before.File.Path);
                            if (extra.Length > 0) { EnsureHeader(); WriteTags(db, tx, key, tags); }
                            if (!string.IsNullOrWhiteSpace(plan.Edit.Group))
                            {
                                var name = ValidateName(plan.Edit.Group);
                                var normalized = SearchLanguage.Normalize(name);
                                string? group;
                                using (var find = Cmd(db, "SELECT id FROM file_groups WHERE name_key=$key", tx, ("$key", normalized))) group = find.ExecuteScalar() as string;
                                if (group is null)
                                {
                                    EnsureHeader(); group = Guid.NewGuid().ToString("N");
                                    using var insert = Cmd(db, "INSERT INTO file_groups(id,name,name_key,is_private) VALUES($id,$name,$key,$priv)", tx,
                                        ("$id",group),("$name",name),("$key",normalized),("$priv",plan.Private));
                                    insert.ExecuteNonQuery();
                                    using var own = Cmd(db, "INSERT INTO ai_batch_created_groups(batch_id,group_id,name,name_key,is_private) VALUES($batch,$group,$name,$key,$priv)", tx,
                                        ("$batch",batchId),("$group",group),("$name",name),("$key",normalized),("$priv",plan.Private));
                                    own.ExecuteNonQuery();
                                }
                                else if (!IsAiGroupVisible(db, tx, group, plan.Private))
                                    throw new IOException("该分组名称在当前空间不可用，请选择其他名称。");
                                if (!before.Groups.Contains(group, StringComparer.Ordinal))
                                {
                                    EnsureHeader(); TouchAiCreatedGroup(db,tx,group,batchId);
                                    using var add = Cmd(db, "INSERT OR IGNORE INTO group_members VALUES($group,$key,$path)", tx,
                                        ("$group",group),("$key",key),("$path",before.File.Path)); add.ExecuteNonQuery();
                                }
                            }
                            after = ReadAiState(db,tx,before.File);
                        }
                        if (before.File == after.File && before.Tags == after.Tags && before.Groups.SequenceEqual(after.Groups))
                        { if (plan.JobOrdinal is int n) skipped.Add(n); continue; }
                        EnsureHeader();
                        using var item = Cmd(db, "INSERT INTO ai_batch_items(batch_id,ordinal,before_value,after_value) VALUES($batch,$ordinal,$before,$after)", tx,
                            ("$batch",batchId),("$ordinal",++ordinal),("$before",JsonSerializer.Serialize(before)),("$after",JsonSerializer.Serialize(after)));
                        item.ExecuteNonQuery();
                        if (plan.JobOrdinal is int jobOrdinal)
                        {
                            changed.Add(jobOrdinal);
                            using var link = Cmd(db, "INSERT INTO ai_batch_job_items VALUES($batch,$ordinal,$job,$item)",tx,
                                ("$batch",batchId),("$ordinal",ordinal),("$job",jobId),("$item",jobOrdinal)); link.ExecuteNonQuery();
                        }
                    }
                    if (ordinal == firstOrdinal && jobId is null) throw new ArgumentException("没有需要应用的变更。");
                    if (jobId is not null)
                    {
                        using var mark = Cmd(db, "UPDATE ai_job_items SET state=$state,error=$error,updated=$now WHERE job_id=$id AND ordinal=$ordinal AND state IN ('Completed','Skipped')",tx,
                            ("$id",jobId),("$ordinal",0),("$state","Applied"),("$error",null),("$now",Stamp(DateTime.UtcNow)));
                        foreach (int n in changed) { mark.Parameters["$ordinal"].Value=n; mark.ExecuteNonQuery(); }
                        mark.Parameters["$state"].Value="Skipped"; mark.Parameters["$error"].Value="无需应用，当前文件已包含建议内容。";
                        foreach (int n in skipped) { mark.Parameters["$ordinal"].Value=n; mark.ExecuteNonQuery(); }
                    }
                    tx.Commit();
                    return new AiBatchChunkResult(header ? new(batchId,created,mode,ordinal) : null,ordinal-firstOrdinal,skipped.Count);
                }
                catch (Exception ex) when (failover.Count > 0) { RecoverRenames(failover,ex); throw; }
            }).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    [SupportedOSPlatform("windows")]
    public async Task<AiUndoResult> UndoAiBatchAsync(string batchId, CancellationToken cancellationToken = default, bool? privacyMode = null)
    {
        await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ShellFileOperations.RunAsync(() =>
            {
                using var db = Open();
                using var tx = db.BeginTransaction();
                var pending = new List<(int Ordinal, AiFileState Before, AiFileState After)>();
                using (var query = Cmd(db, """
                    SELECT ordinal,before_value,after_value FROM ai_batch_items WHERE batch_id=$id AND restored=0 ORDER BY ordinal
                    """, tx, ("$id", batchId)))
                using (var reader = query.ExecuteReader())
                    while (reader.Read()) pending.Add((reader.GetInt32(0),
                        JsonSerializer.Deserialize<AiFileState>(reader.GetString(1))!, JsonSerializer.Deserialize<AiFileState>(reader.GetString(2))!));
                var sources = ReadWriteSources(db, tx);
                var conflicts = new List<string>();
                var reversed = new List<(FileStamp File, string Original)>();
                int restored = 0;
                try
                {
                    foreach (var operation in pending)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (ordinal, before, after) = operation;
                        var key = Key(after.File.Path);
                        if (privacyMode is bool scope && !IsPathInPrivacyScope(db, tx, after.File.Path, scope)) continue;
                        bool rename = before.File.Path != after.File.Path;
                        var current = ReadAiState(db, tx, after.File);
                        try
                        {
                            if (SafePath.Capture(after.File.Path) != after.File)
                                throw new IOException("文件已移动或修改。");
                            ValidateIndexedFile(db, tx, after.File);
                            if (current.Tags != after.Tags || !current.Groups.SequenceEqual(after.Groups))
                                throw new IOException("标签或分组已另行编辑。");
                            if (rename)
                            {
                                var review = new FileWriteItem(after.File, AssociatedSources(db, tx, sources, after.File.Path));
                                ValidateFileWrite(db, tx, sources, review, ShellWriteMode.Move, before.File.Path);
                            }
                            else if (before.Groups.Except(after.Groups).Any())
                                throw new IOException("已找不到原分组。");
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            conflicts.Add($"{Path.GetFileName(after.File.Path)}，{ex.Message}");
                            continue;
                        }
                        if (rename)
                        {
                            var receipt = ShellFileOperations.Execute(new(ShellWriteMode.Move, after.File, before.File.Path), cancellationToken);
                            var moved = InspectRename(after.File, before.File.Path, receipt);
                            if (moved is not null) reversed.Add((moved, after.File.Path));
                            if (receipt.Status != FileWriteStatus.Succeeded || moved is null)
                            {
                                if (moved is not null || receipt.Status == FileWriteStatus.Unconfirmed)
                                    throw new IOException(receipt.Message ?? "撤销时的文件位置未能核对。");
                                conflicts.Add($"{Path.GetFileName(after.File.Path)}，{receipt.Message ?? "Windows 未完成恢复。"}");
                                continue;
                            }
                            IndexTransfer(db, tx, sources, after.File, before.File.Path, true);
                        }
                        else
                        {
                            if (before.Tags != after.Tags) WriteTags(db, tx, key, before.Tags);
                            foreach (var added in after.Groups.Except(before.Groups))
                            {
                                TouchAiCreatedGroup(db,tx,added,batchId);
                                using var delete = Cmd(db, "DELETE FROM group_members WHERE group_id=$group AND path_key=$key", tx,
                                    ("$group", added), ("$key", key));
                                delete.ExecuteNonQuery();
                            }
                        }
                        using var mark = Cmd(db, "UPDATE ai_batch_items SET restored=1 WHERE batch_id=$id AND ordinal=$ordinal",
                            tx, ("$id", batchId), ("$ordinal", ordinal));
                        mark.ExecuteNonQuery();
                        using var jobMark = Cmd(db, """
                            UPDATE ai_job_items SET state='Skipped',error='建议已撤销，重新加入队列可再次分析。',updated=$now
                            WHERE state='Applied' AND (job_id,ordinal) IN
                              (SELECT job_id,job_ordinal FROM ai_batch_job_items WHERE batch_id=$batch AND ordinal=$ordinal)
                            """,tx,("$now",Stamp(DateTime.UtcNow)),("$batch",batchId),("$ordinal",ordinal));
                        jobMark.ExecuteNonQuery();
                        restored++;
                    }
                    using (var clean = Cmd(db,"""
                        DELETE FROM file_groups WHERE id IN (
                          SELECT o.group_id FROM ai_batch_created_groups o JOIN file_groups g ON g.id=o.group_id
                          WHERE o.batch_id=$batch AND o.touched=0 AND o.name=g.name AND o.name_key=g.name_key AND o.is_private=g.is_private
                            AND NOT EXISTS(SELECT 1 FROM group_members m WHERE m.group_id=g.id))
                        """,tx,("$batch",batchId))) clean.ExecuteNonQuery();
                    tx.Commit();
                    return new AiUndoResult(restored, conflicts);
                }
                catch (Exception ex) when (reversed.Count > 0)
                {
                    RecoverRenames(reversed, ex);
                    throw;
                }
            }).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    private static AiFileState ReadAiState(SqliteConnection db, SqliteTransaction tx, FileStamp file)
    {
        var key = Key(file.Path);
        using var tags = Cmd(db, "SELECT tags FROM file_tags WHERE path_key=$key", tx, ("$key", key));
        using var groups = Cmd(db, "SELECT group_id FROM group_members WHERE path_key=$key ORDER BY group_id", tx, ("$key", key));
        var values = new List<string>();
        using (var reader = groups.ExecuteReader())
            while (reader.Read()) values.Add(reader.GetString(0));
        return new(file, tags.ExecuteScalar() as string ?? "", values.ToArray());
    }

    private static bool IsAiGroupVisible(SqliteConnection db, SqliteTransaction tx, string group, bool privacyMode)
    {
        using var query = Cmd(db,$"""
            SELECT 1 FROM file_groups g WHERE id=$id AND (
              EXISTS(SELECT 1 FROM group_members m WHERE m.group_id=g.id AND ({PrivacyScopeSql("m.path_key")}))
              OR (g.is_private=$priv AND NOT EXISTS(SELECT 1 FROM group_members m JOIN entries e ON e.path_key=m.path_key WHERE m.group_id=g.id)))
            """,tx,("$id",group),("$priv",privacyMode));
        return query.ExecuteScalar() is not null;
    }

    private static void TouchAiCreatedGroup(SqliteConnection db, SqliteTransaction? tx, string id, string? ownerBatch = null)
    {
        using var touch = Cmd(db,"UPDATE ai_batch_created_groups SET touched=1 WHERE group_id=$id AND ($owner IS NULL OR batch_id<>$owner)",tx,
            ("$id",id),("$owner",ownerBatch)); touch.ExecuteNonQuery();
    }

    private static string ValidateFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name != name.Trim() || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            throw new ArgumentException("建议名称含无效字符，或超出长度限制。");
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])))
            throw new ArgumentException("建议名称是 Windows 保留名称。");
        return name;
    }

    [SupportedOSPlatform("windows")]
    private static FileStamp? InspectRename(FileStamp previous, string target, FileWriteResult receipt)
    {
        string actual = receipt.NewPath ?? target;
        if (SafePath.IsMissing(previous.Path) && !SafePath.IsMissing(actual))
        {
            var moved = SafePath.Capture(actual);
            if (moved == (previous with { Path = actual })) return moved;
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static void RecoverRenames(IEnumerable<(FileStamp File, string Original)> moved, Exception cause)
    {
        var unrecovered = new List<string>();
        foreach (var (file, original) in moved.Reverse())
        {
            var undo = ShellFileOperations.Execute(new(ShellWriteMode.Move, file, original), CancellationToken.None);
            if (undo.Status != FileWriteStatus.Succeeded) unrecovered.Add(Path.GetFileName(file.Path));
        }
        if (unrecovered.Count > 0)
            throw new IOException($"操作中断，以下文件需核对位置后恢复：{string.Join("、", unrecovered)}。{cause.Message}", cause);
    }
}
