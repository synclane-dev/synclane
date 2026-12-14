using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SyncLane.Cli.Mcp;

/// <summary>
/// What the answers show beyond keys, codes, counts and times, as <c>--include</c> names it. Nothing by default: it was
/// written by people and other people's APIs, and everything shown reaches the assistant's provider.
/// </summary>
[Flags]
internal enum Shown
{
    Nothing = 0,

    /// <summary>Owners' names, and who did something.</summary>
    Names = 1,

    /// <summary>Error texts, and the reasons people gave.</summary>
    Text = 2
}

/// <summary>An owner's or a person's name. Not kept, so <c>null</c>, unless <see cref="Shown.Names"/> is set.</summary>
internal sealed record NameAnswer(string Value);

/// <summary>An error's text or a reason. Not kept, so <c>null</c>, unless <see cref="Shown.Text"/> is set.</summary>
internal sealed record TextAnswer(string Value);

/// <summary>A job's error: its code always, and its text only when <see cref="Shown.Text"/> is set.</summary>
internal sealed partial record ErrorAnswer(string Code, TextAnswer? Text)
{
    /// <summary>As the monitor does it: the first SyncLane code in the text, else what stands before the first colon.</summary>
    public static string CodeOf(string error) =>
        SyncLaneCode().Match(error) is { Success: true } code ? code.Value : error.Split(':', 2)[0];

    [GeneratedRegex("SL[0-9]{4}")]
    private static partial Regex SyncLaneCode();
}

/// <summary>
/// Reads the monitor's answers, dropping what is not to be shown while it is read: a tool cannot return by mistake what it
/// never had.
/// </summary>
internal static class AnswerJson
{
    public static JsonSerializerOptions Options(Shown shown) => new(JsonSerializerDefaults.Web)
    {
        Converters =
        {
            new Words<NameAnswer>(value => shown.HasFlag(Shown.Names) ? new NameAnswer(value) : null),
            new Words<TextAnswer>(value => shown.HasFlag(Shown.Text) ? new TextAnswer(value) : null),
            new Words<ErrorAnswer>(value => new ErrorAnswer(ErrorAnswer.CodeOf(value), shown.HasFlag(Shown.Text) ? new TextAnswer(value) : null))
        }
    };

    private sealed class Words<T>(Func<string, T?> read) : JsonConverter<T> where T : class
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String ? read(reader.GetString()!) : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => throw new NotSupportedException();
    }
}
