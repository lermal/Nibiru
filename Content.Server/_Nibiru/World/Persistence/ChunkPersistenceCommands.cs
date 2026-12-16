using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._Nibiru.World.Persistence;

[AdminCommand(AdminFlags.Server)]
public sealed class ChunkFlushCommand : IConsoleCommand
{
    public string Command => "chunkflush";
    public string Description => "Flushes dirty map chunks to the SQLite persistence database.";
    public string Help => "Usage: chunkflush";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var sys = IoCManager.Resolve<IEntityManager>().System<ChunkPersistenceSystem>();
        sys.FlushDirtyChunks(wait: true);
        shell.WriteLine("Flushed dirty map chunks to SQLite.");
    }
}
