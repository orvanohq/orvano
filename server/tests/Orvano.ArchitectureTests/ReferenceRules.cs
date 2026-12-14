namespace Orvano.ArchitectureTests;

/// <summary>
/// The project reference rules from spec 0001 (docs/specs/0001-stack-architecture/index.md, "Project reference rules").
/// "May reference" is an allow list of repo projects, checked on direct references.
/// "Must never reference" is checked on everything a project pulls in, directly or indirectly.
/// </summary>
public static class ReferenceRules
{
    public const string AspNetCoreFramework = "Microsoft.AspNetCore.App";

    private const string Wire = "Orvano.Wire";
    private const string Contracts = "Orvano.Contracts";
    private const string Infrastructure = "Orvano.Infrastructure";
    private const string ServiceDefaults = "Orvano.ServiceDefaults";
    private const string Host = "Orvano.Host";
    private const string Executor = "Orvano.Executor";
    private const string AppHost = "Orvano.AppHost";
    private const string Cli = "Orvano.Cli";
    private const string IntegrationTests = "Orvano.IntegrationTests";
    private const string SdkGen = "Orvano.SdkGen";
    private const string SdkGenTests = "Orvano.SdkGen.Tests";
    private const string CliTests = "Orvano.Cli.Tests";
    private const string ExecutorTests = "Orvano.Executor.Tests";
    private const string SdkTestServer = "Orvano.SdkTestServer";
    private const string OidcStub = "Orvano.OidcStub";
    private const string Sdk = "Orvano.Sdk";
    private const string SdkTests = "Orvano.Sdk.Tests";
    private const string SdkIntegrationTests = "Orvano.Sdk.IntegrationTests";
    private const string SdkSamples = "Orvano.Sdk.Samples";
    private const string ModulePrefix = "Orvano.Modules.";

    /// <summary>Package families. A package belongs to one when its id equals the prefix or starts with the prefix and a dot.</summary>
    public enum Family
    {
        AspNetCore,
        EfCore,
        Npgsql,
    }

    public static bool IsModule(string name) => name.StartsWith(ModulePrefix, StringComparison.Ordinal);

    public static bool InFamily(string packageId, Family family) => family switch
    {
        Family.AspNetCore => HasPrefix(packageId, "Microsoft.AspNetCore"),
        Family.EfCore => HasPrefix(packageId, "Microsoft.EntityFrameworkCore"),
        Family.Npgsql => HasPrefix(packageId, "Npgsql"),
        _ => false,
    };

    private static bool HasPrefix(string id, string prefix) =>
        id.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns every rule this project breaks. Empty means it follows the rules.</summary>
    public static IReadOnlyList<string> Check(ProjectInfo project, IReadOnlyDictionary<string, ProjectInfo> all)
    {
        var violations = new List<string>();
        var name = project.Name;

        void AllowOnly(Func<string, bool> allowed, string description)
        {
            foreach (var reference in project.DirectProjects.Where(r => !allowed(r)))
            {
                violations.Add($"{name} references {reference}, but may reference {description} only.");
            }
        }

        void NeverProject(Func<string, bool> forbidden, string description)
        {
            foreach (var reference in project.AllProjects.Where(forbidden))
            {
                violations.Add($"{name} pulls in {reference} ({description}), which it must never reference.");
            }
        }

        void NeverFamilies(params Family[] families)
        {
            foreach (var family in families)
            {
                foreach (var package in project.AllPackages.Where(p => InFamily(p, family)))
                {
                    violations.Add($"{name} pulls in package {package} ({family}), which it must never reference.");
                }
            }

            if (families.Contains(Family.AspNetCore))
            {
                foreach (var source in FrameworkSources(project, all, AspNetCoreFramework))
                {
                    violations.Add($"{name} gets the {AspNetCoreFramework} framework through {source}, which it must never reference.");
                }
            }
        }

        // Spec 0015, AC-21: the SDK generator reads only the committed contract, so nothing but its own tests may reference it.
        if (name is not SdkGen and not SdkGenTests && project.AllProjects.Contains(SdkGen))
        {
            violations.Add($"{name} pulls in {SdkGen}, which only {SdkGenTests} may reference.");
        }

        // Spec 0020, AC-21: the SDK test server runs the host as a child process, so nothing references it.
        if (name != SdkTestServer && project.AllProjects.Contains(SdkTestServer))
        {
            violations.Add($"{name} pulls in {SdkTestServer}, which no project may reference.");
        }

        // Spec 0022: the OIDC stub is a test double, so only test projects and the SDK test server may reference it.
        if (name != OidcStub && name != SdkTestServer && !project.IsTestProject && project.AllProjects.Contains(OidcStub))
        {
            violations.Add($"{name} pulls in {OidcStub}, which only test projects and {SdkTestServer} may reference.");
        }

        // Spec 0073: the C# SDK is a published package, so only its own tests and the docs samples may reference it.
        if (name is not Sdk and not SdkTests and not SdkIntegrationTests and not SdkSamples && project.AllProjects.Contains(Sdk))
        {
            violations.Add($"{name} pulls in {Sdk}, which only {SdkTests}, {SdkIntegrationTests} and {SdkSamples} may reference.");
        }

        switch (name)
        {
            case Sdk:
                AllowOnly(_ => false, "no repo project (a published MIT package: Generated/ comes from the contract, never server code)");
                break;

            case SdkSamples:
                AllowOnly(r => r == Sdk, $"{Sdk} only (the docs samples call Orvano as a reader would)");
                break;

            case SdkTestServer:
                AllowOnly(r => r == OidcStub, $"{OidcStub} only (it runs Orvano.Host as a child process)");
                break;

            case OidcStub:
                AllowOnly(_ => false, "no repo project (it stands in for Google and Apple over HTTP)");
                break;

            case SdkGen:
                AllowOnly(_ => false, "no repo project (it reads the contract files, never server or CLI code)");
                break;

            case Wire:
                AllowOnly(_ => false, "no repo project");
                NeverFamilies(Family.AspNetCore, Family.EfCore, Family.Npgsql);
                break;

            case Contracts:
                AllowOnly(r => r == Wire, Wire);
                NeverFamilies(Family.AspNetCore, Family.EfCore, Family.Npgsql);
                NeverProject(IsModule, "a module");
                break;

            case Infrastructure:
                AllowOnly(r => r is Wire or Contracts, $"{Wire}, {Contracts}");
                NeverProject(r => IsModule(r) || r == Host, "a module or the host");
                break;

            case ServiceDefaults:
                AllowOnly(_ => false, "no repo project");
                NeverProject(_ => true, "any repo project");
                break;

            case Host:
                AllowOnly(
                    r => all.TryGetValue(r, out var p) && p.IsUnderServerSrc && r is not AppHost and not Executor,
                    $"projects under server/src/ other than {AppHost} and {Executor}");
                break;

            case Executor:
                AllowOnly(r => r is Wire or ServiceDefaults, $"{Wire}, {ServiceDefaults}");
                NeverProject(r => r == Contracts || r == Infrastructure || IsModule(r), "contracts, infrastructure or a module");
                break;

            case Cli:
                AllowOnly(r => r == Wire, Wire);
                NeverProject(r => r != Wire && all.TryGetValue(r, out var p) && p.RelativePath.StartsWith("server/", StringComparison.Ordinal),
                    "server code other than Orvano.Wire");
                break;

            case AppHost:
                AllowOnly(r => r is Host or Executor, $"{Host}, {Executor}");
                break;

            default:
                if (IsModule(name))
                {
                    AllowOnly(r => r is Wire or Contracts or Infrastructure, $"{Wire}, {Contracts}, {Infrastructure}");
                    NeverProject(r => (IsModule(r) && r != name) || r == Host, "another module or the host");
                }
                else if (project.IsTestProject)
                {
                    foreach (var reference in project.DirectProjects)
                    {
                        // The one exception (spec 0002, AC-13): the integration tests start the host in memory.
                        // Spec 0001 also names Orvano.ContractTests; add it here when feature 9 creates that project.
                        if (name == IntegrationTests && reference == Host)
                        {
                            continue;
                        }

                        // Spec 0015, AC-21: the generator's own tests call the tool in process.
                        if (name == SdkGenTests && reference == SdkGen)
                        {
                            continue;
                        }

                        // Spec 0031, AC-19: the CLI's tests run its commands in process.
                        if (name == CliTests && reference == Cli)
                        {
                            continue;
                        }

                        // Spec 0053, AC-8: the executor's tests check its policy code in process and mount its build
                        // output into the executor container they start.
                        if (name == ExecutorTests && reference == Executor)
                        {
                            continue;
                        }

                        if (all.TryGetValue(reference, out var target) && target.IsExecutable)
                        {
                            violations.Add($"{name} references {reference}, an executable project. Test projects reference library projects only.");
                        }
                    }
                }
                else
                {
                    AllowOnly(r => !(all.TryGetValue(r, out var p) && p.IsUnderServerSrc),
                        "nothing under server/src/ (no spec row covers this project yet)");
                }

                break;
        }

        return violations;
    }

    /// <summary>Names the project itself and any repo project it pulls in that brings the given shared framework.</summary>
    private static IEnumerable<string> FrameworkSources(ProjectInfo project, IReadOnlyDictionary<string, ProjectInfo> all, string framework)
    {
        if (project.FrameworkReferences.Contains(framework))
        {
            yield return "its own project file";
        }

        foreach (var reference in project.AllProjects)
        {
            if (all.TryGetValue(reference, out var p) && p.FrameworkReferences.Contains(framework))
            {
                yield return reference;
            }
        }
    }
}
