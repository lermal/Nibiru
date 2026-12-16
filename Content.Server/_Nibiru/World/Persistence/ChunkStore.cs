using System.IO;
using Microsoft.Data.Sqlite;

namespace Content.Server._Nibiru.World.Persistence;

/// <summary>
/// SQLite WAL store for compressed map-chunk tile blobs.
/// Connections are not shared across threads.
/// </summary>
internal sealed class ChunkStore : IDisposable
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();
    private bool _initialized;

    public ChunkStore(string connectionString)
    {
        _connectionString = connectionString;
    }

    public void Initialize()
    {
        using var connection = Open();
        connection.Open();

        Execute(connection, "PRAGMA journal_mode=WAL;");
        Execute(connection, "PRAGMA synchronous=NORMAL;");
        Execute(connection, "PRAGMA busy_timeout=5000;");
        Execute(connection,
            """
            CREATE TABLE IF NOT EXISTS grid_chunks (
                grid_id INTEGER NOT NULL,
                chunk_x INTEGER NOT NULL,
                chunk_y INTEGER NOT NULL,
                tile_data BLOB NOT NULL,
                last_saved TIMESTAMP NOT NULL,
                PRIMARY KEY (grid_id, chunk_x, chunk_y)
            );
            """);
        Execute(connection,
            """
            CREATE TABLE IF NOT EXISTS player_characters (
                user_id TEXT NOT NULL,
                slot INTEGER NOT NULL,
                character_name TEXT NOT NULL,
                grid_id INTEGER NOT NULL,
                pos_x REAL NOT NULL,
                pos_y REAL NOT NULL,
                entity_data BLOB NOT NULL,
                last_saved TIMESTAMP NOT NULL,
                PRIMARY KEY (user_id, slot)
            );
            """);
        Execute(connection,
            """
            CREATE TABLE IF NOT EXISTS factions (
                name TEXT NOT NULL PRIMARY KEY,
                data BLOB NOT NULL,
                last_saved TIMESTAMP NOT NULL
            );
            """);
        Execute(connection,
            """
            CREATE TABLE IF NOT EXISTS deleted_factions (
                name TEXT NOT NULL PRIMARY KEY
            );
            """);
        Execute(connection,
            """
            CREATE TABLE IF NOT EXISTS faction_research (
                name TEXT NOT NULL PRIMARY KEY,
                data BLOB NOT NULL,
                last_saved TIMESTAMP NOT NULL
            );
            """);

        _initialized = true;
    }

    public bool TryGetChunk(int gridId, int chunkX, int chunkY, out byte[] tileData)
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT tile_data FROM grid_chunks WHERE grid_id = @grid_id AND chunk_x = @chunk_x AND chunk_y = @chunk_y;";
        cmd.Parameters.AddWithValue("@grid_id", gridId);
        cmd.Parameters.AddWithValue("@chunk_x", chunkX);
        cmd.Parameters.AddWithValue("@chunk_y", chunkY);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            tileData = Array.Empty<byte>();
            return false;
        }

        tileData = reader.GetFieldValue<byte[]>(0);
        return true;
    }

    public void UpsertChunks(IReadOnlyList<ChunkBlob> blobs)
    {
        if (blobs.Count == 0)
            return;

        EnsureInitialized();

        lock (_writeLock)
        {
            using var connection = Open();
            connection.Open();
            using var tx = connection.BeginTransaction();

            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO grid_chunks (grid_id, chunk_x, chunk_y, tile_data, last_saved)
                VALUES (@grid_id, @chunk_x, @chunk_y, @tile_data, @last_saved)
                ON CONFLICT(grid_id, chunk_x, chunk_y) DO UPDATE SET
                    tile_data = excluded.tile_data,
                    last_saved = excluded.last_saved;
                """;

            var gridParam = cmd.Parameters.Add("@grid_id", SqliteType.Integer);
            var xParam = cmd.Parameters.Add("@chunk_x", SqliteType.Integer);
            var yParam = cmd.Parameters.Add("@chunk_y", SqliteType.Integer);
            var dataParam = cmd.Parameters.Add("@tile_data", SqliteType.Blob);
            var savedParam = cmd.Parameters.Add("@last_saved", SqliteType.Text);

            var savedAt = DateTime.UtcNow.ToString("o");

            foreach (var blob in blobs)
            {
                gridParam.Value = blob.GridId;
                xParam.Value = blob.ChunkX;
                yParam.Value = blob.ChunkY;
                dataParam.Value = blob.TileData;
                savedParam.Value = savedAt;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public bool TryGetPlayer(string userId, int slot, out PlayerCharacterRecord record)
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT character_name, grid_id, pos_x, pos_y, entity_data
            FROM player_characters
            WHERE user_id = @user_id AND slot = @slot;
            """;
        cmd.Parameters.AddWithValue("@user_id", userId);
        cmd.Parameters.AddWithValue("@slot", slot);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            record = default;
            return false;
        }

        record = new PlayerCharacterRecord(
            userId,
            slot,
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetFloat(2),
            reader.GetFloat(3),
            reader.GetFieldValue<byte[]>(4));
        return true;
    }

    public void UpsertPlayer(PlayerCharacterRecord record)
    {
        EnsureInitialized();

        lock (_writeLock)
        {
            using var connection = Open();
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO player_characters (
                    user_id, slot, character_name, grid_id, pos_x, pos_y, entity_data, last_saved)
                VALUES (
                    @user_id, @slot, @character_name, @grid_id, @pos_x, @pos_y, @entity_data, @last_saved)
                ON CONFLICT(user_id, slot) DO UPDATE SET
                    character_name = excluded.character_name,
                    grid_id = excluded.grid_id,
                    pos_x = excluded.pos_x,
                    pos_y = excluded.pos_y,
                    entity_data = excluded.entity_data,
                    last_saved = excluded.last_saved;
                """;
            cmd.Parameters.AddWithValue("@user_id", record.UserId);
            cmd.Parameters.AddWithValue("@slot", record.Slot);
            cmd.Parameters.AddWithValue("@character_name", record.CharacterName);
            cmd.Parameters.AddWithValue("@grid_id", record.GridId);
            cmd.Parameters.AddWithValue("@pos_x", record.PosX);
            cmd.Parameters.AddWithValue("@pos_y", record.PosY);
            cmd.Parameters.AddWithValue("@entity_data", record.EntityData);
            cmd.Parameters.AddWithValue("@last_saved", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    public void UpsertFaction(string name, byte[] data)
    {
        EnsureInitialized();

        lock (_writeLock)
        {
            using var connection = Open();
            connection.Open();
            using var tx = connection.BeginTransaction();

            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText =
                    """
                    INSERT INTO factions (name, data, last_saved)
                    VALUES (@name, @data, @last_saved)
                    ON CONFLICT(name) DO UPDATE SET
                        data = excluded.data,
                        last_saved = excluded.last_saved;
                    """;
                upsert.Parameters.AddWithValue("@name", name);
                upsert.Parameters.AddWithValue("@data", data);
                upsert.Parameters.AddWithValue("@last_saved", DateTime.UtcNow.ToString("o"));
                upsert.ExecuteNonQuery();
            }

            using (var clearDeleted = connection.CreateCommand())
            {
                clearDeleted.Transaction = tx;
                clearDeleted.CommandText = "DELETE FROM deleted_factions WHERE name = @name;";
                clearDeleted.Parameters.AddWithValue("@name", name);
                clearDeleted.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void DeleteFaction(string name)
    {
        EnsureInitialized();

        lock (_writeLock)
        {
            using var connection = Open();
            connection.Open();
            using var tx = connection.BeginTransaction();

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM factions WHERE name = @name;";
                delete.Parameters.AddWithValue("@name", name);
                delete.ExecuteNonQuery();
            }

            using (var deleteResearch = connection.CreateCommand())
            {
                deleteResearch.Transaction = tx;
                deleteResearch.CommandText = "DELETE FROM faction_research WHERE name = @name;";
                deleteResearch.Parameters.AddWithValue("@name", name);
                deleteResearch.ExecuteNonQuery();
            }

            using (var tombstone = connection.CreateCommand())
            {
                tombstone.Transaction = tx;
                tombstone.CommandText =
                    "INSERT OR IGNORE INTO deleted_factions (name) VALUES (@name);";
                tombstone.Parameters.AddWithValue("@name", name);
                tombstone.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<FactionRecord> GetAllFactions()
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, data FROM factions;";

        var factions = new List<FactionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            factions.Add(new FactionRecord(
                reader.GetString(0),
                reader.GetFieldValue<byte[]>(1)));
        }

        return factions;
    }

    public bool IsFactionDeleted(string name)
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM deleted_factions WHERE name = @name;";
        cmd.Parameters.AddWithValue("@name", name);

        using var reader = cmd.ExecuteReader();
        return reader.Read();
    }

    public List<string> GetPlayerNames(string userId)
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT character_name FROM player_characters WHERE user_id = @user_id;";
        cmd.Parameters.AddWithValue("@user_id", userId);

        var names = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public void UpsertFactionResearch(string name, byte[] data)
    {
        EnsureInitialized();

        lock (_writeLock)
        {
            using var connection = Open();
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO faction_research (name, data, last_saved)
                VALUES (@name, @data, @last_saved)
                ON CONFLICT(name) DO UPDATE SET
                    data = excluded.data,
                    last_saved = excluded.last_saved;
                """;
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@data", data);
            cmd.Parameters.AddWithValue("@last_saved", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    public bool TryGetFactionResearch(string name, out byte[] data)
    {
        EnsureInitialized();

        using var connection = Open();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT data FROM faction_research WHERE name = @name;";
        cmd.Parameters.AddWithValue("@name", name);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            data = Array.Empty<byte>();
            return false;
        }

        data = reader.GetFieldValue<byte[]>(0);
        return true;
    }

    public void Dispose()
    {
        _initialized = false;
    }

    private SqliteConnection Open()
    {
        return new SqliteConnection(_connectionString);
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
            throw new InvalidOperationException("ChunkStore has not been initialized.");
    }
}

internal readonly record struct ChunkBlob(int GridId, int ChunkX, int ChunkY, byte[] TileData);

internal readonly record struct PlayerCharacterRecord(
    string UserId,
    int Slot,
    string CharacterName,
    int GridId,
    float PosX,
    float PosY,
    byte[] EntityData);

internal readonly record struct FactionRecord(string Name, byte[] Data);
