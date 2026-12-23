namespace SyncLane.Cli;

/// <summary>Every message of the <c>synclane</c> command: what went wrong and how to fix it.</summary>
internal static class CliErrors
{
    public static SyncError CurlWithoutUrl() => new(
        CliErrorCodes.CurlWithoutUrl, SyncErrorKind.Validation,
        "No curl command with an http or https URL was given. Type 'synclane init' and paste the curl after it, as copied " +
        "from the API's documentation or the browser's \"Copy as cURL\", or pipe it in: pbpaste | synclane init.");

    public static SyncError ProbeRefused(int status) => new(
        CliErrorCodes.ProbeRefused, SyncErrorKind.Unavailable,
        $"The API answered {status} to the curl's request, so there was no answer to learn from. " + status switch
        {
            >= 300 and < 400 => "The URL redirects elsewhere, and recipes do not follow redirects: put the address it redirects to in the curl ('curl -v' shows it as Location).",
            401 or 403 => "The credential in the curl is missing, expired or not allowed; copy a fresh curl.",
            404 => "The URL does not exist; check it against the API's documentation.",
            429 => "The API asks to slow down; wait a moment and run the command again.",
            _ => "Run the curl itself to see what the API says."
        });

    public static SyncError ProbeNotJson(string contentType) => new(
        CliErrorCodes.ProbeNotJson, SyncErrorKind.Validation,
        $"The API answered with {contentType}, not JSON, and recipes read JSON. Check that the curl asks for JSON, for example with -H 'Accept: application/json'.");

    public static SyncError ProbeUnreachable(HttpRequestError error) => new(
        CliErrorCodes.ProbeUnreachable, SyncErrorKind.Unavailable,
        $"The curl's request did not reach the API: {Reason(error)}. Check the URL and the connection, then run the command again.");

    public static SyncError ProbeTimedOut(TimeSpan timeout) => new(
        CliErrorCodes.ProbeUnreachable, SyncErrorKind.Unavailable,
        $"The API did not answer the curl's request within {timeout.TotalSeconds:0} seconds. Run the curl itself to see whether it answers at all.");

    public static SyncError OutputExists(string file) => new(
        CliErrorCodes.OutputExists, SyncErrorKind.Conflict,
        $"'{file}' already exists, and synclane init does not replace a file unasked. Name another file with --out, or pass --force to replace it.");

    public static SyncError RecipeFileMissing(string file) => new(
        CliErrorCodes.RecipeFileMissing, SyncErrorKind.NotFound,
        $"There is no recipe file at '{file}'. Give the path of a recipe, such as one 'synclane init' wrote.");

    public static SyncError CredentialNotGiven(string credential, IEnumerable<string> variables) => new(
        CliErrorCodes.CredentialNotGiven, SyncErrorKind.Configuration,
        $"The recipe needs the credential '{credential}', and there is no terminal to ask for it in. " +
        $"Set {string.Join(" and ", variables)} in the environment.");

    public static SyncError SignedNotTestable(string recipe) => new(
        CliErrorCodes.SignedNotTestable, SyncErrorKind.Configuration,
        $"Recipe '{recipe}' signs its requests with an IRequestSigner of your application, which synclane test cannot load. " +
        "Run the job from your application instead, for example with EnqueueAsync and a test owner.");

    public static SyncError OwnerNeeded(string recipe) => new(
        CliErrorCodes.OwnerNeeded, SyncErrorKind.Validation,
        $"Recipe '{recipe}' uses the owner's values ({{{{owner.key}}}}), so the test needs one. Pass --owner with the key of an owner to test with.");

    public static SyncError PageRepeated(int page, string paging) => new(
        CliErrorCodes.PageRepeated, SyncErrorKind.Validation,
        $"Page {page} brought the same records as page {page - 1}: the API did not read the {paging}. " +
        "Check the parameter's name in the API's documentation and correct the recipe's pagination.");

    public static SyncError PageCutShort(string recipe, int size, int given) => new(
        CliErrorCodes.PageCutShort, SyncErrorKind.Validation,
        $"Recipe '{recipe}' says a page holds {size} records and the API gave {given}, with more on the next page. A job takes a page shorter than its size for the last, " +
        $"so it would stop there and lose the rest. Set pagination.size to {given}, or to the most the API's documentation says it gives.");

    public static SyncError PathOutsideFolder(string file) => new(
        CliErrorCodes.PathOutsideFolder, SyncErrorKind.Validation,
        $"'{file}' is outside the folder synclane mcp was started in, and its tools read and write only inside it. " +
        "Give a path inside that folder, or start the server in the folder that holds the recipes.");

    public static SyncError FolderMissing(string folder) => new(
        CliErrorCodes.FolderMissing, SyncErrorKind.Validation,
        $"The folder '{folder}' does not exist. Give --folder a folder that holds recipes, or leave it out to work in the folder the server starts in.");

    public static SyncError OwnerValuesNeeded(string recipe, IReadOnlyList<string> names) => new(
        CliErrorCodes.OwnerValuesNeeded, SyncErrorKind.Validation,
        $"The recipe '{recipe}' uses values of the owner that were not given: {string.Join(", ", names)}. " +
        $"Pass them as {string.Join(" ", names.Select(name => $"--value {name}=..."))}.");

    public static SyncError SinceInvalid(string value) => new(
        CliErrorCodes.SinceInvalid, SyncErrorKind.Validation,
        $"--since '{value}' is neither a length of time nor a date. Give a length such as 7d, 12h or 30m, or a date such as 2026-10-01.");

    public static SyncError ServerAddressInvalid() => new(
        CliErrorCodes.ServerSettingInvalid, SyncErrorKind.Validation,
        "The address given to --server cannot be used. Give the address MapSyncLane is mapped at, such as https://app.example.com/synclane, " +
        "without a user name, query or fragment. It must be https, so the token and the answers are not sent in the clear; http is only for this machine (localhost).");

    public static SyncError ServerTokenInvalid(string variable) => new(
        CliErrorCodes.ServerSettingInvalid, SyncErrorKind.Validation,
        $"The token in {variable} holds a space, a line break or a character that is not ASCII, so it cannot be sent. Set the variable to the token alone, without 'Bearer' before it.");

    public static SyncError ServerUnreachable(HttpRequestError error) => new(
        CliErrorCodes.ServerUnreachable, SyncErrorKind.Unavailable,
        $"The application given to --server was not reached: {Reason(error)}. Check that it runs, and the address in the assistant's MCP settings.");

    public static SyncError ServerTimedOut(TimeSpan timeout) => new(
        CliErrorCodes.ServerUnreachable, SyncErrorKind.Unavailable,
        $"The application given to --server did not answer within {timeout.TotalSeconds:0} seconds. Check that it runs and that its database answers.");

    public static SyncError ServerFailed(int status) => new(
        CliErrorCodes.ServerUnreachable, SyncErrorKind.Unavailable,
        $"The application given to --server answered {status} when its monitor was read. Its own log says why; check its database first.");

    public static SyncError ServerRefused(int status, string variable, bool tokenSent) => new(
        CliErrorCodes.ServerRefused, SyncErrorKind.Unauthorized,
        $"The application given to --server refused the request ({status}). " + (tokenSent
            ? $"The token in {variable} is expired, or the policy on its MapSyncLane does not accept it: a policy that only knows cookies sends every token to its login page."
            : $"It wants a token: set {variable} in the assistant's MCP settings. A mapping without authorization answers only its own machine, for example through 'kubectl port-forward' or 'ssh -L'."));

    public static SyncError ServerNotSyncLane() => new(
        CliErrorCodes.ServerNotSyncLane, SyncErrorKind.NotFound,
        "The address given to --server did not answer as SyncLane's monitor does. Give the prefix passed to MapSyncLane, such as /synclane; an endpoint that came with a later version is missing until the application's SyncLane packages are updated.");

    public static SyncError ServerAnswerTooLarge(int bytes) => new(
        CliErrorCodes.ServerAnswerTooLarge, SyncErrorKind.Unavailable,
        $"The application's answer is larger than {bytes / (1024 * 1024)} MB, more than a page of SyncLane's monitor. Check that --server names the prefix passed to MapSyncLane.");

    public static SyncError RehearsalDatabaseMissing(string variable) => new(
        CliErrorCodes.RehearsalDatabaseMissing, SyncErrorKind.Configuration,
        $"A rehearsal runs on a real PostgreSQL, and {variable} is not set. Set it to the connection string of a server on which " +
        "it may create databases, such as a local one. It creates its own, drops them afterwards and touches nothing else there.");

    public static SyncError RehearsalDatabaseUnusable(string variable, string? sqlState) => new(
        CliErrorCodes.RehearsalDatabaseUnusable, SyncErrorKind.Unavailable,
        $"The PostgreSQL server in {variable} could not be used" + sqlState switch
        {
            null => ": it was not reached, or the connection string cannot be read. Check that the server runs and that 'Host=...;Username=...;Database=...' is right.",
            "42501" => ": its user may not create databases. Run ALTER ROLE ... CREATEDB, or name another user.",
            "28P01" or "28000" => ": it refused the user or the password, or takes only encrypted connections, which a rehearsal does not use. Check them, or name a local server.",
            _ => $" (SQLSTATE {sqlState}). SyncLane needs PostgreSQL 14 or newer and a server of its own, not a connection pooler."
        });

    public static SyncError NotRehearsable(string recipe, string reason) => new(
        CliErrorCodes.NotRehearsable, SyncErrorKind.Validation,
        $"Recipe '{recipe}' cannot be rehearsed: {reason}. Whether such a window includes its last day differs from one API to the next, and a recipe does not say. " +
        "'synclane test' runs every recipe.");

    public static SyncError LengthInvalid(string option, string text) => new(
        CliErrorCodes.RehearsalOptionInvalid, SyncErrorKind.Validation,
        $"{option} is '{text}', which is not a length of time. Give a number and a unit, such as 90s, 15m, 1h or 7d.");

    public static SyncError OptionNeedsWindow(string option, string recipe) => new(
        CliErrorCodes.RehearsalOptionUnused, SyncErrorKind.Validation,
        $"{option} is for a recipe with a time window, and '{recipe}' has none: each run reads the whole list. Leave {option} out, or write {{{{window.start}}}} into the request if the API can list what changed since a time.");

    public static SyncError PathInvalid(string option, string text) => new(
        CliErrorCodes.RehearsalOptionInvalid, SyncErrorKind.Validation,
        $"{option} is '{text}', which is not the path of one field in a record. Give one such as $.id or $.meta.updated_at, in quotes, since a shell reads $ itself.");

    public static SyncError RehearsalStuck(string waitedFor, TimeSpan patience) => new(
        CliErrorCodes.RehearsalStuck, SyncErrorKind.Unavailable,
        $"The rehearsal stopped, and says nothing about the recipe: it waited for {waitedFor}, longer than {patience.TotalSeconds:0} seconds. " +
        "Run it again when the machine and the server are less busy.");

    private static string Reason(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "the host name could not be resolved",
        HttpRequestError.ConnectionError => "the connection could not be made",
        HttpRequestError.SecureConnectionError => "the secure connection (TLS) could not be set up",
        HttpRequestError.ProxyTunnelError => "the proxy refused the connection",
        _ => $"the request failed ({error})"
    };
}
