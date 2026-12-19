#!/bin/sh
# One step of a generation, inside the container: generate-contestant <minutes>. The step's prompt is /task/step.md,
# the assistant works in /work, and the transcript goes to /out. The first step starts the session; each next one
# resumes it, so the assistant keeps what it did. On side A, SyncLane's packages and documentation are in /synclane,
# its packages are a NuGet source as they would be from nuget.org, and its MCP server is the only one the assistant
# has. Side B has none.
set -e
minutes="$1"
set --

if [ "$SIDE" = "a" ]; then
    dotnet nuget add source /synclane/packages --name synclane >/dev/null
    dotnet tool install SyncLane.Cli --version "$SYNCLANE_VERSION" --tool-path /home/dev/.synclane >/dev/null
    printf '{"mcpServers":{"synclane":{"command":"/home/dev/.synclane/synclane","args":["mcp"]}}}' > /home/dev/mcp.json
    set -- --mcp-config /home/dev/mcp.json
fi

# A spending cap only means money with an API key; on a subscription the session ends at the plan's own limit.
if [ -n "$MAX_BUDGET_USD" ]; then
    set -- "$@" --max-budget-usd "$MAX_BUDGET_USD"
fi

# Claude Code keeps its settings file next to the folder it keeps the session in; the next step's container starts
# without it, so it is brought back from the copy Claude Code leaves in that folder.
if [ ! -f /home/dev/.claude.json ]; then
    saved=$(ls -t /home/dev/.claude/backups/.claude.json.backup.* 2>/dev/null | head -n 1)
    if [ -n "$saved" ]; then
        cp "$saved" /home/dev/.claude.json
    fi
fi

if [ -s /out/session ]; then
    set -- "$@" --resume "$(cat /out/session)"
else
    cat /proc/sys/kernel/random/uuid > /out/session
    set -- "$@" --session-id "$(cat /out/session)"
fi

step=$(($(ls /out/transcript-*.jsonl 2>/dev/null | wc -l) + 1))
status=0
timeout "${minutes}m" claude -p "$(cat /task/step.md)" \
    --model "$MODEL" \
    --output-format stream-json --verbose \
    --permission-mode bypassPermissions \
    --disallowedTools "WebFetch,WebSearch" \
    --strict-mcp-config "$@" \
    > "/out/transcript-$step.jsonl" || status=$?

# 124 is the timeout: the assistant was stopped before it said it was done.
exit "$status"
