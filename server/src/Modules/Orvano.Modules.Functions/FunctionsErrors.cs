using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Functions;

/// <summary>The Functions module's error codes (spec 0055, "API surface"; spec 0060; spec 0062; spec 0064).</summary>
internal static class FunctionsErrors
{
    private const string Docs = "/docs/functions/runtimes-and-builds/";

    public static readonly ErrorDefinition FunctionNotFound = new("function.not_found", 404, "Function not found",
        "The project has no function with this name, or, on a call, the function's invoke rule does not let this caller call it (spec 0062): the two answer alike.",
        "List the project's functions. A function name is lowercase letters, digits and hyphens. To call a function, open its invoke rule or call with a server key holding functions.write.",
        Docs);

    public static readonly ErrorDefinition NameTaken = new("function.name_taken", 409, "Function name taken",
        "The project already has a function with this name. Function names are unique in a project and never change.",
        "Pick another name, or build the existing function.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("function.limit_reached", 409, "Too many functions",
        "The project already holds the most functions this instance allows (Functions:MaxPerProject).",
        "Delete a function you no longer use.",
        Docs);

    public static readonly ErrorDefinition BuildNotFound = new("function_build.not_found", 404, "Build not found",
        "The function has no build with this ID. It may belong to another function, or it was deleted or trimmed.",
        "List the function's builds. A build ID starts with bld_.",
        Docs);

    public static readonly ErrorDefinition BuildLimitReached = new("function_build.limit_reached", 409, "Too many builds waiting",
        "The project already has the most queued and running builds this instance allows (Functions:Builds:MaxActivePerProject).",
        "Wait for a build to finish, or cancel one, then start this build again.",
        Docs);

    public static readonly ErrorDefinition SourceInvalid = new("function_build.source_invalid", 422, "Source not valid",
        "The upload is not a multipart/form-data body with exactly one file part named source holding a zip or a gzipped tar, or an entry breaks a rule: an absolute path, a .. segment, a backslash or control character, a path twice, a file and a folder of one name, a link out of the folder, a hard link, a device, too many entries, or an encrypted zip entry. The detail names the rule.",
        "Upload the function's folder as a zip or .tar.gz of plain files, folders and relative links, as orvano functions build does.",
        Docs);

    public static readonly ErrorDefinition SourceTooLarge = new("function_build.source_too_large", 413, "Source too large",
        "The upload is larger than Functions:Builds:MaxUploadMb, or unpacked it is larger than Functions:Builds:MaxSourceMb.",
        "Leave dependencies and build outputs such as node_modules, bin and obj out of the upload; the build installs them.",
        Docs);

    public static readonly ErrorDefinition BuildFinished = new("function_build.finished", 409, "Build already finished",
        "The build has already succeeded, failed or been canceled, so there is nothing to cancel.",
        "Read the build to see how it ended.",
        Docs);

    public static readonly ErrorDefinition BuildActive = new("function_build.active", 409, "Build still running",
        "The build is queued or building. Only a finished build can be deleted.",
        "Cancel the build first, then delete it.",
        Docs);

    private const string DeployDocs = "/docs/functions/deployments-and-secrets/";

    public static readonly ErrorDefinition BuildDeployed = new("function_build.deployed", 409, "Build has a deployment",
        "The build has a deployment, so it cannot be deleted on its own (spec 0060, AC-6).",
        "Delete its deployment instead, which deletes the build with it; an active deployment must be replaced by another first.",
        DeployDocs);

    public static readonly ErrorDefinition DeploymentNotFound = new("function_deployment.not_found", 404, "Deployment not found",
        "The function has no deployment with this ID. It may belong to another function, or it was deleted.",
        "List the function's deployments. A deployment ID starts with dpl_.",
        DeployDocs);

    public static readonly ErrorDefinition BuildNotSucceeded = new("function_deployment.build_not_succeeded", 409, "Build not succeeded",
        "Only a succeeded build can become a deployment; this one is queued, building, failed or canceled.",
        "Wait for the build to succeed, or deploy a build that did.",
        DeployDocs);

    public static readonly ErrorDefinition DeploymentExists = new("function_deployment.exists", 409, "Build already deployed",
        "The build already has a deployment; a build has at most one.",
        "Activate that deployment instead: the hint names it.",
        DeployDocs);

    public static readonly ErrorDefinition DeploymentLimitReached = new("function_deployment.limit_reached", 409, "Too many deployments",
        "The function already holds the most deployments this instance allows (Functions:Deployments:MaxPerFunction).",
        "Delete deployments you no longer need.",
        DeployDocs);

    public static readonly ErrorDefinition DeploymentActive = new("function_deployment.active", 409, "Deployment is active",
        "The function's calls run this deployment, so it cannot be deleted.",
        "Activate another deployment first, then delete this one.",
        DeployDocs);

    public static readonly ErrorDefinition SecretNotFound = new("secret.not_found", 404, "Secret not found",
        "The project has no secret with this name. Names are case sensitive.",
        "List the project's secrets.",
        DeployDocs);

    public static readonly ErrorDefinition SecretNameReserved = new("secret.name_reserved", 422, "Secret name reserved",
        "The name is one the sandbox sets itself (PORT, HOME, PATH, HTTP_PROXY, HTTPS_PROXY, NO_PROXY, ORVANO_SANDBOX and ORVANO_SANDBOX_*) or starts with ORVANO_, in any case.",
        "Pick another name.",
        DeployDocs);

    public static readonly ErrorDefinition SecretLimitReached = new("secret.limit_reached", 409, "Too many secrets",
        "The project already holds the most secrets this instance allows (Functions:Secrets:MaxPerProject), or its secrets' names and values together would pass 49,152 bytes. The detail says which.",
        "Delete secrets you no longer use, or shorten values.",
        DeployDocs);

    private const string CallDocs = "/docs/functions/calling-functions/";

    public static readonly ErrorDefinition CallInvalid = new("function_call.invalid_request", 400, "Call not valid",
        "The call's path, method, headers or body break a rule: a control character, space, # or backslash in the path, a header name that is not an HTTP token or a value with CR, LF or NUL, or a base64 body that does not decode. The detail names the rule.",
        "Fix the request as the detail says.",
        CallDocs);

    public static readonly ErrorDefinition UriTooLong = new("function_call.uri_too_long", 414, "Path or query too long",
        "The path after the function name is longer than 1,024 bytes, or the query is longer than 8,192 bytes.",
        "Send long input in the body.",
        CallDocs);

    public static readonly ErrorDefinition BodyTooLarge = new("function_call.body_too_large", 413, "Body too large",
        "The call's body is larger than Functions:Calls:MaxBodyBytes (6 MiB by default).",
        "Send less, or store large input in a bucket and pass its file ID.",
        CallDocs);

    public static readonly ErrorDefinition HeadersTooLarge = new("function_call.headers_too_large", 431, "Too many headers",
        "The caller's headers passed to the function are more than Functions:Calls:MaxHeaderCount (64) or Functions:Calls:MaxHeaderBytes (16,384 bytes of names and values).",
        "Send fewer or shorter headers.",
        CallDocs);

    public static readonly ErrorDefinition DepthExceeded = new("function_call.depth_exceeded", 409, "Call chain too deep",
        "Functions calling functions with their keys went deeper than Functions:Calls:MaxDepth (5 by default). The call was not made.",
        "Look for a function that calls itself, or a loop of functions calling each other.",
        CallDocs);

    public static readonly ErrorDefinition NotDeployed = new("function_call.not_deployed", 503, "Function not deployed",
        "The function has no active deployment, so there is nothing to run.",
        "Deploy the function, or activate one of its deployments.",
        CallDocs);

    public static readonly ErrorDefinition CallBusy = new("function_call.busy", 503, "Function busy",
        "Every run container the function's concurrency allows is serving a call, or this server holds as many call bodies as it may (Functions:Calls:MaxInFlightBytes).",
        "Retry after the Retry-After seconds, or raise the function's concurrency.",
        CallDocs);

    public static readonly ErrorDefinition Rebuilding = new("function.rebuilding", 503, "Function being rebuilt",
        "The instance was restored from a backup without this deployment's run image, and Orvano is building that image again from the kept source (spec 0092). Calls answer this until the rebuild ends.",
        "Retry after the Retry-After seconds. The rebuild ends with a function_build.rebuilt event; if it could not rebuild, deploy the function again.",
        CallDocs);

    public static readonly ErrorDefinition CallUnavailable = new("function_call.unavailable", 503, "Functions unavailable",
        "The executor could not be reached or cannot run containers right now.",
        "Retry after the Retry-After seconds. An operator can check orvano executor status.",
        CallDocs);

    public static readonly ErrorDefinition SecretsUnavailable = new("function_call.secrets_unavailable", 500, "Secrets unavailable",
        "A project secret could not be opened, so the call was not made: a function gets every secret or none.",
        "An operator can check the master key and the secret keys.",
        CallDocs);

    public static readonly ErrorDefinition CallFailed = new("function_call.failed", 500, "Call failed",
        "The call could not be made for a reason inside Orvano. The server log names it by run and request ID.",
        "Retry the call; if it keeps failing, an operator can read the log for this request ID.",
        CallDocs);

    public static readonly ErrorDefinition CallTimeout = new("function_call.timeout", 504, "Function timed out",
        "The function did not answer within its timeout_ms. Its container was stopped; the run keeps what it wrote before.",
        "Read the run's logs, make the function faster, or raise its timeout_ms.",
        CallDocs);

    public static readonly ErrorDefinition CallOutOfMemory = new("function_call.out_of_memory", 502, "Function out of memory",
        "The function used more than its memory_mb and was stopped.",
        "Read the run's logs, use less memory, or raise its memory_mb.",
        CallDocs);

    public static readonly ErrorDefinition CallCrashed = new("function_call.crashed", 502, "Function crashed",
        "The function's process ended before it answered.",
        "Read the run's logs for the error.",
        CallDocs);

    public static readonly ErrorDefinition CallStartFailed = new("function_call.start_failed", 502, "Function did not start",
        "The function's container did not become ready, usually because the handler failed to load.",
        "Read the run's logs, and check the handler loads as the runtime's starter shows.",
        CallDocs);

    public static readonly ErrorDefinition ResponseTooLarge = new("function_call.response_too_large", 502, "Answer too large",
        "The function's answer passed the executor's caps: 6 MiB of body, 100 headers or 32 KiB of headers.",
        "Answer with less, or store large output in a bucket and answer its file ID.",
        CallDocs);

    public static readonly ErrorDefinition BadAnswer = new("function_call.bad_answer", 502, "Answer not valid",
        "The function answered with a status outside 200 to 599.",
        "Answer with a status from 200 to 599.",
        CallDocs);

    public static readonly ErrorDefinition RunNotFound = new("function_run.not_found", 404, "Run not found",
        "The function has no run with this ID. It may belong to another function, or it was trimmed.",
        "List the function's runs. A run ID starts with run_.",
        CallDocs);

    public static readonly ErrorDefinition FunctionKeyInvalid = CredentialErrors.FunctionKeyInvalid;

    public static readonly ErrorDefinition FunctionKeyExpired = CredentialErrors.FunctionKeyExpired;

    private const string TriggerDocs = "/docs/functions/triggers/";

    public static readonly ErrorDefinition TriggerNotFound = new("function_trigger.not_found", 404, "Trigger not found",
        "The function has no trigger with this ID. It may belong to another function, or it was deleted.",
        "List the function's triggers. A trigger ID starts with trg_.",
        TriggerDocs);

    public static readonly ErrorDefinition TriggerLimitReached = new("function_trigger.limit_reached", 409, "Too many triggers",
        "The function or the project already holds the most triggers this instance allows (Functions:Triggers:MaxPerFunction, MaxPerProject or MaxCronPerProject). The detail names the limit.",
        "Delete a trigger you no longer use, or put more event patterns on one trigger.",
        TriggerDocs);

    public static readonly ErrorDefinition TriggerEventPatternInvalid = new("function_trigger.event_pattern_invalid", 422, "Event pattern not valid",
        "An event pattern is not valid, is repeated, matches no event a trigger can receive, or there are more than 20. The detail names the first bad one.",
        "Use an event type such as db.default.orders.created or user.created, a type with * for its last part such as db.default.orders.* or storage.file.*, or * for every event. List the event types with GET /v1/webhooks/event_types.",
        TriggerDocs);

    public static readonly ErrorDefinition TriggerCronInvalid = new("function_trigger.cron_invalid", 422, "Cron line not valid",
        "The cron line cannot be read as 5 fields (minute, hour, day of month, month, day of week), or it never runs within the next 366 days.",
        "Write a standard 5 field cron line, such as 0 9 * * * for every day at 09:00 or */15 * * * * for every 15 minutes.",
        TriggerDocs);

    public static readonly ErrorDefinition TriggerTimeZoneInvalid = new("function_trigger.time_zone_invalid", 422, "Time zone not valid",
        "The time zone is not an IANA time zone this server knows.",
        "Use an IANA name such as UTC, Europe/Berlin or America/New_York.",
        TriggerDocs);

    public static readonly ErrorDefinition GitHubLinkNotFound = new("function_github_link.not_found", 404, "No GitHub link",
        "The function is not linked to a GitHub repository.",
        "Link it with PUT /v1/functions/{function}/github, or orvano functions github link.",
        "/docs/functions/github-deploys/");

    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        CallInvalid, UriTooLong, BodyTooLarge, HeadersTooLarge, DepthExceeded, NotDeployed, CallBusy, CallUnavailable, SecretsUnavailable, Rebuilding,
        CallFailed, CallTimeout, CallOutOfMemory, CallCrashed, CallStartFailed, ResponseTooLarge, BadAnswer, RunNotFound, FunctionKeyInvalid, FunctionKeyExpired,
        FunctionNotFound, NameTaken, LimitReached, BuildNotFound, BuildLimitReached, SourceInvalid, SourceTooLarge, BuildFinished, BuildActive,
        BuildDeployed, DeploymentNotFound, BuildNotSucceeded, DeploymentExists, DeploymentLimitReached, DeploymentActive, SecretNotFound, SecretNameReserved,
        SecretLimitReached, TriggerNotFound, TriggerLimitReached, TriggerEventPatternInvalid, TriggerCronInvalid, TriggerTimeZoneInvalid,
        GitHubLinkNotFound,
    ];
}
