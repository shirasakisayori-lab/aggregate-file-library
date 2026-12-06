using System.Numerics.Tensors;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private sealed record PersonVector(string Id, float[] Vector, double Quality, string? ClusterId = null);
    private sealed record PersonAssignment(string FaceId, string? ClusterId, PersonMatch Match);
    private sealed record VideoPersonTrack(float[] Sum, PersonFeature Representative, double LastSeconds);

    private static int PersonDimensions(RecognitionDomain domain) => domain == RecognitionDomain.RealPerson ? 512 : 768;

    private static bool NormalizeVector(float[] vector)
    {
        float norm = TensorPrimitives.Norm(vector);
        if (!float.IsFinite(norm) || norm <= 0) return false;
        TensorPrimitives.Divide(vector, norm, vector);
        return true;
    }

    private static float Similarity(float[] a, float[] b) => TensorPrimitives.CosineSimilarity(a, b);
    private static bool Unit(double value) => double.IsFinite(value) && value is >= 0 and <= 1;

    private static IReadOnlyList<PersonFeature> PreparePersonFeatures(RecognitionDomain domain, FileItem file,
        IReadOnlyList<PersonFeature> features, CancellationToken token)
    {
        foreach (var face in features)
        {
            var box = face.Box;
            if (face.Embedding.Length != PersonDimensions(domain) || !NormalizeVector(face.Embedding) ||
                !Unit(face.Sharpness) || !Unit(face.PoseSymmetry) || !Unit(face.AreaRatio) || !Unit(face.DetectionScore) ||
                !Unit(box.X) || !Unit(box.Y) || !Unit(box.Width) || !Unit(box.Height) || box.Width <= 0 || box.Height <= 0 ||
                box.X + box.Width > 1.00001 || box.Y + box.Height > 1.00001 ||
                face.CropJpeg.Length is < 5 or > 131072 || face.CropJpeg[0] != 255 || face.CropJpeg[1] != 216 ||
                face.CropJpeg[^2] != 255 || face.CropJpeg[^1] != 217 ||
                (file.Kind == "video" ? face.FrameSeconds is not double time || !double.IsFinite(time) || time < 0 : face.FrameSeconds != null))
                throw new IOException("人物识别模型输出无效。");
        }
        if (file.Kind != "video") return features;

        var tracks = new List<VideoPersonTrack>();
        foreach (var face in features.OrderBy(x => x.FrameSeconds).ThenByDescending(x => x.DetectionScore))
        {
            token.ThrowIfCancellationRequested();
            double seconds = face.FrameSeconds!.Value;
            int best = -1;
            float strongest = .62f;
            for (int index = 0; index < tracks.Count; index++)
            {
                if (tracks[index].LastSeconds == seconds) continue;
                float score = Similarity(face.Embedding, tracks[index].Sum);
                if (score < strongest) continue;
                best = index;
                strongest = score;
            }
            if (best < 0)
            {
                tracks.Add(new((float[])face.Embedding.Clone(), face, seconds));
                continue;
            }
            var track = tracks[best];
            TensorPrimitives.Add(track.Sum, face.Embedding, track.Sum);
            tracks[best] = track with
            {
                LastSeconds = seconds,
                Representative = face.Sharpness > track.Representative.Sharpness ? face : track.Representative
            };
        }
        return tracks.Select(track =>
        {
            NormalizeVector(track.Sum);
            return track.Representative with { Embedding = track.Sum };
        }).ToArray();
    }

    private void ClusterPersonScope(PersonSelection selection, RecognitionDomain domain, string modelKey, CancellationToken token)
    {
        // Compute against a read snapshot and take the write lock only while persisting assignments.
        using var db = Open();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            long version = PersonDataVersion(db);
            List<PersonVector> candidates = [], named = [];
            using (var read = db.BeginTransaction(deferred: true))
            {
                var (where, parameters) = PersonFilter(db, read, selection);
                using (var query = Cmd(db, $"""
                    SELECT f.id,f.embedding_blob,f.sharpness+.12*f.pose_symmetry+.08*f.area_ratio,c.id
                    {PersonFileTables} {PersonResultsJoin} WHERE {where} AND fs.model_key=$model
                    AND f.cluster_confidence IN ('Unassigned','Noise','High') AND COALESCE(c.name,'')=''
                    ORDER BY f.id
                    """, read, [.. parameters, ("$domain", (int)domain), ("$model", modelKey)]))
                using (var rows = query.ExecuteReader())
                {
                    while (rows.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        candidates.Add(new(rows.GetString(0), ReadVector(rows, 1), rows.GetDouble(2),
                            rows.IsDBNull(3) ? null : rows.GetString(3)));
                    }
                }
                if (candidates.Count == 0) return;
                using (var query = Cmd(db, """
                    SELECT id,centroid_blob FROM person_clusters WHERE domain=$domain AND model_key=$model
                        AND is_private=$priv AND name<>'' AND face_count>0 ORDER BY id
                    """, read, ("$domain", (int)domain), ("$model", modelKey), ("$priv", selection.PrivacyMode)))
                using (var rows = query.ExecuteReader())
                {
                    while (rows.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        named.Add(new(rows.GetString(0), ReadVector(rows, 1), 0));
                    }
                }
                for (int index = named.Count - 1; index >= 0; index--)
                {
                    if (named[index].Vector.Length != 0) continue;
                    var (centroid, _, _) = ReadPersonCentroid(db, read, named[index].Id, domain, selection.PrivacyMode, token);
                    if (centroid.Length == 0) named.RemoveAt(index);
                    else named[index] = named[index] with { Vector = centroid };
                }
                read.Commit();
            }
            var (assignments, newClusters) = AssignPersonClusters(domain, candidates, named, token);
            using var write = db.BeginTransaction();
            if (PersonDataVersion(db, write) != version) continue;
            foreach (var id in newClusters) AddPersonCluster(db, write, id, domain, modelKey, selection.PrivacyMode, "");
            foreach (var assignment in assignments)
            {
                token.ThrowIfCancellationRequested();
                using var update = Cmd(db, """
                    UPDATE face_occurrences SET cluster_id=$cluster,cluster_confidence=$match
                    WHERE id=$id AND domain=$domain AND is_private=$priv
                    """, write, ("$cluster", assignment.ClusterId), ("$match", assignment.Match.ToString()), ("$id", assignment.FaceId),
                    ("$domain", (int)domain), ("$priv", selection.PrivacyMode));
                update.ExecuteNonQuery();
            }
            var touched = assignments.Select(x => x.ClusterId).Concat(candidates.Select(x => x.ClusterId))
                .OfType<string>().Distinct();
            foreach (var id in touched) RefreshPersonCentroid(db, write, id, domain, selection.PrivacyMode, token);
            token.ThrowIfCancellationRequested();
            write.Commit();
            return;
        }
        throw new IOException("资料库持续变化，本次已保存识别记录。请稍后重新识别以完成分组。");
    }

    private static long PersonDataVersion(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var query = Cmd(db, "PRAGMA data_version", tx);
        return (long)query.ExecuteScalar()!;
    }

    private static (List<PersonAssignment> Assignments, List<string> NewClusters) AssignPersonClusters(RecognitionDomain domain,
        IReadOnlyList<PersonVector> candidates, IReadOnlyList<PersonVector> named, CancellationToken token)
    {
        var assignments = new List<PersonAssignment>(candidates.Count);
        var unassigned = new List<PersonVector>();
        float high = domain == RecognitionDomain.RealPerson ? .68f : .86f;
        float suggested = domain == RecognitionDomain.RealPerson ? .52f : .69f;
        foreach (var face in candidates)
        {
            token.ThrowIfCancellationRequested();
            PersonVector? best = null;
            float first = -1, second = -1;
            foreach (var candidate in named)
            {
                float score = Similarity(face.Vector, candidate.Vector);
                if (score > first) { second = first; first = score; best = candidate; }
                else if (score > second) second = score;
            }
            if (best is not null && first >= suggested)
                assignments.Add(new(face.Id, best.Id, first >= high && first - second >= .05f ? PersonMatch.High : PersonMatch.Suggested));
            else unassigned.Add(face);
        }

        // DBSCAN with minPts=2 (including the sample itself) reduces to connected
        // components of the similarity neighborhood. A singleton is available for manual naming.
        float minimum = domain == RecognitionDomain.RealPerson ? .58f : .72f;
        var parent = Enumerable.Range(0, unassigned.Count).ToArray();
        int Root(int index)
        {
            while (parent[index] != index) { parent[index] = parent[parent[index]]; index = parent[index]; }
            return index;
        }
        for (int i = 0; i < unassigned.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            for (int j = i + 1; j < unassigned.Count; j++)
            {
                if ((j & 255) == 0) token.ThrowIfCancellationRequested();
                int a = Root(i), b = Root(j);
                if (a != b && Similarity(unassigned[i].Vector, unassigned[j].Vector) >= minimum) parent[b] = a;
            }
        }
        var ids = new List<string>();
        foreach (var component in Enumerable.Range(0, unassigned.Count).GroupBy(Root))
        {
            token.ThrowIfCancellationRequested();
            var members = component.Select(i => unassigned[i]).ToArray();
            var existing = members.Select(x => x.ClusterId).OfType<string>().Order(StringComparer.Ordinal).FirstOrDefault();
            if (existing is null && members.Length > 1)
            {
                existing = Guid.NewGuid().ToString("N");
                ids.Add(existing);
            }
            var match = existing is null ? PersonMatch.Noise : PersonMatch.High;
            assignments.AddRange(members.Select(member => new PersonAssignment(member.Id, existing, match)));
        }
        return (assignments, ids);
    }

    private static void AddPersonCluster(SqliteConnection db, SqliteTransaction tx, string id, RecognitionDomain domain,
        string modelKey, bool privacyMode, string name)
    {
        using var insert = Cmd(db, """
            INSERT INTO person_clusters(id,domain,model_key,name,name_key,is_private,updated)
            VALUES($id,$domain,$model,$name,$nameKey,$priv,$updated)
            """, tx, ("$id", id), ("$domain", (int)domain), ("$model", modelKey), ("$name", name), ("$nameKey", Key(name)),
            ("$priv", privacyMode), ("$updated", Stamp(DateTime.UtcNow)));
        insert.ExecuteNonQuery();
    }

    private static (float[] Centroid, string? Cover, int Count) ReadPersonCentroid(SqliteConnection db, SqliteTransaction tx,
        string clusterId, RecognitionDomain domain, bool privacyMode, CancellationToken token)
    {
        using var query = Cmd(db, $"""
            SELECT f.id,f.embedding_blob {PersonFileTables} {PersonResultsJoin}
            WHERE {PersonFilePrivacy} AND c.id=$cluster AND f.cluster_confidence='High'
            ORDER BY f.sharpness+.12*f.pose_symmetry+.08*f.area_ratio DESC,f.id
            """, tx, ("$cluster", clusterId), ("$domain", (int)domain), ("$priv", privacyMode));
        using var rows = query.ExecuteReader();
        var sum = new float[PersonDimensions(domain)];
        string? cover = null;
        int count = 0;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            cover ??= rows.GetString(0);
            TensorPrimitives.Add(sum, ReadVector(rows, 1), sum);
            count++;
        }
        return (count > 0 && NormalizeVector(sum) ? sum : [], cover, count);
    }

    private static void RefreshPersonCentroid(SqliteConnection db, SqliteTransaction tx, string clusterId,
        RecognitionDomain domain, bool privacyMode, CancellationToken token)
    {
        var (centroid, cover, count) = ReadPersonCentroid(db, tx, clusterId, domain, privacyMode, token);
        using var update = Cmd(db, """
            UPDATE person_clusters SET centroid_blob=$centroid,cover_face_id=$cover,face_count=$count,updated=$updated
                WHERE id=$cluster AND domain=$domain AND is_private=$priv;
            DELETE FROM person_clusters WHERE id=$cluster AND domain=$domain AND is_private=$priv AND name=''
                AND NOT EXISTS(SELECT 1 FROM face_occurrences WHERE cluster_id=$cluster);
            """, tx, ("$centroid", VectorBytes(centroid)), ("$cover", cover), ("$count", count), ("$updated", Stamp(DateTime.UtcNow)),
            ("$cluster", clusterId), ("$domain", (int)domain), ("$priv", privacyMode));
        update.ExecuteNonQuery();
    }

    public async Task ReviewPersonOccurrenceAsync(PersonSelection selection, RecognitionDomain domain, string id,
        string? name = null, bool ignore = false, CancellationToken token = default)
    {
        if (name is not null) name = ValidateName(name);
        if (!await personScanGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("请先结束正在运行的人物/角色识别。");
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            var (where, parameters) = PersonFilter(db, tx, selection);
            string? cluster;
            string model;
            PersonMatch match;
            using (var query = Cmd(db, $"""
                SELECT c.id,fs.model_key,f.cluster_confidence {PersonFileTables} {PersonResultsJoin}
                WHERE {where} AND f.id=$id AND f.cluster_confidence<>'Ignored'
                """, tx, [.. parameters, ("$id", id), ("$domain", (int)domain)]))
            using (var row = query.ExecuteReader())
            {
                if (!row.Read()) throw new IOException("此识别结果已变化，请刷新。");
                cluster = row.IsDBNull(0) ? null : row.GetString(0);
                model = row.GetString(1);
                match = Enum.Parse<PersonMatch>(row.GetString(2));
            }
            string? previous = cluster;
            if (ignore) { cluster = null; match = PersonMatch.Ignored; }
            else if (name is not null)
            {
                if (match == PersonMatch.Suggested) throw new ArgumentException("请先确认该条匹配。");
                if (cluster is null)
                {
                    cluster = Guid.NewGuid().ToString("N");
                    AddPersonCluster(db, tx, cluster, domain, model, selection.PrivacyMode, name);
                }
                else
                {
                    using var rename = Cmd(db, """
                        UPDATE person_clusters SET name=$name,name_key=$key,linked_tag=NULL,linked_group_id=NULL
                        WHERE id=$cluster AND domain=$domain AND is_private=$priv AND name<>$name
                        """, tx, ("$name", name), ("$key", Key(name)), ("$cluster", cluster), ("$domain", (int)domain),
                        ("$priv", selection.PrivacyMode));
                    rename.ExecuteNonQuery();
                }
                match = PersonMatch.High;
            }
            else if (match == PersonMatch.Suggested && cluster is not null) match = PersonMatch.High;
            else throw new ArgumentException("此结果无需确认。");

            using var update = Cmd(db, """
                UPDATE face_occurrences SET cluster_id=$cluster,cluster_confidence=$match
                WHERE id=$id AND domain=$domain AND is_private=$priv
                """, tx, ("$cluster", cluster), ("$match", match.ToString()), ("$id", id),
                ("$domain", (int)domain), ("$priv", selection.PrivacyMode));
            update.ExecuteNonQuery();
            if ((cluster ?? previous) is string changed) RefreshPersonCentroid(db, tx, changed, domain, selection.PrivacyMode, token);
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        finally { personScanGate.Release(); }
    }

    [SupportedOSPlatform("windows")]
    public async Task<AiBatchSummary?> ApplyPersonClusterAsync(PersonSelection selection, RecognitionDomain domain,
        string clusterId, bool asGroup, CancellationToken token = default)
    {
        if (!await personScanGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new InvalidOperationException("请先结束正在运行的人物/角色识别。");
        try
        {
            var rows = GetPersonOccurrences(selection, domain, token: token)
                .Where(row => row.ClusterId == clusterId && row.Match == PersonMatch.High)
                .DistinctBy(row => Key(row.File.FullPath)).ToArray();
            if (rows.Length == 0 || rows[0].ClusterName.Length == 0)
                throw new IOException("请先为人物/角色命名。");
            var name = rows[0].ClusterName;
            if (!asGroup && (SplitTags(name) is not [var tag] || tag != name))
                throw new ArgumentException("此名称含标签分隔符，请修改名称后重试。");
            var groupId = asGroup ? GetFileGroups(selection.PrivacyMode)
                .FirstOrDefault(g => SearchLanguage.Normalize(g.Name) == SearchLanguage.Normalize(name))?.Id : null;
            AiBatchSummary? batch = null;
            foreach (var chunk in rows.Select(x => x.File).Chunk(500))
            {
                token.ThrowIfCancellationRequested();
                var edits = PrepareAiTargets(chunk, token)
                    .Where(t => asGroup ? groupId is null || !t.GroupIds.Contains(groupId) :
                        !SplitTags(t.File.Tags).Contains(name, StringComparer.OrdinalIgnoreCase))
                    .Select(t => new AiReviewedEdit(t, asGroup ? [] : [name], asGroup ? name : null, null)).ToArray();
                if (edits.Length == 0) continue;
                batch = (await ApplyAiBatchChunkAsync(AiSuggestionMode.TagsAndGroup, edits, token,
                    existingBatchId: batch?.Id, privacyMode: selection.PrivacyMode).ConfigureAwait(false)).Batch;
            }
            if (batch is null) return null;
            using var db = Open();
            using var link = Cmd(db, asGroup ? """
                UPDATE person_clusters SET linked_group_id=(SELECT id FROM file_groups WHERE name_key=$key AND is_private=$priv)
                WHERE id=$cluster AND domain=$domain AND is_private=$priv AND name=$name
                """ : """
                UPDATE person_clusters SET linked_tag=$name WHERE id=$cluster AND domain=$domain AND is_private=$priv AND name=$name
                """, null, ("$name", name), ("$key", SearchLanguage.Normalize(name)), ("$cluster", clusterId),
                ("$domain", (int)domain), ("$priv", selection.PrivacyMode));
            link.ExecuteNonQuery();
            return batch;
        }
        finally { personScanGate.Release(); }
    }
}
