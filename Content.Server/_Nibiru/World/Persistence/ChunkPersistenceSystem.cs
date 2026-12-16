using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._Nibiru.SaveLoad;
using Content.Server.Decals;
using Content.Server.Parallax;
using Content.Shared._CE.ZLevels.Core.Components;
using Content.Shared.CCVar;
using Content.Shared.Ghost;
using Content.Shared.GameTicking;
using Content.Shared.Tag;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Map.Events;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._Nibiru.World.Persistence;

/// <summary>
/// Persists MapGrid 16x16 chunks (tiles, entities, decals) to a local SQLite WAL database.
/// Entity YAML is captured from the live world so loaded entities receive new UIDs.
/// Compression and SQLite writes run on a background task every <see cref="CCVars.ChunkSaveInterval"/>.
/// </summary>
public sealed partial class ChunkPersistenceSystem : EntitySystem
{
    [Dependency] private DecalSystem _decals = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IDependencyCollection _deps = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IResourceManager _res = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private TagSystem _tags = default!;

    private const byte BlobVersion = 2;
    private const byte LegacyBlobVersion = 1;
    private const ushort MapChunkSize = 16;
    /// <summary>Matches <c>SharedBiomeSystem.ChunkSize</c>; biome load/unload is the capture unit.</summary>
    private const ushort RegionSize = 8;
    private const int SubCount = 4;

    private static readonly ProtoId<TagPrototype> BiomeMobTag = "BiomeMob";

    private readonly Dictionary<EntityUid, int> _uidToGridId = new();
    private readonly Dictionary<int, EntityUid> _gridIdToUid = new();
    private readonly Dictionary<ChunkKey, ChunkSnapshot> _chunkCache = new();
    private readonly HashSet<ChunkKey> _dirtyChunks = new();
    private readonly HashSet<(ChunkKey Key, int Sub)> _loadedSubs = new();
    private readonly HashSet<EntityUid> _lookupEntities = new();
    private readonly HashSet<EntityUid> _serializeRoots = new();
    private readonly List<(Vector2i GridIndices, Tile Tile)> _applyTiles = new();
    private readonly List<string> _uniqueNames = new();
    private readonly Dictionary<string, ushort> _nameToIndex = new();

    private EntityQuery<ActorComponent> _actorQuery;
    private EntityQuery<GhostComponent> _ghostQuery;
    private EntityQuery<MapComponent> _mapQuery;
    private EntityQuery<MapGridComponent> _gridQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<NibiruSavedPlayerComponent> _savedPlayerQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private ChunkStore? _store;
    private float _saveInterval = 30f;
    private float _saveAccumulator;
    private float _loadRange = 48f;
    private int _suppressDirty;
    private int _flushing;
    private Task? _flushTask;
    private bool _enabled = true;

    public override void Initialize()
    {
        base.Initialize();

        UpdatesBefore.Add(typeof(BiomeSystem));
        _actorQuery = GetEntityQuery<ActorComponent>();
        _ghostQuery = GetEntityQuery<GhostComponent>();
        _mapQuery = GetEntityQuery<MapComponent>();
        _gridQuery = GetEntityQuery<MapGridComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _savedPlayerQuery = GetEntityQuery<NibiruSavedPlayerComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<TileChangedEvent>(OnTileChanged);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoval);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestart);
        SubscribeLocalEvent<TransformComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<EntityTerminatingEvent>(OnEntityTerminating);

        _cfg.OnValueChanged(CCVars.ChunkPersistenceEnabled, OnEnabledChanged, true);
        _cfg.OnValueChanged(CCVars.ChunkSaveInterval, OnSaveIntervalChanged, true);
        _cfg.OnValueChanged(CCVars.ChunkLoadRange, OnLoadRangeChanged, true);

        OpenStore();
    }

    public override void Shutdown()
    {
        FlushDirtyChunks(wait: true);
        _store?.Dispose();
        _store = null;
        ClearRuntimeState();
        base.Shutdown();
    }

    private void OnTileChanged(ref TileChangedEvent ev)
    {
        if (_suppressDirty > 0 || !_enabled)
            return;

        if (!TryGetGridId(ev.Entity, out var gridId))
            return;

        foreach (var change in ev.Changes)
        {
            var chunkIndex = SharedMapSystem.GetChunkIndices(change.GridIndices, MapChunkSize);
            var key = new ChunkKey(gridId, chunkIndex.X, chunkIndex.Y);
            WriteSnapshotTile(key, change.GridIndices, change.NewTile);
            _dirtyChunks.Add(key);
        }
    }

    private void OnGridRemoval(GridRemovalEvent ev)
    {
        if (_uidToGridId.Remove(ev.EntityUid, out var gridId))
            _gridIdToUid.Remove(gridId);
    }

    private void OnRoundRestart(RoundRestartCleanupEvent ev)
    {
        FlushDirtyChunks(wait: true);
        ClearRuntimeState();
    }

    private void OnMapInit(Entity<TransformComponent> ent, ref MapInitEvent args)
    {
        MarkEntityChunkDirty(ent.Owner, ent.Comp);
    }

    private void OnEntityTerminating(ref EntityTerminatingEvent args)
    {
        if (!_xformQuery.TryComp(args.Entity.Owner, out var xform))
            return;

        MarkEntityChunkDirty(args.Entity.Owner, xform);
    }

    /// <summary>
    /// Binds a runtime grid entity to a stable integer id used as <c>grid_id</c> in SQLite.
    /// Z-level depth is the persistent key for Nibiru planet maps.
    /// </summary>
    public void RegisterGrid(EntityUid gridUid, int gridId)
    {
        _uidToGridId[gridUid] = gridId;
        _gridIdToUid[gridId] = gridUid;

        if (!TryComp<MapGridComponent>(gridUid, out var grid))
            return;

        TryLoadMapChunk(gridUid, grid, Vector2i.Zero);
    }

    public void UpsertFaction(string name, byte[] data)
    {
        if (!_enabled || _store == null)
            return;

        _store.UpsertFaction(name, data);
    }

    public void DeleteFaction(string name)
    {
        if (!_enabled || _store == null)
            return;

        _store.DeleteFaction(name);
    }

    internal IReadOnlyList<FactionRecord> GetFactions()
    {
        if (!_enabled || _store == null)
            return Array.Empty<FactionRecord>();

        return _store.GetAllFactions();
    }

    public bool IsFactionDeleted(string name)
    {
        if (!_enabled || _store == null)
            return false;

        return _store.IsFactionDeleted(name);
    }

    public void UpsertFactionResearch(string name, byte[] data)
    {
        if (!_enabled || _store == null)
            return;

        _store.UpsertFactionResearch(name, data);
    }

    public bool TryGetFactionResearch(string name, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (!_enabled || _store == null)
            return false;

        return _store.TryGetFactionResearch(name, out data);
    }

    /// <summary>
    /// Loads the biome-sized region that contains <paramref name="tile"/> if it exists in cache or SQLite.
    /// Returns true when that region was previously captured, so biome generation should not run.
    /// </summary>
    public bool TryLoadChunkAt(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        var origin = SharedMapSystem.GetChunkIndices(tile, RegionSize) * RegionSize;
        return TryLoadRegion(gridUid, grid, origin);
    }

    /// <summary>
    /// Deletes persisted entities and decals in a biome-sized region after it has been captured.
    /// </summary>
    public void PurgeRegion(EntityUid gridUid, MapGridComponent grid, Vector2i tileOrigin, int regionSize)
    {
        if (!_enabled)
            return;

        var origin = SharedMapSystem.GetChunkIndices(tileOrigin, RegionSize) * RegionSize;
        var bounds = RegionBounds(origin, regionSize);

        _suppressDirty++;
        try
        {
            _lookupEntities.Clear();
            _lookup.GetLocalEntitiesIntersecting(gridUid, bounds, _lookupEntities, LookupFlags.Uncontained);

            foreach (var uid in _lookupEntities)
            {
                if (!IsPersistableRoot(uid, gridUid))
                    continue;

                if (!_xformQuery.TryComp(uid, out var xform))
                    continue;

                if (!RegionContainsTile(gridUid, grid, xform, origin, regionSize))
                    continue;

                Del(uid);
            }

            foreach (var (id, _) in _decals.GetDecalsIntersecting(gridUid, bounds))
            {
                _decals.RemoveDecal(gridUid, id);
            }
        }
        finally
        {
            _suppressDirty--;
        }

        if (TryGetGridId(gridUid, out var gridId))
        {
            var mapChunk = SharedMapSystem.GetChunkIndices(origin, MapChunkSize);
            var key = new ChunkKey(gridId, mapChunk.X, mapChunk.Y);
            _loadedSubs.Remove((key, SubIndex(origin, mapChunk * MapChunkSize)));
        }
    }

    public void BeginSuppressTileDirty()
    {
        _suppressDirty++;
    }

    public void EndSuppressTileDirty()
    {
        if (_suppressDirty > 0)
            _suppressDirty--;
    }

    /// <summary>
    /// Copies dirty chunks from the write-back cache and writes them to SQLite on a background thread.
    /// </summary>
    public void FlushDirtyChunks(bool wait = false)
    {
        if (wait)
            WaitForFlush();

        if (_store == null || _dirtyChunks.Count == 0)
            return;

        if (!wait && Interlocked.CompareExchange(ref _flushing, 1, 0) != 0)
            return;

        foreach (var key in _dirtyChunks)
        {
            RefreshLoadedSubs(key);
        }

        var pending = new List<(ChunkKey Key, byte[] Raw)>(_dirtyChunks.Count);
        foreach (var key in _dirtyChunks)
        {
            if (!_chunkCache.TryGetValue(key, out var snapshot))
                continue;

            pending.Add((key, SerializeSnapshot(snapshot)));
        }

        _dirtyChunks.Clear();

        if (pending.Count == 0)
        {
            if (!wait)
                Interlocked.Exchange(ref _flushing, 0);
            return;
        }

        if (wait)
        {
            WriteBlobs(pending);
            return;
        }

        var toWrite = pending;
        _flushTask = Task.Run(() =>
        {
            try
            {
                WriteBlobs(toWrite);
            }
            finally
            {
                Interlocked.Exchange(ref _flushing, 0);
            }
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_enabled || _store == null)
            return;

        LoadChunksAroundPlayers();

        _saveAccumulator += frameTime;
        if (_saveAccumulator < _saveInterval)
            return;

        _saveAccumulator = 0f;
        FlushDirtyChunks();
    }

    private void WriteBlobs(List<(ChunkKey Key, byte[] Raw)> pending)
    {
        if (_store == null)
            return;

        try
        {
            var blobs = new List<ChunkBlob>(pending.Count);
            foreach (var (key, raw) in pending)
            {
                blobs.Add(new ChunkBlob(key.GridId, key.X, key.Y, Compress(raw)));
            }

            _store.UpsertChunks(blobs);
            Log.Info("Wrote {Count} map chunks to SQLite", blobs.Count);
        }
        catch (Exception e)
        {
            Log.Error("Failed to write map chunks to SQLite: {Error}", e);
        }
    }

    private void LoadChunksAroundPlayers()
    {
        foreach (var session in _playerManager.Sessions)
        {
            if (session.AttachedEntity is not { Valid: true } player)
                continue;

            if (!_xformQuery.TryComp(player, out var xform))
                continue;

            if (xform.GridUid is not { Valid: true } gridUid)
                continue;

            if (!TryComp<MapGridComponent>(gridUid, out var grid))
                continue;

            if (!TryGetGridId(gridUid, out _))
                continue;

            var worldPos = _transform.GetWorldPosition(xform);
            var enumerator = new ChunkIndicesEnumerator(worldPos, _loadRange, MapChunkSize);

            while (enumerator.MoveNext(out var chunkIndex))
            {
                TryLoadMapChunk(gridUid, grid, chunkIndex.Value);
            }
        }
    }

    private void TryLoadMapChunk(EntityUid gridUid, MapGridComponent grid, Vector2i chunkIndex)
    {
        var origin = chunkIndex * MapChunkSize;
        for (var sy = 0; sy < MapChunkSize / RegionSize; sy++)
        {
            for (var sx = 0; sx < MapChunkSize / RegionSize; sx++)
            {
                TryLoadRegion(gridUid, grid, origin + new Vector2i(sx * RegionSize, sy * RegionSize));
            }
        }
    }

    private bool TryLoadRegion(EntityUid gridUid, MapGridComponent grid, Vector2i origin)
    {
        if (!TryGetGridId(gridUid, out var gridId))
            return false;

        var mapChunk = SharedMapSystem.GetChunkIndices(origin, MapChunkSize);
        var key = new ChunkKey(gridId, mapChunk.X, mapChunk.Y);
        var sub = SubIndex(origin, mapChunk * MapChunkSize);

        if (!_chunkCache.TryGetValue(key, out var snapshot))
        {
            if (_store == null || !_store.TryGetChunk(gridId, mapChunk.X, mapChunk.Y, out var blob))
                return false;

            if (!TryDeserializeSnapshot(blob, out snapshot))
            {
                Log.Error("Failed to deserialize chunk ({GridId}, {X}, {Y})", gridId, mapChunk.X, mapChunk.Y);
                return false;
            }

            _chunkCache[key] = snapshot;
        }

        if (_loadedSubs.Contains((key, sub)))
            return snapshot.Captured[sub];

        ApplyRegion(gridUid, grid, origin, snapshot, sub);
        _loadedSubs.Add((key, sub));
        return snapshot.Captured[sub] || RegionHasTiles(gridUid, grid, origin);
    }

    private void ApplyRegion(EntityUid gridUid, MapGridComponent grid, Vector2i origin, ChunkSnapshot snapshot, int sub)
    {
        var mapOrigin = SharedMapSystem.GetChunkIndices(origin, MapChunkSize) * MapChunkSize;
        _applyTiles.Clear();

        for (var y = 0; y < RegionSize; y++)
        {
            for (var x = 0; x < RegionSize; x++)
            {
                var tilePos = origin + new Vector2i(x, y);
                var local = tilePos - mapOrigin;
                var tile = snapshot.Tiles[local.X + local.Y * MapChunkSize];
                if (tile.IsEmpty)
                    continue;

                _applyTiles.Add((tilePos, tile));
            }
        }

        _suppressDirty++;
        try
        {
            if (_applyTiles.Count > 0)
                _map.SetTiles(gridUid, grid, _applyTiles);

            ApplyEntities(gridUid, snapshot.EntityYaml[sub]);
            ApplyDecals(gridUid, snapshot.Decals, origin);
        }
        finally
        {
            _suppressDirty--;
        }
    }

    private void ApplyEntities(EntityUid gridUid, string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return;

        using var reader = new StringReader(yaml);
        MappingDataNode? data = null;
        var documentCount = 0;
        foreach (var document in DataNodeParser.ParseYamlStream(reader))
        {
            documentCount++;
            if (documentCount == 1 && document.Root is MappingDataNode mapping)
                data = mapping;
        }

        if (documentCount != 1 || data == null)
        {
            Log.Error("Failed to parse persisted entity YAML for grid {Grid}", ToPrettyString(gridUid));
            return;
        }

        var ev = new BeforeEntityReadEvent();
        RaiseLocalEvent(ev);

        var deserializer = new EntityDeserializer(
            _deps,
            data,
            new DeserializationOptions
            {
                LogOrphanedGrids = false,
                LogInvalidEntities = false,
            },
            ev.RenamedPrototypes,
            ev.DeletedPrototypes);

        if (!deserializer.TryProcessData())
        {
            Log.Error("Failed to process persisted entities for grid {Grid}", ToPrettyString(gridUid));
            return;
        }

        try
        {
            deserializer.CreateEntities();
        }
        catch (Exception e)
        {
            Log.Error("Failed to create persisted entities for grid {Grid}: {Error}", ToPrettyString(gridUid), e);
            _mapLoader.Delete(deserializer.Result);
            return;
        }

        // Physics init forces CanCollide=false in nullspace. Parent to the live grid before StartEntities.
        foreach (var uid in deserializer.Result.Orphans)
        {
            if (!_xformQuery.TryComp(uid, out var xform) || !_metaQuery.TryComp(uid, out var meta))
                continue;

            _transform.SetCoordinates(
                (uid, xform, meta),
                new EntityCoordinates(gridUid, xform.LocalPosition),
                unanchor: false);
        }

        try
        {
            deserializer.StartEntities();
        }
        catch (Exception e)
        {
            Log.Error("Failed to start persisted entities for grid {Grid}: {Error}", ToPrettyString(gridUid), e);
            _mapLoader.Delete(deserializer.Result);
        }
    }

    private void ApplyDecals(EntityUid gridUid, List<PersistedDecal> decals, Vector2i origin)
    {
        var bounds = RegionBounds(origin, RegionSize);
        foreach (var decal in decals)
        {
            if (!bounds.Contains(decal.Coordinates))
                continue;

            _decals.TryAddDecal(
                decal.Id,
                new EntityCoordinates(gridUid, decal.Coordinates),
                out _,
                decal.Color,
                decal.Angle,
                decal.ZIndex,
                decal.Cleanable);
        }
    }

    public void CaptureRegion(EntityUid gridUid, MapGridComponent grid, Vector2i tileOrigin, int regionSize, bool markDirty = true)
    {
        if (!_enabled)
            return;

        if (!TryGetGridId(gridUid, out var gridId))
            return;

        var origin = SharedMapSystem.GetChunkIndices(tileOrigin, RegionSize) * RegionSize;
        var mapChunk = SharedMapSystem.GetChunkIndices(origin, MapChunkSize);
        var mapOrigin = mapChunk * MapChunkSize;
        var key = new ChunkKey(gridId, mapChunk.X, mapChunk.Y);
        var snapshot = GetOrCreateSnapshot(key);
        var sub = SubIndex(origin, mapOrigin);

        for (var y = 0; y < regionSize; y++)
        {
            for (var x = 0; x < regionSize; x++)
            {
                var tilePos = origin + new Vector2i(x, y);
                var tile = _map.TryGetTileRef(gridUid, grid, tilePos, out var tileRef)
                    ? tileRef.Tile
                    : Tile.Empty;
                WriteSnapshotTile(key, tilePos, tile);
            }
        }

        var bounds = RegionBounds(origin, regionSize);
        snapshot.Decals.RemoveAll(decal => bounds.Contains(decal.Coordinates));
        foreach (var (_, decal) in _decals.GetDecalsIntersecting(gridUid, bounds))
        {
            snapshot.Decals.Add(new PersistedDecal(
                decal.Id,
                decal.Coordinates,
                decal.Color,
                decal.Angle,
                decal.ZIndex,
                decal.Cleanable));
        }

        snapshot.EntityYaml[sub] = SerializeEntities(gridUid, grid, origin, regionSize);
        snapshot.Captured[sub] = true;

        if (markDirty)
            _dirtyChunks.Add(key);
    }

    private void WriteSnapshotTile(ChunkKey key, Vector2i gridIndices, Tile tile)
    {
        var snapshot = GetOrCreateSnapshot(key);
        var mapOrigin = new Vector2i(key.X, key.Y) * MapChunkSize;
        var local = gridIndices - mapOrigin;
        if (local.X < 0 || local.Y < 0 || local.X >= MapChunkSize || local.Y >= MapChunkSize)
            return;

        snapshot.Tiles[local.X + local.Y * MapChunkSize] = tile;
    }

    private void RefreshLoadedSubs(ChunkKey key)
    {
        if (!_gridIdToUid.TryGetValue(key.GridId, out var gridUid))
            return;

        if (!TryComp<MapGridComponent>(gridUid, out var grid))
            return;

        var origin = new Vector2i(key.X, key.Y) * MapChunkSize;
        for (var sy = 0; sy < MapChunkSize / RegionSize; sy++)
        {
            for (var sx = 0; sx < MapChunkSize / RegionSize; sx++)
            {
                var regionOrigin = origin + new Vector2i(sx * RegionSize, sy * RegionSize);
                if (!RegionHasTiles(gridUid, grid, regionOrigin))
                    continue;

                CaptureRegion(gridUid, grid, regionOrigin, RegionSize, markDirty: false);
            }
        }
    }

    private string SerializeEntities(EntityUid gridUid, MapGridComponent grid, Vector2i origin, int regionSize)
    {
        _lookupEntities.Clear();
        _lookup.GetLocalEntitiesIntersecting(gridUid, RegionBounds(origin, regionSize), _lookupEntities, LookupFlags.Uncontained);

        _serializeRoots.Clear();
        foreach (var uid in _lookupEntities)
        {
            if (!IsPersistableRoot(uid, gridUid))
                continue;

            if (!_xformQuery.TryComp(uid, out var xform))
                continue;

            if (!RegionContainsTile(gridUid, grid, xform, origin, regionSize))
                continue;

            _serializeRoots.Add(uid);
        }

        if (_serializeRoots.Count == 0)
            return string.Empty;

        var opts = new SerializationOptions
        {
            ErrorOnOrphan = false,
            MissingEntityBehaviour = MissingEntityBehaviour.Ignore,
            EntityExceptionBehaviour = EntityExceptionBehaviour.IgnoreEntityAndChildren,
        };

        try
        {
            var serializer = new EntitySerializer(_deps, opts);
            serializer.OnIsSerializeable += OnIsChunkSerializable;
            serializer.SerializeEntityRecursive(_serializeRoots);
            var data = serializer.Write();

            using var writer = new StringWriter();
            var document = new YamlDocument(data.ToYaml());
            var stream = new YamlStream { document };
            stream.Save(new YamlMappingFix(new Emitter(writer)), false);
            return writer.ToString();
        }
        catch (Exception e)
        {
            Log.Error("Failed to serialize chunk entities on {Grid}: {Error}", ToPrettyString(gridUid), e);
            return string.Empty;
        }
    }

    private void OnIsChunkSerializable(Entity<MetaDataComponent> ent, ref bool serializable)
    {
        if (!serializable)
            return;

        if (_actorQuery.HasComp(ent) ||
            _ghostQuery.HasComp(ent) ||
            _mapQuery.HasComp(ent) ||
            _gridQuery.HasComp(ent) ||
            _savedPlayerQuery.HasComp(ent))
            serializable = false;
    }

    private bool IsPersistableRoot(EntityUid uid, EntityUid gridUid)
    {
        if (uid == gridUid)
            return false;

        if (!_metaQuery.TryComp(uid, out var meta))
            return false;

        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
            return false;

        if (meta.EntityPrototype?.MapSavable == false)
            return false;

        if (_actorQuery.HasComp(uid) ||
            _ghostQuery.HasComp(uid) ||
            _mapQuery.HasComp(uid) ||
            _gridQuery.HasComp(uid) ||
            _savedPlayerQuery.HasComp(uid))
            return false;

        if (_tags.HasTag(uid, BiomeMobTag))
            return false;

        if (!_xformQuery.TryComp(uid, out var xform) || xform.ParentUid != gridUid)
            return false;

        return true;
    }

    private bool RegionContainsTile(EntityUid gridUid, MapGridComponent grid, TransformComponent xform, Vector2i origin, int regionSize)
    {
        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        return tile.X >= origin.X &&
               tile.Y >= origin.Y &&
               tile.X < origin.X + regionSize &&
               tile.Y < origin.Y + regionSize;
    }

    private bool RegionHasTiles(EntityUid gridUid, MapGridComponent grid, Vector2i origin)
    {
        var bounds = RegionBounds(origin, RegionSize);
        var existing = _map.GetLocalTilesEnumerator(gridUid, grid, bounds, ignoreEmpty: true);
        return existing.MoveNext(out _);
    }

    private void MarkEntityChunkDirty(EntityUid uid, TransformComponent xform)
    {
        if (_suppressDirty > 0 || !_enabled)
            return;

        if (xform.GridUid is not { Valid: true } gridUid)
            return;

        if (uid == gridUid)
            return;

        if (!TryGetGridId(gridUid, out var gridId))
            return;

        if (!TryComp<MapGridComponent>(gridUid, out var grid))
            return;

        var tile = _map.LocalToTile(gridUid, grid, xform.Coordinates);
        var chunkIndex = SharedMapSystem.GetChunkIndices(tile, MapChunkSize);
        _dirtyChunks.Add(new ChunkKey(gridId, chunkIndex.X, chunkIndex.Y));
    }

    private ChunkSnapshot GetOrCreateSnapshot(ChunkKey key)
    {
        if (_chunkCache.TryGetValue(key, out var snapshot))
            return snapshot;

        snapshot = new ChunkSnapshot();
        _chunkCache[key] = snapshot;
        return snapshot;
    }

    public bool TryGetGridId(EntityUid gridUid, out int gridId)
    {
        if (_uidToGridId.TryGetValue(gridUid, out gridId))
            return true;

        if (!TryComp<CEZLevelMapComponent>(gridUid, out var zLevel))
            return false;

        gridId = zLevel.Depth;
        _uidToGridId[gridUid] = gridId;
        _gridIdToUid[gridId] = gridUid;
        return true;
    }

    public bool TryGetGridUid(int gridId, out EntityUid gridUid)
    {
        return _gridIdToUid.TryGetValue(gridId, out gridUid);
    }

    private byte[] SerializeSnapshot(ChunkSnapshot snapshot)
    {
        _uniqueNames.Clear();
        _nameToIndex.Clear();
        _uniqueNames.Add(string.Empty);
        _nameToIndex[string.Empty] = 0;

        var nameIndices = new ushort[snapshot.Tiles.Length];
        for (var i = 0; i < snapshot.Tiles.Length; i++)
        {
            var name = ResolveTileName(snapshot.Tiles[i].TypeId);
            if (!_nameToIndex.TryGetValue(name, out var index))
            {
                index = (ushort)_uniqueNames.Count;
                _uniqueNames.Add(name);
                _nameToIndex[name] = index;
            }

            nameIndices[i] = index;
        }

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(BlobVersion);
            writer.Write(MapChunkSize);
            writer.Write((ushort)_uniqueNames.Count);

            foreach (var name in _uniqueNames)
            {
                writer.Write(name);
            }

            for (var i = 0; i < snapshot.Tiles.Length; i++)
            {
                writer.Write(nameIndices[i]);
                writer.Write(snapshot.Tiles[i].Flags);
                writer.Write(snapshot.Tiles[i].Variant);
                writer.Write(snapshot.Tiles[i].RotationMirroring);
            }

            writer.Write((byte)SubCount);
            for (var i = 0; i < SubCount; i++)
            {
                writer.Write(snapshot.Captured[i]);
                writer.Write(snapshot.EntityYaml[i] ?? string.Empty);
            }

            writer.Write(snapshot.Decals.Count);
            foreach (var decal in snapshot.Decals)
            {
                writer.Write(decal.Id);
                writer.Write(decal.Coordinates.X);
                writer.Write(decal.Coordinates.Y);
                writer.Write(decal.Color != null);
                if (decal.Color is { } color)
                {
                    writer.Write(color.RByte);
                    writer.Write(color.GByte);
                    writer.Write(color.BByte);
                    writer.Write(color.AByte);
                }

                writer.Write(decal.Angle.Theta);
                writer.Write(decal.ZIndex);
                writer.Write(decal.Cleanable);
            }
        }

        return stream.ToArray();
    }

    private bool TryDeserializeSnapshot(byte[] compressed, out ChunkSnapshot snapshot)
    {
        snapshot = new ChunkSnapshot();

        byte[] raw;
        try
        {
            raw = Decompress(compressed);
        }
        catch (Exception e)
        {
            Log.Error("Failed to decompress chunk blob: {Error}", e);
            return false;
        }

        using var stream = new MemoryStream(raw, writable: false);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8);

        var version = reader.ReadByte();
        if (version is not (LegacyBlobVersion or BlobVersion))
        {
            Log.Error("Unsupported chunk blob version {Version}", version);
            return false;
        }

        var chunkSize = reader.ReadUInt16();
        if (chunkSize != MapChunkSize)
        {
            Log.Error("Chunk size mismatch: stored {Stored}, grid {Grid}", chunkSize, MapChunkSize);
            return false;
        }

        var uniqueCount = reader.ReadUInt16();
        var names = new string[uniqueCount];
        for (var i = 0; i < uniqueCount; i++)
        {
            names[i] = reader.ReadString();
        }

        var tileCount = chunkSize * chunkSize;
        snapshot.Tiles = new Tile[tileCount];
        for (var i = 0; i < tileCount; i++)
        {
            var nameIndex = reader.ReadUInt16();
            var flags = reader.ReadByte();
            var variant = reader.ReadByte();
            var rotation = reader.ReadByte();

            if (nameIndex >= names.Length)
                continue;

            var name = names[nameIndex];
            if (string.IsNullOrEmpty(name))
            {
                snapshot.Tiles[i] = Tile.Empty;
                continue;
            }

            if (!_tiles.TryGetDefinition(name, out var def))
            {
                Log.Warning("Unknown tile prototype {Proto} in persisted chunk, leaving empty", name);
                snapshot.Tiles[i] = Tile.Empty;
                continue;
            }

            snapshot.Tiles[i] = new Tile(def.TileId, flags, variant, rotation);
        }

        if (version == LegacyBlobVersion)
            return true;

        var subCount = reader.ReadByte();
        if (subCount != SubCount)
        {
            Log.Error("Chunk sub-region count mismatch: stored {Stored}, expected {Expected}", subCount, SubCount);
            return false;
        }

        for (var i = 0; i < SubCount; i++)
        {
            snapshot.Captured[i] = reader.ReadBoolean();
            snapshot.EntityYaml[i] = reader.ReadString();
        }

        var decalCount = reader.ReadInt32();
        snapshot.Decals.Capacity = decalCount;
        for (var i = 0; i < decalCount; i++)
        {
            var id = reader.ReadString();
            var x = reader.ReadSingle();
            var y = reader.ReadSingle();
            Color? color = null;
            if (reader.ReadBoolean())
            {
                color = new Color(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
            }

            var angle = new Angle(reader.ReadDouble());
            var zIndex = reader.ReadInt32();
            var cleanable = reader.ReadBoolean();
            snapshot.Decals.Add(new PersistedDecal(id, new Vector2(x, y), color, angle, zIndex, cleanable));
        }

        return true;
    }

    private string ResolveTileName(int typeId)
    {
        if (typeId == 0)
            return string.Empty;

        return _tiles.TryGetDefinition(typeId, out var def) ? def.ID : string.Empty;
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var input = new MemoryStream(data, writable: false);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        brotli.CopyTo(output);
        return output.ToArray();
    }

    private static Box2 RegionBounds(Vector2i origin, int regionSize)
    {
        return Box2.FromDimensions((Vector2)origin, new Vector2(regionSize, regionSize));
    }

    private static int SubIndex(Vector2i origin, Vector2i mapOrigin)
    {
        var local = origin - mapOrigin;
        return local.X / RegionSize + local.Y / RegionSize * (MapChunkSize / RegionSize);
    }

    private void OpenStore()
    {
        var relative = _cfg.GetCVar(CCVars.ChunkDbPath);
        string connectionString;

        if (_res.UserData.RootDir == null)
        {
            connectionString = "Data Source=:memory:";
            Log.Warning("UserData root is unavailable; using in-memory SQLite for chunk persistence");
        }
        else
        {
            var path = Path.Combine(_res.UserData.RootDir, relative);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            connectionString = $"Data Source={path}";
            Log.Info("Opening chunk persistence database at {Path}", path);
        }

        _store = new ChunkStore(connectionString);
        _store.Initialize();
    }

    private void WaitForFlush()
    {
        try
        {
            _flushTask?.Wait();
        }
        catch (Exception e)
        {
            Log.Error("Chunk flush task failed: {Error}", e);
        }
    }

    private void ClearRuntimeState()
    {
        _uidToGridId.Clear();
        _gridIdToUid.Clear();
        _chunkCache.Clear();
        _dirtyChunks.Clear();
        _loadedSubs.Clear();
        _saveAccumulator = 0f;
    }

    private void OnEnabledChanged(bool value)
    {
        _enabled = value;
    }

    private void OnSaveIntervalChanged(float value)
    {
        _saveInterval = Math.Max(1f, value);
    }

    private void OnLoadRangeChanged(float value)
    {
        _loadRange = Math.Max(8f, value);
    }

    private readonly record struct ChunkKey(int GridId, int X, int Y);

    private readonly record struct PersistedDecal(
        string Id,
        Vector2 Coordinates,
        Color? Color,
        Angle Angle,
        int ZIndex,
        bool Cleanable);

    private sealed class ChunkSnapshot
    {
        public Tile[] Tiles = new Tile[MapChunkSize * MapChunkSize];
        public readonly string[] EntityYaml = ["", "", "", ""];
        public readonly bool[] Captured = new bool[SubCount];
        public readonly List<PersistedDecal> Decals = [];
    }
}
