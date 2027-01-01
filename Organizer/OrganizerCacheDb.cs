using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlashView.Organizer;

public sealed record CachedFileRecord(
    string Path,
    long Size,
    long MtimeTicks,
    long TakenAtTicks,
    string DateSource,
    string Kind,
    bool IsCorrupt,
    int Width,
    int Height,
    string CameraMake,
    string CameraModel,
    string LensModel,
    double? Latitude,
    double? Longitude,
    string LocationName,
    string PartialHash,
    string Sha256,
    ulong? DHash,
    ulong? PHash,
    ulong? ColorSig,
    double FocusScore,
    double BrightnessMean,
    ExposureIssue ExposureIssue,
    bool HasVisual = true);

public sealed record CullMetadataRecord(
    string Path,
    PickStatus PickStatus,
    int Rating,
    ColorLabel ColorLabel,
    List<string> Tags);

public sealed record CachedAiRecord(
    string Path,
    long Size,
    long MtimeTicks,
    int ModelMask,
    int FaceCount,
    bool HasBlinkSuspect,
    double FaceFocusScore,
    List<string> AiTags);

public sealed record CustomOrganizePreset(
    string Id,
    string Kind,     // "folder" | "filename"
    string Name,
    string Template)
{
    public string DisplayLabel => $"★ {Name}";
}

public sealed record OperationEntryRecord(
    string Action,       // "move" | "copy" | "rename" | "set_time"
    string SourcePath,
    string TargetPath,
    long? OriginalMtimeTicks = null,
    long? NewMtimeTicks = null);

public sealed record OperationBatchRecord(
    string BatchId,
    DateTime ExecutedAt,
    string Description,
    bool IsUndone,
    List<OperationEntryRecord> Entries)
{
    public string DisplayTitle => $"{ExecutedAt:yyyy-MM-dd HH:mm} · {Description}";
    public string DisplayStats => IsUndone
        ? $"되돌림 완료 ({Entries.Count:N0}건)"
        : $"{Entries.Count:N0}건 처리됨";
}

/// <summary>
/// Lightweight SQLite incremental index cache, culling metadata store, and transactional Undo journal.
/// Stored in %LocalAppData%/FlashView/organizer-cache.db — deleting the DB never harms user photos.
/// </summary>
public sealed class OrganizerCacheDb : IDisposable
{
    private readonly string _dbPath;
    private readonly object _lock = new();
    private bool _initialized;

    public string DatabasePath => _dbPath;

    public OrganizerCacheDb(string? customDbPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customDbPath))
        {
            _dbPath = customDbPath;
        }
        else
        {
            string appDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FlashView");
            Directory.CreateDirectory(appDir);
            _dbPath = Path.Combine(appDir, "organizer-cache.db");
        }
        EnsureInitialized();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath};Cache=Shared");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_lock)
        {
            if (_initialized) return;
            string? dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS file_cache (
                    path TEXT PRIMARY KEY,
                    size INTEGER NOT NULL,
                    mtime_ticks INTEGER NOT NULL,
                    taken_ticks INTEGER NOT NULL,
                    date_source TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    is_corrupt INTEGER NOT NULL,
                    width INTEGER NOT NULL,
                    height INTEGER NOT NULL,
                    camera_make TEXT NOT NULL,
                    camera_model TEXT NOT NULL,
                    lens_model TEXT NOT NULL,
                    latitude REAL NULL,
                    longitude REAL NULL,
                    location_name TEXT NOT NULL,
                    partial_hash TEXT NOT NULL,
                    sha256 TEXT NOT NULL,
                    dhash INTEGER NULL,
                    phash INTEGER NULL,
                    color_sig INTEGER NULL,
                    focus_score REAL NOT NULL,
                    brightness_mean REAL NOT NULL,
                    exposure_issue INTEGER NOT NULL,
                    has_visual INTEGER NOT NULL DEFAULT 1
                );

                CREATE TABLE IF NOT EXISTS user_cull (
                    path TEXT PRIMARY KEY,
                    pick_status INTEGER NOT NULL,
                    rating INTEGER NOT NULL,
                    color_label INTEGER NOT NULL,
                    tags_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS op_batches (
                    batch_id TEXT PRIMARY KEY,
                    executed_ticks INTEGER NOT NULL,
                    description TEXT NOT NULL,
                    is_undone INTEGER NOT NULL DEFAULT 0,
                    entries_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ai_cache (
                    path TEXT PRIMARY KEY,
                    size INTEGER NOT NULL,
                    mtime_ticks INTEGER NOT NULL,
                    model_mask INTEGER NOT NULL,
                    face_count INTEGER NOT NULL,
                    has_blink INTEGER NOT NULL,
                    face_focus_score REAL NOT NULL,
                    ai_tags_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS custom_presets (
                    id TEXT PRIMARY KEY,
                    kind TEXT NOT NULL,
                    name TEXT NOT NULL,
                    template TEXT NOT NULL,
                    updated_ticks INTEGER NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();

            // Safe migration for existing DBs created before has_visual column
            try
            {
                using var mig = conn.CreateCommand();
                mig.CommandText = "ALTER TABLE file_cache ADD COLUMN has_visual INTEGER NOT NULL DEFAULT 1;";
                mig.ExecuteNonQuery();
            }
            catch
            {
                // Column already exists
            }

            _initialized = true;
        }
    }

    public Dictionary<string, CachedFileRecord> LoadAllUnderFolder(string folderPath)
    {
        var result = new Dictionary<string, CachedFileRecord>(StringComparer.OrdinalIgnoreCase);
        string prefix = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT path, size, mtime_ticks, taken_ticks, date_source, kind, is_corrupt,
                           width, height, camera_make, camera_model, lens_model,
                           latitude, longitude, location_name,
                           partial_hash, sha256, dhash, phash, color_sig,
                           focus_score, brightness_mean, exposure_issue, has_visual
                    FROM file_cache
                    WHERE path LIKE $prefix ESCAPE '\' OR path = $exact
                    """;
                string escapedPrefix = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                cmd.Parameters.AddWithValue("$prefix", escapedPrefix);
                cmd.Parameters.AddWithValue("$exact", folderPath);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = new CachedFileRecord(
                        Path: reader.GetString(0),
                        Size: reader.GetInt64(1),
                        MtimeTicks: reader.GetInt64(2),
                        TakenAtTicks: reader.GetInt64(3),
                        DateSource: reader.GetString(4),
                        Kind: reader.GetString(5),
                        IsCorrupt: reader.GetInt32(6) != 0,
                        Width: reader.GetInt32(7),
                        Height: reader.GetInt32(8),
                        CameraMake: reader.GetString(9),
                        CameraModel: reader.GetString(10),
                        LensModel: reader.GetString(11),
                        Latitude: reader.IsDBNull(12) ? null : reader.GetDouble(12),
                        Longitude: reader.IsDBNull(13) ? null : reader.GetDouble(13),
                        LocationName: reader.GetString(14),
                        PartialHash: reader.GetString(15),
                        Sha256: reader.GetString(16),
                        DHash: reader.IsDBNull(17) ? null : unchecked((ulong)reader.GetInt64(17)),
                        PHash: reader.IsDBNull(18) ? null : unchecked((ulong)reader.GetInt64(18)),
                        ColorSig: reader.IsDBNull(19) ? null : unchecked((ulong)reader.GetInt64(19)),
                        FocusScore: reader.GetDouble(20),
                        BrightnessMean: reader.GetDouble(21),
                        ExposureIssue: (ExposureIssue)reader.GetInt32(22),
                        HasVisual: reader.IsDBNull(23) || reader.GetInt32(23) != 0);
                    result[rec.Path] = rec;
                }
            }
            catch
            {
                // Non-fatal: cache miss simply re-scans files
            }
        }
        return result;
    }

    public void UpsertCacheBatch(IEnumerable<CachedFileRecord> records)
    {
        var list = records as IList<CachedFileRecord> ?? records.ToList();
        if (list.Count == 0) return;

        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO file_cache (
                        path, size, mtime_ticks, taken_ticks, date_source, kind, is_corrupt,
                        width, height, camera_make, camera_model, lens_model,
                        latitude, longitude, location_name,
                        partial_hash, sha256, dhash, phash, color_sig,
                        focus_score, brightness_mean, exposure_issue, has_visual
                    ) VALUES (
                        $path, $size, $mtime, $taken, $date_source, $kind, $corrupt,
                        $w, $h, $make, $model, $lens,
                        $lat, $lon, $loc,
                        $phash_file, $sha, $dhash, $phash, $csig,
                        $focus, $bright, $exp, $has_visual
                    )
                    ON CONFLICT(path) DO UPDATE SET
                        size=excluded.size, mtime_ticks=excluded.mtime_ticks,
                        taken_ticks=excluded.taken_ticks, date_source=excluded.date_source,
                        kind=excluded.kind, is_corrupt=excluded.is_corrupt,
                        width=excluded.width, height=excluded.height,
                        camera_make=excluded.camera_make, camera_model=excluded.camera_model,
                        lens_model=excluded.lens_model, latitude=excluded.latitude,
                        longitude=excluded.longitude, location_name=excluded.location_name,
                        partial_hash=excluded.partial_hash, sha256=excluded.sha256,
                        dhash=excluded.dhash, phash=excluded.phash, color_sig=excluded.color_sig,
                        focus_score=excluded.focus_score, brightness_mean=excluded.brightness_mean,
                        exposure_issue=excluded.exposure_issue, has_visual=excluded.has_visual;
                    """;

                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
                var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
                var pTaken = cmd.Parameters.Add("$taken", SqliteType.Integer);
                var pDateSrc = cmd.Parameters.Add("$date_source", SqliteType.Text);
                var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
                var pCorrupt = cmd.Parameters.Add("$corrupt", SqliteType.Integer);
                var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
                var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
                var pMake = cmd.Parameters.Add("$make", SqliteType.Text);
                var pModel = cmd.Parameters.Add("$model", SqliteType.Text);
                var pLens = cmd.Parameters.Add("$lens", SqliteType.Text);
                var pLat = cmd.Parameters.Add("$lat", SqliteType.Real);
                var pLon = cmd.Parameters.Add("$lon", SqliteType.Real);
                var pLoc = cmd.Parameters.Add("$loc", SqliteType.Text);
                var pPartial = cmd.Parameters.Add("$phash_file", SqliteType.Text);
                var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
                var pDhash = cmd.Parameters.Add("$dhash", SqliteType.Integer);
                var pPhash = cmd.Parameters.Add("$phash", SqliteType.Integer);
                var pCsig = cmd.Parameters.Add("$csig", SqliteType.Integer);
                var pFocus = cmd.Parameters.Add("$focus", SqliteType.Real);
                var pBright = cmd.Parameters.Add("$bright", SqliteType.Real);
                var pExp = cmd.Parameters.Add("$exp", SqliteType.Integer);
                var pHasVisual = cmd.Parameters.Add("$has_visual", SqliteType.Integer);

                foreach (var r in list)
                {
                    pPath.Value = r.Path;
                    pSize.Value = r.Size;
                    pMtime.Value = r.MtimeTicks;
                    pTaken.Value = r.TakenAtTicks;
                    pDateSrc.Value = r.DateSource;
                    pKind.Value = r.Kind;
                    pCorrupt.Value = r.IsCorrupt ? 1 : 0;
                    pW.Value = r.Width;
                    pH.Value = r.Height;
                    pMake.Value = r.CameraMake;
                    pModel.Value = r.CameraModel;
                    pLens.Value = r.LensModel;
                    pLat.Value = r.Latitude.HasValue ? r.Latitude.Value : DBNull.Value;
                    pLon.Value = r.Longitude.HasValue ? r.Longitude.Value : DBNull.Value;
                    pLoc.Value = r.LocationName;
                    pPartial.Value = r.PartialHash;
                    pSha.Value = r.Sha256;
                    pDhash.Value = r.DHash.HasValue ? unchecked((long)r.DHash.Value) : DBNull.Value;
                    pPhash.Value = r.PHash.HasValue ? unchecked((long)r.PHash.Value) : DBNull.Value;
                    pCsig.Value = r.ColorSig.HasValue ? unchecked((long)r.ColorSig.Value) : DBNull.Value;
                    pFocus.Value = r.FocusScore;
                    pBright.Value = r.BrightnessMean;
                    pExp.Value = (int)r.ExposureIssue;
                    pHasVisual.Value = r.HasVisual ? 1 : 0;
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                // Ignore transient DB write failures
            }
        }
    }

    public Dictionary<string, CullMetadataRecord> LoadAllCullMetadata()
    {
        var map = new Dictionary<string, CullMetadataRecord>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT path, pick_status, rating, color_label, tags_json FROM user_cull";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string path = reader.GetString(0);
                    var tags = JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? [];
                    map[path] = new CullMetadataRecord(
                        path,
                        (PickStatus)reader.GetInt32(1),
                        reader.GetInt32(2),
                        (ColorLabel)reader.GetInt32(3),
                        tags);
                }
            }
            catch { }
        }
        return map;
    }

    public void SaveCullMetadata(OrganizerItem item)
    {
        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO user_cull (path, pick_status, rating, color_label, tags_json)
                    VALUES ($path, $pick, $rating, $color, $tags)
                    ON CONFLICT(path) DO UPDATE SET
                        pick_status=excluded.pick_status,
                        rating=excluded.rating,
                        color_label=excluded.color_label,
                        tags_json=excluded.tags_json;
                    """;
                cmd.Parameters.AddWithValue("$path", item.Path);
                cmd.Parameters.AddWithValue("$pick", (int)item.PickStatus);
                cmd.Parameters.AddWithValue("$rating", item.Rating);
                cmd.Parameters.AddWithValue("$color", (int)item.ColorLabel);
                cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(item.Tags));
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
    }

    public void UpdateMovedPaths(IEnumerable<(string OldPath, string NewPath)> moves)
    {
        var list = moves.ToList();
        if (list.Count == 0) return;

        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                foreach (var (oldPath, newPath) in list)
                {
                    using var c1 = conn.CreateCommand();
                    c1.Transaction = tx;
                    c1.CommandText = "UPDATE OR REPLACE file_cache SET path = $new WHERE path = $old";
                    c1.Parameters.AddWithValue("$old", oldPath);
                    c1.Parameters.AddWithValue("$new", newPath);
                    c1.ExecuteNonQuery();

                    using var c2 = conn.CreateCommand();
                    c2.Transaction = tx;
                    c2.CommandText = "UPDATE OR REPLACE user_cull SET path = $new WHERE path = $old";
                    c2.Parameters.AddWithValue("$old", oldPath);
                    c2.Parameters.AddWithValue("$new", newPath);
                    c2.ExecuteNonQuery();

                    using var c3 = conn.CreateCommand();
                    c3.Transaction = tx;
                    c3.CommandText = "UPDATE OR REPLACE ai_cache SET path = $new WHERE path = $old";
                    c3.Parameters.AddWithValue("$old", oldPath);
                    c3.Parameters.AddWithValue("$new", newPath);
                    c3.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch { }
        }
    }

    public void RecordOperationBatch(OperationBatchRecord batch)
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO op_batches (batch_id, executed_ticks, description, is_undone, entries_json)
                VALUES ($id, $ticks, $desc, $undone, $json)
                """;
            cmd.Parameters.AddWithValue("$id", batch.BatchId);
            cmd.Parameters.AddWithValue("$ticks", batch.ExecutedAt.Ticks);
            cmd.Parameters.AddWithValue("$desc", batch.Description);
            cmd.Parameters.AddWithValue("$undone", batch.IsUndone ? 1 : 0);
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(batch.Entries));
            cmd.ExecuteNonQuery();
        }
    }

    public List<OperationBatchRecord> GetRecentBatches(int limit = 20)
    {
        var list = new List<OperationBatchRecord>();
        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT batch_id, executed_ticks, description, is_undone, entries_json
                    FROM op_batches
                    ORDER BY executed_ticks DESC
                    LIMIT $limit
                    """;
                cmd.Parameters.AddWithValue("$limit", limit);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var entries = JsonSerializer.Deserialize<List<OperationEntryRecord>>(reader.GetString(4)) ?? [];
                    list.Add(new OperationBatchRecord(
                        reader.GetString(0),
                        new DateTime(reader.GetInt64(1), DateTimeKind.Local),
                        reader.GetString(2),
                        reader.GetInt32(3) != 0,
                        entries));
                }
            }
            catch { }
        }
        return list;
    }

    public void MarkBatchUndone(string batchId)
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE op_batches SET is_undone = 1 WHERE batch_id = $id";
            cmd.Parameters.AddWithValue("$id", batchId);
            cmd.ExecuteNonQuery();
        }
    }

    public (int CachedFiles, long DbSizeBytes) GetStats()
    {
        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM file_cache";
                int count = Convert.ToInt32(cmd.ExecuteScalar());
                long bytes = File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0;
                return (count, bytes);
            }
            catch
            {
                return (0, 0);
            }
        }
    }

    public Dictionary<string, CachedAiRecord> LoadAllAiCacheUnderFolder(string folderPath)
    {
        var result = new Dictionary<string, CachedAiRecord>(StringComparer.OrdinalIgnoreCase);
        string prefix = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT path, size, mtime_ticks, model_mask, face_count, has_blink, face_focus_score, ai_tags_json
                    FROM ai_cache
                    WHERE path LIKE $prefix ESCAPE '\' OR path = $exact
                    """;
                string escapedPrefix = prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                cmd.Parameters.AddWithValue("$prefix", escapedPrefix);
                cmd.Parameters.AddWithValue("$exact", folderPath);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var tags = JsonSerializer.Deserialize<List<string>>(reader.GetString(7)) ?? [];
                    var rec = new CachedAiRecord(
                        Path: reader.GetString(0),
                        Size: reader.GetInt64(1),
                        MtimeTicks: reader.GetInt64(2),
                        ModelMask: reader.GetInt32(3),
                        FaceCount: reader.GetInt32(4),
                        HasBlinkSuspect: reader.GetInt32(5) != 0,
                        FaceFocusScore: reader.GetDouble(6),
                        AiTags: tags);
                    result[rec.Path] = rec;
                }
            }
            catch { }
        }
        return result;
    }

    public void UpsertAiCacheBatch(IEnumerable<CachedAiRecord> records)
    {
        var list = records as IList<CachedAiRecord> ?? records.ToList();
        if (list.Count == 0) return;

        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO ai_cache (path, size, mtime_ticks, model_mask, face_count, has_blink, face_focus_score, ai_tags_json)
                    VALUES ($path, $size, $mtime, $mask, $faces, $blink, $focus, $tags)
                    ON CONFLICT(path) DO UPDATE SET
                        size=excluded.size, mtime_ticks=excluded.mtime_ticks,
                        model_mask=excluded.model_mask, face_count=excluded.face_count,
                        has_blink=excluded.has_blink, face_focus_score=excluded.face_focus_score,
                        ai_tags_json=excluded.ai_tags_json;
                    """;

                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
                var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
                var pMask = cmd.Parameters.Add("$mask", SqliteType.Integer);
                var pFaces = cmd.Parameters.Add("$faces", SqliteType.Integer);
                var pBlink = cmd.Parameters.Add("$blink", SqliteType.Integer);
                var pFocus = cmd.Parameters.Add("$focus", SqliteType.Real);
                var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);

                foreach (var r in list)
                {
                    pPath.Value = r.Path;
                    pSize.Value = r.Size;
                    pMtime.Value = r.MtimeTicks;
                    pMask.Value = r.ModelMask;
                    pFaces.Value = r.FaceCount;
                    pBlink.Value = r.HasBlinkSuspect ? 1 : 0;
                    pFocus.Value = r.FaceFocusScore;
                    pTags.Value = JsonSerializer.Serialize(r.AiTags);
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch { }
        }
    }

    public List<CustomOrganizePreset> LoadCustomPresets(string kind)
    {
        var list = new List<CustomOrganizePreset>();
        lock (_lock)
        {
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT id, kind, name, template
                    FROM custom_presets
                    WHERE kind = $kind
                    ORDER BY updated_ticks ASC
                    """;
                cmd.Parameters.AddWithValue("$kind", kind);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new CustomOrganizePreset(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3)));
                }
            }
            catch { }
        }
        return list;
    }

    public void SaveCustomPreset(CustomOrganizePreset preset)
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO custom_presets (id, kind, name, template, updated_ticks)
                VALUES ($id, $kind, $name, $tpl, $ticks)
                ON CONFLICT(id) DO UPDATE SET
                    name=excluded.name,
                    template=excluded.template,
                    updated_ticks=excluded.updated_ticks;
                """;
            cmd.Parameters.AddWithValue("$id", preset.Id);
            cmd.Parameters.AddWithValue("$kind", preset.Kind);
            cmd.Parameters.AddWithValue("$name", preset.Name);
            cmd.Parameters.AddWithValue("$tpl", preset.Template);
            cmd.Parameters.AddWithValue("$ticks", DateTime.UtcNow.Ticks);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteCustomPreset(string presetId)
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM custom_presets WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", presetId);
            cmd.ExecuteNonQuery();
        }
    }

    public void ClearFileCache()
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM file_cache; DELETE FROM ai_cache; VACUUM;";
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        // Connections are short-lived and disposed per operation
    }
}
