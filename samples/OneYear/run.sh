#!/bin/sh
# Runs the one-year test from scratch and prints the report. Every setting has a default; override any of them:
#
#   samples/OneYear/run.sh                 # the published year: 365 days of 20 s, about two hours
#   samples/OneYear/run.sh --days 30       # a smoke run, about a quarter of an hour
#   ACCOUNTS=50 samples/OneYear/run.sh
#
# Needs Docker with Compose v2 and openssl. The stack is removed at the end; the report stays in results/.
set -e
cd "$(dirname "$0")"

while [ $# -gt 0 ]; do
    case "$1" in
        --days) export DAYS="$2"; shift 2 ;;
        *) echo "Unknown option $1. Settings are environment variables; see README.md." >&2; exit 2 ;;
    esac
done

# The client secret is made up for each run, so none is ever written down.
CLIENT_SECRET="$(openssl rand -hex 16)"
export CLIENT_SECRET

docker compose down -v --remove-orphans >/dev/null 2>&1 || true
docker compose build --quiet
status=0
docker compose up --attach world --exit-code-from world || status=$?
mkdir -p results
docker compose logs --no-color synclane > "results/last-run-synclane.log" 2>&1 || true
docker compose down -v --remove-orphans >/dev/null 2>&1
exit $status
