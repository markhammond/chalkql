using Chalk.Sessions;
using Microsoft.Data.Sqlite;

namespace Chalk.Sample.Excel;

/// <summary>
/// Connection keys kept in a SQLite file, so that they outlive a restart: the one durable store the sample
/// shows. A host keeps them in its own database the same way: a key's hash, never the key.
/// </summary>
/// <remarks>
/// The hash is unique and indexed, so a handshake finds its key with one lookup; the endpoint then compares
/// the hash it holds with the one it computed in constant time. Each call opens its own connection, which
/// SQLite's pool makes cheap, so the store is safe to share.
/// </remarks>
public sealed class SqliteConnectionKeyStore : IConnectionKeyStore
{
    private readonly string _connectionString;

    public SqliteConnectionKeyStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        using var connection = Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS connection_keys (
                id        TEXT PRIMARY KEY,
                subject   TEXT NOT NULL,
                user_name TEXT NOT NULL,
                label     TEXT NOT NULL,
                hash      BLOB NOT NULL UNIQUE,
                created   INTEGER NOT NULL,
                expires   INTEGER NOT NULL,
                last_used INTEGER NULL,
                revoked   INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS connection_keys_subject ON connection_keys (subject);
            """;
        create.ExecuteNonQuery();

        // A key names the environment it was made in. A file from before it did gains the column, and its
        // keys belong to the environment with no name, as they did.
        using var columns = connection.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('connection_keys') WHERE name = 'environment'";
        if (Convert.ToInt64(columns.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            using var add = connection.CreateCommand();
            add.CommandText = "ALTER TABLE connection_keys ADD COLUMN environment TEXT NOT NULL DEFAULT ''";
            add.ExecuteNonQuery();
        }
    }

    public async ValueTask AddAsync(ConnectionKeyRecord key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var connection = Open();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO connection_keys (id, subject, user_name, label, hash, created, expires, last_used, revoked, environment)
            VALUES ($id, $subject, $user_name, $label, $hash, $created, $expires, $last_used, $revoked, $environment)
            """;
        Bind(insert, key);
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<ConnectionKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> hash, CancellationToken ct)
    {
        await using var connection = Open();
        await using var find = connection.CreateCommand();
        find.CommandText = "SELECT * FROM connection_keys WHERE hash = $hash";
        find.Parameters.AddWithValue("$hash", hash.ToArray());
        return (await ReadAsync(find, ct).ConfigureAwait(false)).FirstOrDefault();
    }

    public async ValueTask<ConnectionKeyRecord?> FindAsync(string id, CancellationToken ct)
    {
        await using var connection = Open();
        await using var find = connection.CreateCommand();
        find.CommandText = "SELECT * FROM connection_keys WHERE id = $id";
        find.Parameters.AddWithValue("$id", id);
        return (await ReadAsync(find, ct).ConfigureAwait(false)).FirstOrDefault();
    }

    public async ValueTask<IReadOnlyList<ConnectionKeyRecord>> ListAsync(string subject, CancellationToken ct)
    {
        await using var connection = Open();
        await using var list = connection.CreateCommand();
        list.CommandText = "SELECT * FROM connection_keys WHERE subject = $subject ORDER BY created";
        list.Parameters.AddWithValue("$subject", subject);
        return await ReadAsync(list, ct).ConfigureAwait(false);
    }

    public async ValueTask UpdateAsync(ConnectionKeyRecord key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var connection = Open();
        await using var update = connection.CreateCommand();
        update.CommandText = """
            UPDATE connection_keys
            SET subject = $subject, user_name = $user_name, label = $label, hash = $hash,
                created = $created, expires = $expires, last_used = $last_used, revoked = $revoked,
                environment = $environment
            WHERE id = $id
            """;
        Bind(update, key);
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void Bind(SqliteCommand command, ConnectionKeyRecord key)
    {
        command.Parameters.AddWithValue("$id", key.Id);
        command.Parameters.AddWithValue("$subject", key.Subject);
        command.Parameters.AddWithValue("$user_name", key.UserName);
        command.Parameters.AddWithValue("$label", key.Label);
        command.Parameters.AddWithValue("$hash", key.Hash.ToArray());
        command.Parameters.AddWithValue("$created", key.Created.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$expires", key.Expires.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$last_used", (object?)key.LastUsed?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.Parameters.AddWithValue("$revoked", (object?)key.Revoked?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.Parameters.AddWithValue("$environment", key.Environment);
    }

    private static async Task<IReadOnlyList<ConnectionKeyRecord>> ReadAsync(SqliteCommand command, CancellationToken ct)
    {
        var keys = new List<ConnectionKeyRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            keys.Add(new ConnectionKeyRecord
            {
                Id = reader.GetString(reader.GetOrdinal("id")),
                Subject = reader.GetString(reader.GetOrdinal("subject")),
                UserName = reader.GetString(reader.GetOrdinal("user_name")),
                Label = reader.GetString(reader.GetOrdinal("label")),
                Hash = (byte[])reader["hash"],
                Created = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(reader.GetOrdinal("created"))),
                Expires = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(reader.GetOrdinal("expires"))),
                LastUsed = Instant(reader, "last_used"),
                Revoked = Instant(reader, "revoked"),
                Environment = reader.GetString(reader.GetOrdinal("environment")),
            });
        }

        return keys;
    }

    private static DateTimeOffset? Instant(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal));
    }
}
