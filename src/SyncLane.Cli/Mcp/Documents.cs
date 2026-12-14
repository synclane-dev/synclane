using System.Text.RegularExpressions;

namespace SyncLane.Cli.Mcp;

/// <summary>The pages of <c>docs</c> the command carries, and the error catalog looked up in them.</summary>
internal static partial class Documents
{
    public static string Read(string name)
    {
        using var stream = typeof(Documents).Assembly.GetManifestResourceStream($"SyncLane.Cli.{name}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static bool IsErrorCode(string code) => ErrorCode().IsMatch(code);

    /// <summary>The cause and the fix of an error code, or <c>null</c> for one this version does not know.</summary>
    public static (string Kind, string Cause, string Fix)? Explain(string code)
    {
        var row = Read("errors.md").Split('\n').FirstOrDefault(line => line.StartsWith($"| `{code}` |", StringComparison.Ordinal));
        if (row is null)
            return null;

        var cells = row.Split('|', StringSplitOptions.TrimEntries);
        return (cells[2], cells[3], cells[4]);
    }

    [GeneratedRegex(@"^SL\d{4}\z")]
    private static partial Regex ErrorCode();
}
