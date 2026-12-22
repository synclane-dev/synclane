using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>A recipe and the server it is rehearsed on: lives one world after another, each in a database of its own.</summary>
internal sealed class RehearsedRecipe(HttpRecipe recipe, OneOwner owner, string server, CliHost host)
{
    private readonly HttpRecipe _recipe = Twin.Rehearsed(recipe);

    public async Task<SyncResult<WorldEnd>> LiveAsync(RehearsalSettings settings, int seed, Trouble trouble, CancellationToken cancellationToken)
    {
        await using var database = await RehearsalDatabase.CreateAsync(server, host, cancellationToken);
        return await new RehearsedWorld(_recipe, settings, owner, database.Connection, seed, trouble).LiveAsync(cancellationToken);
    }
}
