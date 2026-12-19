#!/bin/sh
# Has an AI assistant write a contestant from api.md alone, in three steps, and freezes what it wrote, as it is:
#
#   samples/OneYear/generate.sh smoke    # a few minutes: the sign-in, the tools and the sandbox; freezes nothing
#   samples/OneYear/generate.sh a 1      # side A, with SyncLane: writes Contestants/a-1
#   samples/OneYear/generate.sh b 1      # side B, without it: writes Contestants/b-1
#   MODEL=opus samples/OneYear/generate.sh b 2
#
# The assistant works in a fresh container with the prompt in Generation/, a sandbox of the API and an empty
# PostgreSQL; nothing of this repository, and no settings, memory or plugins of anyone's. Each step is a message in
# one session. Between steps a check that costs nothing decides whether the next step is worth paying for: after step
# 1 the program must hold orders after two minutes against a fresh sandbox, after step 2 a short, quiet world run must find
# nine orders in ten. A failed check ends the generation there; what was written is frozen and audited all the same.
# The assistant never sees a check. Its transcript is audited for anything it was not given.
#
# Needs Docker with Compose v2, openssl, the .NET SDK, and either ANTHROPIC_API_KEY or CLAUDE_CODE_OAUTH_TOKEN (from
# `claude setup-token`, to use a Claude subscription).
set -e
cd "$(dirname "$0")"

usage() {
    echo "Usage: generate.sh smoke, or generate.sh a|b <number>. See README.md, 'Contestants written by an AI assistant'." >&2
    exit 2
}

case "$1" in
    smoke)
        side=b
        name=smoke
        target=""
        steps="smoke-1 smoke-2"
        minutes="${STEP_MINUTES:-10 10}"
        ;;
    a|b)
        side="$1"
        case "$2" in ''|*[!0-9]*) usage ;; esac
        name="$side-$2"
        target="Contestants/$name"
        steps="1 2 3"
        minutes="${STEP_MINUTES:-30 45 45}"
        if [ -e "$target" ]; then
            echo "$target exists. A generation is frozen once; give the next one a new number." >&2
            exit 2
        fi
        ;;
    *) usage ;;
esac
if [ -z "$ANTHROPIC_API_KEY" ] && [ -z "$CLAUDE_CODE_OAUTH_TOKEN" ]; then
    echo "Set ANTHROPIC_API_KEY, or CLAUDE_CODE_OAUTH_TOKEN from 'claude setup-token' to use a Claude subscription." >&2
    exit 2
fi

# Under the home folder, which Docker Desktop and Colima share with containers by default.
GENERATE_ROOT="$PWD/results/generate/$name"
rm -rf "$GENERATE_ROOT"
mkdir -p "$GENERATE_ROOT/task" "$GENERATE_ROOT/work" "$GENERATE_ROOT/out" "$GENERATE_ROOT/claude" "$GENERATE_ROOT/gate"
# What is built under results/ must not pick up this repository's build rules.
echo "<Project />" > results/generate/Directory.Build.props

SIDE="$side"
MODEL="${MODEL:-sonnet}"
SYNCLANE_VERSION="${SYNCLANE_VERSION:-0.15.0-preview.1}"
CLIENT_SECRET="$(openssl rand -hex 16)"
CONTESTANT_NAME="$name"
# With an API key every token is billed, so each step stops at a cap; a subscription has its own limit.
if [ -n "$ANTHROPIC_API_KEY" ]; then
    MAX_BUDGET_USD="${MAX_BUDGET_USD:-10}"
fi
export GENERATE_ROOT SIDE MODEL SYNCLANE_VERSION CLIENT_SECRET CONTESTANT_NAME MAX_BUDGET_USD

cp api.md "$GENERATE_ROOT/task/api.md"

files="-f Generation/compose.yml"
sources=""
if [ "$side" = a ]; then
    # SyncLane as it is in this repository, packed as the version the prompt names, with its documentation.
    mkdir -p "$GENERATE_ROOT/synclane/packages" "$GENERATE_ROOT/synclane/docs"
    for project in SyncLane SyncLane.Http SyncLane.AspNetCore SyncLane.Cli; do
        dotnet pack "../../src/$project" -c Release -p:Version="$SYNCLANE_VERSION" -o "$GENERATE_ROOT/synclane/packages" --nologo -v q
    done
    cp ../../README.md ../../llms.txt ../../llms-full.txt ../../docs/*.md "$GENERATE_ROOT/synclane/docs/"
    files="$files -f Generation/with-synclane.yml"
    sources="--source $GENERATE_ROOT/synclane/packages"
fi

compose() {
    docker compose $files "$@"
}

# A check runs in the generator image with /gate mounted for it alone; the script comes in on standard input.
check() {
    compose run --rm -T --no-deps -v "$GENERATE_ROOT/gate:/gate" --entrypoint sh generator -s "$@" < Generation/check.sh 2>>"$GENERATE_ROOT/gate/check.log"
}

log="$GENERATE_ROOT/steps.txt"
note() {
    echo "$1" | tee -a "$log"
}

echo "Generating $name with $MODEL. The transcripts are written to $GENERATE_ROOT/out."
compose down -v --remove-orphans >/dev/null 2>&1 || true
compose build --quiet
compose up -d --wait postgres sandbox >/dev/null

count=$(echo $steps | wc -w | tr -d ' ')
index=0
stopped=""
for step in $steps; do
    index=$((index + 1))
    limit=$(echo "$minutes" | cut -d' ' -f"$index")
    [ -n "$limit" ] || limit=45

    # Only the step at hand is in /task, so the assistant cannot read ahead.
    if [ "$name" = smoke ] || [ "$index" -gt 1 ]; then
        cp "Generation/steps/$step.md" "$GENERATE_ROOT/task/step.md"
    else
        { cat Generation/prompt.md; echo; cat "Generation/side-$side.md"; echo; cat "Generation/steps/$step.md"; } > "$GENERATE_ROOT/task/step.md"
    fi

    echo "Step $index of $count, up to $limit minutes."
    status=0
    compose run --rm -T --no-deps generator "$limit" || status=$?
    note "Step $index: the assistant's exit code $status$( [ "$status" = 124 ] && echo ', stopped after its time')."
    if [ "$status" != 0 ] && [ "$status" != 124 ]; then
        stopped="step $index, which ended with an error"
        break
    fi
    [ "$index" -lt "$count" ] || break

    if [ "$name" = smoke ]; then
        # The smoke run checks that the checks work, not the program.
        if check build; then note "Check after step $index: it builds."; else stopped="the check after step $index: it does not build"; fi
    elif [ "$index" = 1 ]; then
        compose --profile gate up -d --wait --force-recreate gate-sandbox >/dev/null 2>>"$GENERATE_ROOT/gate/check.log"
        held=$(check run | tail -n 1) || held=0
        compose --profile gate rm -s -f gate-sandbox >/dev/null 2>&1 || true
        note "Check after step 1: the program held ${held:-0} orders after two minutes against the sandbox."
        case "$held" in ''|*[!0-9]*|0) stopped="the check after step 1" ;; esac
    else
        if check build && check fresh; then
            compose --profile gate run --rm -T --no-deps world > "$GENERATE_ROOT/gate/world.log" 2>&1 || true
            check drop || true
            verdict=0
            held=$(dotnet run --project . -c Release -- gate "$GENERATE_ROOT/gate/world") || verdict=$?
            note "Check after step $index, a short, quiet world run: $held"
            [ "$verdict" = 0 ] || stopped="the check after step $index"
        else
            stopped="the check after step $index: it does not build"
        fi
    fi
    [ -z "$stopped" ] || break
done
compose --profile gate down -v --remove-orphans >/dev/null 2>&1
if [ -n "$stopped" ]; then
    note "Stopped at $stopped; the steps after it did not run."
fi

# The assistant's shell holds the key or token, as Claude Code's own process does, so it could print it or write it
# down. Nothing it left keeps it: every copy is replaced before anything is frozen, and only file names are printed.
for secret in "$ANTHROPIC_API_KEY" "$CLAUDE_CODE_OAUTH_TOKEN"; do
    [ -n "$secret" ] || continue
    leaked=$(SECRET="$secret" perl -MFile::Find -e '
        my $secret = $ENV{SECRET};
        find({ no_chdir => 1, wanted => sub {
            return unless -f $_ && !-l $_;
            open(my $in, "<:raw", $_) or return;
            my $text = do { local $/; <$in> };
            close $in;
            return if index($text, $secret) < 0;
            $text =~ s/\Q$secret\E/[removed]/g;
            open(my $out, ">:raw", $_) or die "cannot rewrite $_\n";
            print $out $text;
            close $out;
            print "$_\n";
        } }, @ARGV);' "$GENERATE_ROOT/work" "$GENERATE_ROOT/out" "$GENERATE_ROOT/claude")
    if [ -n "$leaked" ]; then
        note "The key or token was found in $(echo "$leaked" | wc -l | tr -d ' ') files and removed from them:"
        echo "$leaked" | sed "s|^$GENERATE_ROOT/||" | tee -a "$log"
    fi
done

cat "$GENERATE_ROOT"/out/transcript-*.jsonl > "$GENERATE_ROOT/out/transcript.jsonl" 2>/dev/null || true

if [ -z "$target" ]; then
    # The smoke run freezes nothing: its audit is written next to what it left.
    target="$GENERATE_ROOT/work"
else
    # Freeze what it left, without what a build makes, and never change a line of it afterwards.
    mkdir -p "$target"
    (cd "$GENERATE_ROOT/work" && tar --exclude bin --exclude obj --exclude out --exclude publish -cf - .) | (cd "$target" && tar -xf -)
    cp "$log" "$target/steps.txt"
fi

# Build a copy the way the test runs it, so the frozen folder stays as it was left.
built=failed
rm -rf "$GENERATE_ROOT/build" "$GENERATE_ROOT/app"
cp -R "$target" "$GENERATE_ROOT/build"
rm -rf "$GENERATE_ROOT/build/bin" "$GENERATE_ROOT/build/obj" "$GENERATE_ROOT/build/out"
if [ -f "$GENERATE_ROOT/build/Contestant.csproj" ] &&
   dotnet publish "$GENERATE_ROOT/build/Contestant.csproj" -c Release -o "$GENERATE_ROOT/app" $sources --source https://api.nuget.org/v3/index.json --nologo -v q; then
    built=built
fi

status=0
dotnet run --project . -c Release -- audit "$GENERATE_ROOT/out/transcript.jsonl" "$side" "$target" "$built" || status=$?
if [ "$built" = built ] && [ "$name" != smoke ]; then
    echo "Run it in the test with CONTESTANT=$name CONTESTANT_COMMAND=\"dotnet $GENERATE_ROOT/app/Contestant.dll\"."
fi
exit $status
