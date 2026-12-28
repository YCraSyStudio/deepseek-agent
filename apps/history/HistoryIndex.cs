using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ydsa.History;

public sealed record HistoryScope(string UserId, string WorkspaceId, string ConversationId);
public sealed record AuthorizedTurn(string Id, string Revision, string RedactedText,
    long Sequence, DateTimeOffset? ExpiresAt);
public sealed record Candidate(string Id, string Revision);
public enum IndexStatus { Ready, Disabled, Stale, Unavailable }
public sealed record SearchResult(IndexStatus Status, IReadOnlyList<Candidate> Candidates);

/// <summary>One private cache per scope. The host owns authorization and source generations.</summary>
public sealed class HistoryIndex
{
    private readonly string path;
    private readonly string key;
    private readonly TimeProvider clock;

    public HistoryIndex(string privateCacheRoot, HistoryScope scope, TimeProvider? clock = null)
    {
        if (!Path.IsPathFullyQualified(privateCacheRoot))
            throw new ArgumentException("Expected an absolute cache root.");
        RequireId(scope.UserId);
        RequireId(scope.WorkspaceId);
        RequireId(scope.ConversationId);
        key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope)));
        path = Path.Combine(privateCacheRoot, "ydsa-fts-v1", key + ".sqlite");
        this.clock = clock ?? TimeProvider.System;
    }

    private static void RequireId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            throw new ArgumentException("Expected a non-empty identifier.");
    }

    public IndexStatus Rebuild(bool enabled, string generation, IEnumerable<AuthorizedTurn> snapshot)
    {
        if (!enabled) return Purge();
        RequireId(generation);
        return Run(true, db =>
        {
            db.Execute("""
                DROP TABLE IF EXISTS docs;
                DROP TABLE IF EXISTS turns;
                DROP TABLE IF EXISTS state;
                CREATE TABLE state(scope TEXT PRIMARY KEY, generation TEXT NOT NULL);
                CREATE TABLE turns(id TEXT NOT NULL UNIQUE, revision TEXT NOT NULL,
                    seq INTEGER NOT NULL, expires INTEGER);
                CREATE INDEX expiration ON turns(expires);
                CREATE VIRTUAL TABLE docs USING fts5(body, tokenize="unicode61 remove_diacritics 2 tokenchars '_'");
                INSERT INTO docs(docs,rank) VALUES('secure-delete',1);
                """);
            foreach (var turn in snapshot) Insert(db, turn);
            db.Execute("INSERT INTO state VALUES($p0,$p1)", key, generation);
            return IndexStatus.Ready;
        });
    }

    /// <summary>Apply a complete generation transition. A removal wins unless also replaced.</summary>
    public IndexStatus Apply(bool enabled, string previous, string generation,
        IEnumerable<string> removed, IEnumerable<AuthorizedTurn> replacements)
    {
        if (!enabled) return Purge();
        RequireId(previous);
        RequireId(generation);
        if (previous == generation) throw new ArgumentException("Expected a new generation.");
        return Run(false, db =>
        {
            if (!Current(db, previous)) return IndexStatus.Stale;
            foreach (var id in removed) Delete(db, id);
            foreach (var turn in replacements)
            {
                Delete(db, turn.Id);
                Insert(db, turn);
            }
            Expire(db);
            db.Execute("UPDATE state SET generation=$p0 WHERE scope=$p1", generation, key);
            return IndexStatus.Ready;
        });
    }

    public IndexStatus Sweep(bool enabled) => enabled ? Run(false, db =>
    {
        Expire(db);
        return IndexStatus.Ready;
    }) : Purge();

    public IndexStatus Purge() => Run(false, db =>
    {
        db.Execute("DELETE FROM docs; DELETE FROM turns; DELETE FROM state;");
        return IndexStatus.Disabled;
    }, IndexStatus.Disabled);

    public SearchResult Search(bool enabled, string generation, string query, int limit = 10)
    {
        if (!enabled) return new(IndexStatus.Disabled, []);
        RequireId(generation);
        var terms = Regex.Matches(query[..Math.Min(query.Length, 1024)], @"[\p{L}\p{N}_][\p{L}\p{N}\p{M}_]*")
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(24)
            .Select(word => "\"" + word.Replace("\"", "\"\"") + "\"");
        var expression = string.Join(" OR ", terms);
        List<Candidate> hits = [];
        var status = Run(false, db =>
        {
            if (!Current(db, generation)) return IndexStatus.Stale;
            if (expression.Length == 0 || limit <= 0) return IndexStatus.Ready;
            using var command = db.Command("""
                SELECT t.id,t.revision FROM docs JOIN turns t ON t.rowid=docs.rowid
                WHERE docs MATCH $p0 AND (t.expires IS NULL OR t.expires > $p1)
                ORDER BY rank,t.seq DESC,t.id LIMIT $p2
                """, expression, clock.GetUtcNow().UtcTicks, Math.Min(limit, 10));
            using var reader = command.ExecuteReader();
            while (reader.Read()) hits.Add(new(reader.GetString(0), reader.GetString(1)));
            return IndexStatus.Ready;
        }, readOnly: true);
        return new(status, status == IndexStatus.Ready ? hits : []);
    }

    private bool Current(Session db, string generation)
    {
        using var command = db.Command("SELECT generation FROM state WHERE scope=$p0", key);
        return command.ExecuteScalar() as string == generation;
    }

    private void Insert(Session db, AuthorizedTurn turn)
    {
        RequireId(turn.Id);
        RequireId(turn.Revision);
        if (turn.ExpiresAt <= clock.GetUtcNow() || string.IsNullOrWhiteSpace(turn.RedactedText)) return;
        db.Execute("INSERT INTO turns VALUES($p0,$p1,$p2,$p3)",
            turn.Id, turn.Revision, turn.Sequence, turn.ExpiresAt?.UtcTicks);
        db.Execute("INSERT INTO docs(rowid,body) VALUES(last_insert_rowid(),$p0)", turn.RedactedText);
    }

    private static void Delete(Session db, string id)
    {
        RequireId(id);
        db.Execute("""
            DELETE FROM docs WHERE rowid IN (SELECT rowid FROM turns WHERE id=$p0);
            DELETE FROM turns WHERE id=$p0;
            """, id);
    }

    private void Expire(Session db) => db.Execute("""
        DELETE FROM docs WHERE rowid IN (SELECT rowid FROM turns WHERE expires <= $p0);
        DELETE FROM turns WHERE expires <= $p0;
        """, clock.GetUtcNow().UtcTicks);

    private IndexStatus Run(bool create, Func<Session, IndexStatus> action,
        IndexStatus missing = IndexStatus.Stale, bool readOnly = false)
    {
        try
        {
            if (create) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            else
            {
                try { File.GetAttributes(path); }
                catch (FileNotFoundException) { return missing; }
                catch (DirectoryNotFoundException) { return missing; }
            }

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = readOnly ? SqliteOpenMode.ReadOnly :
                    create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using (var setup = connection.CreateCommand())
            {
                setup.CommandText = "PRAGMA temp_store=MEMORY; PRAGMA secure_delete=ON;";
                setup.ExecuteNonQuery();
            }
            using var transaction = connection.BeginTransaction(deferred: readOnly);
            var result = action(new Session(connection, transaction));
            transaction.Commit();
            return result;
        }
        catch (Exception error) when (error is SqliteException or IOException or
            UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or TypeInitializationException or PlatformNotSupportedException)
        {
            return IndexStatus.Unavailable;
        }
    }

    private sealed class Session(SqliteConnection connection, SqliteTransaction transaction)
    {
        public SqliteCommand Command(string sql, params object?[] values)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++)
                command.Parameters.AddWithValue($"$p{i}", values[i] ?? DBNull.Value);
            return command;
        }

        public void Execute(string sql, params object?[] values)
        {
            using var command = Command(sql, values);
            command.ExecuteNonQuery();
        }
    }
}
