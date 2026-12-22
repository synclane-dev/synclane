using System.Text.Json;
using System.Text.RegularExpressions;
using SyncLane.Http;

namespace SyncLane.Cli.Rehearsal;

/// <summary>Which ends of its job's window a recipe sends, wherever in the request it writes them.</summary>
internal readonly partial record struct RecipeWindow(bool HasStart, bool HasEnd)
{
    public bool Exists => HasStart || HasEnd;

    public static RecipeWindow Of(HttpRecipe recipe)
    {
        var request = JsonSerializer.Serialize(recipe.Request);
        return new RecipeWindow(Start().IsMatch(request), End().IsMatch(request));
    }

    [GeneratedRegex(@"\{\{\s*window\.start\s*\}\}")]
    private static partial Regex Start();

    [GeneratedRegex(@"\{\{\s*window\.end\s*\}\}")]
    private static partial Regex End();
}
