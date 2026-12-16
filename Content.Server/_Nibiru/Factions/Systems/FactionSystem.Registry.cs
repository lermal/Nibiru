using System;
using System.Collections.Generic;
using System.IO;
using Content.Shared.Humanoid;
using Content.Shared._Nibiru.Factions;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Map;
using System.Linq;

namespace Content.Server._Nibiru.Factions;

public sealed partial class FactionSystem
{
    /// <summary>
    /// Update available factions list
    /// </summary>
    public List<FactionInfo> UpdateAvailableFactionsList()
    {
        var factions = new List<FactionInfo>();

        // Go through all maps
        var query = EntityQueryEnumerator<FactionRegistryComponent, MapComponent>();
        while (query.MoveNext(out var mapUid, out var registry, out _))
        {
            foreach (var (factionName, data) in registry.Factions)
            {
                // Convert NetEntity back to EntityUid
                var leaderUid = GetEntity(data.Leader);

                // Count live members (including leader)
                var aliveCount = 0;
                if (_entityManager.EntityExists(leaderUid) &&
                    TryComp<MobStateComponent>(leaderUid, out var leaderMs) &&
                    leaderMs.CurrentState == MobState.Alive)
                {
                    aliveCount++;
                }

                var deadNetMembers = new List<NetEntity>();
                foreach (var netMember in data.Members)
                {
                    var memberUid = GetEntity(netMember);
                    if (!_entityManager.EntityExists(memberUid))
                    {
                        deadNetMembers.Add(netMember);
                        continue;
                    }
                    if (TryComp<MobStateComponent>(memberUid, out var ms) && ms.CurrentState == MobState.Alive)
                        aliveCount++;
                }

                // Remove non-existent members
                foreach (var dead in deadNetMembers)
                    data.Members.Remove(dead);

                if (aliveCount == 0 || !data.IsRecruiting)
                    continue;

                // Don't add duplicates
                if (factions.Any(f => f.FactionName == factionName))
                    continue;

                factions.Add(new FactionInfo
                {
                    FactionName = factionName,
                    MemberCount = aliveCount,
                    Color = data.Color,
                    Description = data.Description,
                    IconPath = data.IconPath,
                    LogoBackground = data.LogoBackground,
                    LogoPixels = data.LogoPixels,
                    LogoPixels8x8 = data.LogoPixels8x8,
                    Status = data.Status,
                    IsRecruiting = data.IsRecruiting,
                    WhiteListSpecies = data.WhiteListSpecies,
                    WhiteListGender = data.WhiteListGender,
                    WhiteListSkinColors = data.WhiteListSkinColors,
                    WhiteListNames = data.WhiteListNames,
                    Leader = data.Leader,
                    Roles = data.Roles
                });
            }
        }

        AvailableFactions = factions;
        _broadcast.BroadcastFactionsList();

        return factions;
    }

    /// <summary>
    /// Register faction in all map registries
    /// </summary>
    public void RegisterFaction(FactionComponent faction)
    {
        if (string.IsNullOrWhiteSpace(faction.FactionName))
            return;

        var leaderNet = GetNetEntity(faction.Leader != default ? faction.Leader : faction.Owner);
        var membersNet = new List<NetEntity>();

        foreach (var member in faction.Members)
        {
            var netMember = GetNetEntity(member);
            if (netMember != leaderNet)
                membersNet.Add(netMember);
        }

        var data = new FactionRegistryData
        {
            Name = faction.FactionName,
            Leader = leaderNet,
            Members = membersNet,
            AllMembers = faction.AllMembers,
            Color = faction.FactionColor,
            Description = faction.Description,
            IconPath = faction.IconPath,
            LogoBackground = faction.LogoBackground,
            LogoPixels = faction.LogoPixels,
            LogoPixels8x8 = faction.LogoPixels8x8,
            Status = faction.Status,
            IsRecruiting = faction.IsRecruiting,
            WhiteListSpecies = faction.WhiteListSpecies,
            WhiteListGender = faction.WhiteListGender,
            WhiteListSkinColors = faction.WhiteListSkinColors,
            WhiteListNames = faction.WhiteListNames,
            Created = _timing.CurTime,
            Roles = faction.Roles.Count > 0 ? faction.Roles : GetDefaultRoles()
        };

        if (faction.Roles.Count == 0)
            faction.Roles = GetDefaultRoles();

        var mapQuery = EntityQueryEnumerator<MapComponent>();
        while (mapQuery.MoveNext(out var mapUid, out _))
        {
            var registry = EnsureComp<FactionRegistryComponent>(mapUid);
            registry.Factions[faction.FactionName] = data;
            Dirty(mapUid, registry);
        }

        Dirty(faction.Owner, faction);
        PersistFaction(data);
        UpdateAvailableFactionsList();
    }

    /// <summary>
    /// Register faction from lobby to registry
    /// </summary>
    public void RegisterLobbyPref(NibiruFactionLeaderPrefsMessage pref)
    {
        if (string.IsNullOrWhiteSpace(pref.FactionName))
            return;

        if (_chunks.IsFactionDeleted(pref.FactionName))
            return;

        FactionRegistryData? persisted = null;
        var query = EntityQueryEnumerator<MapComponent>();
        while (query.MoveNext(out var mapUid, out _))
        {
            var registry = EnsureComp<FactionRegistryComponent>(mapUid);

            if (registry.Factions.ContainsKey(pref.FactionName))
                continue;

            var data = new FactionRegistryData
            {
                Name = pref.FactionName,
                Leader = NetEntity.Invalid,
                Members = new List<NetEntity>(),
                Color = pref.Color,
                Description = pref.Description,
                IconPath = pref.IconPath,
                LogoBackground = pref.LogoBackground,
                LogoPixels = new(pref.Logo16),
                LogoPixels8x8 = new(pref.Logo8),
                Status = FactionStatus.Active,
                IsRecruiting = pref.IsRecruiting,
                WhiteListSpecies = new(pref.FilterSpecies),
                WhiteListGender = pref.FilterGender == "Male"
                    ? new List<Sex> { Sex.Male }
                    : pref.FilterGender == "Female"
                    ? new List<Sex> { Sex.Female }
                    : pref.FilterGender == "Unsexed"
                    ? new List<Sex> { Sex.Unsexed }
                    : new List<Sex>(),
                WhiteListSkinColors = new(),
                WhiteListNames = !string.IsNullOrWhiteSpace(pref.FilterName)
                    ? pref.FilterName.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList()
                    : new List<string>(),
                Roles = pref.Roles.Count > 0 ? new(pref.Roles) : GetDefaultRoles()
            };
            registry.Factions[pref.FactionName] = data;
            persisted = data;
            Dirty(mapUid, registry);
        }

        if (persisted is { } created)
            PersistFaction(created);
    }

    /// <summary>
    /// Update faction data in all registries
    /// </summary>
    private void UpdateFactionRegistry(FactionComponent faction)
    {
        var leaderNet = GetNetEntity(faction.Leader != default ? faction.Leader : faction.Owner);
        var membersNet = new List<NetEntity>();
        foreach (var member in faction.Members)
        {
            var netMember = GetNetEntity(member);
            if (netMember != leaderNet)
                membersNet.Add(netMember);
        }

        var query = EntityQueryEnumerator<FactionRegistryComponent>();
        FactionRegistryData? persisted = null;
        while (query.MoveNext(out var mapEntity, out var registry))
        {
            if (!registry.Factions.ContainsKey(faction.FactionName))
                continue;

            var data = registry.Factions[faction.FactionName];
            data.Color = faction.FactionColor;
            data.Description = faction.Description;
            data.IconPath = faction.IconPath;
            data.LogoBackground = faction.LogoBackground;
            data.LogoPixels = faction.LogoPixels;
            data.LogoPixels8x8 = faction.LogoPixels8x8;
            data.Status = faction.Status;
            data.IsRecruiting = faction.IsRecruiting;
            data.WhiteListSpecies = faction.WhiteListSpecies;
            data.WhiteListGender = faction.WhiteListGender;
            data.WhiteListSkinColors = faction.WhiteListSkinColors;
            data.WhiteListNames = faction.WhiteListNames;
            data.Leader = leaderNet;
            data.Members = membersNet;
            data.AllMembers = faction.AllMembers;
            data.Roles = faction.Roles;

            registry.Factions[faction.FactionName] = data;
            persisted = data;
            Dirty(mapEntity, registry);
        }

        if (persisted is { } updated)
            PersistFaction(updated);

        UpdateMemberDataUI(faction.Owner, faction);

        UpdateAvailableFactionsList();
    }

    /// <summary>
    /// Remove faction from all registries
    /// </summary>
    private void UnregisterFaction(string factionName)
    {
        var query = EntityQueryEnumerator<FactionRegistryComponent>();
        while (query.MoveNext(out var mapEntity, out var registry))
        {
            if (registry.Factions.Remove(factionName))
            {
                Dirty(mapEntity, registry);
            }
        }

        _chunks.DeleteFaction(factionName);
        UpdateAvailableFactionsList();
    }

    private void OnFactionStartup(EntityUid uid, FactionComponent component, ComponentStartup args)
    {
        if (!component.IsCreator)
            return;

        var xform = Transform(uid);
        if (xform.MapID == MapId.Nullspace)
            return;

        RegisterFaction(component);
    }

    private bool TryGetFactionData(string factionName, out FactionRegistryData data)
    {
        var query = EntityQueryEnumerator<FactionRegistryComponent>();
        while (query.MoveNext(out var registry))
        {
            if (registry.Factions.TryGetValue(factionName, out data))
                return true;
        }

        data = default;
        return false;
    }

    private void RestorePersistedFactions()
    {
        foreach (var record in _chunks.GetFactions())
        {
            if (!TryDeserializeFaction(record.Data, out var data))
                continue;

            var mapQuery = EntityQueryEnumerator<MapComponent>();
            while (mapQuery.MoveNext(out var mapUid, out _))
            {
                var registry = EnsureComp<FactionRegistryComponent>(mapUid);
                if (registry.Factions.ContainsKey(data.Name))
                    continue;

                registry.Factions[data.Name] = data;
                Dirty(mapUid, registry);
            }
        }
    }

    private void PersistFaction(FactionRegistryData data)
    {
        try
        {
            _chunks.UpsertFaction(data.Name, SerializeFaction(data));
        }
        catch (Exception e)
        {
            Log.Error("Failed to persist faction {Name}: {Error}", data.Name, e);
        }
    }

    private static byte[] SerializeFaction(FactionRegistryData data)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)1);
            writer.Write(data.Name);
            WriteColor(writer, data.Color);
            writer.Write(data.Description ?? string.Empty);
            writer.Write(data.IconPath ?? string.Empty);
            WriteColor(writer, data.LogoBackground);
            WriteColors(writer, data.LogoPixels);
            WriteColors(writer, data.LogoPixels8x8);
            writer.Write((byte)data.Status);
            writer.Write(data.IsRecruiting);
            WriteStrings(writer, data.WhiteListSpecies);
            writer.Write(data.WhiteListGender?.Count ?? 0);
            if (data.WhiteListGender != null)
            {
                foreach (var sex in data.WhiteListGender)
                    writer.Write((byte)sex);
            }

            writer.Write(data.WhiteListSkinColors?.Count ?? 0);
            if (data.WhiteListSkinColors != null)
            {
                foreach (var (species, filter) in data.WhiteListSkinColors)
                {
                    writer.Write(species);
                    WriteColor(writer, filter.Color);
                    writer.Write(filter.PassHigher);
                }
            }

            WriteStrings(writer, data.WhiteListNames);
            writer.Write(data.Roles?.Count ?? 0);
            if (data.Roles != null)
            {
                foreach (var role in data.Roles)
                {
                    writer.Write(role.Name ?? string.Empty);
                    writer.Write(role.CanInvite);
                    writer.Write(role.CanResearch);
                    writer.Write(role.CanManageRoles);
                    writer.Write(role.CanInherit);
                }
            }

            writer.Write(data.Created.Ticks);
            writer.Write(data.AllMembers?.Count ?? 0);
            if (data.AllMembers != null)
            {
                foreach (var member in data.AllMembers)
                {
                    writer.Write(member.Name ?? string.Empty);
                    writer.Write(member.JoinedTime.Ticks);
                }
            }
        }

        return stream.ToArray();
    }

    private static bool TryDeserializeFaction(byte[] blob, out FactionRegistryData data)
    {
        data = default;
        if (blob.Length < 1 || blob[0] != 1)
            return false;

        try
        {
            using var stream = new MemoryStream(blob, writable: false);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8);
            reader.ReadByte();

            data = new FactionRegistryData
            {
                Name = reader.ReadString(),
                Leader = NetEntity.Invalid,
                Members = new List<NetEntity>(),
                Color = ReadColor(reader),
                Description = reader.ReadString(),
                IconPath = reader.ReadString(),
                LogoBackground = ReadColor(reader),
                LogoPixels = ReadColors(reader),
                LogoPixels8x8 = ReadColors(reader),
                Status = (FactionStatus)reader.ReadByte(),
                IsRecruiting = reader.ReadBoolean(),
                WhiteListSpecies = ReadStrings(reader),
                WhiteListGender = new List<Sex>(),
                WhiteListSkinColors = new Dictionary<string, FactionSkinColorFilter>(),
                WhiteListNames = new List<string>(),
                Roles = new List<FactionRole>(),
                AllMembers = new List<FactionMemberRecord>(),
            };

            var genderCount = reader.ReadInt32();
            for (var i = 0; i < genderCount; i++)
                data.WhiteListGender.Add((Sex)reader.ReadByte());

            var skinCount = reader.ReadInt32();
            for (var i = 0; i < skinCount; i++)
            {
                data.WhiteListSkinColors[reader.ReadString()] = new FactionSkinColorFilter
                {
                    Color = ReadColor(reader),
                    PassHigher = reader.ReadBoolean(),
                };
            }

            data.WhiteListNames = ReadStrings(reader);

            var roleCount = reader.ReadInt32();
            for (var i = 0; i < roleCount; i++)
            {
                data.Roles.Add(new FactionRole
                {
                    Name = reader.ReadString(),
                    CanInvite = reader.ReadBoolean(),
                    CanResearch = reader.ReadBoolean(),
                    CanManageRoles = reader.ReadBoolean(),
                    CanInherit = reader.ReadBoolean(),
                });
            }

            data.Created = TimeSpan.FromTicks(reader.ReadInt64());

            var memberCount = reader.ReadInt32();
            for (var i = 0; i < memberCount; i++)
            {
                data.AllMembers.Add(new FactionMemberRecord
                {
                    Entity = NetEntity.Invalid,
                    Name = reader.ReadString(),
                    JoinedTime = TimeSpan.FromTicks(reader.ReadInt64()),
                });
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void WriteColor(BinaryWriter writer, Color color)
    {
        writer.Write(color.R);
        writer.Write(color.G);
        writer.Write(color.B);
        writer.Write(color.A);
    }

    private static Color ReadColor(BinaryReader reader)
    {
        return new Color(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }

    private static void WriteColors(BinaryWriter writer, List<Color>? colors)
    {
        writer.Write(colors?.Count ?? 0);
        if (colors == null)
            return;

        foreach (var color in colors)
            WriteColor(writer, color);
    }

    private static List<Color> ReadColors(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var colors = new List<Color>(count);
        for (var i = 0; i < count; i++)
            colors.Add(ReadColor(reader));
        return colors;
    }

    private static void WriteStrings(BinaryWriter writer, List<string>? values)
    {
        writer.Write(values?.Count ?? 0);
        if (values == null)
            return;

        foreach (var value in values)
            writer.Write(value ?? string.Empty);
    }

    private static List<string> ReadStrings(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        var values = new List<string>(count);
        for (var i = 0; i < count; i++)
            values.Add(reader.ReadString());
        return values;
    }
}
