using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string FoobarDeliverySchema = """
        CREATE TABLE IF NOT EXISTS foobar_connection (
            id INTEGER PRIMARY KEY CHECK(id=1), file_path TEXT NOT NULL,
            receiver_id TEXT NOT NULL, playlist_id TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS foobar_deliveries (
            batch_id TEXT PRIMARY KEY, file_path TEXT NOT NULL, receiver_id TEXT NOT NULL, playlist_id TEXT NOT NULL,
            created TEXT NOT NULL, item_count INTEGER NOT NULL, state INTEGER NOT NULL DEFAULT 0,
            appended INTEGER NOT NULL DEFAULT 0, already_present INTEGER NOT NULL DEFAULT 0, detail TEXT NOT NULL DEFAULT '',privacy_mode INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS foobar_delivery_items (
            batch_id TEXT NOT NULL REFERENCES foobar_deliveries(batch_id), position INTEGER NOT NULL,
            inbox_id INTEGER NOT NULL, path_key TEXT NOT NULL, identity TEXT NOT NULL,
            PRIMARY KEY(batch_id,position));
        CREATE INDEX IF NOT EXISTS foobar_delivery_items_inbox ON foobar_delivery_items(inbox_id);
        CREATE INDEX IF NOT EXISTS foobar_delivery_items_path ON foobar_delivery_items(path_key);
        CREATE INDEX IF NOT EXISTS foobar_delivery_items_identity ON foobar_delivery_items(identity);
        """;

    private const string FoobarProtocol = "AFL-FOOBAR-1";
    private const int MaxFoobarRequestBytes = 256 * 1024;
    private static readonly UTF8Encoding FoobarUtf8 = new(false, true);
    private static readonly TimeSpan FoobarReceiptWait = TimeSpan.FromSeconds(15);

    public FoobarConnection? GetFoobarConnection()
    {
        using var db = Open();
        using var command = Cmd(db, "SELECT file_path,receiver_id,playlist_id FROM foobar_connection WHERE id=1");
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    public FoobarConnection SetFoobarConnection(string filePath)
    {
        var connection = ReadFoobarEndpoint(filePath);
        using var db = Open();
        using var command = Cmd(db, """
            INSERT INTO foobar_connection(id,file_path,receiver_id,playlist_id) VALUES(1,$path,$receiver,$playlist)
            ON CONFLICT(id) DO UPDATE SET file_path=excluded.file_path,receiver_id=excluded.receiver_id,playlist_id=excluded.playlist_id
            """, null, ("$path",connection.FilePath), ("$receiver",connection.ReceiverId), ("$playlist",connection.PlaylistId));
        command.ExecuteNonQuery();
        return connection;
    }

    public FoobarDeliveryReceipt QueueFoobarDelivery(IReadOnlyList<long> inboxIds, bool privacyMode = false)
    {
        if (inboxIds.Count is 0 or > MaxFoobarBatchSize || inboxIds.Distinct().Count() != inboxIds.Count)
            throw new InvalidOperationException($"请选择 1–{MaxFoobarBatchSize} 个不同的就绪音频。");
        var connection = GetFoobarConnection() ?? throw new InvalidOperationException("请先选择 foobar2000 的连接文件。");
        var endpoint = ReadFoobarEndpoint(connection.FilePath);
        if (endpoint != connection) throw new InvalidOperationException("foobar2000 的目标绑定已变更。请核对后重新选择连接文件。");
        _ = RefreshFoobarDeliveries();

        var files = GetAudioInboxFiles(inboxIds, privacyMode);
        if (files.Count != inboxIds.Count)
            throw new InvalidOperationException("部分文件已变化或未就绪，请重新检查。此次未发送。");
        var stamps = files.Select(file =>
        {
            var stamp = SafePath.Capture(file.FullPath);
            if (stamp.Size != file.Size || stamp.ModifiedUtc != file.ModifiedUtc)
                throw new IOException("文件内容已变化。此次未发送。");
            return stamp;
        }).ToArray();
        var id = Guid.NewGuid().ToString("D");
        var now = DateTime.UtcNow;
        var packet = new StringBuilder();
        packet.Append(FoobarProtocol).Append('\n').Append(id).Append('\n')
            .Append(connection.ReceiverId).Append('\n').Append(connection.PlaylistId).Append('\n')
            .Append(stamps.Length.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var stamp in stamps)
        {
            if (!IsFoobarLocalPath(stamp.Path) || stamp.Path.IndexOfAny(['\r', '\n', '\t']) >= 0)
                throw new IOException("后台投递仅接受本机音频文件路径。");
            packet.Append(stamp.Size.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(stamp.ModifiedUtc.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(stamp.Identity).Append('\t').Append(stamp.Path).Append('\n');
        }
        var bytes = FoobarUtf8.GetBytes(packet.ToString());
        if (bytes.Length > MaxFoobarRequestBytes) throw new IOException("本批路径过长，请分批发送。");
        var requestDirectory = Path.Combine(Path.GetDirectoryName(connection.FilePath)!, "requests");
        SafePath.EnsureNoReparsePoints(requestDirectory);

        using var db = Open();
        using (var tx = db.BeginTransaction())
        {
            using var conflict = Cmd(db, """
                SELECT EXISTS(SELECT 1 FROM foobar_delivery_items i JOIN foobar_deliveries d ON d.batch_id=i.batch_id
                    WHERE (i.inbox_id=$inbox OR i.path_key=$path OR i.identity=$identity) AND d.state<>$rejected
                    AND d.receiver_id=$receiver AND d.playlist_id=$playlist)
                """, tx, ("$inbox",0L), ("$path",""), ("$identity",""), ("$rejected",(int)FoobarDeliveryState.Rejected),
                ("$receiver",connection.ReceiverId), ("$playlist",connection.PlaylistId));
            using var items = Cmd(db, """
                INSERT INTO foobar_delivery_items(batch_id,position,inbox_id,path_key,identity)
                VALUES ($id,$position,$inbox,$path,$identity)
                """, tx, ("$id",id), ("$position",0), ("$inbox",0L), ("$path",""), ("$identity",""));
            using var batch = Cmd(db, """
                INSERT INTO foobar_deliveries(batch_id,file_path,receiver_id,playlist_id,created,item_count,privacy_mode)
                VALUES($id,$file,$receiver,$playlist,$created,$count,$priv)
                """, tx, ("$id",id), ("$file",connection.FilePath), ("$receiver",connection.ReceiverId),
                ("$playlist",connection.PlaylistId), ("$created",Stamp(now)), ("$count",inboxIds.Count), ("$priv",privacyMode));
            batch.ExecuteNonQuery();
            for (int i = 0; i < inboxIds.Count; i++)
            {
                var stamp = stamps[i];
                var path = Key(stamp.Path);
                conflict.Parameters["$inbox"].Value = inboxIds[i];
                conflict.Parameters["$path"].Value = path;
                conflict.Parameters["$identity"].Value = stamp.Identity;
                if (Convert.ToInt32(conflict.ExecuteScalar()) != 0)
                    throw new InvalidOperationException("所选音频中有已投递或待核对的条目，请先查看投递记录。此次未发送。");
                items.Parameters["$position"].Value = i;
                items.Parameters["$inbox"].Value = inboxIds[i];
                items.Parameters["$path"].Value = path;
                items.Parameters["$identity"].Value = stamp.Identity;
                items.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var pending = new FoobarDeliveryReceipt(id, now, inboxIds.Count, FoobarDeliveryState.Pending, 0, 0, "");
        var unpublished = Path.Combine(requestDirectory, id + ".tmp");
        bool publishing = false;
        try
        {
            using (var file = new FileStream(unpublished, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            publishing = true;
            File.Move(unpublished, Path.Combine(requestDirectory, id + ".request"));
            return pending;
        }
        catch (Exception ex) when (FoobarIoError(ex))
        {
            // Once the rename is attempted, only a verified receiver receipt can settle the batch.
            if (publishing) return pending with { State = FoobarDeliveryState.Uncertain, Detail = "发送状态待核对，请检查回执。" };
            var failed = pending with { State = FoobarDeliveryState.Rejected, Detail = "连接目录不可写，未发送。" };
            SaveFoobarReceipt(failed);
            return failed;
        }
    }

    public IReadOnlyList<FoobarDeliveryReceipt> RefreshFoobarDeliveries(bool? privacyMode = null)
    {
        var batches = new List<(FoobarDeliveryReceipt Receipt, FoobarConnection Endpoint)>();
        using (var db = Open())
        using (var command = Cmd(db, $"""
            SELECT batch_id,created,item_count,state,appended,already_present,detail,file_path,receiver_id,playlist_id
            FROM foobar_deliveries d WHERE $all=1 OR (d.privacy_mode=$priv AND NOT EXISTS(
              SELECT 1 FROM foobar_delivery_items di WHERE di.batch_id=d.batch_id AND NOT ({PrivacyScopeSql("di.path_key")})))
            ORDER BY created DESC,batch_id DESC LIMIT 100
            """, null, ("$all",privacyMode is null), ("$priv",privacyMode ?? false)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                batches.Add((new(reader.GetString(0), Time(reader.GetString(1)), reader.GetInt32(2),
                    (FoobarDeliveryState)reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetString(6)),
                    new(reader.GetString(7), reader.GetString(8), reader.GetString(9))));
        var results = new List<FoobarDeliveryReceipt>(batches.Count);
        foreach (var (receipt, endpoint) in batches)
        {
            if (receipt.State != FoobarDeliveryState.Pending)
            {
                results.Add(receipt);
                continue;
            }
            var received = ReadFoobarReceipt(receipt, endpoint);
            if (received is not null)
            {
                SaveFoobarReceipt(received);
                results.Add(received);
            }
            else results.Add(DateTime.UtcNow - receipt.CreatedUtc < FoobarReceiptWait ? receipt :
                receipt with { State = FoobarDeliveryState.Uncertain, Detail = "尚未收到可验证的回执。可再次检查这批回执。" });
        }
        return results;
    }

    private void SaveFoobarReceipt(FoobarDeliveryReceipt receipt)
    {
        using var db = Open();
        using var update = Cmd(db, """
            UPDATE foobar_deliveries SET state=$state,appended=$added,already_present=$present,detail=$detail
            WHERE batch_id=$id AND state=0
            """, null, ("$state",(int)receipt.State), ("$added",receipt.Appended), ("$present",receipt.AlreadyPresent),
            ("$detail",receipt.Detail), ("$id",receipt.BatchId));
        update.ExecuteNonQuery();
    }

    private static FoobarDeliveryReceipt? ReadFoobarReceipt(FoobarDeliveryReceipt receipt, FoobarConnection endpoint)
    {
        var path = Path.Combine(Path.GetDirectoryName(endpoint.FilePath)!, "receipts", receipt.BatchId + ".receipt");
        string[] lines;
        try { lines = ReadFoobarSmallFile(path, 512); }
        catch (Exception ex) when (FoobarIoError(ex) || ex is DecoderFallbackException) { return null; }
        if (lines.Length != 7 || lines[0] != FoobarProtocol || lines[1] != receipt.BatchId ||
            lines[2] != endpoint.ReceiverId || lines[3] != endpoint.PlaylistId ||
            !int.TryParse(lines[5], NumberStyles.None, CultureInfo.InvariantCulture, out var appended) ||
            !int.TryParse(lines[6], NumberStyles.None, CultureInfo.InvariantCulture, out var present))
            return null;
        if (lines[4] == "confirmed" && appended <= receipt.Count && present == receipt.Count - appended)
            return receipt with { State = FoobarDeliveryState.Confirmed, Appended = appended, AlreadyPresent = present };
        if (appended != 0 || present != 0) return null;
        return lines[4] switch
        {
            "target" => receipt with { State = FoobarDeliveryState.Rejected, Detail = "绑定的「待分类」已更名、被删除或当前不可写。" },
            "media" => receipt with { State = FoobarDeliveryState.Rejected, Detail = "音频已变化，或播放器无法按原顺序识别这一批文件。" },
            "binding" => receipt with { State = FoobarDeliveryState.Rejected, Detail = "请求与播放器当前绑定不一致。" },
            "cancelled" => receipt with { State = FoobarDeliveryState.Rejected, Detail = "播放器中止了音频读取。" },
            "uncertain" => receipt with { State = FoobarDeliveryState.Uncertain, Detail = "播放器无法确认追加结果，请在「待分类」中核对。" },
            _ => null
        };
    }

    private static FoobarConnection ReadFoobarEndpoint(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!IsFoobarLocalPath(fullPath) || !Path.GetFileName(fullPath).Equals(FoobarConnectionFileName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择播放器建立的本地 connect.afl 连接文件。");
        var fields = ReadFoobarSmallFile(fullPath, 512);
        if (fields.Length != 5 || fields[0] != FoobarProtocol || !CanonicalFoobarGuid(fields[1]) ||
            !CanonicalFoobarGuid(fields[2]) || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
            !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var started))
            throw new IOException("foobar2000 连接文件格式无效。");
        try
        {
            using var player = Process.GetProcessById(pid);
            if (!player.HasExited && player.ProcessName.Equals("foobar2000", StringComparison.OrdinalIgnoreCase) &&
                player.StartTime.ToUniversalTime().ToFileTimeUtc() == started)
                return new(fullPath, fields[1], fields[2]);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { throw new IOException("请打开已绑定的 foobar2000 后重试。", ex); }
        throw new IOException("请打开已绑定的 foobar2000 后重试。");
    }

    private static string[] ReadFoobarSmallFile(string path, int maxLength)
    {
        SafePath.EnsureNoReparsePoints(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > maxLength) throw new IOException("foobar2000 连接或回执文件过长。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return FoobarUtf8.GetString(bytes).TrimEnd('\n').Split('\n');
    }

    private static bool IsFoobarLocalPath(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        new DriveInfo(path[..3]).DriveType is DriveType.Fixed or DriveType.Removable;

    private static bool CanonicalFoobarGuid(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;

    private static bool FoobarIoError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;
}
