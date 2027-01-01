using System.Text.Json.Nodes;
namespace Orvano.Cli.Core;

/// <summary>The fixed exit codes (spec 0031, AC-8). Scripts rely on them, so they never change.</summary>
internal static class ExitCodes
{
    public const int Done = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int NotSignedIn = 3;
    public const int Forbidden = 4;
    public const int NotFound = 5;
    public const int Invalid = 6;
    public const int Conflict = 7;
    public const int ConfirmationRequired = 8;
    public const int Unavailable = 9;

    /// <summary>Spec 0061, AC-20: an agent's migration waits for a person's approval.</summary>
    public const int ApprovalPending = 10;
    public const int Interrupted = 130;

    /// <summary>The exit code for a problem the API answered with.</summary>
    public static int ForProblem(int status, string code) => code switch
    {
        "db.migration_failed" => Failed,
        "db.confirmation_required" => ConfirmationRequired,
        _ => status switch
        {
            401 => NotSignedIn,
            403 => Forbidden,
            404 => NotFound,
            400 or 422 => Invalid,
            409 => Conflict,
            429 or 502 or 503 or 504 => Unavailable,
            _ => Failed,
        },
    };
}

/// <summary>One bad field, as the API names it, or a line the CLI wrote in its place (a file and operation).</summary>
/// <param name="Field">The field, such as <c>operations[2].column</c>, or a mapped place such as <c>20261208120000_add_posts.json, operation 2, column</c>.</param>
/// <param name="Code">What is wrong, such as <c>column_exists</c>.</param>
/// <param name="Detail">A readable sentence.</param>
internal sealed record CliFieldError(string Field, string Code, string Detail);

/// <summary>
/// Any failure the CLI reports: one of its own (<c>cli.</c> codes, no status) or a problem the API answered with
/// (its code, status and request ID kept). <see cref="Program"/> turns it into the error output and the exit code.
/// </summary>
internal sealed class CliException(
    string code,
    string detail,
    string? hint,
    int exitCode,
    int? status = null,
    string? requestId = null,
    string? docsUrl = null,
    string? title = null,
    IReadOnlyList<CliFieldError>? errors = null,
    int? retryAfter = null) : Exception(detail)
{
    public string Code { get; } = code;

    public string Detail { get; } = detail;

    public string? Hint { get; } = hint;

    public int ExitCode { get; } = exitCode;

    public int? Status { get; } = status;

    public string? RequestId { get; } = requestId;

    public string? DocsUrl { get; } = docsUrl;

    public string Title { get; } = title ?? code;

    public IReadOnlyList<CliFieldError> Errors { get; } = errors ?? [];

    /// <summary>The API's <c>Retry-After</c> in seconds, when it sent one.</summary>
    public int? RetryAfter { get; } = retryAfter;

    /// <summary>Spec 0061: the files applied before the stop and the file that waits for approval, for <c>--json</c>.</summary>
    public (IReadOnlyList<AppliedFile> Applied, PendingFileApproval Pending)? Approval { get; init; }

    /// <summary>Spec 0070, AC-12: the approval an agent's delete waits for, for <c>--json</c>.</summary>
    public PendingApproval? PendingApproval { get; init; }

    /// <summary>Spec 0104, AC-6: the plan nobody confirmed, for <c>--json</c>.</summary>
    public JsonNode? Plan { get; init; }

    /// <summary>Spec 0075, AC-13: what an apply that stopped had done and what it had not, for <c>--json</c>.</summary>
    public (JsonArray Applied, JsonArray Left)? Progress { get; set; }

    /// <summary>Whether this is a problem the API answered with, rather than one of the CLI's own.</summary>
    public bool FromApi => Status is not null;

    /// <summary>The same error with other field lines (the precheck maps API fields to files).</summary>
    public CliException WithErrors(IReadOnlyList<CliFieldError> errors) =>
        new(Code, Detail, Hint, ExitCode, Status, RequestId, DocsUrl, Title, errors, RetryAfter);

    /// <summary>The same error with another code and exit code, keeping the API's request ID.</summary>
    public CliException As(string code, string detail, string? hint, int exitCode) =>
        new(code, detail, hint, exitCode, null, RequestId, null, null, Errors, RetryAfter);
}

/// <summary>The CLI's own errors (spec 0031, "CLI error codes"), each with its fixed exit code and a hint.</summary>
internal static class CliErrors
{
    public static CliException Usage(string detail, string? hint = "Run orvano --help to see the commands and options.") =>
        new("cli.usage", detail, hint, ExitCodes.Usage);

    public static CliException InputRequired(string detail, string flag) =>
        new("cli.input_required", detail, $"The CLI is not interactive here. Pass {flag}.", ExitCodes.Usage);

    public static CliException NoInstance(string? hint = null) =>
        new("cli.no_instance", "No Orvano instance is set for this command.", hint ?? "Run orvano login --url https://your-orvano.example.com, or set ORVANO_URL.", ExitCodes.Usage);

    public static CliException UrlInvalid(string url) =>
        new("cli.url_invalid", $"{url} is not an Orvano instance address.", "Use the address you open the console at, such as https://orvano.example.com, with no path.", ExitCodes.Usage);

    public static CliException HttpsRequired(string url) =>
        new("cli.https_required", $"{url} uses plain HTTP, which would send your token unencrypted.", "Use https://. Plain HTTP works only on localhost, *.localhost, 127.0.0.1 and ::1.", ExitCodes.Usage);

    public static CliException NotSignedIn(string url) =>
        new("cli.not_signed_in", $"You are not signed in to {url}.", $"Run orvano login --url {url}, or set ORVANO_TOKEN.", ExitCodes.NotSignedIn);

    public static CliException TokenUnsupported(string source) =>
        new("cli.token_unsupported", $"The token in {source} is not a CLI login token or an agent token.",
            "The CLI takes a CLI login token (orl_ followed by 48 characters) or an agent token (ora_ followed by 48 characters). An API key (ork_) cannot call the management API. Run orvano login --print-token to make one for CI.",
            ExitCodes.Usage);

    /// <summary>Spec 0033, AC-23: a command an agent token may not run.</summary>
    public static CliException AgentTokenNotAllowed(string command) =>
        new("cli.agent_token_not_allowed", $"orvano {command} cannot run with an agent token.",
            "This command needs a person's CLI login (orvano login). Agent tokens cannot run it.", ExitCodes.Forbidden);

    /// <summary>Spec 0033, AC-23: an agent token acts only in its own project.</summary>
    public static CliException ProjectMismatch(string given, string tokenProject) =>
        new("cli.project_mismatch", $"This agent token belongs to project {tokenProject}, not {given}.",
            $"Leave the project out, or name {tokenProject}: an agent token acts only in its own project.", ExitCodes.Usage);

    /// <summary>Spec 0036: a flag names something the command cannot use, such as <c>--out</c> naming a folder.</summary>
    /// <summary>Spec 0078, AC-13: a file could not be written or deleted, or a folder stands where a file goes.</summary>
    public static CliException WriteFailed(IEnumerable<string> paths) =>
        new("cli.write_failed", $"Could not write {string.Join(", ", paths)}.", "Check the paths are files you can write, then run the command again.", ExitCodes.Failed);

    public static CliException InputInvalid(string detail, string hint) =>
        new("cli.input_invalid", detail, hint, ExitCodes.Invalid);

    public static CliException NotLinked() =>
        new("cli.not_linked", "No project is chosen for this command.", "Run orvano link in your project's folder, or pass --project or set ORVANO_PROJECT.", ExitCodes.Usage);

    public static CliException ProjectNotFound(string project, string? requestId = null) =>
        new("cli.project_not_found", $"No project matches {project}.", "Check the name or ID with orvano link, which lists your projects.", ExitCodes.NotFound, requestId: requestId);

    public static CliException ProjectAmbiguous(string name, IEnumerable<string> ids) =>
        new("cli.project_ambiguous", $"More than one project is named {name}: {string.Join(", ", ids)}.", "Pass the project ID (prj_...) instead of its name.", ExitCodes.Usage);

    public static CliException MigrationFileInvalid(string file, string detail) =>
        new("cli.migration_file_invalid", $"{file}: {detail}", "A migration file is named <yyyyMMddHHmmss>_<name>.json and holds {\"operations\": [ ... ]} with at most 500 operations.", ExitCodes.Usage);

    public static CliException MigrationExists(string path) =>
        new("cli.migration_exists", $"{path} already exists.", "Pick another name, or wait a second and run the command again.", ExitCodes.Usage);

    /// <summary>Spec 0104, AC-1 to AC-3: nobody said yes. <paramref name="command"/> is the exact command that does.</summary>
    public static CliException ConfirmationRequired(string detail, string command, JsonNode? plan = null) =>
        new("cli.confirmation_required", detail, $"Run {command}", ExitCodes.ConfirmationRequired) { Plan = plan };

    /// <summary>Spec 0061, AC-20: an agent token's apply waits for a person; nothing after the file ran.</summary>
    public static CliException ApprovalPending(IReadOnlyList<AppliedFile> applied, PendingFileApproval pending, string command) =>
        new("cli.approval_pending",
            $"{pending.File} waits for a person's approval ({pending.PendingApproval.Id}).",
            $"Ask a person to approve {pending.PendingApproval.Id} in the console, then run {command} again.",
            ExitCodes.ApprovalPending)
        {
            Approval = (applied, pending),
        };

    /// <summary>Spec 0070, AC-11: a generated change that asks for confirmation, when nobody can answer or the answer did not match.</summary>
    public static CliException NotConfirmed(string what, bool asked) =>
        new("cli.confirmation_required",
            asked ? $"The text you typed does not match, so nothing was changed." : $"{what} needs your confirmation.",
            asked ? "Run the command again and type the value it asks for, or pass --yes." : "Pass --yes to confirm.",
            ExitCodes.ConfirmationRequired);

    /// <summary>Spec 0070, AC-12: an agent token's delete waits for a person's approval.</summary>
    public static CliException ApprovalRequested(string what, PendingApproval approval) =>
        new("cli.approval_pending",
            $"{what} waits for a person's approval ({approval.Id}).",
            "A person approves or rejects it in the console under Approvals.",
            ExitCodes.ApprovalPending)
        {
            PendingApproval = approval,
        };

    /// <summary>Spec 0070, AC-15: no file of the bucket has this name.</summary>
    public static CliException FileNotFound(string bucket, string name) =>
        new("cli.file_not_found", $"No file in {bucket} is named {name}.", $"List the bucket with orvano storage ls {bucket}:, or name the file by its ID: {bucket}:<fil_id>.", ExitCodes.NotFound);

    /// <summary>Spec 0070, AC-15: more than one file of the bucket has this name.</summary>
    public static CliException FileAmbiguous(string bucket, string name, IEnumerable<string> ids) =>
        new("cli.file_ambiguous", $"More than one file in {bucket} is named {name}: {string.Join(", ", ids)}.", $"Name the file by its ID: {bucket}:<fil_id>.", ExitCodes.Usage);

    public static CliException ConfigInvalid(string path, string detail) =>
        new("cli.config_invalid", $"{path} cannot be read: {detail}", "Fix the file, or delete it and run orvano login again.", ExitCodes.Failed);

    public static CliException Network(string url, string? hint = null) =>
        new("cli.network", $"Could not reach {url}.", hint ?? "Check the address and your connection, then try again.", ExitCodes.Unavailable);

    public static CliException Timeout(string url, string? hint = null) =>
        new("cli.timeout", $"{url} did not answer in time.", hint ?? "Try again. If it keeps happening, check the server's logs.", ExitCodes.Unavailable);

    public static CliException LoginExpired() =>
        new("cli.login_expired", "The sign in request expired before it was approved.", "Run orvano login again and approve the code in the console within its time.", ExitCodes.NotSignedIn);

    public static CliException LoginDenied() =>
        new("cli.login_denied", "The sign in was denied in the console.", "If that was a mistake, run orvano login again.", ExitCodes.NotSignedIn);

    public static CliException InstanceUnclaimed(string url) =>
        new("cli.instance_unclaimed", $"{url} has not been set up yet, so nobody can sign in.", $"Open {url}/console/setup/ to claim it first.", ExitCodes.Usage);

    // ---- Spec 0059: orvano dev ------------------------------------------------------------------------------------

    public static CliException DockerUnavailable(string detail) =>
        new("cli.docker_unavailable", detail, "Install Docker (Docker Desktop on macOS and Windows), start it, and run the command again.", ExitCodes.Unavailable);

    public static CliException DockerComposeTooOld(string? found) =>
        new("cli.docker_compose_too_old", found is null ? "Docker Compose v2 is not installed." : $"Docker Compose {found} is too old; Orvano needs 2.24.4 or newer.",
            "Update Docker Desktop, or install the current Docker Compose plugin.", ExitCodes.Unavailable);

    public static CliException DevPortInUse(int port) =>
        new("cli.dev_port_in_use", $"Port {port} on 127.0.0.1 is already in use.", $"Stop what listens there, or pick another port with orvano dev --port <port>.", ExitCodes.Conflict);

    public static CliException DevBusy(string name) =>
        new("cli.dev_busy", $"Another orvano dev command is running for the local stack {name}.", "Wait for it to finish, then run the command again.", ExitCodes.Conflict);

    public static CliException DevStartFailed(string detail, string name) =>
        new("cli.dev_start_failed", detail, $"See what went wrong with {DevCommandFor("logs", name)}, then run {DevCommandFor("up", name)} again: it carries on from where it stopped.", ExitCodes.Failed);

    /// <summary>Spec 0059, AC-15 and AC-18: Docker kept something of the stack that <c>stop</c> or <c>reset</c> removes.</summary>
    public static CliException DevNotRemoved(IReadOnlyList<string> kept, string verb, string name) =>
        new("cli.dev_start_failed", $"Docker did not remove {string.Join("; ", kept)}.",
            $"Stop or remove what still uses it, then run {DevCommandFor(verb, name)} again.", ExitCodes.Failed);

    public static CliException DevVersionChanged(string name, string dataTag, string wantedTag) =>
        new("cli.dev_version_changed", $"The local stack {name} holds data made by Orvano {dataTag}, not {wantedTag}.",
            $"Until Orvano 1.0 data cannot move between versions. Run {DevCommandFor("reset", name)} to start over on {wantedTag} (this deletes the local data), or pass --image-tag {dataTag}.",
            ExitCodes.Conflict);

    public static CliException DevImagesMissing(string tag) =>
        new("cli.dev_images_missing", $"This is a development build of the CLI, and the Orvano images tagged {tag} are not in your local Docker.",
            $"From a checkout, build them with: ORVANO_VERSION={tag} POSTGRES_PASSWORD=unused ORVANO_EXECUTOR_TOKEN=unused docker compose -f deploy/compose.yaml -f deploy/compose.build.yaml build orvano orvano-executor. Or pass --image-tag <a released version>.",
            ExitCodes.NotFound);

    public static CliException DevStateLost(string name) =>
        new("cli.dev_state_lost", $"The local stack {name} is already set up, but the CLI no longer has its admin's password.",
            $"Run {DevCommandFor("reset", name)} to start over (this deletes the local data).", ExitCodes.Conflict);

    public static CliException DevNotCreated(string name) =>
        new("cli.dev_not_created", $"There is no local stack named {name}.", $"Start it with {DevCommandFor("up", name)}.", ExitCodes.NotFound);

    public static CliException DevLoginFailed(string url, string name) =>
        new("cli.dev_login_failed", $"The local stack's admin password no longer signs in to {url}: it was changed in the console, or the account is locked.",
            $"Sign in yourself with orvano login --url {url}, or run {DevCommandFor("reset", name)} to start over (this deletes the local data).", ExitCodes.NotSignedIn);

    public static CliException DevResetConfirmation(string name) =>
        new("cli.confirmation_required", $"Resetting the local stack {name} deletes all of its data, so it needs your confirmation.",
            $"Run {DevCommandFor("reset", name)} --yes", ExitCodes.ConfirmationRequired);

    // ---- Spec 0089: orvano server init ----------------------------------------------------------------------------

    public const string ServerDocsUrl = "https://orvano.dev/docs/start/install/";

    public static CliException DockerEngineTooOld(string found) =>
        new("cli.docker_engine_too_old", $"Docker Engine {found} is too old; Orvano needs Docker Engine 25.0 or newer.",
            "Update Docker Engine: https://docs.docker.com/engine/install/", ExitCodes.Unavailable);

    public static CliException ServerUnsupported(string os) =>
        new("cli.server_unsupported", $"orvano server init sets up a Linux server; this is {os}.",
            "For a local Orvano on this machine, run orvano dev. To install a server, run the command on the server.", ExitCodes.Unavailable);

    public static CliException ServerDockerUnsupported(string mode) =>
        new("cli.server_unsupported", $"Docker runs {mode} here, and Orvano's socket proxy needs the root Docker socket.",
            "Use Docker Engine run by root, without userns-remap: https://docs.docker.com/engine/install/", ExitCodes.Unavailable);

    public static CliException ServerStateExists(string dir) =>
        new("cli.server_state_exists", $"{dir} has no .env, but Docker still holds containers or volumes of the Compose project orvano.",
            $"New secrets would not open the old database. Put the old .env back in {dir} and run the command again, or remove the old stack and all its data with: docker compose -p orvano down -v",
            ExitCodes.Conflict);

    public static CliException ServerImagesUnavailable(string tag, string? reason) =>
        new("cli.server_images_unavailable", $"Docker could not pull the Orvano images tagged {tag}{(reason is null ? "." : $": {reason}")}",
            $"Check the tag is a released version and that ghcr.io/orvanohq/orvano:{tag} can be pulled from this server (the packages must be public), then run orvano server init again.",
            ExitCodes.Unavailable);

    public static CliException ServerUnreachable(string detail, string consoleUrl, string dir) =>
        new("cli.server_unreachable", detail,
            $"The stack is running. Finish in your browser at {consoleUrl}setup/ with the ORVANO_SETUP_TOKEN from {Path.Combine(dir, ".env")}.",
            ExitCodes.Unavailable);

    public static CliException ServerNeedsRoot(string dir) =>
        new("cli.server_needs_root", $"Setting up {dir} needs root.", "Run sudo orvano server init, or pick a folder you can write with --dir.", ExitCodes.Forbidden);

    public static CliException ServerPortInUse(int port, bool udp = false) =>
        new("cli.server_port_in_use", $"{(udp ? "UDP port" : "Port")} {port} on this server is already in use, and Orvano's Caddy needs ports 80 and 443{(udp ? ", 443 on UDP too (HTTP/3)" : "")}.",
            "Stop what listens there (another web server or proxy). If a platform such as Coolify or Dokploy owns the ports, follow https://orvano.dev/docs/start/coolify-and-dokploy/ instead.",
            ExitCodes.Conflict);

    public static CliException ServerDirNotEmpty(string dir) =>
        new("cli.server_dir_not_empty", $"{dir} already holds files, but no .env from orvano server init.",
            "Pick an empty folder with --dir, or move those files away and run the command again.", ExitCodes.Conflict);

    public static CliException ServerAlreadyInitialized(string dir, string domain) =>
        new("cli.server_already_initialized", $"{dir} is already set up for {domain}.",
            $"To change the domain, edit ORVANO_DOMAIN in {Path.Combine(dir, ".env")} and run orvano server init again. Leave out --domain to keep it.", ExitCodes.Conflict);

    /// <summary>The console's own domain cannot be used as it is set (spec 0105, AC-17).</summary>
    public static CliException ServerConsoleDomain(string detail, string hint) => new("cli.server_console_domain", detail, hint, ExitCodes.Conflict);

    public static CliException ServerClaimNeedsToken(string dir) =>
        new("cli.server_claim_needs_token", $"The instance in {dir} is not claimed yet, and its .env holds no ORVANO_SETUP_TOKEN.",
            "Claim it in the console with the setup token from its logs: https://orvano.dev/docs/start/first-run/", ExitCodes.Conflict);

    public static CliException ServerBusy(string dir) =>
        new("cli.server_busy", $"Another orvano server init is running for {dir}, or set it up while this one ran.", "Wait for it to finish, then run the command again.", ExitCodes.Conflict);

    public static CliException ServerStartFailed(string detail, string dir) =>
        new("cli.server_start_failed", detail,
            $"See what went wrong with docker compose --project-directory {dir} logs, then run orvano server init again: it keeps your settings.", ExitCodes.Failed);

    /// <summary>The command to suggest for a local stack, with <c>--name</c> only when it is not the default.</summary>
    public static string DevCommandFor(string verb, string name) =>
        name == "default" ? $"orvano dev {verb}" : $"orvano dev {verb} --name {name}";
    /// <summary>Spec 0055, AC-15: the build <c>functions build</c> followed did not succeed.</summary>
    public static CliException BuildFailed(string build, string status, string? reason, long? exitCode) =>
        new("cli.build_failed",
            status == "canceled" ? $"Build {build} was canceled." : $"Build {build} failed{(reason is null ? "" : $": {reason}{(exitCode is { } code ? $" (exit code {code})" : "")}")}.",
            status == "canceled" ? "Run orvano functions build again to start a new one." : "Read the log above, fix the source and run orvano functions build again.",
            ExitCodes.Failed);

    /// <summary>Spec 0082, AC-16: a Next.js site's build ended without a ready deployment (the same code as a function build).</summary>
    public static CliException SiteBuildFailed(string deployment, string? reason, long? exitCode) =>
        new("cli.build_failed",
            $"The build of deployment {deployment} failed{(reason is null ? "" : $": {reason}{(exitCode is { } code ? $" (exit code {code})" : "")}")}.",
            "Read the log above, fix the source and run orvano sites deploy again.",
            ExitCodes.Failed);

    /// <summary>Spec 0060, AC-14: <c>functions deploy</c> ended without an active deployment of its build.</summary>
    public static CliException DeployNotActive(string build, string? deployment) =>
        new("cli.deploy_not_active",
            deployment is null ? $"Build {build} succeeded but made no deployment." : $"Build {build} made the deployment {deployment}, but a newer one is active.",
            deployment is null
                ? "Read the log above: the function may hold the most deployments allowed. Delete old ones with orvano functions deployments delete."
                : $"Activate it with orvano functions deployments activate <name> {deployment} if you want it live.",
            ExitCodes.Failed);

    /// <summary>Spec 0060, AC-14: <c>functions rollback</c> found nothing to roll back to.</summary>
    public static CliException NothingToRollBack(string function, bool noneActive) =>
        new("cli.nothing_to_roll_back",
            noneActive ? $"{function} has no active deployment to roll back from." : $"{function} has no deployment older than the active one.",
            "List its deployments with orvano functions deployments list " + function + ".",
            ExitCodes.Failed);

    // ---- Spec 0075: config as code -------------------------------------------------------------------------------

    /// <summary>AC-1: orvano.json does not read cleanly; every problem is a field line.</summary>
    public static CliException OrvanoJsonInvalid(string file, IReadOnlyList<CliFieldError> problems) =>
        new("cli.orvano_json_invalid", $"{file} has {problems.Count} problem{(problems.Count == 1 ? "" : "s")}.",
            "Fix each one, then run the command again. The format is at https://orvano.dev/schema/orvano.json.", ExitCodes.Usage, errors: problems);

    /// <summary>AC-1: there is no orvano.json.</summary>
    public static CliException OrvanoJsonMissing(string path) =>
        new("cli.file_not_found", $"There is no orvano.json at {path}.", "Run orvano pull to write one from the project, or create it by hand.", ExitCodes.NotFound);

    /// <summary>AC-20: a function's source folder is not there.</summary>
    public static CliException SourceMissing(string function, string folder) =>
        new("cli.file_not_found", $"The source folder of the function {function} does not exist: {folder}.", "Fix functions." + function + ".source in orvano.json, or create the folder.", ExitCodes.NotFound);

    /// <summary>AC-10: a check by dry run was refused.</summary>
    public static CliException PlanInvalid(int refused) =>
        new("cli.plan_invalid", $"The server refused {refused} change{(refused == 1 ? "" : "s")} of this plan when it checked {(refused == 1 ? "it" : "them")}.",
            "Read each refused change above, fix orvano.json, then plan again. Nothing was changed.", ExitCodes.Invalid);

    /// <summary>AC-11: <c>plan --check</c> found differences.</summary>
    public static CliException DriftDetected(string counts) =>
        new("cli.drift_detected", "The project differs from your files.", $"{counts}. Run orvano plan to see them, and orvano apply to make the project match.", ExitCodes.Conflict);

    /// <summary>AC-21: the saved plan no longer matches.</summary>
    public static CliException PlanStale(string detail) =>
        new("cli.plan_stale", detail, "Run orvano plan again and review it.", ExitCodes.Conflict);

    /// <summary>AC-16: applied migrations no file holds.</summary>
    public static CliException MigrationsNotInFiles(IReadOnlyList<string> migrations) =>
        new("cli.migrations_not_in_files", $"The project has applied migrations your files do not hold: {string.Join(", ", migrations)}.",
            "Run orvano db pull to add them to your files, then plan again.", ExitCodes.Conflict);

    /// <summary>AC-17: an environment variable the file names is not set.</summary>
    public static CliException EnvMissing(string name, string path) =>
        new("cli.env_missing", $"{path} reads the environment variable {name}, which is not set.", $"Set {name}, then run the command again.", ExitCodes.Usage);

    /// <summary>AC-25: orvano.json exists and nobody confirmed replacing it.</summary>
    public static CliException FileExists(string path) =>
        new("cli.file_exists", $"{path} already exists.", "Pass --force to replace it.", ExitCodes.Conflict);

    /// <summary>*Diff rules*: two project entries share the key the file matches by.</summary>
    public static CliException ConfigAmbiguous(string detail, string hint) =>
        new("cli.config_ambiguous", detail, hint, ExitCodes.Conflict);

    /// <summary>AC-19: an agent's apply left changes only a person may make.</summary>
    public static CliException PersonRequired(int changes) =>
        new("cli.person_required", $"{changes} change{(changes == 1 ? "" : "s")} of this plan need{(changes == 1 ? "s" : "")} a person.",
            "Ask a person to run orvano apply with their own CLI login.", ExitCodes.ApprovalPending);

    /// <summary>AC-19: an agent's apply asked for approvals.</summary>
    public static CliException ApprovalsPending(int approvals) =>
        new("cli.approval_pending", $"{approvals} change{(approvals == 1 ? "" : "s")} of this plan wait{(approvals == 1 ? "s" : "")} for a person's approval.",
            "A person approves or rejects them in the console under Approvals; then run orvano apply again.", ExitCodes.ApprovalPending);

    /// <summary>Spec 0079, AC-9: files a template would write already exist with other content.</summary>
    public static CliException TemplateConflicts(IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(20));
        var more = paths.Count > 20 ? $" and {paths.Count - 20} more" : "";
        return new("cli.file_exists", $"These files already exist: {shown}{more}.",
            "Move those files, or pass --force to replace them. To link again or set up an agent only, run orvano init without --template.", ExitCodes.Conflict);
    }

    /// <summary>Spec 0079, AC-4: an agent token cannot create a project.</summary>
    public static CliException CreateNeedsPerson() =>
        new("cli.agent_token_not_allowed", "orvano init --new-project cannot run with an agent token.", "Sign in as a person to create a project.", ExitCodes.Forbidden);

    /// <summary>Spec 0079, AC-4: the link file names a project that is gone or out of reach.</summary>
    public static CliException LinkedProjectGone(string project) =>
        new("cli.project_not_found", $"The linked project {project} was not found.", "The linked project is gone or you lost access. Pass --project or --new-project.", ExitCodes.NotFound);

    /// <summary>Spec 0079, AC-5: the folder is linked to another project or instance.</summary>
    public static CliException LinkedElsewhere(LinkFile link) =>
        new("cli.file_exists", $".orvano/link.json links this folder to {link.ProjectName} ({link.ProjectId}) on {link.Url}.",
            "Run orvano link to point it elsewhere, or pass --force.", ExitCodes.Conflict);

    /// <summary>Spec 0079, AC-20: a file changed between the plan and the write.</summary>
    public static CliException ChangedMeanwhile(string path) =>
        new("cli.file_exists", $"{path} changed while init ran.", "Run the same orvano init again.", ExitCodes.Conflict);

    /// <summary>Spec 0079, AC-20: a path that would leave the folder or pass through a link.</summary>
    public static CliException UnsafePath(string path) =>
        new("cli.unsafe_path", $"{path} is a link, or lies under one, or leaves the folder.",
            "init writes only inside the folder, never through a link. Remove the link or pick another folder.", ExitCodes.Invalid);

    /// <summary>Spec 0079, AC-9: a plain file stands where init needs a folder.</summary>
    public static CliException FolderIsFile(string path) =>
        new("cli.file_exists", $"{path} is a file, and init needs a folder there.", $"Move or rename {path}, then run the same orvano init again.", ExitCodes.Conflict);

    /// <summary>Spec 0079, AC-20: the file system refused a write.</summary>
    public static CliException WriteFailed(string path, string reason, string command = "orvano init") =>
        new("cli.write_failed", $"Could not write {path}: {reason}", $"Check that you can write {path}, then run the same {command} again.", ExitCodes.Failed);

    public static CliException Interrupted(string? hint = null) =>
        new("cli.interrupted", "Stopped.", hint, ExitCodes.Interrupted);

    /// <summary>The file system refused a read or a write no command names more exactly; its message names the path.</summary>
    public static CliException FileUnreadable(string reason) =>
        new("cli.file_unreadable", reason, "Check that the path is there and that you may read and write it, then run the command again.", ExitCodes.Failed);

    /// <summary>A bug in the CLI. Its message is left out, since it could repeat a value such as a token; the type and place say enough to report it.</summary>
    public static CliException Internal(Exception error)
    {
        var place = error.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("at Orvano.", StringComparison.Ordinal));
        return new("cli.internal", $"The CLI failed in a way it does not handle: {error.GetType().Name}{(place is null ? "" : " " + place)}.",
            $"This is a bug in the CLI. Report it with the command you ran: {CliText.FeedbackUrl}", ExitCodes.Failed);
    }

    public static CliException Unexpected(string detail, int? status = null, string? requestId = null) =>
        new("cli.unexpected", detail, $"Check that the address is an Orvano instance and that the CLI and server versions match. If they do, report it: {CliText.FeedbackUrl}", ExitCodes.Failed,
            requestId: requestId, title: status is { } s ? $"HTTP {s}" : null);
}
