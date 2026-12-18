using OneYear;
using OneYear.World;
using OneYear.WithSyncLane;

// One image, two roles: the world (the API, the data it changes, and the judge) and a contestant that syncs it.
// See README.md.
var settings = new Settings();

return args.FirstOrDefault() switch
{
    "world" => await WorldHost.RunAsync(settings),
    "synclane" => await Contestant.RunAsync(settings),
    _ => Usage()
};

static int Usage()
{
    Console.Error.WriteLine("Usage: OneYear world|synclane. Start everything with samples/OneYear/run.sh.");
    return 2;
}
