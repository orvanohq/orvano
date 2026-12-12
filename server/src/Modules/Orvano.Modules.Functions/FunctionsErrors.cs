using Orvano.Wire.Errors;

namespace Orvano.Modules.Functions;

/// <summary>The Functions module's error codes (spec 0055, "API surface").</summary>
internal static class FunctionsErrors
{
    private const string Docs = "/docs/functions/runtimes-and-builds/";

    public static readonly ErrorDefinition FunctionNotFound = new("function.not_found", 404, "Function not found",
        "The project has no function with this name.",
        "List the project's functions. A function name is lowercase letters, digits and hyphens.",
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

    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        FunctionNotFound, NameTaken, LimitReached, BuildNotFound, BuildLimitReached, SourceInvalid, SourceTooLarge, BuildFinished, BuildActive,
    ];
}
