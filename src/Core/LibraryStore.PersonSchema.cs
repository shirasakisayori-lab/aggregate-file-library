namespace FileLibrary.Core;

public sealed partial class LibraryStore
{
    private const string PersonSchema = """
        CREATE TABLE IF NOT EXISTS person_scan_scopes(
            id TEXT PRIMARY KEY, source_id TEXT NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
            folder_relative_path TEXT NOT NULL, folder_relative_key TEXT NOT NULL,
            include_subfolders INTEGER NOT NULL, domain INTEGER NOT NULL CHECK(domain IN (0,1)),
            is_private INTEGER NOT NULL, created TEXT NOT NULL,
            UNIQUE(source_id,folder_relative_key,domain)
        );
        CREATE TABLE IF NOT EXISTS person_clusters(
            id TEXT PRIMARY KEY, domain INTEGER NOT NULL CHECK(domain IN (0,1)),
            model_key TEXT NOT NULL, name TEXT NOT NULL DEFAULT '', name_key TEXT NOT NULL DEFAULT '',
            linked_tag TEXT, linked_group_id TEXT REFERENCES file_groups(id) ON DELETE SET NULL,
            cover_face_id TEXT, centroid_blob BLOB NOT NULL DEFAULT X'', face_count INTEGER NOT NULL DEFAULT 0,
            is_private INTEGER NOT NULL, updated TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS person_clusters_space ON person_clusters(is_private,domain,model_key,name_key);
        CREATE TABLE IF NOT EXISTS face_scans(
            source_id TEXT NOT NULL, relative_key TEXT NOT NULL, domain INTEGER NOT NULL CHECK(domain IN (0,1)),
            path_key TEXT NOT NULL, size INTEGER NOT NULL, modified TEXT NOT NULL, file_identity TEXT NOT NULL,
            model_key TEXT NOT NULL, is_private INTEGER NOT NULL,
            status TEXT NOT NULL CHECK(status IN ('Processed','NoFace','Failed')),
            face_count INTEGER NOT NULL, updated TEXT NOT NULL,
            PRIMARY KEY(source_id,relative_key,domain),
            FOREIGN KEY(source_id,relative_key) REFERENCES entries(source_id,relative_key) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS face_scans_path ON face_scans(path_key,domain);
        CREATE TABLE IF NOT EXISTS face_occurrences(
            id TEXT PRIMARY KEY, source_id TEXT NOT NULL, relative_key TEXT NOT NULL, domain INTEGER NOT NULL,
            path_key TEXT NOT NULL, full_path TEXT NOT NULL, media_kind TEXT NOT NULL, frame_seconds REAL,
            bbox_json TEXT NOT NULL, embedding_blob BLOB NOT NULL, det_score REAL NOT NULL,
            sharpness REAL NOT NULL, pose_symmetry REAL NOT NULL, area_ratio REAL NOT NULL,
            crop_cache_key TEXT NOT NULL UNIQUE, crop_jpeg BLOB NOT NULL,
            cluster_id TEXT REFERENCES person_clusters(id) ON DELETE SET NULL,
            cluster_confidence TEXT NOT NULL DEFAULT 'Unassigned', is_private INTEGER NOT NULL,
            FOREIGN KEY(source_id,relative_key,domain) REFERENCES face_scans(source_id,relative_key,domain) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS face_occurrences_path ON face_occurrences(path_key,domain);
        CREATE INDEX IF NOT EXISTS face_occurrences_scope ON face_occurrences(source_id,relative_key,domain);
        CREATE INDEX IF NOT EXISTS face_occurrences_cluster ON face_occurrences(cluster_id,cluster_confidence);
        CREATE TABLE IF NOT EXISTS created_source_folders(
            source_id TEXT NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
            relative_key TEXT NOT NULL, relative_path TEXT NOT NULL, PRIMARY KEY(source_id,relative_key)
        ) WITHOUT ROWID;

        -- Invalidate a centroid before it can be used after its members leave the index or space.
        CREATE TRIGGER IF NOT EXISTS person_remove_occurrence AFTER DELETE ON face_occurrences
        WHEN OLD.cluster_id IS NOT NULL BEGIN
            UPDATE person_clusters SET centroid_blob=X'',cover_face_id=NULL,
                face_count=MAX(0,face_count-(OLD.cluster_confidence='High'))
                WHERE id=OLD.cluster_id;
            DELETE FROM person_clusters WHERE id=OLD.cluster_id AND name=''
                AND NOT EXISTS(SELECT 1 FROM face_occurrences WHERE cluster_id=OLD.cluster_id);
        END;
        CREATE TRIGGER IF NOT EXISTS person_entry_changed AFTER UPDATE OF path_key,size,modified ON entries
        WHEN NEW.path_key<>OLD.path_key OR NEW.size<>OLD.size OR NEW.modified<>OLD.modified BEGIN
            DELETE FROM face_scans WHERE source_id=OLD.source_id AND relative_key=OLD.relative_key;
        END;
        CREATE TRIGGER IF NOT EXISTS person_identity_changed AFTER UPDATE OF identity ON file_identity
        WHEN NEW.identity<>OLD.identity BEGIN
            DELETE FROM face_scans WHERE path_key=OLD.path_key AND file_identity<>NEW.identity;
        END;
        CREATE TRIGGER IF NOT EXISTS person_new_private_root AFTER INSERT ON sources WHEN NEW.is_private=1 BEGIN
            DELETE FROM face_scans WHERE is_private=0 AND path_key >= rtrim(NEW.root_key,char(92))||char(92)
                AND path_key < rtrim(NEW.root_key,char(92))||char(93);
            DELETE FROM person_scan_scopes WHERE is_private=0 AND EXISTS(SELECT 1 FROM sources s WHERE s.id=source_id
                AND substr(rtrim(rtrim(s.root_key,char(92))||char(92)||folder_relative_key,char(92))||char(92),
                    1,length(rtrim(NEW.root_key,char(92)))+1)=rtrim(NEW.root_key,char(92))||char(92));
        END;
        CREATE TRIGGER IF NOT EXISTS person_source_scope_changed AFTER UPDATE OF root_key,is_private ON sources
        WHEN NEW.is_private<>OLD.is_private OR NEW.root_key<>OLD.root_key BEGIN
            DELETE FROM face_scans WHERE source_id=NEW.id OR (NEW.is_private=1 AND is_private=0
                AND path_key >= rtrim(NEW.root_key,char(92))||char(92) AND path_key < rtrim(NEW.root_key,char(92))||char(93));
            DELETE FROM person_scan_scopes WHERE source_id=NEW.id OR (NEW.is_private=1 AND is_private=0
                AND EXISTS(SELECT 1 FROM sources s WHERE s.id=source_id
                AND substr(rtrim(rtrim(s.root_key,char(92))||char(92)||folder_relative_key,char(92))||char(92),
                    1,length(rtrim(NEW.root_key,char(92)))+1)=rtrim(NEW.root_key,char(92))||char(92)));
        END;
        """;
}
