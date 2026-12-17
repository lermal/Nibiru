using System.Collections.Generic;
using Content.Server._Nibiru.World;
using Content.Server._Nibiru.World.Persistence;
using Content.Shared._Nibiru.GameTicking.Rules;
using Content.Shared.Parallax.Biomes;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using static Content.IntegrationTests.Tests._Nibiru.World.WorldPersistenceTestServer;
using static Robust.UnitTesting.RobustIntegrationTest;

namespace Content.IntegrationTests.Tests._Nibiru.World;

[TestFixture]
[NonParallelizable]
public sealed class ChunkPersistenceTest
{
    private static Entity<MapGridComponent> CreateGrid(ServerIntegrationInstance server, int depth = 0)
    {
        var uid = server.System<SharedMapSystem>().CreateMap();
        var grid = server.EntMan.EnsureComponent<MapGridComponent>(uid);
        server.System<ChunkPersistenceSystem>().RegisterGrid(uid, depth);
        return (uid, grid);
    }

    private static Tile Floor(ServerIntegrationInstance server, string id = "FloorSteel")
    {
        return new Tile(server.ResolveDependency<ITileDefinitionManager>()[id].TileId, flags: 1, variant: 2, rotationMirroring: 5);
    }

    [Test]
    public Task SameCoordinatesOnDifferentLevelsRemainIndependent()
    {
        var pos = new Vector2i(23, -11);
        return AcrossRestart(server =>
        {
            var map = server.System<SharedMapSystem>();
            map.SetTile(CreateGrid(server, -1), pos, Floor(server, "FloorWood"));
            map.SetTile(CreateGrid(server, 0), pos, Floor(server));
            server.System<ChunkPersistenceSystem>().FlushDirtyChunks(wait: true);
        }, server =>
        {
            var map = server.System<SharedMapSystem>();
            var chunks = server.System<ChunkPersistenceSystem>();
            var surface = CreateGrid(server, 0);
            var cave = CreateGrid(server, -1);
            Assert.That(chunks.TryLoadChunkAt(surface, surface.Comp, pos), Is.True);
            Assert.That(chunks.TryLoadChunkAt(cave, cave.Comp, pos), Is.True);
            Assert.That(map.GetTileRef(surface, pos).Tile, Is.EqualTo(Floor(server)));
            Assert.That(map.GetTileRef(cave, pos).Tile, Is.EqualTo(Floor(server, "FloorWood")));
        });
    }

    [Test]
    public Task WorldSeedSurvivesRestart()
    {
        static int InitializePlanet(ServerIntegrationInstance server)
        {
            var rule = new NibiruSurvivalRuleComponent
            {
                Biome = "NibiruContinental",
                CaveBiome = "NibiruCaveStandard",
            };
            var surface = server.System<NibiruWorldSystem>().InitializeWorld(rule);
            var seed = server.EntMan.GetComponent<BiomeComponent>(surface).Seed;
            Assert.That(server.EntMan.GetComponent<BiomeComponent>(rule.CaveMap).Seed, Is.EqualTo(seed));
            return seed;
        }

        var originalSeed = -1;
        return AcrossRestart(server =>
        {
            originalSeed = InitializePlanet(server);
            server.System<ChunkPersistenceSystem>().FlushDirtyChunks(wait: true);
        }, server => Assert.That(InitializePlanet(server), Is.EqualTo(originalSeed),
            "Unexplored terrain must continue with the same seed after restart."));
    }

    private static List<EntityCoordinates> CrowbarPositions(ServerIntegrationInstance server)
    {
        // Inspect every instance so an extra item in another region or in nullspace also fails the test.
        var result = new List<EntityCoordinates>();
        var query = server.EntMan.AllEntityQueryEnumerator<MetaDataComponent, TransformComponent>();
        while (query.MoveNext(out _, out var meta, out var transform))
        {
            if (meta.EntityPrototype?.ID == "Crowbar")
                result.Add(transform.Coordinates);
        }

        return result;
    }

    [Test]
    public Task RepeatedRegionLoadDoesNotDuplicateItems()
    {
        var pos = new Vector2i(21, 21);
        return AcrossRestart(server =>
        {
            var grid = CreateGrid(server);
            var map = server.System<SharedMapSystem>();
            map.SetTile(grid, pos, Floor(server));
            var coords = map.GridTileToLocal(grid, grid.Comp, pos);
            server.EntMan.SpawnEntity("Crowbar", coords);
            Assert.That(CrowbarPositions(server), Is.EqualTo(new[] { coords }));
            server.System<ChunkPersistenceSystem>().FlushDirtyChunks(wait: true);
        }, server =>
        {
            var grid = CreateGrid(server);
            var chunks = server.System<ChunkPersistenceSystem>();
            var coords = server.System<SharedMapSystem>().GridTileToLocal(grid, grid.Comp, pos);
            for (var i = 0; i < 3; i++)
            {
                Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, pos), Is.True);
                Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, pos), Is.True);
                Assert.That(CrowbarPositions(server), Is.EqualTo(new[] { coords }), $"Load cycle {i}");
                chunks.CaptureRegion(grid, grid.Comp, pos, 8, markDirty: false);
                chunks.PurgeRegion(grid, grid.Comp, pos, 8);
                Assert.That(CrowbarPositions(server), Is.Empty, $"Unload cycle {i}");
            }
        });
    }

    [Test]
    public Task MovedItemSurvivesOnlyInDestinationChunk()
    {
        var source = new Vector2i(31, 4);
        var destination = new Vector2i(32, 4);
        return AcrossRestart(server =>
        {
            var grid = CreateGrid(server);
            var map = server.System<SharedMapSystem>();
            var chunks = server.System<ChunkPersistenceSystem>();
            map.SetTile(grid, source, Floor(server));
            map.SetTile(grid, destination, Floor(server));
            var start = map.GridTileToLocal(grid, grid.Comp, source);
            var end = map.GridTileToLocal(grid, grid.Comp, destination);
            var item = server.EntMan.SpawnEntity("Crowbar", start);
            Assert.That(CrowbarPositions(server), Is.EqualTo(new[] { start }));
            chunks.FlushDirtyChunks(wait: true);

            // Only movement occurs between saves. A tile edit would mask missing dirty tracking.
            server.System<SharedTransformSystem>().SetCoordinates(item, end);
            Assert.That(CrowbarPositions(server), Is.EqualTo(new[] { end }));
            chunks.FlushDirtyChunks(wait: true);
        }, server =>
        {
            var grid = CreateGrid(server);
            var chunks = server.System<ChunkPersistenceSystem>();
            Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, source), Is.True);
            Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, destination), Is.True);
            var expected = server.System<SharedMapSystem>().GridTileToLocal(grid, grid.Comp, destination);
            Assert.That(CrowbarPositions(server), Is.EqualTo(new[] { expected }), "Item position after restart");
        });
    }

    [Test]
    public Task TilesSurviveRestartAcrossRegionAndChunkBoundaries()
    {
        Vector2i[] positions = [new(-17, -1), new(-16, -1), new(-9, -1), new(-8, -1), new(-1, -1),
            new(7, 7), new(8, 7), new(7, 8), new(8, 8), new(15, 15), new(16, 16)];

        return AcrossRestart(server =>
        {
            var grid = CreateGrid(server);
            var map = server.System<SharedMapSystem>();
            foreach (var pos in positions)
                map.SetTile(grid, pos, Floor(server));

            server.System<ChunkPersistenceSystem>().FlushDirtyChunks(wait: true);
        }, server =>
        {
            var grid = CreateGrid(server);
            var chunks = server.System<ChunkPersistenceSystem>();
            var map = server.System<SharedMapSystem>();
            foreach (var pos in positions)
            {
                Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, pos), Is.True, $"Missing region at {pos}");
                Assert.That(map.GetTileRef(grid, pos).Tile, Is.EqualTo(Floor(server)), $"Tile at {pos}");
            }

            Assert.That(chunks.TryLoadChunkAt(grid, grid.Comp, new Vector2i(24, 16)), Is.False,
                "An uncaptured neighbour must remain available for biome generation.");
        });
    }
}
