using Robust.Shared.Configuration;

namespace Content.Shared.CCVar;

public sealed partial class CCVars
{
    public static readonly CVarDef<int> ZLevelsCount =
        CVarDef.Create("world.z_levels_count", 2, CVar.SERVER);

    /// <summary>
    /// Enables SQLite write-back persistence for map grid chunks.
    /// </summary>
    public static readonly CVarDef<bool> ChunkPersistenceEnabled =
        CVarDef.Create("nibiru.chunk_persistence", true, CVar.SERVERONLY);

    /// <summary>
    /// Path to the chunk SQLite database, relative to the server UserData directory.
    /// </summary>
    public static readonly CVarDef<string> ChunkDbPath =
        CVarDef.Create("nibiru.chunk_db_path", "nibiru/chunks.db", CVar.SERVERONLY);

    /// <summary>
    /// Interval in seconds between write-back flushes of dirty chunks.
    /// </summary>
    public static readonly CVarDef<float> ChunkSaveInterval =
        CVarDef.Create("nibiru.chunk_save_interval", 30f, CVar.SERVERONLY);

    /// <summary>
    /// World-unit radius around players used to load persisted chunks.
    /// </summary>
    public static readonly CVarDef<float> ChunkLoadRange =
        CVarDef.Create("nibiru.chunk_load_range", 48f, CVar.SERVERONLY);
}
