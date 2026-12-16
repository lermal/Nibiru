using System.IO;
using System.IO.Compression;
using System.Numerics;
using Content.Server._Nibiru.Factions;
using Content.Server._Nibiru.SaveLoad;
using Content.Server.Preferences.Managers;
using Content.Shared._Nibiru.Factions;
using Content.Shared._Nibiru.SaveLoad;
using Content.Shared.CCVar;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.GameTicking;
using Content.Shared.Ghost;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Preferences;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._Nibiru.World.Persistence;

/// <summary>
/// Persists character location and progress (hunger, thirst, damage, MapSavable inventory/hands).
/// Species mobs are <c>save: false</c>, so the body is always spawned from the lobby profile.
/// A new lobby character in another slot, or a replaced name in the same slot, spawns fresh.
/// </summary>
public sealed partial class PlayerPersistenceSystem : EntitySystem
{
    [Dependency] private ChunkPersistenceSystem _chunks = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private FactionSystem _factions = default!;
    [Dependency] private HungerSystem _hunger = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IDependencyCollection _deps = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private IResourceManager _res = default!;
    [Dependency] private IServerPreferencesManager _prefs = default!;
    [Dependency] private MapLoaderSystem _mapLoader = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private ThirstSystem _thirst = default!;

    private const byte ProgressVersion = 1;
    private const string InvPrefix = "inv:";
    private const string HandPrefix = "hand:";

    private EntityQuery<GhostComponent> _ghostQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;
    private ChunkStore? _store;
    private float _saveInterval = 30f;
    private float _saveAccumulator;
    private bool _enabled = true;

    public override void Initialize()
    {
        base.Initialize();

        _ghostQuery = GetEntityQuery<GhostComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<NibiruSavedPlayerComponent, PlayerDetachedEvent>(OnPlayerDetached);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestart);
        SubscribeNetworkEvent<RequestSavedCharacterMessage>(OnRequestSavedCharacters);

        _cfg.OnValueChanged(CCVars.ChunkPersistenceEnabled, OnEnabledChanged, true);
        _cfg.OnValueChanged(CCVars.ChunkSaveInterval, OnSaveIntervalChanged, true);

        OpenStore();
    }

    public override void Shutdown()
    {
        FlushPlayers();
        _store?.Dispose();
        _store = null;
        base.Shutdown();
    }

    private void OnPlayerDetached(Entity<NibiruSavedPlayerComponent> ent, ref PlayerDetachedEvent args)
    {
        SavePlayer(ent, ent.Comp);
    }

    private void OnRoundRestart(RoundRestartCleanupEvent ev)
    {
        FlushPlayers();
    }

    private void OnRequestSavedCharacters(RequestSavedCharacterMessage msg, EntitySessionEventArgs args)
    {
        var names = _store?.GetPlayerNames(args.SenderSession.UserId.ToString()) ?? new List<string>();
        RaiseNetworkEvent(new SavedCharacterAvailableMessage(names), args.SenderSession.Channel);
    }

    public void Bind(EntityUid mob, ICommonSession player, HumanoidCharacterProfile profile)
    {
        var saved = EnsureComp<NibiruSavedPlayerComponent>(mob);
        saved.UserId = player.UserId.ToString();
        saved.Slot = GetSlot(player);
        saved.CharacterName = profile.Name;
        EnsureComp<NibiruNoSSDSleepComponent>(mob);
    }

    public bool TryGetSavedLocation(ICommonSession player, HumanoidCharacterProfile profile, out EntityCoordinates coords)
    {
        coords = default;

        if (!TryGetRecord(player, profile, out var record))
            return false;

        if (!_chunks.TryGetGridUid(record.GridId, out var gridUid) ||
            !TryComp<MapGridComponent>(gridUid, out var grid))
        {
            Log.Error("Saved character for {Player} references missing grid {GridId}", player.Name, record.GridId);
            return false;
        }

        var tile = new Vector2i((int)MathF.Floor(record.PosX), (int)MathF.Floor(record.PosY));
        _chunks.TryLoadChunkAt(gridUid, grid, tile);
        coords = new EntityCoordinates(gridUid, new Vector2(record.PosX, record.PosY));
        return true;
    }

    public void ApplyProgress(EntityUid mob, ICommonSession player, HumanoidCharacterProfile profile)
    {
        if (!TryGetRecord(player, profile, out var record))
            return;

        byte[] data;
        try
        {
            data = Decompress(record.EntityData);
        }
        catch (Exception e)
        {
            Log.Error("Failed to decompress saved progress for {Name}: {Error}", record.CharacterName, e);
            return;
        }

        if (data.Length < 1 || data[0] != ProgressVersion)
            return;

        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(stream);
            reader.ReadByte();

            var hunger = reader.ReadSingle();
            if (!float.IsNaN(hunger) && TryComp<HungerComponent>(mob, out var hungerComp))
                _hunger.SetHunger(mob, hunger, hungerComp);

            var thirst = reader.ReadSingle();
            if (!float.IsNaN(thirst) && TryComp<ThirstComponent>(mob, out var thirstComp))
                _thirst.SetThirst(mob, thirstComp, thirst);

            var damage = new DamageSpecifier();
            var damageCount = reader.ReadInt32();
            for (var i = 0; i < damageCount; i++)
            {
                var type = reader.ReadString();
                damage.DamageDict[type] = reader.ReadSingle();
            }

            if (!damage.Empty)
                _damageable.TryChangeDamage(mob, damage, ignoreResistances: true, interruptsDoAfters: false, ignoreGlobalModifiers: true);

            ClearLoadout(mob);

            var itemCount = reader.ReadInt32();
            for (var i = 0; i < itemCount; i++)
            {
                var slotKey = reader.ReadString();
                var yaml = reader.ReadString();
                TryRestoreItem(mob, slotKey, yaml);
            }

            if (stream.Position < stream.Length)
            {
                var factionName = reader.ReadString();
                var rank = reader.ReadString();
                var isCreator = reader.ReadBoolean();
                _factions.TryRestorePlayerFaction(mob, factionName, rank, isCreator);
            }
        }
        catch (Exception e)
        {
            Log.Error("Failed to apply saved progress for {Name}: {Error}", record.CharacterName, e);
        }
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_enabled || _store == null)
            return;

        _saveAccumulator += frameTime;
        if (_saveAccumulator < _saveInterval)
            return;

        _saveAccumulator = 0f;
        FlushPlayers();
    }

    private bool TryGetRecord(ICommonSession player, HumanoidCharacterProfile profile, out PlayerCharacterRecord record)
    {
        record = default;

        if (!_enabled || _store == null)
            return false;

        var slot = GetSlot(player);
        if (!_store.TryGetPlayer(player.UserId.ToString(), slot, out record))
            return false;

        return string.Equals(record.CharacterName, profile.Name, StringComparison.Ordinal);
    }

    private void FlushPlayers()
    {
        var query = EntityQueryEnumerator<NibiruSavedPlayerComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var saved, out var xform))
        {
            SavePlayer(uid, saved, xform);
        }
    }

    private void SavePlayer(EntityUid uid, NibiruSavedPlayerComponent saved, TransformComponent? xform = null)
    {
        if (!_enabled || _store == null)
            return;

        if (TerminatingOrDeleted(uid) || _ghostQuery.HasComp(uid))
            return;

        if (xform == null && !_xformQuery.TryComp(uid, out xform))
            return;

        if (xform.GridUid is not { Valid: true } gridUid)
            return;

        if (!_chunks.TryGetGridId(gridUid, out var gridId))
            return;

        var world = _transform.GetWorldPosition(xform);
        var local = Vector2.Transform(world, _transform.GetInvWorldMatrix(gridUid));

        try
        {
            _store.UpsertPlayer(new PlayerCharacterRecord(
                saved.UserId,
                saved.Slot,
                saved.CharacterName,
                gridId,
                local.X,
                local.Y,
                Compress(WriteProgress(uid))));
        }
        catch (Exception e)
        {
            Log.Error("Failed to save character {Name} for {User}: {Error}", saved.CharacterName, saved.UserId, e);
        }
    }

    private byte[] WriteProgress(EntityUid uid)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(ProgressVersion);

            if (TryComp<HungerComponent>(uid, out var hunger))
                writer.Write(_hunger.GetHunger(hunger));
            else
                writer.Write(float.NaN);

            if (TryComp<ThirstComponent>(uid, out var thirst))
                writer.Write(_thirst.GetThirst(thirst));
            else
                writer.Write(float.NaN);

            if (TryComp<DamageableComponent>(uid, out var damageable))
            {
                var damage = _damageable.GetPositiveDamage((uid, damageable));
                writer.Write(damage.DamageDict.Count);
                foreach (var (type, value) in damage.DamageDict)
                {
                    writer.Write(type.Id);
                    writer.Write((float)value);
                }
            }
            else
            {
                writer.Write(0);
            }

            var items = CollectItems(uid);
            writer.Write(items.Count);
            foreach (var (slotKey, yaml) in items)
            {
                writer.Write(slotKey);
                writer.Write(yaml);
            }

            if (TryComp<FactionComponent>(uid, out var faction))
            {
                writer.Write(faction.FactionName);
                writer.Write(faction.Rank);
                writer.Write(faction.IsCreator);
            }
            else
            {
                writer.Write(string.Empty);
                writer.Write(string.Empty);
                writer.Write(false);
            }
        }

        return stream.ToArray();
    }

    private List<(string SlotKey, string Yaml)> CollectItems(EntityUid uid)
    {
        var items = new List<(string SlotKey, string Yaml)>();

        var slots = _inventory.GetSlotEnumerator(uid);
        while (slots.NextItem(out var item, out var slot))
        {
            if (!TrySerializeItem(item, out var yaml))
                continue;

            items.Add((InvPrefix + slot.Name, yaml));
        }

        foreach (var handId in _hands.EnumerateHands(uid))
        {
            if (!_hands.TryGetHeldItem(uid, handId, out var held))
                continue;

            if (!TrySerializeItem(held.Value, out var yaml))
                continue;

            items.Add((HandPrefix + handId, yaml));
        }

        return items;
    }

    private bool TrySerializeItem(EntityUid uid, out string yaml)
    {
        yaml = string.Empty;

        if (!_metaQuery.TryComp(uid, out var meta))
            return false;

        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
            return false;

        if (meta.EntityPrototype?.MapSavable == false)
            return false;

        var opts = new SerializationOptions
        {
            ErrorOnOrphan = false,
            MissingEntityBehaviour = MissingEntityBehaviour.Ignore,
            EntityExceptionBehaviour = EntityExceptionBehaviour.IgnoreEntityAndChildren,
        };

        try
        {
            var serializer = new EntitySerializer(_deps, opts);
            serializer.SerializeEntityRecursive(uid);
            var data = serializer.Write();

            using var writer = new StringWriter();
            var document = new YamlDocument(data.ToYaml());
            var stream = new YamlStream { document };
            stream.Save(new YamlMappingFix(new Emitter(writer)), false);
            yaml = writer.ToString();
            return !string.IsNullOrWhiteSpace(yaml);
        }
        catch (Exception e)
        {
            Log.Error("Failed to serialize saved item {Entity}: {Error}", ToPrettyString(uid), e);
            return false;
        }
    }

    private void ClearLoadout(EntityUid mob)
    {
        var slots = _inventory.GetSlotEnumerator(mob);
        while (slots.NextItem(out var item, out var slot))
        {
            if (_inventory.TryUnequip(mob, slot.Name, out var removed, silent: true, force: true, reparent: false))
                QueueDel(removed.Value);
            else
                QueueDel(item);
        }

        foreach (var handId in _hands.EnumerateHands(mob))
        {
            if (!_hands.TryGetHeldItem(mob, handId, out var held))
                continue;

            _hands.TryDrop(mob, handId, checkActionBlocker: false, doDropInteraction: false);
            if (!TerminatingOrDeleted(held.Value))
                QueueDel(held.Value);
        }
    }

    private void TryRestoreItem(EntityUid mob, string slotKey, string yaml)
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
            Log.Error("Failed to parse saved item YAML for slot {Slot}", slotKey);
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
            Log.Error("Failed to process saved item for slot {Slot}", slotKey);
            return;
        }

        try
        {
            deserializer.CreateEntities();
        }
        catch (Exception e)
        {
            Log.Error("Failed to create saved item for slot {Slot}: {Error}", slotKey, e);
            _mapLoader.Delete(deserializer.Result);
            return;
        }

        if (!_xformQuery.TryComp(mob, out var mobXform))
        {
            _mapLoader.Delete(deserializer.Result);
            return;
        }

        var dest = mobXform.Coordinates;
        foreach (var uid in deserializer.Result.Orphans)
        {
            if (!_xformQuery.TryComp(uid, out var xform) || !_metaQuery.TryComp(uid, out var meta))
                continue;

            _transform.SetCoordinates((uid, xform, meta), dest, unanchor: false);
        }

        try
        {
            deserializer.StartEntities();
        }
        catch (Exception e)
        {
            Log.Error("Failed to start saved item for slot {Slot}: {Error}", slotKey, e);
            _mapLoader.Delete(deserializer.Result);
            return;
        }

        EntityUid? root = null;
        foreach (var uid in deserializer.Result.Orphans)
        {
            if (Deleted(uid))
                continue;

            root = uid;
            break;
        }

        if (root == null)
        {
            _mapLoader.Delete(deserializer.Result);
            return;
        }

        var equipped = false;
        if (slotKey.StartsWith(InvPrefix, StringComparison.Ordinal))
        {
            equipped = _inventory.TryEquip(mob, root.Value, slotKey[InvPrefix.Length..], silent: true, force: true);
        }
        else if (slotKey.StartsWith(HandPrefix, StringComparison.Ordinal))
        {
            equipped = _hands.TryPickup(mob, root.Value, slotKey[HandPrefix.Length..], checkActionBlocker: false, animate: false);
        }

        if (!equipped)
            _mapLoader.Delete(deserializer.Result);
    }

    private int GetSlot(ICommonSession player)
    {
        if (_prefs.TryGetCachedPreferences(player.UserId, out var prefs))
            return prefs.SelectedCharacterIndex;

        return 0;
    }

    private void OpenStore()
    {
        var relative = _cfg.GetCVar(CCVars.ChunkDbPath);
        string connectionString;

        if (_res.UserData.RootDir == null)
        {
            connectionString = "Data Source=:memory:";
            Log.Warning("UserData root is unavailable; using in-memory SQLite for player persistence");
        }
        else
        {
            var path = Path.Combine(_res.UserData.RootDir, relative);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            connectionString = $"Data Source={path}";
        }

        _store = new ChunkStore(connectionString);
        _store.Initialize();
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

    private void OnEnabledChanged(bool value)
    {
        _enabled = value;
    }

    private void OnSaveIntervalChanged(float value)
    {
        _saveInterval = Math.Max(1f, value);
    }
}
