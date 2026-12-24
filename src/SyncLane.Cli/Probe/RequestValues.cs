using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SyncLane.Http;

namespace SyncLane.Cli.Probe;

/// <summary>
/// The single values a request sends, wherever they are: its query parameters, and the values in its JSON body, each
/// under the path a recipe writes for it, such as <c>$.filter.updated_at.start_at</c>.
/// </summary>
internal sealed partial class RequestValues
{
    private readonly HttpRecipeRequest _request;
    private readonly Dictionary<string, string> _query;
    private readonly JsonObject? _body;
    private readonly List<RequestValue> _all = [];

    public RequestValues(HttpRecipeRequest request)
    {
        _request = request;
        _query = new Dictionary<string, string>(request.Query, StringComparer.Ordinal);
        _body = request.Body is { ValueKind: JsonValueKind.Object } body ? JsonObject.Create(body) : null;

        _all.AddRange(_query.Select(pair => new RequestValue(pair.Key, pair.Key, pair.Value)));
        if (_body is not null)
            Collect(_body, "$");

        // Paging is asked for near the top of a body; the same name further down is more often part of a filter.
        _all = [.. _all.OrderBy(value => value.InBody ? value.Param.Count(letter => letter == '.') : 0)];
    }

    public IReadOnlyList<RequestValue> All => _all;

    /// <summary>Whether what is not in the request yet goes in its body.</summary>
    public bool InBody => _body is not null;

    /// <summary>Whether the body is a GraphQL query, whose values go in its variables.</summary>
    public bool IsGraphQl => _body?["query"] is JsonValue query && query.TryGetValue<string>(out var text) && GraphQlQuery().IsMatch(text);

    /// <summary>What a recipe calls a value the request does not send yet.</summary>
    public string Place(string name) => IsGraphQl ? $"$.variables.{name}" : InBody ? $"$.{name}" : name;

    public RequestValue? Named(IReadOnlyList<string> names) => _all.FirstOrDefault(value => names.Contains(value.Name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Writes something else for a value, which then no longer stands for what the curl sent.</summary>
    public void Set(RequestValue value, string text)
    {
        _all.Remove(value);
        if (value.InBody)
            Holder(value)[value.Name] = text;
        else
            _query[value.Param] = text;
    }

    public void Remove(RequestValue value)
    {
        _all.Remove(value);
        if (value.InBody)
            Holder(value).Remove(value.Name);
        else
            _query.Remove(value.Param);
    }

    public HttpRecipeRequest Request() => _request with
    {
        Query = _query,
        Body = _body is null ? _request.Body : JsonSerializer.SerializeToElement(_body)
    };

    private JsonObject Holder(RequestValue value) =>
        value.Param.Split('.')[1..^1].Aggregate(_body!, (at, name) => (JsonObject)at[name]!);

    private void Collect(JsonObject node, string path)
    {
        // A name a path cannot hold, and a value inside a list, are left as the curl sent them.
        foreach (var (name, value) in node.Where(member => PathName().IsMatch(member.Key)))
        {
            if (value is JsonObject nested)
                Collect(nested, $"{path}.{name}");
            else if (value is not JsonArray)
                _all.Add(new RequestValue($"{path}.{name}", name, value?.ToString() ?? "", value?.GetValueKind() == JsonValueKind.Number));
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+$")]
    private static partial Regex PathName();

    [GeneratedRegex(@"^\s*(\{|query\b)")]
    private static partial Regex GraphQlQuery();
}

/// <summary>One value of a request: what a recipe calls it, its own name, and the value as text.</summary>
/// <param name="Param">The query parameter, or the path in the body.</param>
/// <param name="Name">The name alone, which hints at what the value is for.</param>
/// <param name="Text">The value, empty for <c>null</c>.</param>
/// <param name="IsNumber">Whether the body has it as a JSON number.</param>
internal sealed record RequestValue(string Param, string Name, string Text, bool IsNumber = false)
{
    public bool InBody => Param.StartsWith("$.", StringComparison.Ordinal);

    /// <summary>Where a comment about it goes: at the parameter, or above the body, whose fields have no lines of their own.</summary>
    public string Field => InBody ? "request.body" : $"request.query.{Param}";
}
