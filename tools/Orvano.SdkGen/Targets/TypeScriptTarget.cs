using System.Text.RegularExpressions;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using Orvano.SdkGen.Output;

namespace Orvano.SdkGen.Targets;

/// <summary>
/// Casts a target model into TypeScript (spec 0015, "Type rules", "Method shape") and renders <c>Templates/ts</c>:
/// <c>index.ts</c>, <c>models.ts</c>, <c>errors.ts</c> and one <c>services/&lt;group&gt;.ts</c> per group.
/// </summary>
internal sealed partial class TypeScriptTarget
{
    /// <summary>Words a TypeScript argument cannot be named; such an argument gets the suffix <c>Value</c>.</summary>
    public static readonly IReadOnlySet<string> ReservedWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum",
        "export", "extends", "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null",
        "return", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield",
        "let", "static", "implements", "interface", "package", "private", "protected", "public", "await", "arguments", "eval",
    };

    /// <summary>Method names a TypeScript class cannot have.</summary>
    public static readonly IReadOnlySet<string> ReservedMethods = new HashSet<string>(StringComparer.Ordinal) { "constructor" };

    private const string OpenString = "(string & {})";

    private readonly TargetModel _model;
    private readonly bool _fixture;
    private readonly string _openApiFile;
    private readonly List<ContractProblem> _problems = [];

    private TypeScriptTarget(TargetModel model, bool fixture, string openApiFile)
    {
        _model = model;
        _fixture = fixture;
        _openApiFile = openApiFile;
    }

    /// <summary>Renders one TypeScript target into its file set, or answers the naming problems it found.</summary>
    public static (FileSet Files, IReadOnlyList<ContractProblem> Problems) Render(TargetModel model, bool fixture, string openApiFile)
    {
        var target = new TypeScriptTarget(model, fixture, openApiFile);
        var files = target.RenderAll();
        return (files, target._problems);
    }

    private string Folder => _model.Spec.OwnedFolder(_fixture);

    private bool IsServer => _model.Spec.Surface == Surface.Server;

    private bool IsManagement => _model.Spec.Surface == Surface.Management;

    private FileSet RenderAll()
    {
        var files = new FileSet(Folder);
        files.Add("models.ts", RenderModels());
        files.Add("errors.ts", RenderErrors());
        foreach (var service in _model.Services)
        {
            files.Add($"services/{Naming.Kebab(service.Group)}.ts", RenderService(service));
        }

        files.Add("index.ts", RenderIndex());
        return files;
    }

    // ---- models.ts ----

    private string RenderModels()
    {
        var used = new UsedNames();
        var declarations = new List<DeclarationView>();
        foreach (var name in _model.Models)
        {
            var schema = _model.Schemas[name];
            var model = Naming.ModelName(name);
            var doc = CodeText.TsDoc(CodeText.Lines(schema.Description));
            switch (schema)
            {
                case ObjectSchema obj when obj.Properties.Count == 0:
                    declarations.Add(new DeclarationView(doc, false, model, "", " Record<string, never>", []));
                    break;
                case ObjectSchema obj:
                    var open = _model.ResponseReached.Contains(name);
                    var dryRunResult = name == ContractReader.DryRunResultSchema;
                    var fields = obj.Properties.Select(p => new FieldView(
                        CodeText.TsDoc(CodeText.Lines(p.Description)),
                        PropertyName(p.WireName),
                        p.Required ? "" : "?",
                        dryRunResult && p.WireName == "result" ? " T" : Format(p.Type, open, "  ", used))).ToList();
                    declarations.Add(new DeclarationView(doc, true, model, dryRunResult ? "<T>" : "", "", fields));
                    break;
                case MapSchema:
                    declarations.Add(new DeclarationView(doc, false, model, "", " Record<string, unknown>", []));
                    break;
                case StringSchema str:
                    var ids = IdPrefixes(str.Pattern);
                    var members = ids is null ? ["string"] : ids.Select(p => $"`{CodeText.TsTemplatePart(p)}_${{string}}`").ToList();
                    declarations.Add(new DeclarationView(doc, false, model, "", Union(members, ""), []));
                    break;
                case EnumSchema e:
                    declarations.Add(new DeclarationView(doc, false, model, "", Union([.. e.Values.Select(CodeText.TsString)], ""), []));
                    break;
            }
        }

        var imports = new List<IReadOnlyList<string>>();
        var fromBase = used.Models.Where(_model.ImportedModels.Contains).Select(Naming.ModelName).Order(StringComparer.Ordinal).ToList();
        if (fromBase.Count > 0)
        {
            imports.Add([$"import type {{ {string.Join(", ", fromBase)} }} from \"../client/models.ts\";"]);
        }

        return TemplateRenderer.Render("ts/models", new ModelsView(imports, declarations.Count == 0, declarations));
    }

    // ---- errors.ts ----

    private string RenderErrors()
    {
        var codes = _model.ErrorCodes
            .Select(e => new CodeView(CodeText.TsDoc(CodeText.Lines(e.Title)), CodeText.TsString(e.Code)))
            .ToList();
        return TemplateRenderer.Render("ts/errors", new ErrorsView(codes.Count == 0, codes));
    }

    // ---- index.ts ----

    private string RenderIndex()
    {
        var surface = _model.Spec.Surface.ToString();
        var groups = new List<(string Group, string Type, string File, bool Base)>();
        foreach (var service in OrderedGroups())
        {
            var own = _model.Services.FirstOrDefault(s => s.Group == service);
            groups.Add(own is not null
                ? (service, ServiceClass(own), $"./services/{Naming.Kebab(service)}.ts", false)
                : (service, $"{Naming.Pascal(service)}Service", $"../client/services/{Naming.Kebab(service)}.ts", true));
        }

        var relative = groups
            .OrderBy(g => g.File, StringComparer.Ordinal)
            .Select(g => $"import {{ {g.Type} }} from \"{g.File}\";")
            .ToList();
        List<IReadOnlyList<string>> imports = [[$"import type {{ Transport }} from \"{SeamImport("index.ts")}\";"]];
        if (relative.Count > 0)
        {
            imports.Add(relative);
        }

        var exports = new List<string>();
        if (IsServer)
        {
            exports.Add("export type * from \"../client/models.ts\";");
            exports.AddRange(_model.BaseServices.Select(s => $"export * from \"../client/services/{Naming.Kebab(s.Group)}.ts\";"));
        }

        exports.Add("export type * from \"./errors.ts\";");
        exports.Add("export type * from \"./models.ts\";");
        exports.AddRange(_model.Services.Select(s => $"export * from \"./services/{Naming.Kebab(s.Group)}.ts\";"));
        exports.Sort(StringComparer.Ordinal);

        var members = groups.Select(g => new MemberView(Naming.Camel(g.Group), g.Type)).ToList();
        return TemplateRenderer.Render("ts/index", new IndexView(
            imports, exports, surface.ToLowerInvariant(), $"{surface}Services", $"create{surface}Services", members.Count == 0, members));
    }

    /// <summary>Every group the entry file builds, in the order the groups first appear in the contract.</summary>
    private IEnumerable<string> OrderedGroups() =>
        _model.BaseServices.Concat(_model.Services)
            .SelectMany(s => s.Operations)
            .OrderBy(o => o.Position)
            .Select(o => o.Group)
            .Distinct(StringComparer.Ordinal);

    // ---- services/<group>.ts ----

    private string RenderService(ServiceModel service)
    {
        var used = new UsedNames();
        var paramsTypes = new List<ParamsView>();
        var methods = new List<MethodView>();
        var dryRunMethods = new List<MethodView>();
        foreach (var operation in service.Operations)
        {
            if (ReservedMethods.Contains(Naming.Camel(operation.Method)))
            {
                Problem(operation.Pointer + "/x-orvano-sdk/method", $"The method {Naming.Camel(operation.Method)} of {operation.Id} is a reserved word in TypeScript.");
                continue;
            }

            if (ParamsType(operation, used) is { } paramsView)
            {
                paramsTypes.Add(paramsView);
            }

            methods.Add(Method(operation, dryRun: false, used));
            if (operation.Cursor)
            {
                methods.Add(Walker(operation, used));
            }

            if (operation.DryRun)
            {
                dryRunMethods.Add(Method(operation, dryRun: true, used));
            }
        }

        var pascal = Naming.Pascal(service.Group);
        var serviceName = ServiceClass(service);
        var dryRunName = IsServer ? $"{pascal}ServerDryRun" : $"{pascal}DryRun";
        var baseService = service.Base;
        var classes = new List<ClassView>
        {
            new(
                CodeText.TsDoc([$"The `{service.Group}` operations."]),
                serviceName,
                baseService is null ? "" : $" extends {pascal}Service",
                baseService is not null,
                service.HasDryRun,
                dryRunName,
                service.HasDryRun && (baseService?.HasDryRun ?? false) ? "override " : "",
                methods),
        };
        if (service.HasDryRun)
        {
            var extendsDryRun = baseService?.HasDryRun ?? false;
            classes.Add(new ClassView(
                CodeText.TsDoc([$"Dry runs of the `{service.Group}` changes: nothing is changed, each answers a `DryRunResult`."]),
                dryRunName,
                extendsDryRun ? $" extends {pascal}DryRun" : "",
                extendsDryRun,
                false,
                "",
                "",
                dryRunMethods));
            used.Models.Add(ContractReader.DryRunResultSchema);
        }

        used.Seam.Add("Transport");
        var imports = new List<IReadOnlyList<string>>();
        var seam = SeamImport($"services/{Naming.Kebab(service.Group)}.ts");
        var seamLines = new List<string>();
        if (used.SeamValues.Count > 0)
        {
            seamLines.Add($"import {{ {string.Join(", ", used.SeamValues.Order(StringComparer.Ordinal))} }} from \"{seam}\";");
        }

        seamLines.Add($"import type {{ {string.Join(", ", used.Seam.Order(StringComparer.Ordinal))} }} from \"{seam}\";");

        var relative = new List<(string Path, string Line)>();
        var own = used.Models.Where(m => !_model.ImportedModels.Contains(m)).Select(Naming.ModelName).Order(StringComparer.Ordinal).ToList();
        var fromBase = used.Models.Where(_model.ImportedModels.Contains).Select(Naming.ModelName).Order(StringComparer.Ordinal).ToList();
        if (own.Count > 0)
        {
            relative.Add(("../models.ts", $"import type {{ {string.Join(", ", own)} }} from \"../models.ts\";"));
        }

        if (fromBase.Count > 0)
        {
            relative.Add(("../../client/models.ts", $"import type {{ {string.Join(", ", fromBase)} }} from \"../../client/models.ts\";"));
        }

        if (baseService is not null)
        {
            var baseNames = new List<string> { $"{pascal}Service" };
            if (baseService.HasDryRun && service.HasDryRun)
            {
                baseNames.Add($"{pascal}DryRun");
            }

            var path = $"../../client/services/{Naming.Kebab(service.Group)}.ts";
            relative.Add((path, $"import {{ {string.Join(", ", baseNames.Order(StringComparer.Ordinal))} }} from \"{path}\";"));
        }

        if (_model.Spec.SeamIsRelative)
        {
            seamLines.AddRange(relative.Select(r => r.Line));
            imports.Add([.. seamLines.Select((line, i) => (line, i)).OrderBy(x => ImportPath(x.line), StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.line)]);
        }
        else
        {
            imports.Add(seamLines);
            if (relative.Count > 0)
            {
                imports.Add([.. relative.OrderBy(r => r.Path, StringComparer.Ordinal).Select(r => r.Line)]);
            }
        }

        return TemplateRenderer.Render("ts/service", new ServiceView(imports, paramsTypes, classes));
    }

    private ParamsView? ParamsType(OperationRecord operation, UsedNames used)
    {
        var parameters = operation.OtherParameters.ToList();
        if (parameters.Count == 0)
        {
            return null;
        }

        var names = new Dictionary<string, ParameterRecord>(StringComparer.Ordinal);
        var fields = new List<FieldView>();
        foreach (var parameter in parameters)
        {
            var name = FieldName(parameter);
            if (names.TryGetValue(name, out var other))
            {
                Problem(parameter.Pointer, $"The parameters {other.Name} and {parameter.Name} of {operation.Id} both give the field {name}.");
                continue;
            }

            names.Add(name, parameter);
            fields.Add(new FieldView(
                CodeText.TsDoc(CodeText.Lines(parameter.Description)),
                PropertyName(name),
                parameter.Required ? "" : "?",
                Format(parameter.Type, false, "  ", used)));
        }

        var kinds = parameters.Select(p => p.Location).Distinct().ToList();
        var what = kinds.Count == 2 ? "Query and header parameters" : kinds[0] == ParameterLocation.Query ? "Query parameters" : "Header parameters";
        return new ParamsView(CodeText.TsDoc([$"{what} of `{operation.Id}`."]), ParamsName(operation), fields);
    }

    private MethodView Method(OperationRecord operation, bool dryRun, UsedNames used)
    {
        var arguments = Arguments(operation, used);
        var parameters = new List<string>(arguments.PathArguments.Select(a => $"{a.Name}: {a.Type}"));
        if (operation.BodySchema is { } body)
        {
            used.Models.Add(body);
            parameters.Add($"body: {Naming.ModelName(body)}{(BodyRequiresNothing(body) ? " = {}" : "")}");
        }

        if (operation.OtherParameters.Any())
        {
            parameters.Add($"params: {ParamsName(operation)}{(operation.OtherParameters.Any(p => p.Required) ? "" : " = {}")}");
        }

        parameters.Add(OptionsParameter(operation, dryRun, used));

        var answer = Answer(operation, used);
        if (dryRun)
        {
            answer = $"DryRunResult<{(operation.Response.Kind == ResponseKind.NoContent ? "null" : answer)}>";
        }

        var call = new List<CallFieldView>
        {
            Field("operation", CodeText.TsString(operation.Id)),
            Field("method", CodeText.TsString(operation.HttpMethod)),
            Field("path", PathExpression(operation, arguments)),
        };

        var query = operation.OtherParameters.Where(p => p.Location == ParameterLocation.Query).ToList();
        if (query.Count > 0)
        {
            call.Add(new CallFieldView("query", "", true,
                [.. query.Select(p => $"{PropertyName(p.Name)}: {ParamsAccess(FieldName(p))}")]));
        }

        var headers = operation.OtherParameters.Where(p => p.Location == ParameterLocation.Header).ToList();
        if (headers.Count > 0)
        {
            call.Add(new CallFieldView("headers", "", true, [.. headers.Select(HeaderEntry)]));
        }

        if (operation.BodySchema is not null)
        {
            // Spec 0041: a multipart form body travels part by part.
            call.Add(Field(operation.BodyKind == BodyKind.Form ? "form" : "body", "body"));
        }

        if (operation.Response.Kind == ResponseKind.Binary && !dryRun)
        {
            call.Add(Field("answer", CodeText.TsString("binary")));
        }

        call.Add(Field("authenticated", Bool(operation.Authenticated)));
        call.Add(Field("projectScope", CodeText.TsString(operation.ProjectScope.ToString().ToLowerInvariant())));
        if (IsManagement && operation.ProjectScope != ProjectScope.None)
        {
            call.Add(Field("project", operation.ProjectScope == ProjectScope.Required ? "options.project" : "options?.project"));
        }

        call.Add(Field("idempotent", Bool(operation.IdempotencyKey && !dryRun)));
        call.Add(Field("dryRun", Bool(dryRun)));
        call.Add(Field("secretResponse", Bool(operation.SecretResponse)));

        return new MethodView(
            CodeText.TsDoc(CodeText.OperationDoc(operation)),
            Naming.Camel(operation.Method),
            parameters.Count == 1,
            parameters,
            $"Promise<{answer}>",
            false,
            "",
            answer,
            call);
    }

    private MethodView Walker(OperationRecord operation, UsedNames used)
    {
        var arguments = Arguments(operation, used);
        var parameters = new List<string>(arguments.PathArguments.Select(a => $"{a.Name}: {a.Type}"));
        var passed = new List<string>(arguments.PathArguments.Select(a => a.Name));
        if (operation.BodySchema is { } body)
        {
            parameters.Add($"body: {Naming.ModelName(body)}{(BodyRequiresNothing(body) ? " = {}" : "")}");
            passed.Add("body");
        }

        var required = operation.OtherParameters.Any(p => p.Required && p.Name != "cursor");
        parameters.Add($"params: Omit<{ParamsName(operation)}, \"cursor\">{(required ? "" : " = {}")}");
        passed.Add("{ ...params, cursor }");
        parameters.Add(OptionsParameter(operation, false, used));
        passed.Add("options");

        used.SeamValues.Add("walkPages");
        var item = Naming.ModelName(operation.Response.SchemaName!);
        used.Models.Add(operation.Response.SchemaName!);
        var method = Naming.Camel(operation.Method);
        return new MethodView(
            CodeText.TsDoc([$"Every item of `{method}`, page after page."]),
            method + "All",
            parameters.Count == 1,
            parameters,
            $"AsyncIterable<{item}>",
            true,
            $"this.{method}({string.Join(", ", passed)})",
            "",
            []);
    }

    private sealed record PathArgument(string Parameter, string Name, string Type);

    private sealed record ArgumentSet(IReadOnlyList<PathArgument> PathArguments);

    /// <summary>The path IDs in path order, named in camelCase, with the suffix Value on a reserved word.</summary>
    private ArgumentSet Arguments(OperationRecord operation, UsedNames used)
    {
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        if (operation.BodySchema is not null)
        {
            taken.Add("body", "the body argument");
        }

        if (operation.OtherParameters.Any())
        {
            taken.Add("params", "the parameters argument");
        }

        taken.Add("options", "the options argument");
        if (operation.Cursor)
        {
            taken.Add("cursor", "the cursor of the walker");
        }

        var result = new List<PathArgument>();
        foreach (var (text, isParameter) in CodeText.PathParts(operation.Path))
        {
            if (!isParameter)
            {
                continue;
            }

            var parameter = operation.PathParameters.First(p => p.Name == text);
            var name = Naming.Camel(parameter.Name);
            if (ReservedWords.Contains(name))
            {
                name += "Value";
            }

            if (!taken.TryAdd(name, $"the path ID {parameter.Name}"))
            {
                Problem(parameter.Pointer, $"The path ID {parameter.Name} of {operation.Id} and {taken[name]} are both named {name}.");
            }

            result.Add(new PathArgument(parameter.Name, name, Format(parameter.Type, false, "", used).Trim()));
        }

        return new ArgumentSet(result);
    }

    private string OptionsParameter(OperationRecord operation, bool dryRun, UsedNames used)
    {
        var options = operation.IdempotencyKey && !dryRun ? "WriteOptions" : "CallOptions";
        used.Seam.Add(options);
        if (IsManagement && operation.ProjectScope != ProjectScope.None)
        {
            used.Models.Add(ContractReader.ProjectIdSchema);
            var projectId = Naming.ModelName(ContractReader.ProjectIdSchema);
            return operation.ProjectScope == ProjectScope.Required
                ? $"options: {options} & {{ project: {projectId} }}"
                : $"options?: {options} & {{ project?: {projectId} }}";
        }

        return $"options?: {options}";
    }

    private static string Answer(OperationRecord operation, UsedNames used)
    {
        switch (operation.Response.Kind)
        {
            case ResponseKind.Model:
                used.Models.Add(operation.Response.SchemaName!);
                return Naming.ModelName(operation.Response.SchemaName!);
            case ResponseKind.Page:
                used.Models.Add(operation.Response.SchemaName!);
                used.Seam.Add("Page");
                return $"Page<{Naming.ModelName(operation.Response.SchemaName!)}>";
            case ResponseKind.Unknown:
                return "unknown";
            case ResponseKind.Binary:
                return "Blob";
            default:
                return "void";
        }
    }

    private static string PathExpression(OperationRecord operation, ArgumentSet arguments)
    {
        var parts = CodeText.PathParts(operation.Path);
        if (parts.All(p => !p.IsParameter))
        {
            return CodeText.TsString(operation.Path);
        }

        var text = string.Concat(parts.Select(p => p.IsParameter
            ? $"${{encodeURIComponent({arguments.PathArguments.First(a => a.Parameter == p.Text).Name})}}"
            : CodeText.TsTemplatePart(p.Text)));
        return $"`{text}`";
    }

    private static string HeaderEntry(ParameterRecord header)
    {
        var access = ParamsAccess(FieldName(header));
        var value = header.Type is ScalarType { Kind: ScalarKind.String or ScalarKind.DateTime } or NamedType or InlineEnumType
            ? access
            : $"String({access})";
        var key = CodeText.TsString(header.Name);
        return header.Required
            ? $"{key}: {value}"
            : $"...({access} === undefined ? {{}} : {{ {key}: {value} }})";
    }

    private bool BodyRequiresNothing(string schema) =>
        _model.Schemas.TryGetValue(schema, out var s) && s is ObjectSchema o && !o.Properties.Any(p => p.Required);

    private string ServiceClass(ServiceModel service) => $"{Naming.Pascal(service.Group)}{(IsServer ? "Server" : "")}Service";

    private static string ParamsName(OperationRecord operation) => $"{Naming.Pascal(operation.Group)}{Naming.Pascal(operation.Method)}Params";

    /// <summary>The field of a query parameter is its wire name; of a header, the header rule of spec 0015.</summary>
    private static string FieldName(ParameterRecord parameter) =>
        parameter.Location == ParameterLocation.Header ? Naming.HeaderName(parameter.Name) : parameter.Name;

    private static string ParamsAccess(string field) => Naming.IsIdentifier(field) ? $"params.{field}" : $"params[{CodeText.TsString(field)}]";

    private static string PropertyName(string wireName) => Naming.IsIdentifier(wireName) ? wireName : CodeText.TsString(wireName);

    private static string Bool(bool value) => value ? "true" : "false";

    private static CallFieldView Field(string name, string value) => new(name, name == value ? name : $"{name}: {value}", false, []);

    /// <summary>The seam import of a file at <paramref name="relativeToFolder"/> in the owned folder.</summary>
    private string SeamImport(string relativeToFolder)
    {
        if (!_model.Spec.SeamIsRelative)
        {
            return _model.Spec.SeamPath;
        }

        var fileFolder = Path.GetDirectoryName((Folder + relativeToFolder).Replace('/', Path.DirectorySeparatorChar))!;
        var relative = Path.GetRelativePath(fileFolder, _model.Spec.SeamPath.Replace('/', Path.DirectorySeparatorChar)).Replace('\\', '/');
        return relative.StartsWith("../", StringComparison.Ordinal) ? relative : "./" + relative;
    }

    private static string ImportPath(string line)
    {
        var start = line.IndexOf('"', StringComparison.Ordinal);
        return line[(start + 1)..line.LastIndexOf('"')];
    }

    // ---- types ----

    /// <summary>A type after a colon or <c>=</c>: <c>" T"</c>, or a union of more than three members one per line.</summary>
    private string Format(TypeRef type, bool open, string indent, UsedNames used) => Union(Members(type, open, indent, used), indent);

    private static string Union(List<string> members, string indent) =>
        members.Count <= 3
            ? " " + string.Join(" | ", members)
            : "\n" + string.Join("\n", members.Select(m => $"{indent}  | {m}"));

    private List<string> Members(TypeRef type, bool open, string indent, UsedNames used)
    {
        switch (type)
        {
            case NullableType nullable:
                return [.. Members(nullable.Inner, open, indent, used), "null"];
            case ScalarType scalar:
                return [scalar.Kind switch
                {
                    ScalarKind.Integer or ScalarKind.Number => "number",
                    ScalarKind.Boolean => "boolean",
                    _ => "string",
                }];
            case UnknownType:
                return ["unknown"];
            case BinaryType:
                return ["Blob"];
            case NamedType named:
                used.Models.Add(named.SchemaName);
                var name = Naming.ModelName(named.SchemaName);
                return open && _model.Schemas.TryGetValue(named.SchemaName, out var schema) && schema is EnumSchema ? [name, OpenString] : [name];
            case InlineEnumType inline:
                var literals = inline.Values.Select(CodeText.TsString).ToList();
                if (open)
                {
                    literals.Add(OpenString);
                }

                return literals;
            case ArrayType array:
                var items = Members(array.Item, open, indent + "  ", used);
                if (items.Count == 1)
                {
                    return [items[0] + "[]"];
                }

                if (items.Count <= 3)
                {
                    return [$"({string.Join(" | ", items)})[]"];
                }

                return ["(\n" + string.Join("\n", items.Select(m => $"{indent}  | {m}")) + $"\n{indent})[]"];
            default:
                throw new InvalidOperationException($"Unknown type {type}.");
        }
    }

    /// <summary>The prefixes of a typed ID pattern, <c>^prj_…$</c> or <c>^(acc|usr)_…$</c>; null for any other pattern.</summary>
    public static IReadOnlyList<string>? IdPrefixes(string? pattern)
    {
        if (pattern is null)
        {
            return null;
        }

        var match = IdPattern().Match(pattern);
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["one"].Success
            ? [match.Groups["one"].Value]
            : match.Groups["many"].Value.Split('|');
    }

    [GeneratedRegex(@"^\^(?:(?<one>[a-z][a-z0-9]*)|\((?<many>[a-z][a-z0-9]*(?:\|[a-z][a-z0-9]*)+)\))_\[0-9a-hjkmnp-tv-z\]\{26\}\$\z")]
    private static partial Regex IdPattern();

    private void Problem(string pointer, string message) => _problems.Add(new ContractProblem(_openApiFile, pointer, message));

    /// <summary>The names one file uses, so it imports exactly those.</summary>
    private sealed class UsedNames
    {
        public HashSet<string> Models { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Seam { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeamValues { get; } = new(StringComparer.Ordinal);
    }

    // ---- views (the templates read these) ----

    internal sealed record FieldView(IReadOnlyList<string> Doc, string Name, string Mark, string Type);

    internal sealed record DeclarationView(IReadOnlyList<string> Doc, bool IsObject, string Name, string Generic, string Type, IReadOnlyList<FieldView> Fields);

    internal sealed record ModelsView(IReadOnlyList<IReadOnlyList<string>> ImportBlocks, bool Empty, IReadOnlyList<DeclarationView> Declarations);

    internal sealed record CodeView(IReadOnlyList<string> Doc, string Literal);

    internal sealed record ErrorsView(bool Empty, IReadOnlyList<CodeView> Codes);

    internal sealed record MemberView(string Name, string Type);

    internal sealed record IndexView(
        IReadOnlyList<IReadOnlyList<string>> ImportBlocks,
        IReadOnlyList<string> Exports,
        string Surface,
        string TypeName,
        string FunctionName,
        bool Empty,
        IReadOnlyList<MemberView> Members);

    internal sealed record ParamsView(IReadOnlyList<string> Doc, string Name, IReadOnlyList<FieldView> Fields);

    internal sealed record CallFieldView(string Name, string Text, bool HasEntries, IReadOnlyList<string> Entries);

    internal sealed record MethodView(
        IReadOnlyList<string> Doc,
        string Name,
        bool OneParam,
        IReadOnlyList<string> Params,
        string Returns,
        bool IsWalker,
        string WalkCall,
        string Answer,
        IReadOnlyList<CallFieldView> Call)
    {
        public string FirstParam => Params[0];
    }

    internal sealed record ClassView(
        IReadOnlyList<string> Doc,
        string Name,
        string Extends,
        bool Super,
        bool HasDryRun,
        string DryRunType,
        string DryRunOverride,
        IReadOnlyList<MethodView> Methods);

    internal sealed record ServiceView(IReadOnlyList<IReadOnlyList<string>> ImportBlocks, IReadOnlyList<ParamsView> ParamsTypes, IReadOnlyList<ClassView> Classes);
}
