namespace SyncLane.Cli.Mcp;

/// <summary>One heading of a guide and what stands under it, up to the next heading.</summary>
internal sealed record GuidePart(string Name, string Text);
