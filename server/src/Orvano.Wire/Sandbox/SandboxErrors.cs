using Orvano.Wire.Errors;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The error codes of the executor's control API (spec 0053). The API is internal between <c>orvano</c> and
/// <c>orvano-executor</c>, so these codes are never registered with <c>orvano</c>'s error catalog and never appear in
/// <c>contract/errors.yaml</c>; the public functions endpoints of later features answer with their own codes.
/// </summary>
public static class SandboxErrors
{
    private const string Docs = "/docs/start/function-sandbox/";

    /// <summary>No token, or the wrong one.</summary>
    public static readonly ErrorDefinition Unauthorized = new("sandbox.unauthorized", 401, "Executor token required",
        "Every executor control call needs Authorization: Bearer with the executor token.",
        "Set the same ORVANO_EXECUTOR_TOKEN on orvano and orvano-executor.", Docs);

    /// <summary>A call from an address inside the sandbox subnet pool.</summary>
    public static readonly ErrorDefinition Forbidden = new("sandbox.forbidden", 403, "Not from a sandbox",
        "The executor's control API refuses every call that arrives on a sandbox network.",
        "Call the executor only from orvano.", Docs);

    /// <summary>A body or path the executor cannot read.</summary>
    public static readonly ErrorDefinition InvalidRequest = new("sandbox.invalid_request", 400, "Request not valid",
        "The request is not valid JSON of the expected shape, or a field such as the project or build ID is malformed. The detail names the field.",
        "Check the field the detail names.", Docs);

    /// <summary>A limit outside the executor's bounds.</summary>
    public static readonly ErrorDefinition LimitOutOfRange = new("sandbox.limit_out_of_range", 422, "Limit out of range",
        "A memory, CPU, timeout or concurrency limit is outside the bounds the executor allows. The detail names the field.",
        "Ask for a limit inside the executor's Sandbox and Builds settings.", Docs);

    /// <summary>A build base image that is not on the allowlist.</summary>
    public static readonly ErrorDefinition BaseImageNotAllowed = new("sandbox.base_image_not_allowed", 422, "Base image not allowed",
        "Builds may start only from the exact image references in Executor:Builds:BaseImages.",
        "Use one of the configured runtime base images.", Docs);

    /// <summary>A source archive that breaks the archive rules.</summary>
    public static readonly ErrorDefinition SourceInvalid = new("sandbox.source_invalid", 422, "Source archive not valid",
        "The source tar has an absolute path, a .. segment, a hard link, a link out of the workspace, a device, FIFO or socket, too many entries, or is not a tar.",
        "Send a plain tar of regular files, folders and relative symbolic links.", Docs);

    /// <summary>A source archive larger than the cap.</summary>
    public static readonly ErrorDefinition SourceTooLarge = new("sandbox.source_too_large", 413, "Source archive too large",
        "The source tar is larger than Executor:Builds:MaxSourceMb.",
        "Leave build outputs and dependencies out of the source.", Docs);

    /// <summary>A build whose container or image already exists.</summary>
    public static readonly ErrorDefinition BuildExists = new("sandbox.build_exists", 409, "Build already exists",
        "A build container or a function image already exists for this project and build ID.",
        "Use a new build ID for every build.", Docs);

    /// <summary>An invocation body larger than the cap.</summary>
    public static readonly ErrorDefinition BodyTooLarge = new("sandbox.body_too_large", 413, "Body too large",
        "The invocation's request body is larger than Executor:Sandbox:MaxBodyBytes.",
        "Send a smaller body.", Docs);

    /// <summary>An image that is not a function image of this project.</summary>
    public static readonly ErrorDefinition ImageNotFound = new("sandbox.image_not_found", 404, "Image not found",
        "There is no function image with this ID for this project.",
        "Build the function again.", Docs);

    /// <summary>No capacity: containers, builds, subnets or tunnels all in use.</summary>
    public static readonly ErrorDefinition Busy = new("sandbox.busy", 503, "Executor busy",
        "The executor has no free container, build slot or project network for this call.",
        "Try again shortly, or raise the executor's limits.", Docs);

    /// <summary>The socket proxy does not answer.</summary>
    public static readonly ErrorDefinition DockerUnavailable = new("sandbox.docker_unavailable", 503, "Docker not reachable",
        "The executor cannot reach Docker through the socket proxy.",
        "Check that docker-socket-proxy is running and Executor:Docker:Url points at it.", Docs);

    /// <summary>A Docker Engine older than 25.0.5.</summary>
    public static readonly ErrorDefinition DockerTooOld = new("sandbox.docker_too_old", 503, "Docker too old",
        "The executor needs Docker Engine 25.0.5 or newer, the first that gives internal networks no outside name lookups.",
        "Upgrade Docker Engine.", Docs);

    /// <summary>The configured runtime is not installed.</summary>
    public static readonly ErrorDefinition RuntimeUnavailable = new("sandbox.runtime_unavailable", 503, "Runtime not installed",
        "Docker does not list the runtime named in Executor:Sandbox:Runtime. The executor never falls back to another runtime.",
        "Install the runtime (for gVisor: runsc) and restart Docker, or set the runtime back to runc.", Docs);

    /// <summary>A build base image that is missing and could not be pulled (spec 0055, AC-16).</summary>
    public static readonly ErrorDefinition BaseImageUnavailable = new("sandbox.base_image_unavailable", 503, "Base image not available",
        "The build's base image is not on this host and pulling it failed. The executor logs the reference.",
        "Check that the runtime registry is reachable and holds the image, or build the runtime images locally with deploy/build-runtimes.sh.", Docs);

    /// <summary>Every code, for the executor's problem writer.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        Unauthorized, Forbidden, InvalidRequest, LimitOutOfRange, BaseImageNotAllowed, SourceInvalid, SourceTooLarge,
        BuildExists, BodyTooLarge, ImageNotFound, Busy, DockerUnavailable, DockerTooOld, RuntimeUnavailable, BaseImageUnavailable,
    ];
}
