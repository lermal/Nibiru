using System.IO;
using Content.Shared.CCVar;
using Microsoft.Data.Sqlite;
using Robust.Shared;
using Robust.Shared.Log;
using static Robust.UnitTesting.RobustIntegrationTest;

namespace Content.IntegrationTests.Tests._Nibiru.World;

internal static class WorldPersistenceTestServer
{
    // A restart must discard the entire entity manager, including the chunk cache.
    public static async Task AcrossRestart(
        Action<ServerIntegrationInstance> save,
        Action<ServerIntegrationInstance> load)
    {
        var directory = Directory.CreateTempSubdirectory("nibiru-world-");
        var chunks = Path.Combine(directory.FullName, "chunks.db");
        var preferences = Path.Combine(directory.FullName, "preferences.db");
        try
        {
            await RunServer(save);
            Assert.That(File.Exists(chunks), Is.True, "The first server did not create its chunk database.");
            await RunServer(load);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        async Task RunServer(Action<ServerIntegrationInstance> action)
        {
            var log = new PoolTestLogHandler("SERVER");
            log.ActivateContext(TestContext.Out);
            var options = new ServerIntegrationOptions
            {
                ContentStart = true,
                LoadTestAssembly = false,
                ContentAssemblies = PoolManager.Instance.ServerAssemblies,
                OverrideLogHandler = () => log,
                // With virtual UserData the persistence systems fall back to :memory:.
                Options = new() { LoadConfigAndUserData = true },
            };

            foreach (var (key, value) in PoolManager.Instance.DefaultCvars)
                options.CVarOverrides[key] = value;

            options.CVarOverrides[CVars.HubAdvertise.Name] = "false";
            options.CVarOverrides[CVars.StatusEnabled.Name] = "false";
            options.CVarOverrides[CVars.LogEnabled.Name] = "true";
            options.CVarOverrides[CVars.LogLevel.Name] = "Error";
            options.CVarOverrides[CCVars.DatabaseEngine.Name] = "sqlite";
            // PoolManager runs synchronous database operations, which require a single worker.
            options.CVarOverrides[CCVars.DatabaseSqliteConcurrency.Name] = "1";
            options.CVarOverrides[CCVars.ChunkDbPath.Name] = chunks;
            options.CVarOverrides[CCVars.DatabaseSqliteDbPath.Name] = preferences;
            options.CVarOverrides[CCVars.ChunkPersistenceEnabled.Name] = "true";

            var server = new ServerIntegrationInstance(options);
            try
            {
                await server.WaitIdleAsync();
                log.FailureLevel = LogLevel.Error;
                await server.WaitAssertion(() => action(server));
            }
            finally
            {
                server.Stop();
                try
                {
                    await server.WaitIdleAsync();
                }
                finally
                {
                    ClearPool(chunks);
                    ClearPool(preferences);
                }
            }

            Assert.That(log.FailingLogs, Is.Empty, "Errors while running the save or load phase");
        }

        // Release the two file handles on Windows without clearing other tests' pools.
        static void ClearPool(string path)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            SqliteConnection.ClearPool(connection);
        }
    }
}
