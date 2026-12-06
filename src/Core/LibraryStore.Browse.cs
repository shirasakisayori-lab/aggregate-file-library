using Microsoft.Data.Sqlite;

namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private static void EnsureBrowseIndexes(SqliteConnection db, SqliteTransaction tx)
    {
        db.CreateFunction<string, byte[]>("natural_name_key", NaturalNameComparer.SortKey, isDeterministic: true);
        using var exists = Cmd(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='entry_browse'", tx);
        if (exists.ExecuteScalar() is null)
        {
            // Store the lightweight browse index separately to avoid rewriting indexed file metadata.
            using var create = Cmd(db, $"""
                CREATE TABLE entry_browse(
                    entry_id INTEGER PRIMARY KEY REFERENCES entries(id) ON DELETE CASCADE,
                    source_id TEXT NOT NULL, browse_flags INTEGER NOT NULL, name_order BLOB
                );
                INSERT INTO entry_browse(entry_id,source_id,browse_flags,name_order)
                    SELECT e.id,e.source_id,{BrowseFlags("e.")},natural_name_key(e.name_key) FROM entries e;
                CREATE INDEX entry_browse_name ON entry_browse(name_order,entry_id,browse_flags,source_id);
                CREATE INDEX entry_browse_flags_name ON entry_browse(browse_flags,name_order,entry_id,source_id);
                CREATE INDEX entry_browse_source_name ON entry_browse(source_id,browse_flags,name_order);
                CREATE TRIGGER entry_browse_after_insert AFTER INSERT ON entries BEGIN
                    INSERT INTO entry_browse(entry_id,source_id,browse_flags)
                    VALUES(NEW.id,NEW.source_id,{BrowseFlags("NEW.")});
                END;
                """, tx);
            create.ExecuteNonQuery();
        }
        else
        {
            using var backfill = Cmd(db, """
                UPDATE entry_browse SET name_order=natural_name_key((SELECT name_key FROM entries WHERE id=entry_id))
                WHERE name_order IS NULL
                """, tx);
            backfill.ExecuteNonQuery();
        }
        using var totalsExist = Cmd(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='entry_browse_counts'", tx);
        if (totalsExist.ExecuteScalar() is null)
        {
            // Bare browse requests can return their exact total without scanning the sort index.
            using var totals = Cmd(db, """
                CREATE TABLE entry_browse_counts(
                    source_id TEXT NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                    browse_flags INTEGER NOT NULL, file_count INTEGER NOT NULL,
                    PRIMARY KEY(source_id,browse_flags)
                ) WITHOUT ROWID;
                INSERT INTO entry_browse_counts
                    SELECT source_id,browse_flags,count(*) FROM entry_browse GROUP BY source_id,browse_flags;
                CREATE TRIGGER entry_browse_count_insert AFTER INSERT ON entry_browse BEGIN
                    INSERT INTO entry_browse_counts VALUES(NEW.source_id,NEW.browse_flags,1)
                    ON CONFLICT(source_id,browse_flags) DO UPDATE SET file_count=file_count+1;
                END;
                CREATE TRIGGER entry_browse_count_delete AFTER DELETE ON entry_browse BEGIN
                    UPDATE entry_browse_counts SET file_count=file_count-1
                        WHERE source_id=OLD.source_id AND browse_flags=OLD.browse_flags;
                END;
                """, tx);
            totals.ExecuteNonQuery();
        }
    }

    private static string BrowseFlags(string entry)
    {
        var path = $"('/' || replace({entry}relative_key,char(92),'/'))";
        return $"""
            CASE WHEN {entry}name GLOB '.*' OR {entry}relative_key GLOB '.*' OR instr({path},'/.')>0 THEN 1 ELSE 0 END +
            CASE WHEN {entry}extension IN ('.clpi','.mpls','.bdmv','.bdjo','.bup','.ifo')
                OR {path} GLOB '*/BDMV/BACKUP/*' OR {path} GLOB '*/BDMV/CLIPINF/*'
                OR {path} GLOB '*/BDMV/PLAYLIST/*' OR {path} GLOB '*/BDMV/AUXDATA/*'
                OR {path} GLOB '*/BDMV/JAR/*' OR {path} GLOB '*/BDMV/META/*'
                OR {path} GLOB '*/CERTIFICATE/*'
            THEN 2 ELSE 0 END
            """;
    }

    private static (bool Overlap, bool HasPrivate, bool HasPublic) InspectSourcePaths(SqliteConnection db, SqliteTransaction read)
    {
        using var command = Cmd(db, "SELECT root_path,is_private FROM sources", read);
        using var reader = command.ExecuteReader();
        var roots = new List<string>();
        bool hasPrivate = false, hasPublic = false;
        while (reader.Read())
        {
            string root = NormalizeRoot(reader.GetString(0));
            roots.Add(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar);
            if (reader.GetBoolean(1)) hasPrivate = true;
            else hasPublic = true;
        }

        // A descendant sorts next to its ancestor after appending a directory separator.
        roots.Sort(StringComparer.OrdinalIgnoreCase);
        bool overlap = false;
        for (int i = 1; i < roots.Count && !overlap; i++)
            overlap = roots[i].StartsWith(roots[i - 1], StringComparison.OrdinalIgnoreCase);
        return (overlap, hasPrivate, hasPublic);
    }
}
