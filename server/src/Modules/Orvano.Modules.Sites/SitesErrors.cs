using Orvano.Wire.Errors;

namespace Orvano.Modules.Sites;

/// <summary>The Sites module's error codes (spec 0076, "API surface").</summary>
internal static class SitesErrors
{
    private const string Docs = "/docs/sites/static-sites/";

    public static readonly ErrorDefinition SiteNotFound = new("site.not_found", 404, "Site not found",
        "The project has no site with this name.",
        "List the project's sites. A site name is lowercase letters, digits and single hyphens.",
        Docs);

    public static readonly ErrorDefinition NameTaken = new("site.name_taken", 409, "Site name taken",
        "A site of this or another project already has this name. A site's name is its host name, so it is unique on the whole instance.",
        "Pick another name.",
        Docs);

    public static readonly ErrorDefinition NameReserved = new("site.name_reserved", 422, "Site name reserved",
        "The name is reserved for the instance's own services (such as api, console, www or mail).",
        "Pick another name.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("site.limit_reached", 409, "Too many sites",
        "The project already holds the most sites this instance allows (Sites:MaxPerProject).",
        "Delete a site you no longer use.",
        Docs);

    public static readonly ErrorDefinition EnvInvalid = new("site.env_invalid", 422, "Environment variables not valid",
        "An environment variable breaks a rule: a name is A to Z, digits and _, starting with a letter, at most 64 characters and not starting with ORVANO_; a value is at most 4 KiB; an environment holds at most Sites:Env:MaxVars names and Sites:Env:MaxBytes bytes. The detail names the rule and the name, never the value.",
        "Fix the named variable. Values are public: never put a secret there.",
        Docs);

    public static readonly ErrorDefinition NoPreviousDeployment = new("site.no_previous_deployment", 409, "Nothing to roll back to",
        "The site has no previous production deployment to roll back to.",
        "Promote a deployment instead: list the site's deployments and promote one.",
        Docs);

    public static readonly ErrorDefinition StorageLimitReached = new("site.storage_limit_reached", 409, "Site storage full",
        "The project's sites would hold more stored bytes (Sites:Uploads:MaxStoredMbPerProject) or file rows (Sites:Uploads:MaxFileRowsPerProject) than this instance allows.",
        "Delete a site you no longer use, or ask the instance's operator to raise the limit.",
        Docs);

    public static readonly ErrorDefinition DeploymentNotFound = new("site_deployment.not_found", 404, "Deployment not found",
        "The site has no deployment with this ID. It may belong to another site.",
        "List the site's deployments. A site deployment ID starts with sdp_.",
        Docs);

    public static readonly ErrorDefinition ArchiveInvalid = new("site_deployment.archive_invalid", 422, "Archive not valid",
        "The upload is not a multipart/form-data body with exactly one file part named archive holding a zip or a gzipped tar, or an entry breaks a rule: an absolute path, a .. segment, a backslash or control character, a path twice, a file and a folder of one name, a link, a device, a path under __orvano/, an encrypted zip entry, or no file at all. The detail names the rule.",
        "Upload the built folder as a zip or .tar.gz of plain files and folders, as orvano sites deploy does.",
        Docs);

    public static readonly ErrorDefinition ArchiveTooLarge = new("site_deployment.archive_too_large", 413, "Archive too large",
        "The upload, the inflated bytes of its files or its number of entries is over this instance's limit (Sites:Uploads:MaxUploadMb, MaxSiteMb or MaxFiles). The detail names the setting.",
        "Deploy only the build output, without source maps or media you can host elsewhere, or ask the operator to raise the limit.",
        Docs);

    public static readonly ErrorDefinition FallbackNotFound = new("site_deployment.fallback_not_found", 422, "Fallback file missing",
        "The fallback names no file of the deployment, as its path stands after a single top folder is stripped.",
        "Name a file the archive holds, such as index.html or 200.html.",
        Docs);

    public static readonly ErrorDefinition DeploymentLimitReached = new("site_deployment.limit_reached", 409, "Too many deployments",
        "The site already holds the most deployments this instance allows (Sites:Deployments:MaxPerSite). Deployments are kept until their site is deleted.",
        "Make a new site for new deployments, or ask the operator to raise the limit.",
        Docs);

    public static readonly ErrorDefinition UploadBusy = new("site_deployment.upload_busy", 429, "Upload busy",
        "Another upload of this site is running, or this server is already taking the most uploads it allows at once (Sites:Uploads:MaxConcurrent and MaxConcurrentPerProject).",
        "Wait for the other upload to finish, then try again after Retry-After seconds.",
        Docs);

    public static readonly ErrorDefinition GitHubLinkNotFound = new("site_github_link.not_found", 404, "Site not linked to GitHub",
        "The site is not linked to a GitHub repository (spec 0087).",
        "Link it with POST /v1/sites/{site}/github, naming the repository and its production branch.",
        "/docs/sites/github-deploys/");

    private const string DomainDocs = "/docs/sites/custom-domains/";

    public static readonly ErrorDefinition DomainInvalid = new("domain.invalid", 422, "Domain name not valid",
        "The name is not a public host name: it is an IP address, a single label, a wildcard, longer than 253 characters, has a label that is empty, longer than 63 characters, holds a character other than a letter, digit or hyphen or starts or ends with a hyphen, or ends in a special use name such as .local or .test. Unicode names are taken in their xn-- form. The detail names the rule.",
        "Send the host name only, such as shop.example.com, with no scheme, port or path.",
        DomainDocs);

    public static readonly ErrorDefinition DomainReserved = new("domain.reserved", 422, "Domain name reserved",
        "The name is one this instance answers on itself: the host of its public URL (the console and API), its sites domain or a name under it, or its routing target.",
        "Use another name. A site already has its own address under the sites domain.",
        DomainDocs);

    public static readonly ErrorDefinition DomainAlreadyAdded = new("domain.already_added", 409, "Domain already added",
        "The project already holds this domain.",
        "Get the domain to see its records and status.",
        DomainDocs);

    public static readonly ErrorDefinition DomainLimitReached = new("domain.limit_reached", 409, "Too many domains",
        "The project already holds the most custom domains this instance allows (Sites:Domains:MaxPerProject).",
        "Remove a domain you no longer use, or ask the instance's operator to raise the limit.",
        DomainDocs);

    public static readonly ErrorDefinition DomainTargetNotFound = new("domain.target_not_found", 422, "Domain target not found",
        "The project has no site, deployment of that site, or function with the given name or ID.",
        "List the project's sites, the site's deployments or the project's functions, and name one of them.",
        DomainDocs);

    public static readonly ErrorDefinition DomainNotFound = new("domain.not_found", 404, "Domain not found",
        "The project holds no domain with this name.",
        "List the project's domains. Send the host name only, such as shop.example.com.",
        DomainDocs);

    public static readonly ErrorDefinition DomainVerifyTooSoon = new("domain.verify_too_soon", 429, "Verify again later",
        "This domain was checked moments ago (Sites:Domains:VerifyCooldownSeconds), or the project made more verify calls this minute than the instance allows (Sites:Domains:VerifiesPerMinute).",
        "Wait Retry-After seconds. DNS changes can take minutes to reach the resolvers; Orvano also checks a pending domain by itself.",
        DomainDocs);

    public static readonly ErrorDefinition NotReady = new("site_deployment.not_ready", 409, "Deployment not ready",
        "Only a ready deployment can go to production. A Next.js deployment that is still building, failed or expired cannot be promoted.",
        "Wait for its build to be ready, deploy again, or promote a ready deployment.",
        Docs);

    public static readonly ErrorDefinition BuildLimitReached = new("site_deployment.build_limit_reached", 409, "Too many builds",
        "The project already has the most Next.js builds queued or running this instance allows (Sites:Builds:MaxActivePerProject).",
        "Wait for a build to finish, then upload again.",
        Docs);

    public static readonly ErrorDefinition EnvPeopleOnly = new("site.env_people_only", 403, "A site's environment values are set by people",
        "An agent token sees a site's environment names only and never sets a value (spec 0090), so a site an agent creates starts with empty environments.",
        "Create the site without env_production and env_preview; a person sets values in the console or with orvano sites update.",
        "/docs/sites/console/");

    public static readonly ErrorDefinition Rebuilding = new("site.rebuilding", 503, "Site being rebuilt",
        "The instance was restored from a backup without this Next.js deployment's run image, and Orvano is building that image again from the kept source (spec 0092). The site answers this, as plain text with Retry-After, until the rebuild ends.",
        "Retry after the Retry-After seconds. The rebuild ends with a site_deployment.rebuilt event; if it could not rebuild, deploy the site again.",
        "/docs/sites/nextjs/");

    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        DomainInvalid, DomainReserved, DomainAlreadyAdded, DomainLimitReached, DomainTargetNotFound, DomainNotFound, DomainVerifyTooSoon,
        SiteNotFound, NameTaken, NameReserved, LimitReached, EnvInvalid, NoPreviousDeployment, StorageLimitReached, DeploymentNotFound, ArchiveInvalid,
        ArchiveTooLarge, FallbackNotFound, DeploymentLimitReached, UploadBusy, NotReady, BuildLimitReached, GitHubLinkNotFound,
        EnvPeopleOnly, Rebuilding,
    ];
}
