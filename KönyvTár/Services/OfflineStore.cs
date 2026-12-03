using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace KönyvTár.Services;

internal sealed record PendingCommand(
    long Sequence,
    string CommandId,
    string Type,
    string? Target,
    long? ExpectedVersion,
    string Payload,
    string? LocalId);

internal sealed class OfflineStore
{
    public static OfflineStore Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;

    private OfflineStore()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Konyvtar",
            "offline.sqlite3");
        _databasePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
    }

    public async Task InitializeAsync()
    {
        if (_initialized)
            return;
        await _initializationLock.WaitAsync();
        try
        {
            if (_initialized)
                return;
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
            CREATE TABLE IF NOT EXISTS cache (
                user_id TEXT NOT NULL, collection TEXT NOT NULL, json TEXT NOT NULL,
                PRIMARY KEY (user_id, collection));
            CREATE TABLE IF NOT EXISTS outbox (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL,
                command_id TEXT NOT NULL, entity_key TEXT NOT NULL, type TEXT NOT NULL,
                target TEXT, expected_version INTEGER, payload TEXT NOT NULL, local_id TEXT,
                UNIQUE (user_id, command_id), UNIQUE (user_id, entity_key));
            CREATE TABLE IF NOT EXISTS id_map (
                user_id TEXT NOT NULL, local_id TEXT NOT NULL, remote_id TEXT NOT NULL,
                PRIMARY KEY (user_id, local_id));
            """;
            await command.ExecuteNonQueryAsync();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_databasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    public async Task SaveAsync<T>(string userId, string collection, T value)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO cache(user_id, collection, json) VALUES($user, $collection, $json) ON CONFLICT(user_id, collection) DO UPDATE SET json = excluded.json";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value, JsonOptions));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> LoadAsync<T>(string userId, string collection)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM cache WHERE user_id = $user AND collection = $collection";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$collection", collection);
        var json = await command.ExecuteScalarAsync() as string;
        return json is null ? default : JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    public async Task QueueAsync(
        string userId, string type, string? target, long? expectedVersion,
        object payload, string? localId = null, string? commandId = null, bool coalesce = true)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO outbox(user_id, command_id, entity_key, type, target, expected_version, payload, local_id)
            VALUES($user, $id, $key, $type, $target, $version, $payload, $local)
            ON CONFLICT(user_id, entity_key) DO UPDATE SET
                target = excluded.target, expected_version = excluded.expected_version,
                payload = excluded.payload, local_id = excluded.local_id
            """;
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$id", commandId ?? Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$key", target is null || !coalesce ? Guid.NewGuid().ToString() : $"{type}:{target}");
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
        command.Parameters.AddWithValue("$version", (object?)expectedVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(payload, JsonOptions));
        command.Parameters.AddWithValue("$local", (object?)localId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<PendingCommand>> PendingAsync(string userId)
    {
        var result = new List<PendingCommand>();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sequence, command_id, type, target, expected_version, payload, local_id FROM outbox WHERE user_id = $user ORDER BY sequence";
        command.Parameters.AddWithValue("$user", userId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(new PendingCommand(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        return result;
    }

    public async Task RemovePendingAsync(long sequence)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM outbox WHERE sequence = $sequence";
        command.Parameters.AddWithValue("$sequence", sequence);
        await command.ExecuteNonQueryAsync();
    }

    public async Task UpdateExpectedVersionAsync(string userId, string target, long version)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox SET expected_version = $version WHERE user_id = $user AND target = $target";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$version", version);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<int> PendingCountAsync(string userId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM outbox WHERE user_id = $user";
        command.Parameters.AddWithValue("$user", userId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public async Task CancelLocalBorrowingAsync(string userId, string localId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM outbox WHERE user_id = $user AND (local_id = $local OR target = $local)";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$local", localId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> ResolveIdAsync(string userId, string localId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT remote_id FROM id_map WHERE user_id = $user AND local_id = $local";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$local", localId);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task MapIdAsync(string userId, string localId, string remoteId)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO id_map(user_id, local_id, remote_id) VALUES($user, $local, $remote) ON CONFLICT(user_id, local_id) DO UPDATE SET remote_id = excluded.remote_id";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$local", localId);
        command.Parameters.AddWithValue("$remote", remoteId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RemapPendingTargetAsync(string userId, string type, string oldTarget, string newTarget, long currentSequence)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox SET target = $new, entity_key = $key WHERE user_id = $user AND type = $type AND target = $old AND sequence != $sequence";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$old", oldTarget);
        command.Parameters.AddWithValue("$new", newTarget);
        command.Parameters.AddWithValue("$key", $"{type}:{newTarget}");
        command.Parameters.AddWithValue("$sequence", currentSequence);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        await InitializeAsync();
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}
