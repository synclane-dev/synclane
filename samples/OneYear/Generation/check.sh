# The checks between the steps of a generation, run by generate.sh inside the generator image while the assistant is
# not working, with /gate mounted only for them, so the assistant never sees a check or its result.
#   build   builds a copy of what the assistant left into /gate/app
#   run     builds it, starts it for two minutes against a fresh sandbox and an empty database, prints the orders it holds
#   fresh   makes the empty database a short world run gives the program
#   drop    removes that database, so the assistant does not find it in the next step
set -e
admin="host=postgres user=postgres dbname=contestant"

build() {
    if [ "$SIDE" = "a" ]; then
        dotnet nuget add source /synclane/packages --name synclane >/dev/null
    fi
    rm -rf /tmp/source /gate/app
    cp -R /work /tmp/source
    rm -rf /tmp/source/bin /tmp/source/obj /tmp/source/out /tmp/source/publish
    dotnet publish /tmp/source/Contestant.csproj -c Release -o /gate/app --nologo -v q > /gate/build.log 2>&1
}

fresh() { psql "$admin" -q -c "DROP DATABASE IF EXISTS gate WITH (FORCE)" -c "CREATE DATABASE gate"; }
drop() { psql "$admin" -q -c "DROP DATABASE IF EXISTS gate WITH (FORCE)"; }

case "$1" in
    build) build ;;
    fresh) fresh ;;
    drop) drop ;;
    run)
        build
        fresh
        API_URL=http://gate-sandbox:8080 CONTESTANT_DB="Host=postgres;Username=postgres;Database=gate" timeout 120 dotnet /gate/app/Contestant.dll > /gate/run.log 2>&1 || true
        held=$(psql "host=postgres user=postgres dbname=gate" -tA -c "SELECT count(*) FROM oneyear_orders" 2>/dev/null || echo 0)
        drop
        echo "$held"
        ;;
    *) echo "check.sh build|run|fresh|drop" >&2; exit 2 ;;
esac
