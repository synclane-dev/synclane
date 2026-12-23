using System.Text;
using System.Text.RegularExpressions;

namespace SyncLane.Cli.Mcp;

/// <summary>
/// A page of <c>docs</c> in parts, one per heading. The whole page is more than an assistant reads well at once, or than
/// some take from one tool call. A part is named as links on the page name it, so a link leads to the next call.
/// </summary>
internal sealed partial class Guide
{
    private readonly string[] _first;
    private readonly string _elsewhere;

    private Guide(string page, string elsewhere, params string[] first)
    {
        Parts = Split(Documents.Read(page));
        _elsewhere = elsewhere;
        _first = first;
    }

    /// <summary>Starts with the assistant's rules, and the integration most projects need.</summary>
    public static Guide Integrating { get; } = new(
        "integrating.md", "recipes.md is what synclane_recipe_guide returns",
        "for-an-ai-assistant-reading-this-page", "the-short-way-one-recipe-in-a-project-that-syncs-nothing-yet");

    /// <summary>Starts with what every recipe has.</summary>
    public static Guide Recipes { get; } = new(
        "recipes.md", "integrating.md is what synclane_integration_guide returns",
        "a-recipe", "fields", "placeholders", "window-formats", "pagination", "authentication", "rate-budgets",
        "changes-that-show-up-late", "what-a-recipe-can-never-do");

    public IReadOnlyList<GuidePart> Parts { get; }

    /// <summary>The first parts and the names of the others, or the parts asked for.</summary>
    public string Read(IReadOnlyList<string>? names)
    {
        if (names is null or { Count: 0 })
            return $"{string.Join("\n\n", _first.Select(name => Find(name)!.Text))}\n\n## The other parts\n\n" +
                   $"Ask for them by name, several at once if you like. A link that starts with # names a part; a link " +
                   $"to another page leads to docs in SyncLane's repository, and {_elsewhere}.\n\n{Names()}";

        var text = new StringBuilder();
        foreach (var name in names)
            text.Append(Find(name)?.Text ?? $"There is no part '{name}', or more than one starts that way. The parts are:\n\n{Names()}").Append("\n\n");

        return text.ToString().TrimEnd();
    }

    /// <summary>A part by its name, with or without the link's '#', or by the start of it that no other shares, such as "step 4b".</summary>
    private GuidePart? Find(string name)
    {
        var wanted = Slug(name.Trim().TrimStart('#'));
        if (Parts.FirstOrDefault(part => part.Name == wanted) is { } exact)
            return exact;

        var starting = Parts.Where(part => wanted.Length > 0 && part.Name.StartsWith($"{wanted}-", StringComparison.Ordinal)).ToList();
        return starting is [var only] ? only : null;
    }

    private string Names() =>
        string.Join('\n', Parts.Where(part => !_first.Contains(part.Name)).Select(part => $"- {part.Name}"));

    private static List<GuidePart> Split(string page)
    {
        var parts = new List<GuidePart>();
        var code = false;
        StringBuilder? text = null;
        string? title = null;

        foreach (var line in page.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                code = !code;

            if (!code && Heading().Match(line) is { Success: true } heading)
            {
                Add();
                title = heading.Groups[1].Value;
                text = new StringBuilder();
            }

            text?.Append(line).Append('\n');
        }

        Add();
        return parts;

        void Add()
        {
            if (title is not null)
                parts.Add(new GuidePart(Slug(title), text!.ToString().Trim()));
        }
    }

    /// <summary>The name a Markdown link gives a heading: lower case, without punctuation, with hyphens for spaces.</summary>
    private static string Slug(string title) =>
        NotInSlug().Replace(title.ToLowerInvariant(), "").Replace(' ', '-');

    [GeneratedRegex("^#{2,4} (.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"[^\p{L}\p{N}\- ]")]
    private static partial Regex NotInSlug();
}
