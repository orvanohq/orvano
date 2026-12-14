using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen.Model;

/// <summary>
/// Turns the contract into one language neutral model per target: surface filtering, reachability, the model placement
/// rule and the collision checks happen here, once, for both languages (spec 0015, "The pipeline", step 2).
/// </summary>
internal sealed class SdkModelBuilder
{
    /// <summary>Type names the seam or the generated entry files own (spec 0015, "Naming rules").</summary>
    public static readonly IReadOnlySet<string> ReservedTypeNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Page", "Transport", "ApiCall", "CallOptions", "WriteOptions", "ProjectScope", "OrvanoErrorCode", "OrvanoErrorCodes",
        "ClientServices", "ServerServices", "ManagementServices",
    };

    private readonly ContractSet _contract;
    private readonly string _file;
    private readonly List<ContractProblem> _problems = [];

    private SdkModelBuilder(ContractSet contract, string file)
    {
        _contract = contract;
        _file = file;
    }

    /// <summary>Builds every target of the table. <paramref name="openApiFile"/> names the document in problems.</summary>
    public static (IReadOnlyDictionary<string, TargetModel> Targets, IReadOnlyList<ContractProblem> Problems) Build(ContractSet contract, string openApiFile)
    {
        var builder = new SdkModelBuilder(contract, openApiFile);
        var targets = builder.BuildAll();
        return (targets, builder._problems);
    }

    private Dictionary<string, TargetModel> BuildAll()
    {
        CheckGroups();
        var operations = _contract.Operations;
        var client = operations.Where(o => o.Surface == Surface.Client).ToList();
        var server = operations.Where(o => o.Surface == Surface.Server).ToList();
        var management = operations.Where(o => o.Surface == Surface.Management).ToList();

        CheckMethods(client, []);
        CheckMethods(server, client);
        CheckMethods(management, []);

        var clientReach = Reach(client);
        var serverReach = Reach(server);
        var managementReach = Reach(management);
        if (management.Any(o => o.ProjectScope != ProjectScope.None))
        {
            managementReach.Add(ContractReader.ProjectIdSchema);
        }

        var platformCodes = _contract.Errors
            .Where(e => !operations.Any(o => o.Errors.Contains(e.Code)))
            .ToList();

        var result = new Dictionary<string, TargetModel>(StringComparer.Ordinal);
        foreach (var spec in TargetTable.All)
        {
            var model = spec.Language == Language.CSharpSdk
                // One C# package holds both groups (spec 0073, AC-2): it emits what either reaches and imports nothing.
                ? Target(spec, server, client, [.. clientReach.Union(serverReach)], [], [], platformCodes)
                : spec.Surface switch
                {
                    Surface.Client => Target(spec, client, [], clientReach, [], [.. client, .. server], platformCodes),
                    Surface.Server => Target(spec, server, client, [.. serverReach.Where(s => !clientReach.Contains(s))],
                        [.. serverReach.Where(clientReach.Contains)], [], platformCodes),
                    _ => Target(spec, management, [], managementReach, [], [.. management], platformCodes),
                };
            result.Add(spec.Id, model);
        }

        CheckTypeNames(result["ts-client"], result["ts-server"]);
        CheckTypeNames(result["ts-management"]);
        return result;
    }

    private TargetModel Target(
        TargetSpec spec,
        List<OperationRecord> own,
        List<OperationRecord> baseOperations,
        HashSet<string> emitted,
        HashSet<string> imported,
        List<OperationRecord> sharingOperations,
        List<ErrorRecord> platformCodes)
    {
        var baseServices = Services(baseOperations, null);
        var services = Services(own, baseServices);
        var callable = own.Concat(baseOperations).ToList();
        var codes = callable.SelectMany(o => o.Errors).ToHashSet(StringComparer.Ordinal);
        var errorCodes = _contract.Errors
            .Where(e => codes.Contains(e.Code) || platformCodes.Contains(e))
            .OrderBy(e => e.Code, StringComparer.Ordinal)
            .ToList();

        var models = emitted
            .Where(name => !IsPage(name, callable) || IsReachedOtherwise(name, callable))
            .OrderBy(Naming.ModelName, StringComparer.Ordinal)
            .ThenBy(n => n, StringComparer.Ordinal)
            .ToList();

        return new TargetModel
        {
            Spec = spec,
            Services = services,
            BaseServices = baseServices,
            Models = models,
            ImportedModels = imported,
            ResponseReached = ResponseReach(sharingOperations.Concat(callable)),
            RequestNested = RequestNestedReach(sharingOperations.Concat(callable)),
            ClassReached = ClassReach(sharingOperations.Concat(callable)),
            ErrorCodes = errorCodes,
            Schemas = _contract.Schemas,
        };
    }

    private static List<ServiceModel> Services(List<OperationRecord> operations, List<ServiceModel>? baseServices) =>
        [.. operations
            .GroupBy(o => o.Group, StringComparer.Ordinal)
            .Select(g => new ServiceModel(g.Key, [.. g], baseServices?.FirstOrDefault(b => b.Group == g.Key)))];

    // ---- reachability ----

    /// <summary>Every schema the operations reach: parameters, body, answer (a page gives its item), and the dry run result.</summary>
    private HashSet<string> Reach(IEnumerable<OperationRecord> operations)
    {
        var roots = new List<TypeRef>();
        foreach (var operation in operations)
        {
            roots.AddRange(operation.Parameters.Select(p => p.Type));
            if (operation.BodySchema is not null)
            {
                roots.Add(new NamedType(operation.BodySchema));
            }

            roots.AddRange(AnswerRoots(operation));
        }

        return Closure(roots);
    }

    private HashSet<string> ResponseReach(IEnumerable<OperationRecord> operations) =>
        Closure(operations.SelectMany(AnswerRoots));

    private HashSet<string> RequestNestedReach(IEnumerable<OperationRecord> operations) =>
        Closure(operations
            .Where(o => o.BodySchema is not null)
            .SelectMany(o => _contract.Schemas.TryGetValue(o.BodySchema!, out var s) && s is ObjectSchema body
                ? body.Properties.Select(p => p.Type)
                : []));

    private HashSet<string> ClassReach(IEnumerable<OperationRecord> operations)
    {
        var list = operations.ToList();
        var reach = Closure(list.SelectMany(AnswerRoots).Concat(list.SelectMany(o => o.Parameters.Select(p => p.Type))));
        reach.UnionWith(RequestNestedReach(list));
        return reach;
    }

    private static IEnumerable<TypeRef> AnswerRoots(OperationRecord operation)
    {
        if (operation.Response.SchemaName is { } name)
        {
            yield return new NamedType(name);
        }

        if (operation.DryRun)
        {
            yield return new NamedType(ContractReader.DryRunResultSchema);
        }
    }

    private HashSet<string> Closure(IEnumerable<TypeRef> roots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<TypeRef>(roots);
        while (pending.TryPop(out var type))
        {
            switch (type)
            {
                case NamedType named when seen.Add(named.SchemaName):
                    if (_contract.Schemas.TryGetValue(named.SchemaName, out var schema) && schema is ObjectSchema obj)
                    {
                        foreach (var property in obj.Properties)
                        {
                            pending.Push(property.Type);
                        }
                    }

                    break;
                case ArrayType array:
                    pending.Push(array.Item);
                    break;
                case NullableType nullable:
                    pending.Push(nullable.Inner);
                    break;
            }
        }

        return seen;
    }

    /// <summary>A page schema of a cursor operation becomes <c>Page&lt;T&gt;</c> and is not emitted.</summary>
    private static bool IsPage(string schema, IEnumerable<OperationRecord> operations) =>
        operations.Any(o => o.Response.PageSchema == schema);

    /// <summary>A page schema that some field or parameter also names is an ordinary model too.</summary>
    private bool IsReachedOtherwise(string schema, List<OperationRecord> operations)
    {
        var roots = new List<TypeRef>();
        foreach (var operation in operations)
        {
            roots.AddRange(operation.Parameters.Select(p => p.Type));
            if (operation.BodySchema is not null)
            {
                roots.Add(new NamedType(operation.BodySchema));
            }

            if (operation.Response.Kind == ResponseKind.Model && operation.Response.SchemaName is { } model)
            {
                roots.Add(new NamedType(model));
            }

            if (operation.Response.Kind == ResponseKind.Page && operation.Response.SchemaName is { } item)
            {
                roots.Add(new NamedType(item));
            }

            if (operation.DryRun)
            {
                roots.Add(new NamedType(ContractReader.DryRunResultSchema));
            }
        }

        return Closure(roots).Contains(schema);
    }

    // ---- collision checks (AC-5) ----

    private void CheckGroups()
    {
        var byName = new Dictionary<string, OperationRecord>(StringComparer.Ordinal);
        foreach (var operation in _contract.Operations)
        {
            var pascal = Naming.Pascal(operation.Group);
            if (byName.TryGetValue(pascal, out var other) && other.Group != operation.Group)
            {
                Problem(operation.Pointer + "/x-orvano-sdk/group",
                    $"The groups {other.Group} ({other.Id}) and {operation.Group} ({operation.Id}) both give the service {pascal}Service.");
                continue;
            }

            byName.TryAdd(pascal, operation);
        }
    }

    /// <summary>Method names within one class chain: the methods, their walkers and the reserved <c>dryRun</c>.</summary>
    private void CheckMethods(List<OperationRecord> operations, List<OperationRecord> inherited)
    {
        foreach (var group in operations.GroupBy(o => o.Group, StringComparer.Ordinal))
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var operation in inherited.Where(o => o.Group == group.Key))
            {
                Claim(names, operation, null);
            }

            foreach (var operation in group)
            {
                Claim(names, operation, operation.Pointer + "/x-orvano-sdk/method");
            }
        }

        void Claim(Dictionary<string, string> names, OperationRecord operation, string? pointer)
        {
            var method = Naming.Camel(operation.Method);
            var claims = new List<(string Name, string What)> { (method, $"the method of {operation.Id}") };
            if (operation.Cursor)
            {
                claims.Add((method + "All", $"the walker of {operation.Id}"));
            }

            foreach (var (name, what) in claims)
            {
                if (pointer is null)
                {
                    names.TryAdd(name, what);
                    continue;
                }

                if (name == "dryRun")
                {
                    Problem(pointer, $"{what} is named dryRun, which is reserved for the dry run view.");
                }
                else if (names.TryGetValue(name, out var other))
                {
                    Problem(pointer, $"{what} and {other} are both named {name} in {Naming.Pascal(operation.Group)}.");
                }
                else
                {
                    names.Add(name, what);
                }
            }
        }
    }

    /// <summary>Model names after the Body rule, against each other, the reserved names and the generated class names.</summary>
    private void CheckTypeNames(params TargetModel[] targets)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            foreach (var service in target.Services)
            {
                var pascal = Naming.Pascal(service.Group);
                var server = target.Spec.Surface == Surface.Server ? "Server" : "";
                names.TryAdd($"{pascal}{server}Service", $"the service of the group {service.Group}");
                names.TryAdd($"{pascal}{server}DryRun", $"the dry run view of the group {service.Group}");
                foreach (var operation in service.Operations.Where(o => o.OtherParameters.Any()))
                {
                    names.TryAdd($"{pascal}{Naming.Pascal(operation.Method)}Params", $"the parameters of {operation.Id}");
                }
            }
        }

        foreach (var target in targets)
        {
            foreach (var schema in target.Models)
            {
                var model = Naming.ModelName(schema);
                var pointer = ContractReader.Pointer("/components/schemas", schema);
                if (ReservedTypeNames.Contains(model))
                {
                    Problem(pointer, $"The schema {schema} gives the type {model}, which is reserved.");
                }
                else if (names.TryGetValue(model, out var other))
                {
                    Problem(pointer, $"The schema {schema} gives the type {model}, which is also {other}.");
                }
                else
                {
                    names.Add(model, $"the schema {schema}");
                }
            }
        }
    }

    private void Problem(string pointer, string message) => _problems.Add(new ContractProblem(_file, pointer, message));
}
