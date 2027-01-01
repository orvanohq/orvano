using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using Orvano.SdkGen.Output;

namespace Orvano.SdkGen.Targets;

/// <summary>
/// Casts a target model into Dart (spec 0015, "Type rules", "Method shape") and renders <c>Templates/dart</c>:
/// <c>&lt;surface&gt;.dart</c>, <c>models.dart</c>, <c>errors.dart</c> and one <c>services/&lt;group&gt;.dart</c> per group.
/// </summary>
internal sealed class DartTarget
{
    /// <summary>Dart reserved words, plus names that clash with what every object or generated method already has.</summary>
    public static readonly IReadOnlySet<string> ReservedWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "assert", "break", "case", "catch", "class", "const", "continue", "default", "do", "else", "enum", "extends",
        "false", "final", "finally", "for", "if", "in", "is", "new", "null", "rethrow", "return", "super", "switch",
        "this", "throw", "true", "try", "var", "void", "while", "with", "await", "yield",
        "hashCode", "runtimeType", "toString", "noSuchMethod",
    };

    /// <summary>Names a field or parameter cannot take as they are: they get the suffix <c>Value</c>.</summary>
    private static readonly HashSet<string> TakenNames = [.. ReservedWords, "toJson", "fromJson", "json"];

    /// <summary>Enum members that clash with <c>Enum</c> or the generated <c>value</c> getter (spec 0015, "Naming rules").</summary>
    public static readonly IReadOnlySet<string> ReservedMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "unknown", "values", "index", "name", "value",
    };

    /// <summary>
    /// Type names the hand written Dart core owns (spec 0020, AC-19): a model or enum with one of these names would
    /// clash with the package's own exports.
    /// </summary>
    public static readonly IReadOnlySet<string> HandWrittenTypeNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Orvano", "OrvanoServer", "HttpTransport", "OrvanoException", "OrvanoApiException", "OrvanoResponseException",
        "OrvanoNetworkException", "OrvanoAbortedException", "OrvanoSessionStorageException", "OrvanoFieldError",
        "AuthState", "AuthEvent", "AuthSession", "SessionStorage", "MemorySessionStorage", "OrvanoSession",
        "AuthLinkResult", "AuthLinkAction", "OrvanoUpload", "OrvanoForm",
    };

    /// <summary>Group names that would clash with a member of <c>Orvano</c> or of <c>Object</c> (spec 0020, AC-19).</summary>
    public static readonly IReadOnlySet<string> ReservedGroups = new HashSet<string>(StringComparer.Ordinal)
    {
        "session", "close", "endpoint", "project", "hashCode", "runtimeType", "toString", "noSuchMethod",
    };

    /// <summary>The named parameter every Dart method, dry run method and walker ends with (spec 0020, AC-8).</summary>
    public const string AbortTrigger = "abortTrigger";

    private const string Map = "Map<String, Object?>";

    private readonly TargetModel _model;
    private readonly bool _fixture;
    private readonly string _openApiFile;
    private readonly List<ContractProblem> _problems = [];

    /// <summary>Every enum this target declares or reads, by name: named enum schemas and the inline enums of their owners.</summary>
    private readonly Dictionary<string, DartEnum> _enums = new(StringComparer.Ordinal);

    /// <summary>The Dart enum name of each inline enum, by owner and field.</summary>
    private readonly Dictionary<(string Owner, string Field), string> _inlineNames = [];

    private DartTarget(TargetModel model, bool fixture, string openApiFile)
    {
        _model = model;
        _fixture = fixture;
        _openApiFile = openApiFile;
    }

    /// <summary>Renders one Dart target into its file set, or answers the naming problems it found.</summary>
    public static (FileSet Files, IReadOnlyList<ContractProblem> Problems) Render(TargetModel model, bool fixture, string openApiFile)
    {
        var target = new DartTarget(model, fixture, openApiFile);
        var files = target.RenderAll();
        return (files, target._problems);
    }

    private bool IsServer => _model.Spec.Surface == Surface.Server;

    private FileSet RenderAll()
    {
        CheckHandWrittenNames();
        CollectEnums();
        var files = new FileSet(_model.Spec.OwnedFolder(_fixture));
        files.Add("models.dart", RenderModels());
        files.Add("errors.dart", RenderErrors());
        foreach (var service in _model.Services)
        {
            files.Add($"services/{Naming.Snake(service.Group)}.dart", RenderService(service));
        }

        files.Add($"{_model.Spec.Surface.ToString().ToLowerInvariant()}.dart", RenderEntry());
        return files;
    }

    /// <summary>Groups and models whose Dart names the hand written core owns (spec 0020, AC-19).</summary>
    private void CheckHandWrittenNames()
    {
        foreach (var service in _model.Services)
        {
            var member = Naming.Camel(service.Group);
            if (ReservedGroups.Contains(member))
            {
                Problem(service.Operations[0].Pointer + "/x-orvano-sdk/group",
                    $"The group {service.Group} gives the Dart member {member}, which the client class already has.");
            }
        }

        foreach (var schema in _model.Models)
        {
            var name = Naming.ModelName(schema);
            if (HandWrittenTypeNames.Contains(name))
            {
                Problem(ContractReader.Pointer("/components/schemas", schema),
                    $"The schema {schema} gives the Dart type {name}, which the hand written core owns.");
            }
        }
    }

    // ---- enums ----

    private sealed record DartEnum(string Name, IReadOnlyList<string> Values, IReadOnlyList<string> Doc, bool Own);

    /// <summary>
    /// Names every enum: a named enum schema keeps its model name; an inline enum is <c>&lt;Owner&gt;&lt;Field&gt;</c>,
    /// the owner being the model name, a request body's name without <c>Request</c>, or <c>&lt;Group&gt;&lt;Method&gt;</c>.
    /// </summary>
    private void CollectEnums()
    {
        var schemas = _model.Models.Select(m => (Name: m, Own: true))
            .Concat(_model.ImportedModels.Order(StringComparer.Ordinal).Select(m => (Name: m, Own: false)));
        foreach (var (name, own) in schemas)
        {
            switch (_model.Schemas[name])
            {
                case EnumSchema e:
                    AddEnum(Naming.ModelName(name), e.Values, CodeText.Lines(e.Description), own, ContractReader.Pointer("/components/schemas", name));
                    break;
                case ObjectSchema o:
                    var owner = _model.ClassReached.Contains(name) || !name.EndsWith("Request", StringComparison.Ordinal)
                        ? Naming.ModelName(name)
                        : name[..^"Request".Length];
                    foreach (var property in o.Properties)
                    {
                        if (InlineEnum(property.Type) is { } inline)
                        {
                            var enumName = owner + Naming.Pascal(property.WireName);
                            _inlineNames[(name, property.WireName)] = enumName;
                            AddEnum(enumName, inline.Values, [$"The values of `{property.WireName}` in `{Naming.ModelName(name)}`."], own,
                                ContractReader.Pointer("/components/schemas", name, "properties", property.WireName));
                        }
                    }

                    break;
            }
        }

        foreach (var operation in _model.Operations)
        {
            foreach (var parameter in operation.OtherParameters)
            {
                if (InlineEnum(parameter.Type) is { } inline)
                {
                    var enumName = Naming.Pascal(operation.Group) + Naming.Pascal(operation.Method) + Naming.Pascal(FieldWireName(parameter));
                    _inlineNames[(operation.Id, parameter.Name)] = enumName;
                    AddEnum(enumName, inline.Values, [$"The values of `{parameter.Name}` in `{operation.Id}`."], true, parameter.Pointer);
                }
            }
        }
    }

    private void AddEnum(string name, IReadOnlyList<string> values, IReadOnlyList<string> doc, bool own, string pointer)
    {
        if (SdkModelBuilder.ReservedTypeNames.Contains(name) || HandWrittenTypeNames.Contains(name))
        {
            Problem(pointer, $"The enum {name} has a reserved name.");
            return;
        }

        var clash = _model.Models.Concat(_model.ImportedModels)
            .FirstOrDefault(m => Naming.ModelName(m) == name && _model.Schemas[m] is not EnumSchema);
        if (clash is not null || (_enums.TryGetValue(name, out var existing) && !existing.Values.SequenceEqual(values, StringComparer.Ordinal)))
        {
            Problem(pointer, $"The enum {name} clashes with {(clash is null ? "another enum of that name" : $"the schema {clash}")}.");
            return;
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var member = Naming.Camel(value);
            if (!Naming.IsIdentifier(member) || ReservedMembers.Contains(member) || ReservedWords.Contains(member))
            {
                Problem(pointer, $"The enum value {value} of {name} gives the Dart member {member}, which is not allowed.");
            }
            else if (!members.TryAdd(member, value))
            {
                Problem(pointer, $"The enum values {members[member]} and {value} of {name} both give the Dart member {member}.");
            }
        }

        _enums.TryAdd(name, new DartEnum(name, values, doc, own));
    }

    private static InlineEnumType? InlineEnum(TypeRef type) => type switch
    {
        InlineEnumType inline => inline,
        NullableType nullable => InlineEnum(nullable.Inner),
        ArrayType array => InlineEnum(array.Item),
        _ => null,
    };

    // ---- models.dart ----

    private string RenderModels()
    {
        var used = new UsedNames();
        var declarations = new List<DeclarationView>();
        foreach (var name in _model.Models)
        {
            var schema = _model.Schemas[name];
            if (schema is ObjectSchema obj && _model.ClassReached.Contains(name))
            {
                declarations.Add(ModelClass(name, obj, used));
            }
        }

        foreach (var e in _enums.Values.Where(e => e.Own))
        {
            declarations.Add(new DeclarationView(
                Name: e.Name,
                SortKey: e.Name,
                IsEnum: true,
                Doc: CodeText.DartDoc(e.Doc),
                Generic: "",
                Fields: [],
                HasFields: false,
                FromJsonParams: "",
                ToJson: false,
                Members: [.. e.Values.Select(v => new EnumMemberView(Naming.Camel(v), CodeText.DartString(v)))]));
        }

        declarations.Sort((a, b) => string.CompareOrdinal(a.SortKey, b.SortKey));
        var imports = new List<IReadOnlyList<string>>();
        if (declarations.SelectMany(d => d.Fields).Any(f => f.Equal.StartsWith("jsonEquals(", StringComparison.Ordinal)))
        {
            imports.Add([$"import '{_model.Spec.SeamPath}';"]);
        }

        if (used.Base.Count > 0)
        {
            imports.Add(["import '../client/models.dart';"]);
        }

        // An optional field left null is not sent (spec 0015, AC-7), so toJson can hold a plain null check.
        var nullChecks = declarations.Where(d => d.ToJson).SelectMany(d => d.Fields).Any(f => IsPlainNullCheck(f.Entry));
        return TemplateRenderer.Render("dart/models", new ModelsView(imports, nullChecks, declarations));
    }

    private DeclarationView ModelClass(string schemaName, ObjectSchema schema, UsedNames used)
    {
        var name = Naming.ModelName(schemaName);
        var dryRunResult = schemaName == ContractReader.DryRunResultSchema;
        var fields = new List<FieldView>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in schema.Properties)
        {
            var field = SafeName(Naming.Camel(property.WireName));
            if (!names.TryAdd(field, property.WireName))
            {
                Problem(ContractReader.Pointer("/components/schemas", schemaName, "properties", property.WireName),
                    $"The properties {names[field]} and {property.WireName} of {schemaName} both give the Dart field {field}.");
                continue;
            }

            var type = property.Required ? property.Type : AsNullable(property.Type);
            var wire = CodeText.DartString(property.WireName);
            var isResult = dryRunResult && property.WireName == "result";
            var write = Write(type, field, 0);
            var (equal, hash) = Equality(type, field, isResult);
            fields.Add(new FieldView(
                CodeText.DartDoc(CodeText.Lines(property.Description)),
                field,
                isResult ? "T" : DartType(type, schemaName, property.WireName, used),
                property.Required,
                isResult ? $"readResult(json[{wire}])" : Read(type, $"json[{wire}]", schemaName, property.WireName, used, 0),
                wire,
                property.Required ? $"{wire}: {write}" : $"if ({field} != null) {wire}: {write}",
                equal,
                hash));
        }

        return new DeclarationView(
            Name: name,
            SortKey: name,
            IsEnum: false,
            Doc: CodeText.DartDoc(CodeText.Lines(schema.Description)),
            Generic: dryRunResult ? "<T>" : "",
            Fields: fields,
            HasFields: fields.Count > 0,
            FromJsonParams: dryRunResult ? $"{Map} json, T Function(Object? result) readResult" : $"{Map} json",
            ToJson: _model.RequestNested.Contains(schemaName) && !dryRunResult,
            Members: []);
    }

    /// <summary>
    /// How a field takes part in <c>==</c> and <c>hashCode</c> (spec 0020, AC-18): a list, a free JSON value or the
    /// generic dry run result deeply through the seam's <c>jsonEquals</c> and <c>jsonHash</c>, a date by its instant,
    /// anything else by its own <c>==</c>. The parameter of <c>==</c> is named <c>other</c> and hides a field of that
    /// name, which is then read through <c>this</c>.
    /// </summary>
    private (string Equal, string Hash) Equality(TypeRef type, string field, bool isResult)
    {
        var inner = type is NullableType nullable ? nullable.Inner : type;
        var optional = type is NullableType ? "?" : "";
        var own = field == "other" ? "this.other" : field;
        if (isResult || inner is ArrayType or UnknownType || IsMap(inner))
        {
            return ($"jsonEquals({own}, other.{field})", $"jsonHash({field})");
        }

        if (IsDateTime(inner))
        {
            return ($"{own}{optional}.microsecondsSinceEpoch == other.{field}{optional}.microsecondsSinceEpoch",
                $"{field}{optional}.microsecondsSinceEpoch");
        }

        return ($"{own} == other.{field}", field);
    }

    private bool IsMap(TypeRef type) => type is NamedType named && _model.Schemas[named.SchemaName] is MapSchema;

    private bool IsDateTime(TypeRef type) => type switch
    {
        ScalarType { Kind: ScalarKind.DateTime } => true,
        NamedType named => _model.Schemas[named.SchemaName] is StringSchema { Kind: ScalarKind.DateTime },
        _ => false,
    };

    // ---- errors.dart ----

    private string RenderErrors()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var codes = new List<CodeView>();
        foreach (var error in _model.ErrorCodes)
        {
            var name = Naming.Camel(error.Code);
            if (!Naming.IsIdentifier(name) || ReservedWords.Contains(name) || !names.TryAdd(name, error.Code))
            {
                _problems.Add(new ContractProblem(_openApiFile.Replace(ContractReader.OpenApiFile, ContractReader.ErrorsFile, StringComparison.Ordinal), "/errors",
                    $"The error code {error.Code} gives the Dart constant {name}, which is not allowed or is taken by {names.GetValueOrDefault(name)}."));
                continue;
            }

            codes.Add(new CodeView(CodeText.DartDoc(CodeText.Lines(error.Title)), name, CodeText.DartString(error.Code)));
        }

        return TemplateRenderer.Render("dart/errors", new ErrorsView(codes.Count == 0, codes));
    }

    // ---- <surface>.dart ----

    private string RenderEntry()
    {
        var surface = _model.Spec.Surface.ToString();
        var groups = _model.BaseServices.Concat(_model.Services)
            .SelectMany(s => s.Operations)
            .OrderBy(o => o.Position)
            .Select(o => o.Group)
            .Distinct(StringComparer.Ordinal)
            .Select(group => _model.Services.Any(s => s.Group == group)
                ? (Group: group, Type: ServiceClass(group), File: $"services/{Naming.Snake(group)}.dart")
                : (Group: group, Type: $"{Naming.Pascal(group)}Service", File: $"../client/services/{Naming.Snake(group)}.dart"))
            .ToList();

        var imports = new List<IReadOnlyList<string>> { new[] { $"import '{_model.Spec.SeamPath}';" } };
        if (groups.Count > 0)
        {
            imports.Add([.. groups.Select(g => g.File).Order(StringComparer.Ordinal).Select(f => $"import '{f}';")]);
        }

        var exports = new List<string> { "errors.dart", "models.dart" };
        exports.AddRange(_model.Services.Select(s => $"services/{Naming.Snake(s.Group)}.dart"));
        if (IsServer)
        {
            exports.Add("../client/models.dart");
            exports.AddRange(_model.BaseServices.Select(s => $"../client/services/{Naming.Snake(s.Group)}.dart"));
        }

        var members = groups.Select(g => new MemberView(Naming.Camel(g.Group), g.Type)).ToList();
        return TemplateRenderer.Render("dart/entry", new EntryView(
            imports,
            [.. exports.Order(StringComparer.Ordinal).Select(e => $"export '{e}';")],
            surface.ToLowerInvariant(),
            $"{surface}Services",
            members.Count == 0,
            members.Count == 1,
            members));
    }

    // ---- services/<group>.dart ----

    private string RenderService(ServiceModel service)
    {
        var used = new UsedNames();
        var methods = new List<MethodView>();
        var dryRunMethods = new List<MethodView>();
        foreach (var operation in service.Operations)
        {
            var name = Naming.Camel(operation.Method);
            if (ReservedWords.Contains(name))
            {
                Problem(operation.Pointer + "/x-orvano-sdk/method", $"The method {name} of {operation.Id} is a reserved word in Dart.");
                continue;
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
        var dryRunName = IsServer ? $"{pascal}ServerDryRun" : $"{pascal}DryRun";
        var baseService = service.Base;
        var classes = new List<ClassView>
        {
            Class(
                CodeText.DartDoc([$"The `{service.Group}` operations."]),
                ServiceClass(service.Group),
                baseService is null ? "" : $" extends {pascal}Service",
                baseService is not null,
                service.HasDryRun ? dryRunName : null,
                service.HasDryRun && (baseService?.HasDryRun ?? false),
                methods),
        };
        if (service.HasDryRun)
        {
            var extendsDryRun = baseService?.HasDryRun ?? false;
            classes.Add(Class(
                CodeText.DartDoc([$"Dry runs of the `{service.Group}` changes: nothing is changed, each answers a `DryRunResult`."]),
                dryRunName,
                extendsDryRun ? $" extends {pascal}DryRun" : "",
                extendsDryRun,
                null,
                false,
                dryRunMethods));
        }

        var relative = new List<string>();
        if (used.Own.Count > 0)
        {
            relative.Add("../models.dart");
        }

        if (used.Base.Count > 0)
        {
            relative.Add("../../client/models.dart");
        }

        if (baseService is not null)
        {
            relative.Add($"../../client/services/{Naming.Snake(service.Group)}.dart");
        }

        var imports = new List<IReadOnlyList<string>> { new[] { $"import '{_model.Spec.SeamPath}';" } };
        if (relative.Count > 0)
        {
            imports.Add([.. relative.Order(StringComparer.Ordinal).Select(r => $"import '{r}';")]);
        }

        var nullChecks = classes.SelectMany(c => c.Methods).SelectMany(m => m.Call).SelectMany(f => f.Entries).Any(IsPlainNullCheck);
        return TemplateRenderer.Render("dart/service", new ServiceView(imports, nullChecks, classes));
    }

    /// <summary>
    /// An entry such as <c>if (name != null) 'name': name</c>. The lint <c>use_null_aware_elements</c> asks for the Dart
    /// 3.8 form <c>'name': ?name</c>; generated code keeps to Dart 3.0 syntax (spec 0015), so such a file ignores it.
    /// </summary>
    private static bool IsPlainNullCheck(string entry)
    {
        const string Prefix = "if (";
        if (!entry.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var close = entry.IndexOf(" != null) ", StringComparison.Ordinal);
        if (close < 0)
        {
            return false;
        }

        var name = entry[Prefix.Length..close];
        return entry.EndsWith(": " + name, StringComparison.Ordinal);
    }

    private static ClassView Class(IReadOnlyList<string> doc, string name, string extends, bool super, string? dryRunType, bool overrideDryRun, List<MethodView> methods)
    {
        var initializers = new List<string> { "_transport = transport" };
        if (dryRunType is not null)
        {
            initializers.Add($"_dryRun = {dryRunType}(transport)");
        }

        return new ClassView(doc, name, extends, super ? "super.transport" : "Transport transport", initializers.Count == 1, initializers,
            dryRunType is not null, dryRunType ?? "", overrideDryRun, methods);
    }

    private string ServiceClass(string group) => $"{Naming.Pascal(group)}{(IsServer ? "Server" : "")}Service";

    private sealed record NamedParameter(string Name, string Declaration, string? Entry, string Location, string? ClearOf);

    private MethodView Method(OperationRecord operation, bool dryRun, UsedNames used)
    {
        var positional = new List<(string Parameter, string Name)>();
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (text, isParameter) in CodeText.PathParts(operation.Path))
        {
            if (isParameter)
            {
                var name = SafeName(Naming.Camel(text));
                Claim(taken, name, $"the path ID {text}", operation);
                positional.Add((text, name));
            }
        }

        var named = NamedParameters(operation, dryRun, taken, used);
        var declarations = positional.Select(p => $"String {p.Name}").ToList();
        var docExtra = operation.OtherParameters
            .Where(p => p.Description is { Length: > 0 })
            .Select(p => $"[{SafeName(Naming.Camel(FieldWireName(p)))}] {string.Join(" ", CodeText.Lines(p.Description))}")
            .ToList();

        var checks = named
            .Where(n => n.ClearOf is not null)
            .Select(n => new CheckView($"{n.ClearOf} != null && {n.Name}", CodeText.DartString($"Pass {n.ClearOf} or {n.Name}, not both.")))
            .ToList();

        var query = named.Where(n => n.Location == "query").Select(n => n.Entry!).ToList();
        var headers = named.Where(n => n.Location == "header").Select(n => n.Entry!).ToList();
        var body = named.Where(n => n.Location == "body" && n.Entry is not null).Select(n => n.Entry!).ToList();
        var call = new List<CallFieldView>
        {
            Field("operation", CodeText.DartString(operation.Id)),
            Field("method", CodeText.DartString(operation.HttpMethod)),
            Field("path", PathExpression(operation, positional)),
            query.Count == 0 ? Field("query", "const <String, String>{}") : new CallFieldView("query", "<String, String>{", true, query),
            headers.Count == 0 ? Field("headers", "const <String, String>{}") : new CallFieldView("headers", "<String, String>{", true, headers),
            operation.BodySchema is null || operation.BodyKind == BodyKind.Form ? Field("body", "null")
                : named.FirstOrDefault(n => n.Location == "map") is { } map ? Field("body", map.Entry!)
                : body.Count == 0 ? Field("body", $"<String, Object?>{{}}")
                : new CallFieldView("body", "<String, Object?>{", true, body),
            Field("authenticated", Bool(operation.Authenticated)),
            Field("projectScope", $"ProjectScope.{operation.ProjectScope.ToString().ToLowerInvariant()}"),
            Field("idempotent", Bool(operation.IdempotencyKey && !dryRun)),
            Field("idempotencyKey", operation.IdempotencyKey && !dryRun ? "idempotencyKey" : "null"),
            Field("dryRun", Bool(dryRun)),
            Field("secretResponse", Bool(operation.SecretResponse)),
            Field(AbortTrigger, AbortTrigger),
        };

        // Spec 0041: a multipart form body travels part by part, and a binary answer as its bytes.
        if (operation.BodyKind == BodyKind.Form)
        {
            call.Insert(6, new CallFieldView("form", "OrvanoForm(<String, Object?>{", true, body, "})"));
        }

        if (operation.Response.Kind == ResponseKind.Binary && !dryRun)
        {
            call.Insert(call.Count - 1, Field("binaryAnswer", "true"));
        }

        var (returns, answer) = Answer(operation, dryRun, used);
        var signature = Signature(declarations, [.. named.Select(n => n.Declaration)]);
        return new MethodView(
            CodeText.DartDoc(CodeText.OperationDoc(operation, docExtra)),
            Naming.Camel(operation.Method),
            returns,
            signature.Inline,
            signature.InlineParams,
            signature.Open,
            signature.Lines,
            signature.Close,
            false,
            "",
            checks,
            call,
            answer is not null,
            answer ?? "",
            operation.Response.Kind == ResponseKind.NoContent && !dryRun);
    }

    private MethodView Walker(OperationRecord operation, UsedNames used)
    {
        var positional = CodeText.PathParts(operation.Path).Where(p => p.IsParameter).Select(p => SafeName(Naming.Camel(p.Text))).ToList();
        var named = NamedParameters(operation, false, new Dictionary<string, string>(StringComparer.Ordinal), used)
            .Where(n => n.Name != "cursor")
            .ToList();
        var arguments = positional.Concat(named.Select(n => $"{n.Name}: {n.Name}")).Append("cursor: cursor");
        var signature = Signature([.. positional.Select(p => $"String {p}")], [.. named.Select(n => n.Declaration)]);
        var method = Naming.Camel(operation.Method);
        var item = DartType(new NamedType(operation.Response.SchemaName!), null, null, used);
        return new MethodView(
            CodeText.DartDoc([$"Every item of [{method}], page after page."]),
            method + "All",
            $"Stream<{item}>",
            signature.Inline,
            signature.InlineParams,
            signature.Open,
            signature.Lines,
            signature.Close,
            true,
            $"{method}({string.Join(", ", arguments)})",
            [],
            [],
            false,
            "",
            false);
    }

    /// <summary>Body fields, query and header parameters, clear flags, then <c>idempotencyKey</c>, as named parameters.</summary>
    private List<NamedParameter> NamedParameters(OperationRecord operation, bool dryRun, Dictionary<string, string> taken, UsedNames used)
    {
        var result = new List<NamedParameter>();
        var clears = new List<NamedParameter>();
        if (operation.BodySchema is { } mapSchema && _model.Schemas[mapSchema] is MapSchema)
        {
            Claim(taken, "values", "the body", operation);
            result.Add(new NamedParameter("values", $"required {Map} values", "values", "map", null));
        }

        if (operation.BodySchema is { } bodySchema && _model.Schemas[bodySchema] is ObjectSchema body)
        {
            foreach (var property in body.Properties)
            {
                var name = SafeName(Naming.Camel(property.WireName));
                Claim(taken, name, $"the body field {property.WireName}", operation);
                var wire = CodeText.DartString(property.WireName);
                var nullable = property.Type is NullableType;
                if (property.Required)
                {
                    var type = DartType(property.Type, bodySchema, property.WireName, used);
                    result.Add(new NamedParameter(name, $"required {type} {name}", $"{wire}: {Write(property.Type, name, 0)}", "body", null));
                    continue;
                }

                var inner = property.Type is NullableType n ? n.Inner : property.Type;
                result.Add(new NamedParameter(name, $"{NullableDartType(inner, bodySchema, property.WireName, used)} {name}",
                    $"if ({name} != null) {wire}: {Write(inner, name, 0)}", "body", null));
                if (nullable && operation.HttpMethod == "PATCH")
                {
                    var clear = "clear" + Naming.Pascal(property.WireName);
                    Claim(taken, clear, $"the clear flag of {property.WireName}", operation);
                    clears.Add(new NamedParameter(clear, $"bool {clear} = false", $"if ({clear}) {wire}: null", "body", name));
                }
            }
        }

        foreach (var parameter in operation.OtherParameters)
        {
            var name = SafeName(Naming.Camel(FieldWireName(parameter)));
            Claim(taken, name, $"the parameter {parameter.Name}", operation);
            var key = CodeText.DartString(parameter.Name);
            var location = parameter.Location == ParameterLocation.Query ? "query" : "header";
            var owner = operation.Id;
            if (parameter.Required)
            {
                var type = DartType(parameter.Type, owner, parameter.Name, used);
                result.Add(new NamedParameter(name, $"required {type} {name}", $"{key}: {AsString(parameter.Type, name)}", location, null));
            }
            else
            {
                result.Add(new NamedParameter(name, $"{NullableDartType(parameter.Type, owner, parameter.Name, used)} {name}",
                    $"if ({name} != null) {key}: {AsString(parameter.Type, name)}", location, null));
            }
        }

        result.AddRange(clears);
        if (operation.IdempotencyKey && !dryRun)
        {
            Claim(taken, "idempotencyKey", "the idempotency key", operation);
            result.Add(new NamedParameter("idempotencyKey", "String? idempotencyKey", null, "", null));
        }

        Claim(taken, AbortTrigger, "the abort trigger", operation);
        result.Add(new NamedParameter(AbortTrigger, $"Future<void>? {AbortTrigger}", null, "", null));
        return result;
    }

    private void Claim(Dictionary<string, string> taken, string name, string what, OperationRecord operation)
    {
        if (!taken.TryAdd(name, what))
        {
            Problem(operation.Pointer, $"{what} and {taken[name]} of {operation.Id} are both named {name} in Dart.");
        }
    }

    private sealed record SignatureView(bool Inline, string InlineParams, string Open, IReadOnlyList<string> Lines, string Close);

    /// <summary>
    /// The parameter list: on one line when there is at most one parameter, else one per line with a trailing comma,
    /// the named ones inside <c>{ }</c>.
    /// </summary>
    private static SignatureView Signature(List<string> positional, List<string> named)
    {
        if (positional.Count + named.Count <= 1)
        {
            var only = positional.Count == 1 ? positional[0] : named.Count == 1 ? $"{{{named[0]}}}" : "";
            return new SignatureView(true, only, "", [], "");
        }

        var lines = new List<string>();
        for (var i = 0; i < positional.Count; i++)
        {
            lines.Add(positional[i] + (i == positional.Count - 1 && named.Count > 0 ? ", {" : ","));
        }

        lines.AddRange(named.Select(n => n + ","));
        return new SignatureView(false, "", positional.Count == 0 && named.Count > 0 ? "{" : "", lines, named.Count > 0 ? "}" : "");
    }

    /// <summary>The return type and the statement that reads the answer (null when nothing is read).</summary>
    private (string Returns, string? Answer) Answer(OperationRecord operation, bool dryRun, UsedNames used)
    {
        var (type, read) = AnswerRead(operation, "json", used);
        if (!dryRun)
        {
            return ($"Future<{type}>", read);
        }

        MarkUsed(ContractReader.DryRunResultSchema, used);
        var (resultType, resultRead) = AnswerRead(operation, "result", used);
        var reader = operation.Response.Kind == ResponseKind.NoContent ? "(_) {}" : $"(result) => {resultRead}";
        return ($"Future<{Naming.ModelName(ContractReader.DryRunResultSchema)}<{resultType}>>",
            $"{Naming.ModelName(ContractReader.DryRunResultSchema)}.fromJson(json as {Map}, {reader})");
    }

    private (string Type, string? Read) AnswerRead(OperationRecord operation, string source, UsedNames used)
    {
        switch (operation.Response.Kind)
        {
            case ResponseKind.Model:
                var model = new NamedType(operation.Response.SchemaName!);
                return (DartType(model, null, null, used), Read(model, source, null, null, used, 0));
            case ResponseKind.Page:
                var item = new NamedType(operation.Response.SchemaName!);
                return ($"Page<{DartType(item, null, null, used)}>", $"Page.fromJson({source} as {Map}, (item) => {Read(item, "item", null, null, used, 0)})");
            case ResponseKind.Unknown:
                return ("Object?", source);
            case ResponseKind.Binary:
                return ("Uint8List", source == "json" ? "json! as Uint8List" : $"{source} as Object?");
            default:
                return ("void", null);
        }
    }

    private static string PathExpression(OperationRecord operation, List<(string Parameter, string Name)> positional)
    {
        var parts = CodeText.PathParts(operation.Path);
        return "'" + string.Concat(parts.Select(p => p.IsParameter
            ? $"${{Uri.encodeComponent({positional.First(a => a.Parameter == p.Text).Name})}}"
            : CodeText.DartStringPart(p.Text))) + "'";
    }

    // ---- types ----

    /// <summary>The Dart type of a contract type. <paramref name="owner"/> and <paramref name="field"/> name an inline enum.</summary>
    private string DartType(TypeRef type, string? owner, string? field, UsedNames used) => type switch
    {
        NullableType nullable => NullableDartType(nullable.Inner, owner, field, used),
        ScalarType scalar => Scalar(scalar.Kind),
        UnknownType => "Object?",
        BinaryType => "OrvanoUpload",
        ArrayType array => $"List<{DartType(array.Item, owner, field, used)}>",
        InlineEnumType => UseInline(owner, field, used),
        NamedType named => Named(named.SchemaName, used),
        _ => throw new InvalidOperationException($"Unknown type {type}."),
    };

    private string NullableDartType(TypeRef type, string? owner, string? field, UsedNames used)
    {
        var inner = DartType(type, owner, field, used);
        return inner.EndsWith('?') ? inner : inner + "?";
    }

    private string Named(string schemaName, UsedNames used)
    {
        var schema = _model.Schemas[schemaName];
        if (schema is StringSchema str)
        {
            return Scalar(str.Kind);
        }

        if (schema is MapSchema)
        {
            return Map;
        }

        MarkUsed(schemaName, used);
        return Naming.ModelName(schemaName);
    }

    private string UseInline(string? owner, string? field, UsedNames used)
    {
        var name = owner is not null && field is not null && _inlineNames.TryGetValue((owner, field), out var found)
            ? found
            : throw new InvalidOperationException($"No Dart enum for {owner}.{field}.");
        if (_enums.TryGetValue(name, out var e) && !e.Own)
        {
            used.Base.Add(name);
        }
        else
        {
            used.Own.Add(name);
        }

        return name;
    }

    private void MarkUsed(string schemaName, UsedNames used)
    {
        if (_model.ImportedModels.Contains(schemaName))
        {
            used.Base.Add(schemaName);
        }
        else
        {
            used.Own.Add(schemaName);
        }
    }

    private static string Scalar(ScalarKind kind) => kind switch
    {
        ScalarKind.DateTime => "DateTime",
        ScalarKind.Integer => "int",
        ScalarKind.Number => "double",
        ScalarKind.Boolean => "bool",
        _ => "String",
    };

    private static TypeRef AsNullable(TypeRef type) => type is NullableType or UnknownType ? type : new NullableType(type);

    /// <summary>The expression that reads <paramref name="source"/> (an <c>Object?</c>) as the type.</summary>
    private string Read(TypeRef type, string source, string? owner, string? field, UsedNames used, int depth)
    {
        switch (type)
        {
            case NullableType { Inner: ScalarType { Kind: ScalarKind.String or ScalarKind.Integer or ScalarKind.Boolean } scalar }:
                return $"{source} as {Scalar(scalar.Kind)}?";
            case NullableType { Inner: NamedType { SchemaName: var n } } when _model.Schemas[n] is StringSchema { Kind: ScalarKind.String }:
                return $"{source} as String?";
            case NullableType { Inner: UnknownType }:
                return source;
            case NullableType { Inner: NamedType { SchemaName: var m } } when _model.Schemas[m] is MapSchema:
                return $"{source} as {Map}?";
            case NullableType nullable:
                return $"{source} == null ? null : {Read(nullable.Inner, source, owner, field, used, depth)}";
            case ScalarType scalar:
                return scalar.Kind switch
                {
                    ScalarKind.DateTime => $"DateTime.parse({source} as String)",
                    ScalarKind.Number => $"({source} as num).toDouble()",
                    _ => $"{source} as {Scalar(scalar.Kind)}",
                };
            case UnknownType:
                return source;
            case InlineEnumType:
                return $"{UseInline(owner, field, used)}.fromJson({source} as String)";
            case NamedType named:
                return _model.Schemas[named.SchemaName] switch
                {
                    StringSchema str => Read(new ScalarType(str.Kind), source, owner, field, used, depth),
                    MapSchema => $"{source} as {Map}",
                    EnumSchema => $"{Named(named.SchemaName, used)}.fromJson({source} as String)",
                    _ => $"{Named(named.SchemaName, used)}.fromJson({source} as {Map})",
                };
            case ArrayType array:
                var item = depth == 0 ? "e" : $"e{depth}";
                return $"({source} as List<Object?>).map(({item}) => {Read(array.Item, item, owner, field, used, depth + 1)}).toList()";
            default:
                throw new InvalidOperationException($"Unknown type {type}.");
        }
    }

    /// <summary>The JSON value of <paramref name="value"/> for a request.</summary>
    private string Write(TypeRef type, string value, int depth)
    {
        switch (type)
        {
            case NullableType nullable:
                var inner = Write(nullable.Inner, value, depth);
                return inner.StartsWith(value + ".", StringComparison.Ordinal) ? value + "?" + inner[value.Length..] : inner;
            case ScalarType { Kind: ScalarKind.DateTime }:
                return $"{value}.toUtc().toIso8601String()";
            case InlineEnumType:
                return $"{value}.value";
            case NamedType named:
                return _model.Schemas[named.SchemaName] switch
                {
                    StringSchema { Kind: ScalarKind.DateTime } => $"{value}.toUtc().toIso8601String()",
                    StringSchema or MapSchema => value,
                    EnumSchema => $"{value}.value",
                    _ => $"{value}.toJson()",
                };
            case ArrayType array:
                var item = depth == 0 ? "e" : $"e{depth}";
                var write = Write(array.Item, item, depth + 1);
                return write == item ? value : $"{value}.map(({item}) => {write}).toList()";
            default:
                return value;
        }
    }

    /// <summary>A query or header value as a string.</summary>
    private string AsString(TypeRef type, string value) => type switch
    {
        ScalarType { Kind: ScalarKind.String } => value,
        ScalarType { Kind: ScalarKind.DateTime } => $"{value}.toUtc().toIso8601String()",
        ScalarType => $"{value}.toString()",
        InlineEnumType => $"{value}.value",
        NamedType named => _model.Schemas[named.SchemaName] switch
        {
            StringSchema { Kind: ScalarKind.DateTime } => $"{value}.toUtc().toIso8601String()",
            StringSchema => value,
            _ => $"{value}.value",
        },
        _ => $"{value}.toString()",
    };

    /// <summary>A field or parameter name, with the suffix <c>Value</c> when the language reserves it.</summary>
    private static string SafeName(string name) => TakenNames.Contains(name) ? name + "Value" : name;

    /// <summary>A query parameter by its wire name; a header by the header rule of spec 0015.</summary>
    private static string FieldWireName(ParameterRecord parameter) =>
        parameter.Location == ParameterLocation.Header ? Naming.HeaderName(parameter.Name) : parameter.Name;

    private static string Bool(bool value) => value ? "true" : "false";

    private static CallFieldView Field(string name, string value) => new(name, value, false, []);

    private void Problem(string pointer, string message) => _problems.Add(new ContractProblem(_openApiFile, pointer, message));

    /// <summary>The model and enum names one file uses, by the file that declares them.</summary>
    private sealed class UsedNames
    {
        public HashSet<string> Own { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Base { get; } = new(StringComparer.Ordinal);
    }

    // ---- views (the templates read these) ----

    internal sealed record EnumMemberView(string Name, string Literal);

    internal sealed record FieldView(
        IReadOnlyList<string> Doc,
        string Name,
        string Type,
        bool Required,
        string Read,
        string Wire,
        string Entry,
        string Equal,
        string Hash);

    internal sealed record DeclarationView(
        string Name,
        string SortKey,
        bool IsEnum,
        IReadOnlyList<string> Doc,
        string Generic,
        IReadOnlyList<FieldView> Fields,
        bool HasFields,
        string FromJsonParams,
        bool ToJson,
        IReadOnlyList<EnumMemberView> Members);

    internal sealed record ModelsView(IReadOnlyList<IReadOnlyList<string>> ImportBlocks, bool IgnoreNullAware, IReadOnlyList<DeclarationView> Declarations);

    internal sealed record CodeView(IReadOnlyList<string> Doc, string Name, string Literal);

    internal sealed record ErrorsView(bool Empty, IReadOnlyList<CodeView> Codes);

    internal sealed record MemberView(string Name, string Type);

    internal sealed record EntryView(
        IReadOnlyList<IReadOnlyList<string>> ImportBlocks,
        IReadOnlyList<string> Exports,
        string Surface,
        string TypeName,
        bool Empty,
        bool Single,
        IReadOnlyList<MemberView> Members)
    {
        public MemberView? First => Members.Count > 0 ? Members[0] : null;
    }

    internal sealed record CheckView(string Condition, string Message);

    internal sealed record CallFieldView(string Name, string Value, bool HasEntries, IReadOnlyList<string> Entries, string Close = "}");

    internal sealed record MethodView(
        IReadOnlyList<string> Doc,
        string Name,
        string Returns,
        bool Inline,
        string InlineParams,
        string Open,
        IReadOnlyList<string> Lines,
        string Close,
        bool IsWalker,
        string WalkCall,
        IReadOnlyList<CheckView> Checks,
        IReadOnlyList<CallFieldView> Call,
        bool HasAnswer,
        string Answer,
        bool NoAnswer);

    internal sealed record ClassView(
        IReadOnlyList<string> Doc,
        string Name,
        string Extends,
        string Parameter,
        bool OneInitializer,
        IReadOnlyList<string> Initializers,
        bool HasDryRun,
        string DryRunType,
        bool OverrideDryRun,
        IReadOnlyList<MethodView> Methods);

    internal sealed record ServiceView(IReadOnlyList<IReadOnlyList<string>> ImportBlocks, bool IgnoreNullAware, IReadOnlyList<ClassView> Classes);
}
