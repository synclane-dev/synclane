namespace SyncLane.Cli;

/// <summary>
/// Every error code of the <c>synclane</c> command. A code is never reused or renumbered. <c>SL60xx</c> is a curl or a
/// recipe the command cannot work with.
/// </summary>
public static class CliErrorCodes
{
    /// <summary>The text given as a curl command has no http or https URL.</summary>
    public const string CurlWithoutUrl = "SL6001";

    /// <summary>The API refused the probe request, or failed to answer it.</summary>
    public const string ProbeRefused = "SL6002";

    /// <summary>The API answered the probe request with something that is not JSON.</summary>
    public const string ProbeNotJson = "SL6003";

    /// <summary>The probe request did not reach the API, or got no answer in time.</summary>
    public const string ProbeUnreachable = "SL6004";

    /// <summary>The file <c>synclane init</c> would write already exists.</summary>
    public const string OutputExists = "SL6005";

    /// <summary>The recipe file given to <c>synclane test</c> does not exist.</summary>
    public const string RecipeFileMissing = "SL6006";

    /// <summary>The recipe needs a credential that was neither in the environment nor typed in.</summary>
    public const string CredentialNotGiven = "SL6007";

    /// <summary>The recipe signs its requests with code of the application, which the command cannot run.</summary>
    public const string SignedNotTestable = "SL6008";

    /// <summary>The recipe uses the owner's values, and no owner was given.</summary>
    public const string OwnerNeeded = "SL6009";

    /// <summary>A page brought the same records as the page before it: the API did not read the paging parameter.</summary>
    public const string PageRepeated = "SL6010";

    /// <summary>The value of <c>--since</c> is neither a length of time nor a date.</summary>
    public const string SinceInvalid = "SL6011";

    /// <summary>An MCP tool was given a file outside the folder the tools work in.</summary>
    public const string PathOutsideFolder = "SL6012";

    /// <summary>The folder given to <c>synclane mcp --folder</c> does not exist.</summary>
    public const string FolderMissing = "SL6013";

    /// <summary>The recipe uses values of the owner, and <c>synclane test</c> was not given them.</summary>
    public const string OwnerValuesNeeded = "SL6014";

    /// <summary>The address or the token <c>synclane mcp --server</c> was started with cannot be used.</summary>
    public const string ServerSettingInvalid = "SL6015";

    /// <summary>The application given to <c>synclane mcp --server</c> was not reached, or failed to answer.</summary>
    public const string ServerUnreachable = "SL6016";

    /// <summary>The application refused to let the server's token, or a request without one, read its monitor.</summary>
    public const string ServerRefused = "SL6017";

    /// <summary>The address given to <c>synclane mcp --server</c> answers, but not as SyncLane's monitor.</summary>
    public const string ServerNotSyncLane = "SL6018";

    /// <summary>The application's answer is larger than the tools read.</summary>
    public const string ServerAnswerTooLarge = "SL6019";

    /// <summary>No PostgreSQL server was given to <c>synclane rehearse</c>.</summary>
    public const string RehearsalDatabaseMissing = "SL6020";

    /// <summary>The PostgreSQL server given to <c>synclane rehearse</c> cannot be used.</summary>
    public const string RehearsalDatabaseUnusable = "SL6021";

    /// <summary>The recipe describes an API that <c>synclane rehearse</c> has no twin for.</summary>
    public const string NotRehearsable = "SL6022";

    /// <summary>An option of <c>synclane rehearse</c> is neither a length of time nor a record path.</summary>
    public const string RehearsalOptionInvalid = "SL6023";

    /// <summary>A rehearsal could not go on, so it says nothing about the recipe.</summary>
    public const string RehearsalStuck = "SL6024";

    /// <summary>An option of <c>synclane rehearse</c> has nothing to act on in this recipe.</summary>
    public const string RehearsalOptionUnused = "SL6025";

    /// <summary>The API gives shorter pages than the recipe says, so the job would take its first page for the last.</summary>
    public const string PageCutShort = "SL6026";
}
