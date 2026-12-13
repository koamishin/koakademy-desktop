using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KoAkademyDesktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace KoAkademyDesktop.Services.Sync;

/// <summary>
/// Per-tenant SQLite + FTS5 local read mirror for KoAkademy Desktop.
/// Stores compact operational records and a prefix-indexed FTS5 table so global quick search,
/// walk-up lookups, and filtered record views resolve in &lt;2ms with zero WAN round-trips.
/// </summary>
public sealed class LocalMirrorStore : IDisposable
{
    private readonly string _rootDir;
    private readonly ConcurrentDictionary<string, object> _scopeLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _initializedScopes = new(StringComparer.OrdinalIgnoreCase);

    public LocalMirrorStore(string? rootDirectory = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KoAkademyDesktop",
                "Mirror")
            : rootDirectory;
    }

    public string GetDatabasePath(string scopeKey)
    {
        var hash = HashScope(scopeKey);
        return Path.Combine(_rootDir, $"mirror_{hash}.db");
    }

    public string? GetCursor(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            return null;
        }

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT cursor FROM sync_state WHERE scope_key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", scopeKey);
            return cmd.ExecuteScalar() as string;
        }
    }

    public MirrorStatsSnapshot GetStats(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            return new MirrorStatsSnapshot(0, 0, 0, 0, 0, 0, null, null);
        }

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);

            int students = 0, enrollments = 0, classes = 0, faculty = 0, courses = 0, total = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT entity_kind, COUNT(*) FROM mirror_records GROUP BY entity_kind;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var kind = reader.GetString(0);
                    var cnt = reader.GetInt32(1);
                    total += cnt;
                    switch (kind)
                    {
                        case "Student": students = cnt; break;
                        case "Enrollment": enrollments = cnt; break;
                        case "Class": classes = cnt; break;
                        case "Faculty": faculty = cnt; break;
                        case "Course": courses = cnt; break;
                    }
                }
            }

            string? cursor = null;
            DateTimeOffset? lastSynced = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT cursor, last_synced_utc FROM sync_state WHERE scope_key = $k LIMIT 1;";
                cmd.Parameters.AddWithValue("$k", scopeKey);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    cursor = reader.IsDBNull(0) ? null : reader.GetString(0);
                    if (!reader.IsDBNull(1) && DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    {
                        lastSynced = parsed;
                    }
                }
            }

            return new MirrorStatsSnapshot(total, students, enrollments, classes, faculty, courses, cursor, lastSynced);
        }
    }

    public int ApplyDelta(string scopeKey, DeltaSyncEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || envelope.Data is null)
        {
            return 0;
        }

        var upserts = new List<MirrorRecordRow>(256);
        var deletions = new List<(string Kind, string Id)>();

        if (envelope.Data.Students is { } students)
        {
            foreach (var s in students.Upserts ?? [])
            {
                if (string.IsNullOrWhiteSpace(s.Id)) continue;
                var name = string.IsNullOrWhiteSpace(s.FullName) ? (s.StudentId ?? $"Student #{s.Id}") : s.FullName;
                upserts.Add(new MirrorRecordRow(
                    Kind: "Student",
                    Id: s.Id,
                    PrimaryCode: s.StudentId ?? string.Empty,
                    Title: name,
                    Subtitle: JoinDot(s.StudentId, s.Program, s.YearLevel, s.Status),
                    Keywords: $"{s.StudentId} {s.Lrn} {s.Email} {s.Phone} {s.Program} {s.ProgramTitle} {s.Status}",
                    NavigationHint: s.StudentId ?? s.Id,
                    Status: s.Status ?? "Active",
                    Balance: 0,
                    UpdatedAtUtc: ParseUtc(s.UpdatedAt)));
            }
            foreach (var id in students.DeletedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) deletions.Add(("Student", id));
            }
        }

        if (envelope.Data.Enrollments is { } enrollments)
        {
            foreach (var e in enrollments.Upserts ?? [])
            {
                if (string.IsNullOrWhiteSpace(e.Id)) continue;
                var balPart = e.Balance > 0 ? $"Bal ₱{e.Balance:N0}" : "Paid";
                upserts.Add(new MirrorRecordRow(
                    Kind: "Enrollment",
                    Id: e.Id,
                    PrimaryCode: e.StudentId ?? e.Id,
                    Title: string.IsNullOrWhiteSpace(e.StudentName) ? $"Enrollment #{e.Id}" : e.StudentName,
                    Subtitle: JoinDot(e.Program, e.YearLevel > 0 ? $"Yr {e.YearLevel}" : null, e.Status, balPart),
                    Keywords: $"{e.StudentId} {e.Email} {e.Program} {e.SchoolYear} sem {e.Semester} {e.Status}",
                    NavigationHint: e.StudentId ?? e.Id,
                    Status: e.Status ?? "Pending",
                    Balance: e.Balance,
                    UpdatedAtUtc: ParseUtc(e.UpdatedAt)));
            }
            foreach (var id in enrollments.DeletedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) deletions.Add(("Enrollment", id));
            }
        }

        if (envelope.Data.Classes is { } classes)
        {
            foreach (var c in classes.Upserts ?? [])
            {
                if (string.IsNullOrWhiteSpace(c.Id)) continue;
                var code = string.IsNullOrWhiteSpace(c.SubjectCode) ? "CLASS" : c.SubjectCode;
                var title = string.IsNullOrWhiteSpace(c.SubjectTitle) ? code : c.SubjectTitle;
                upserts.Add(new MirrorRecordRow(
                    Kind: "Class",
                    Id: c.Id,
                    PrimaryCode: code,
                    Title: $"{code} · {title}",
                    Subtitle: JoinDot(c.Section, c.FacultyName, c.RoomName, $"{c.EnrolledCount}/{c.Capacity} seats"),
                    Keywords: $"{code} {title} {c.Section} {c.FacultyName} {c.RoomName} {c.SchoolYear}",
                    NavigationHint: code,
                    Status: "Active",
                    Balance: 0,
                    UpdatedAtUtc: ParseUtc(c.UpdatedAt)));
            }
            foreach (var id in classes.DeletedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) deletions.Add(("Class", id));
            }
        }

        if (envelope.Data.Faculty is { } faculty)
        {
            foreach (var f in faculty.Upserts ?? [])
            {
                if (string.IsNullOrWhiteSpace(f.Id)) continue;
                upserts.Add(new MirrorRecordRow(
                    Kind: "Faculty",
                    Id: f.Id,
                    PrimaryCode: f.FacultyId ?? f.Id,
                    Title: string.IsNullOrWhiteSpace(f.FullName) ? "Faculty" : f.FullName,
                    Subtitle: JoinDot(f.Department, f.Position, f.Email),
                    Keywords: $"{f.FacultyId} {f.Email} {f.Department} {f.Position} {f.Status}",
                    NavigationHint: f.FullName ?? f.Id,
                    Status: f.Status ?? "active",
                    Balance: 0,
                    UpdatedAtUtc: ParseUtc(f.UpdatedAt)));
            }
            foreach (var id in faculty.DeletedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) deletions.Add(("Faculty", id));
            }
        }

        if (envelope.Data.Courses is { } courses)
        {
            foreach (var c in courses.Upserts ?? [])
            {
                if (string.IsNullOrWhiteSpace(c.Id)) continue;
                var code = c.Code ?? string.Empty;
                var title = string.IsNullOrWhiteSpace(c.Title) ? code : c.Title;
                upserts.Add(new MirrorRecordRow(
                    Kind: "Course",
                    Id: c.Id,
                    PrimaryCode: code,
                    Title: string.IsNullOrWhiteSpace(code) ? title : $"{code} · {title}",
                    Subtitle: JoinDot("Program", c.Department),
                    Keywords: $"{code} {title} {c.Department}",
                    NavigationHint: code,
                    Status: "Active",
                    Balance: 0,
                    UpdatedAtUtc: ParseUtc(c.UpdatedAt)));
            }
            foreach (var id in courses.DeletedIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id)) deletions.Add(("Course", id));
            }
        }

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);
            using var tx = conn.BeginTransaction();

            UpsertBatchInTransaction(conn, tx, upserts);
            DeleteBatchInTransaction(conn, tx, deletions);

            if (envelope.Meta is not null)
            {
                using var stateCmd = conn.CreateCommand();
                stateCmd.Transaction = tx;
                stateCmd.CommandText = """
                    INSERT INTO sync_state (scope_key, cursor, school_year, semester, last_synced_utc)
                    VALUES ($scope, $cursor, $sy, $sem, $now)
                    ON CONFLICT(scope_key) DO UPDATE SET
                        cursor = COALESCE(excluded.cursor, sync_state.cursor),
                        school_year = excluded.school_year,
                        semester = excluded.semester,
                        last_synced_utc = excluded.last_synced_utc;
                    """;
                stateCmd.Parameters.AddWithValue("$scope", scopeKey);
                stateCmd.Parameters.AddWithValue("$cursor", (object?)envelope.Meta.NextCursor ?? DBNull.Value);
                stateCmd.Parameters.AddWithValue("$sy", envelope.Meta.SchoolYear ?? string.Empty);
                stateCmd.Parameters.AddWithValue("$sem", envelope.Meta.Semester ?? 1);
                stateCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                stateCmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        return upserts.Count + deletions.Count;
    }

    public void UpsertRecords(string scopeKey, IReadOnlyList<MirrorRecordRow> rows)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || rows.Count == 0)
        {
            return;
        }

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);
            using var tx = conn.BeginTransaction();
            UpsertBatchInTransaction(conn, tx, rows);
            tx.Commit();
        }
    }

    /// <summary>
    /// Searches the local SQLite FTS5 mirror in &lt;2ms using BM25 ranking with prefix matching.
    /// </summary>
    public List<MirrorRecordRow> Search(string scopeKey, string? rawQuery, int maxTotal = 16, string? kindFilter = null)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            return [];
        }

        var query = (rawQuery ?? string.Empty).Trim();

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);
            if (string.IsNullOrWhiteSpace(query))
            {
                return ReadRecentRows(conn, maxTotal, kindFilter);
            }

            var ftsQuery = BuildSafeFtsPrefixQuery(query);
            if (string.IsNullOrWhiteSpace(ftsQuery))
            {
                return ReadRecentRows(conn, maxTotal, kindFilter);
            }

            var results = new List<MirrorRecordRow>(maxTotal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.IsNullOrWhiteSpace(kindFilter)
                ? """
                  SELECT r.entity_kind, r.record_id, r.primary_code, r.title, r.subtitle, r.keywords, r.nav_hint, r.status, r.balance, r.updated_at
                  FROM mirror_search_fts f
                  INNER JOIN mirror_records r
                      ON r.entity_kind = f.entity_kind AND r.record_id = f.record_id
                  WHERE mirror_search_fts MATCH $q
                  ORDER BY
                      CASE WHEN LOWER(r.primary_code) = LOWER($exact) THEN 0 ELSE 1 END,
                      bm25(mirror_search_fts, 0.0, 0.0, 10.0, 6.0, 2.0, 1.0),
                      r.updated_at DESC
                  LIMIT $limit;
                  """
                : """
                  SELECT r.entity_kind, r.record_id, r.primary_code, r.title, r.subtitle, r.keywords, r.nav_hint, r.status, r.balance, r.updated_at
                  FROM mirror_search_fts f
                  INNER JOIN mirror_records r
                      ON r.entity_kind = f.entity_kind AND r.record_id = f.record_id
                  WHERE mirror_search_fts MATCH $q AND r.entity_kind = $kind
                  ORDER BY
                      CASE WHEN LOWER(r.primary_code) = LOWER($exact) THEN 0 ELSE 1 END,
                      bm25(mirror_search_fts, 0.0, 0.0, 10.0, 6.0, 2.0, 1.0),
                      r.updated_at DESC
                  LIMIT $limit;
                  """;

            cmd.Parameters.AddWithValue("$q", ftsQuery);
            cmd.Parameters.AddWithValue("$exact", query);
            cmd.Parameters.AddWithValue("$limit", maxTotal);
            if (!string.IsNullOrWhiteSpace(kindFilter))
            {
                cmd.Parameters.AddWithValue("$kind", kindFilter);
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(ReadRow(reader));
            }

            return results;
        }
    }

    public void ClearScope(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            return;
        }

        lock (GetScopeLock(scopeKey))
        {
            using var conn = OpenConnection(scopeKey);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM mirror_records; DELETE FROM mirror_search_fts; DELETE FROM sync_state;";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    /// <summary>
    /// Converts free-form user text into a safe FTS5 prefix-AND query so hyphens,
    /// parentheses, quotes, or colons (e.g. "2026-0192" or "BSCS (3A)") never throw syntax errors.
    /// </summary>
    public static string BuildSafeFtsPrefixQuery(string rawQuery)
    {
        var sb = new StringBuilder(rawQuery.Length + 16);
        var tokenStart = -1;

        void FlushToken(int start, int length)
        {
            if (length <= 0) return;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append('"');
            sb.Append(rawQuery, start, length);
            sb.Append("\"*");
        }

        for (var i = 0; i < rawQuery.Length; i++)
        {
            var c = rawQuery[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (tokenStart < 0) tokenStart = i;
            }
            else if (tokenStart >= 0)
            {
                FlushToken(tokenStart, i - tokenStart);
                tokenStart = -1;
            }
        }

        if (tokenStart >= 0)
        {
            FlushToken(tokenStart, rawQuery.Length - tokenStart);
        }

        return sb.ToString();
    }

    private static List<MirrorRecordRow> ReadRecentRows(SqliteConnection conn, int maxTotal, string? kindFilter)
    {
        var results = new List<MirrorRecordRow>(maxTotal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(kindFilter)
            ? """
              SELECT entity_kind, record_id, primary_code, title, subtitle, keywords, nav_hint, status, balance, updated_at
              FROM mirror_records
              ORDER BY updated_at DESC
              LIMIT $limit;
              """
            : """
              SELECT entity_kind, record_id, primary_code, title, subtitle, keywords, nav_hint, status, balance, updated_at
              FROM mirror_records
              WHERE entity_kind = $kind
              ORDER BY updated_at DESC
              LIMIT $limit;
              """;

        cmd.Parameters.AddWithValue("$limit", maxTotal);
        if (!string.IsNullOrWhiteSpace(kindFilter))
        {
            cmd.Parameters.AddWithValue("$kind", kindFilter);
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadRow(reader));
        }

        return results;
    }

    private static MirrorRecordRow ReadRow(SqliteDataReader reader) =>
        new(
            Kind: reader.GetString(0),
            Id: reader.GetString(1),
            PrimaryCode: reader.GetString(2),
            Title: reader.GetString(3),
            Subtitle: reader.GetString(4),
            Keywords: reader.GetString(5),
            NavigationHint: reader.GetString(6),
            Status: reader.GetString(7),
            Balance: reader.GetDouble(8),
            UpdatedAtUtc: ParseUtc(reader.GetString(9)));

    private static void UpsertBatchInTransaction(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<MirrorRecordRow> rows)
    {
        if (rows.Count == 0) return;

        using var upsertRec = conn.CreateCommand();
        upsertRec.Transaction = tx;
        upsertRec.CommandText = """
            INSERT INTO mirror_records (entity_kind, record_id, primary_code, title, subtitle, keywords, nav_hint, status, balance, updated_at)
            VALUES ($kind, $id, $code, $title, $sub, $kw, $nav, $status, $bal, $upd)
            ON CONFLICT(entity_kind, record_id) DO UPDATE SET
                primary_code = excluded.primary_code,
                title = excluded.title,
                subtitle = excluded.subtitle,
                keywords = excluded.keywords,
                nav_hint = excluded.nav_hint,
                status = excluded.status,
                balance = excluded.balance,
                updated_at = excluded.updated_at;
            """;
        var pKind = upsertRec.Parameters.Add("$kind", SqliteType.Text);
        var pId = upsertRec.Parameters.Add("$id", SqliteType.Text);
        var pCode = upsertRec.Parameters.Add("$code", SqliteType.Text);
        var pTitle = upsertRec.Parameters.Add("$title", SqliteType.Text);
        var pSub = upsertRec.Parameters.Add("$sub", SqliteType.Text);
        var pKw = upsertRec.Parameters.Add("$kw", SqliteType.Text);
        var pNav = upsertRec.Parameters.Add("$nav", SqliteType.Text);
        var pStatus = upsertRec.Parameters.Add("$status", SqliteType.Text);
        var pBal = upsertRec.Parameters.Add("$bal", SqliteType.Real);
        var pUpd = upsertRec.Parameters.Add("$upd", SqliteType.Text);

        using var delFts = conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM mirror_search_fts WHERE entity_kind = $kind AND record_id = $id;";
        var dKind = delFts.Parameters.Add("$kind", SqliteType.Text);
        var dId = delFts.Parameters.Add("$id", SqliteType.Text);

        using var insFts = conn.CreateCommand();
        insFts.Transaction = tx;
        insFts.CommandText = """
            INSERT INTO mirror_search_fts (entity_kind, record_id, primary_code, title, subtitle, keywords)
            VALUES ($kind, $id, $code, $title, $sub, $kw);
            """;
        var fKind = insFts.Parameters.Add("$kind", SqliteType.Text);
        var fId = insFts.Parameters.Add("$id", SqliteType.Text);
        var fCode = insFts.Parameters.Add("$code", SqliteType.Text);
        var fTitle = insFts.Parameters.Add("$title", SqliteType.Text);
        var fSub = insFts.Parameters.Add("$sub", SqliteType.Text);
        var fKw = insFts.Parameters.Add("$kw", SqliteType.Text);

        foreach (var row in rows)
        {
            var upd = (row.UpdatedAtUtc == default ? DateTimeOffset.UtcNow : row.UpdatedAtUtc)
                .ToUniversalTime()
                .ToString("O", CultureInfo.InvariantCulture);

            pKind.Value = row.Kind;
            pId.Value = row.Id;
            pCode.Value = row.PrimaryCode;
            pTitle.Value = row.Title;
            pSub.Value = row.Subtitle;
            pKw.Value = row.Keywords;
            pNav.Value = row.NavigationHint;
            pStatus.Value = row.Status;
            pBal.Value = row.Balance;
            pUpd.Value = upd;
            upsertRec.ExecuteNonQuery();

            dKind.Value = row.Kind;
            dId.Value = row.Id;
            delFts.ExecuteNonQuery();

            fKind.Value = row.Kind;
            fId.Value = row.Id;
            fCode.Value = row.PrimaryCode;
            fTitle.Value = row.Title;
            fSub.Value = row.Subtitle;
            fKw.Value = row.Keywords;
            insFts.ExecuteNonQuery();
        }
    }

    private static void DeleteBatchInTransaction(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<(string Kind, string Id)> deletions)
    {
        if (deletions.Count == 0) return;

        using var delRec = conn.CreateCommand();
        delRec.Transaction = tx;
        delRec.CommandText = "DELETE FROM mirror_records WHERE entity_kind = $kind AND record_id = $id;";
        var rKind = delRec.Parameters.Add("$kind", SqliteType.Text);
        var rId = delRec.Parameters.Add("$id", SqliteType.Text);

        using var delFts = conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM mirror_search_fts WHERE entity_kind = $kind AND record_id = $id;";
        var fKind = delFts.Parameters.Add("$kind", SqliteType.Text);
        var fId = delFts.Parameters.Add("$id", SqliteType.Text);

        foreach (var (kind, id) in deletions)
        {
            rKind.Value = kind;
            rId.Value = id;
            delRec.ExecuteNonQuery();

            fKind.Value = kind;
            fId.Value = id;
            delFts.ExecuteNonQuery();
        }
    }

    private SqliteConnection OpenConnection(string scopeKey)
    {
        Directory.CreateDirectory(_rootDir);
        var dbPath = GetDatabasePath(scopeKey);
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        };

        var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        if (!_initializedScopes.ContainsKey(scopeKey))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA temp_store = MEMORY;
                PRAGMA cache_size = -16000;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS sync_state (
                    scope_key TEXT PRIMARY KEY,
                    cursor TEXT NULL,
                    school_year TEXT NOT NULL DEFAULT '',
                    semester INTEGER NOT NULL DEFAULT 1,
                    last_synced_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS mirror_records (
                    entity_kind TEXT NOT NULL,
                    record_id TEXT NOT NULL,
                    primary_code TEXT NOT NULL,
                    title TEXT NOT NULL,
                    subtitle TEXT NOT NULL,
                    keywords TEXT NOT NULL,
                    nav_hint TEXT NOT NULL,
                    status TEXT NOT NULL,
                    balance REAL NOT NULL DEFAULT 0,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (entity_kind, record_id)
                );

                CREATE INDEX IF NOT EXISTS idx_mirror_records_updated
                    ON mirror_records (updated_at DESC);

                CREATE INDEX IF NOT EXISTS idx_mirror_records_kind_updated
                    ON mirror_records (entity_kind, updated_at DESC);

                CREATE VIRTUAL TABLE IF NOT EXISTS mirror_search_fts USING fts5(
                    entity_kind UNINDEXED,
                    record_id UNINDEXED,
                    primary_code,
                    title,
                    subtitle,
                    keywords,
                    tokenize = 'unicode61 remove_diacritics 2',
                    prefix = '2 3'
                );
                """;
            cmd.ExecuteNonQuery();
            _initializedScopes[scopeKey] = true;
        }
        else
        {
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            pragma.ExecuteNonQuery();
        }

        return conn;
    }

    private object GetScopeLock(string scopeKey) =>
        _scopeLocks.GetOrAdd(scopeKey, static _ => new object());

    private static string HashScope(string scopeKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(scopeKey.ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private static DateTimeOffset ParseUtc(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return DateTimeOffset.UtcNow;
    }

    private static string JoinDot(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
