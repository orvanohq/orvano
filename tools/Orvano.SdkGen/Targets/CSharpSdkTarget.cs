using System.Globalization;
using System.Text;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Model;
using Orvano.SdkGen.Output;

namespace Orvano.SdkGen.Targets;

/// <summary>
/// The <c>cs-server</c> target (spec 0073): casts the merged client and server model into C# and renders
/// <c>Templates/cs</c>: <c>Models.g.cs</c>, <c>Errors.g.cs</c>, <c>Json.g.cs</c>, <c>ServerServices.g.cs</c> and one
/// <c>Services/&lt;Group&gt;Service.g.cs</c> per group. Naming and escaping live here; the templates only lay out.
/// </summary>
internal sealed class CSharpSdkTarget
{
    /// <summary>C# keywords: a parameter named like one gets an <c>@</c>.</summary>
    public static readonly IReadOnlySet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue",
        "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while",
    };

    /// <summary>The public and internal type names of the hand written C# seam; a model may not take one.</summary>
    public static readonly IReadOnlySet<string> SeamTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ApiAnswer", "ApiCall", "DryRunResult", "HttpTransport", "IOrvanoEnumValue", "IOrvanoPresence", "ITransport", "OrvanoApiException",
        "OrvanoColumn", "OrvanoCompareColumn", "OrvanoDb", "OrvanoEnumConverter", "OrvanoEqColumn", "OrvanoErrorCodes", "OrvanoException",
        "OrvanoFieldError", "OrvanoFilter", "OrvanoForm", "OrvanoJson", "OrvanoNetworkException", "OrvanoQuery", "OrvanoRelation",
        "OrvanoResponseException", "OrvanoRowHiddenException", "OrvanoSdkJson", "OrvanoSdkJsonContext", "OrvanoServer",
        "OrvanoServerOptions", "OrvanoTable", "OrvanoTextColumn", "OrvanoUpload", "Page", "Pages", "ProjectScope", "RowInsert",
        "RowJson", "RowQuery", "RowUpdate", "ServerServices", "TableQuery", "TransportSeams", "Validation", "FilterEncoding",
        "OrvanoFileLink", "IOrvanoValue",

        // The outside names the generated code writes unqualified (spec 0073, AC-2): a model of the same name would hide them.
        "Action", "ArgumentNullException", "Array", "Attribute", "Boolean", "Byte", "CancellationToken", "Collections", "DateTimeOffset",
        "Dictionary", "Double", "Enum", "Exception", "Func", "Generic", "HttpMethod", "IAsyncEnumerable", "IReadOnlyList", "Int32",
        "Int64", "Json", "JsonConverter", "JsonConverterAttribute", "JsonIgnore", "JsonIgnoreAttribute", "JsonIgnoreCondition",
        "JsonNode", "JsonObject", "JsonPropertyName", "JsonPropertyNameAttribute", "JsonSerializable", "JsonSerializableAttribute",
        "JsonSerializerContext", "JsonSerializerOptions", "JsonTypeInfo", "KeyValuePair", "List", "Nullable", "Object", "String",
        "System", "Task", "Text", "Threading", "Type", "Uri",
    };

    /// <summary>Members every record already has: a property named like one gets the suffix <c>Value</c>.</summary>
    private static readonly HashSet<string> RecordMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "EqualityContract", "Equals", "GetHashCode", "ToString", "GetType", "Deconstruct", "PrintMembers", "MemberwiseClone", "Finalize",
    };

    /// <summary>Members of <c>OrvanoServer</c> a group property may not take.</summary>
    private static readonly HashSet<string> ServerMembers = new HashSet<string>(StringComparer.Ordinal)
    {
        "Db", "Url", "Project", "Dispose", "Equals", "GetHashCode", "ToString", "GetType",
    };

    /// <summary>Parameter names the generated methods use themselves.</summary>
    private static readonly HashSet<string> OwnParameters = new HashSet<string>(StringComparer.Ordinal)
    {
        "body", "idempotencyKey", "cancellationToken", "answer", "pageCursor", "pageToken",
    };

    private readonly TargetModel _model;
    private readonly bool _fixture;
    private readonly string _openApiFile;
    private readonly List<ContractProblem> _problems = [];

    private CSharpSdkTarget(TargetModel model, bool fixture, string openApiFile)
    {
        _model = model;
        _fixture = fixture;
        _openApiFile = openApiFile;
    }

    /// <summary>The namespace of the real and the fixture output.</summary>
    public static string Namespace(bool fixture) => fixture ? "Orvano.Sdk.Tests.Fixture" : "Orvano.Sdk";

    /// <summary>Renders the target into its file set, or answers the problems it found.</summary>
    public static (FileSet Files, IReadOnlyList<ContractProblem> Problems) Render(TargetModel model, bool fixture, string openApiFile)
    {
        var target = new CSharpSdkTarget(model, fixture, openApiFile);
        var files = target.RenderAll();
        return (files, target._problems);
    }

    private IReadOnlyList<string> Models => _model.Models;

    private FileSet RenderAll()
    {
        var files = new FileSet(_model.Spec.OwnedFolder(_fixture));
        CheckTypeNames();
        files.Add("Models.g.cs", RenderModels());
        files.Add("Errors.g.cs", RenderErrors());
        files.Add("Json.g.cs", RenderJson());
        var groups = Groups();
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (group, operations) in groups)
        {
            // Two groups with one service name are a model problem already; write the first only.
            var path = $"Services/{Naming.Pascal(group)}Service.g.cs";
            if (written.Add(path))
            {
                files.Add(path, RenderService(group, operations));
            }
        }

        files.Add("ServerServices.g.cs", RenderServerServices(groups));
        return files;
    }

    /// <summary>Every group with its client and server operations merged, in the order the groups first appear.</summary>
    private List<(string Group, List<OperationRecord> Operations)> Groups() =>
        [.. _model.BaseServices.Concat(_model.Services)
            .SelectMany(s => s.Operations)
            .OrderBy(o => o.Position)
            .GroupBy(o => o.Group, StringComparer.Ordinal)
            .Select(g => (g.Key, g.ToList()))];

    private bool IsJsonModel(string schema) =>
        schema != ContractReader.DryRunResultSchema && !FormSchemas.Contains(schema) && _model.Schemas[schema] is ObjectSchema or EnumSchema;

    private HashSet<string>? _formSchemas;

    private HashSet<string> FormSchemas => _formSchemas ??= [.. _model.BaseServices.Concat(_model.Services)
        .SelectMany(s => s.Operations)
        .Where(o => o.BodyKind == BodyKind.Form && o.BodySchema is not null)
        .Select(o => o.BodySchema!)];

    // ---- names ----

    private void CheckTypeNames()
    {
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, operations) in Groups())
        {
            var pascal = Naming.Pascal(group);
            taken.TryAdd(pascal + "Service", $"the service of the group {group}");
            if (operations.Any(o => o.DryRun))
            {
                taken.TryAdd(pascal + "DryRun", $"the dry run view of the group {group}");
            }

            if (ServerMembers.Contains(pascal))
            {
                Problem(operations[0].Pointer + "/x-orvano-sdk/group", $"The group {group} gives the property {pascal}, which OrvanoServer already has.");
            }
        }

        foreach (var schema in Models)
        {
            var name = Naming.ModelName(schema);
            var pointer = ContractReader.Pointer("/components/schemas", schema);
            if (schema == ContractReader.DryRunResultSchema)
            {
                continue;
            }

            if (SeamTypes.Contains(name))
            {
                Problem(pointer, $"The schema {schema} gives the C# type {name}, which the seam already has.");
            }
            else if (taken.TryGetValue(name, out var other))
            {
                Problem(pointer, $"The schema {schema} gives the C# type {name}, which is also {other}.");
            }
            else
            {
                taken.Add(name, $"the schema {schema}");
            }
        }
    }

    /// <summary>A PascalCase name from the ASCII letter and digit runs of a value: <c>image/png</c> gives <c>ImagePng</c>.</summary>
    public static string PascalRuns(string value)
    {
        var builder = new StringBuilder();
        var start = true;
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(start ? char.ToUpperInvariant(c) : c);
                start = false;
            }
            else
            {
                start = true;
            }
        }

        if (builder.Length == 0)
        {
            return "Empty";
        }

        return char.IsAsciiDigit(builder[0]) ? "V" + builder : builder.ToString();
    }

    /// <summary>A parameter name: camelCase, with <c>@</c> before a keyword.</summary>
    private static string ParameterName(string name)
    {
        var camel = Naming.Camel(name);
        return Keywords.Contains(camel) ? "@" + camel : camel;
    }

    // ---- types ----

    /// <summary>The C# type of a contract type; <paramref name="nullable"/> adds <c>?</c>.</summary>
    private string Type(TypeRef type, bool nullable)
    {
        switch (type)
        {
            case NullableType inner:
                return Type(inner.Inner, true);
            case ScalarType scalar:
                return scalar.Kind switch
                {
                    ScalarKind.DateTime => "DateTimeOffset",
                    ScalarKind.Integer => "long",
                    ScalarKind.Number => "double",
                    ScalarKind.Boolean => "bool",
                    _ => "string",
                } + (nullable ? "?" : "");
            case UnknownType:
                return "JsonNode?";
            case BinaryType:
                return "OrvanoUpload" + (nullable ? "?" : "");
            case InlineEnumType:
                return "string" + (nullable ? "?" : "");
            case ArrayType array:
                return $"IReadOnlyList<{Type(array.Item, false)}>" + (nullable ? "?" : "");
            case NamedType named:
                var schema = _model.Schemas[named.SchemaName];
                var name = schema switch
                {
                    MapSchema => "JsonObject",
                    StringSchema => "string",
                    _ => Naming.ModelName(named.SchemaName),
                };
                return name + (nullable ? "?" : "");
            default:
                throw new InvalidOperationException($"Unknown type {type}.");
        }
    }

    private bool IsEnum(TypeRef type) =>
        (type is NullableType n ? n.Inner : type) is NamedType named && _model.Schemas[named.SchemaName] is EnumSchema;

    // ---- Models.g.cs ----

    private string RenderModels()
    {
        var blocks = new List<IReadOnlyList<string>>();
        foreach (var schema in Models)
        {
            var record = _model.Schemas[schema];
            switch (record)
            {
                case ObjectSchema obj when schema == ContractReader.DryRunResultSchema:
                    blocks.Add(DryRunResult(obj));
                    break;
                case ObjectSchema obj:
                    blocks.Add(ObjectModel(obj));
                    break;
                case EnumSchema e:
                    blocks.Add(EnumModel(e));
                    break;
            }
        }

        return TemplateRenderer.Render("cs/models", new FileView(Namespace(_fixture), blocks));
    }

    private sealed record PropertyPlan(PropertyRecord Source, string Name, string Type, bool Tracked, int Bit);

    private List<PropertyPlan> Properties(ObjectSchema obj)
    {
        var model = Naming.ModelName(obj.Name);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var plans = new List<PropertyPlan>();
        var bit = 0;
        foreach (var property in obj.Properties)
        {
            var name = Naming.Pascal(property.WireName);
            if (name == model || RecordMembers.Contains(name))
            {
                name += "Value";
            }

            var pointer = ContractReader.Pointer("/components/schemas", obj.Name) + "/properties/" + property.WireName;
            if (!Naming.IsIdentifier(name) || char.IsAsciiDigit(name[0]))
            {
                Problem(pointer, $"The property {property.WireName} of {obj.Name} gives no C# name.");
                continue;
            }

            if (!names.TryAdd(name, property.WireName))
            {
                Problem(pointer, $"The properties {names[name]} and {property.WireName} of {obj.Name} both give the C# property {name}.");
                continue;
            }

            var nullableType = property.Type is NullableType;
            var tracked = !property.Required && nullableType;
            var optional = !property.Required || nullableType;
            plans.Add(new PropertyPlan(property, name, Type(property.Type, optional), tracked, tracked ? bit++ : -1));
        }

        if (bit > 64)
        {
            Problem(ContractReader.Pointer("/components/schemas", obj.Name), $"{obj.Name} has more than 64 optional nullable properties.");
        }

        return plans;
    }

    private List<string> ObjectModel(ObjectSchema obj)
    {
        var model = Naming.ModelName(obj.Name);
        var plans = Properties(obj);
        var tracked = plans.Where(p => p.Tracked).ToList();
        var lines = new List<string>();
        lines.AddRange(Doc(obj.Description, $"The <c>{Xml(obj.Name)}</c> schema."));
        lines.Add($"public sealed record {model}{(tracked.Count > 0 ? " : IOrvanoPresence" : "")}");
        lines.Add("{");
        if (tracked.Count > 0)
        {
            lines.Add("    private readonly ulong _set;");
            foreach (var plan in tracked)
            {
                lines.Add($"    private readonly {plan.Type} _{Naming.Camel(plan.Source.WireName)}{plan.Bit};");
            }

            lines.Add("");
        }

        foreach (var plan in plans)
        {
            lines.AddRange(Doc(plan.Source.Description, $"The <c>{Xml(plan.Source.WireName)}</c> field.").Select(l => "    " + l));
            lines.Add($"    [JsonPropertyName({Literal(plan.Source.WireName)})]");
            if (plan.Source.Required && plan.Source.Type is NullableType or UnknownType)
            {
                lines.Add("    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]");
            }

            var required = plan.Source.Required ? "required " : "";
            if (plan.Tracked)
            {
                var field = $"_{Naming.Camel(plan.Source.WireName)}{plan.Bit}";
                lines.Add($"    public {required}{plan.Type} {plan.Name}");
                lines.Add("    {");
                lines.Add($"        get => {field};");
                lines.Add("        init");
                lines.Add("        {");
                lines.Add($"            {field} = value;");
                lines.Add($"            _set |= 1UL << {plan.Bit};");
                lines.Add("        }");
                lines.Add("    }");
            }
            else
            {
                lines.Add($"    public {required}{plan.Type} {plan.Name} {{ get; init; }}");
            }

            lines.Add("");
        }

        if (tracked.Count > 0)
        {
            lines.Add("    /// <inheritdoc />");
            lines.Add("    bool IOrvanoPresence.IsSet(string wireName) => wireName switch");
            lines.Add("    {");
            foreach (var plan in plans.Where(p => p.Tracked || p.Source.Required))
            {
                lines.Add(plan.Tracked
                    ? $"        {Literal(plan.Source.WireName)} => (_set & (1UL << {plan.Bit})) != 0,"
                    : $"        {Literal(plan.Source.WireName)} => true,");
            }

            lines.Add("        _ => false,");
            lines.Add("    };");
        }

        while (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        lines.Add("}");
        return lines;
    }

    private List<string> DryRunResult(ObjectSchema obj)
    {
        string[] expected = ["dry_run", "status", "result", "effects"];
        var effects = obj.Properties.FirstOrDefault(p => p.WireName == "effects")?.Type as NamedType;
        if (!expected.All(e => obj.Properties.Any(p => p.WireName == e)) || obj.Properties.Count != expected.Length || effects is null)
        {
            Problem(ContractReader.Pointer("/components/schemas", obj.Name), "DryRunResult must have exactly dry_run, status, result and a named effects schema.");
            return [];
        }

        string Describe(string wire, string fallback) => obj.Properties.First(p => p.WireName == wire).Description ?? fallback;
        var lines = new List<string>();
        lines.AddRange(Doc(obj.Description, "What a change would do: nothing was changed."));
        lines.Add("/// <typeparam name=\"T\">The answer the change would give.</typeparam>");
        lines.Add("public sealed record DryRunResult<T>");
        lines.Add("{");
        lines.AddRange(Doc(Describe("dry_run", "Always true."), "").Select(l => "    " + l));
        lines.Add("    public required bool DryRun { get; init; }");
        lines.Add("");
        lines.AddRange(Doc(Describe("status", "The status the change would answer."), "").Select(l => "    " + l));
        lines.Add("    public required int Status { get; init; }");
        lines.Add("");
        lines.AddRange(Doc(Describe("result", "The answer the change would give."), "").Select(l => "    " + l));
        lines.Add("    public T? Result { get; init; }");
        lines.Add("");
        lines.AddRange(Doc(Describe("effects", "What the change would do."), "").Select(l => "    " + l));
        lines.Add($"    public required {Naming.ModelName(effects.SchemaName)} Effects {{ get; init; }}");
        lines.Add("}");
        return lines;
    }

    private static List<string> EnumModel(EnumSchema e)
    {
        var model = Naming.ModelName(e.Name);
        var lines = new List<string>();
        lines.AddRange(Doc(e.Description, $"A <c>{Xml(e.Name)}</c> value. A value the server adds later still reads."));
        lines.Add("/// <param name=\"Value\">The value on the wire.</param>");
        lines.Add($"[JsonConverter(typeof(OrvanoEnumConverter<{model}>))]");
        lines.Add($"public readonly record struct {model}(string Value) : IOrvanoEnumValue<{model}>");
        lines.Add("{");
        var taken = new HashSet<string>(StringComparer.Ordinal) { "Value", "Known", "From", "ToString", "Equals", "GetHashCode", "GetType", "Deconstruct", "EqualityContract", "PrintMembers", model };
        var members = new List<string>();
        foreach (var value in e.Values)
        {
            var name = PascalRuns(value);
            var candidate = name;
            for (var i = 2; !taken.Add(candidate); i++)
            {
                candidate = name + i.ToString(CultureInfo.InvariantCulture);
            }

            members.Add(candidate);
            lines.Add($"    /// <summary>The value <c>{Xml(value)}</c>.</summary>");
            lines.Add($"    public static {model} {candidate} {{ get; }} = new({Literal(value)});");
            lines.Add("");
        }

        lines.Add("    /// <summary>Every value the contract named when this SDK was generated.</summary>");
        lines.Add($"    public static IReadOnlyList<{model}> Known {{ get; }} = [{string.Join(", ", members.Select(m => $"{model}.{m}"))}];");
        lines.Add("");
        lines.Add("    /// <summary>Wraps a wire value, known or not.</summary>");
        lines.Add("    /// <param name=\"value\">The value on the wire.</param>");
        lines.Add($"    public static {model} From(string value) => new(value);");
        lines.Add("");
        lines.Add("    /// <summary>The value on the wire.</summary>");
        lines.Add("    public override string ToString() => Value;");
        lines.Add("}");
        return lines;
    }

    // ---- Errors.g.cs ----

    private string RenderErrors()
    {
        var lines = new List<string>();
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var error in _model.ErrorCodes)
        {
            var name = PascalRuns(error.Code);
            if (!taken.TryAdd(name, error.Code))
            {
                Problem("", $"The error codes {taken[name]} and {error.Code} both give the constant {name}.");
                continue;
            }

            lines.Add($"    /// <summary>{Xml(OneLine(error.Title))} ({error.Status.ToString(CultureInfo.InvariantCulture)})</summary>");
            lines.Add($"    public const string {name} = {Literal(error.Code)};");
            lines.Add("");
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return TemplateRenderer.Render("cs/errors", new FileView(Namespace(_fixture), [lines]));
    }

    // ---- Json.g.cs ----

    private string RenderJson()
    {
        var types = Models.Where(IsJsonModel).Select(Naming.ModelName).Order(StringComparer.Ordinal).ToList();
        var effects = Models.Contains(ContractReader.DryRunResultSchema) && _model.Schemas[ContractReader.DryRunResultSchema] is ObjectSchema dry
            && dry.Properties.FirstOrDefault(p => p.WireName == "effects")?.Type is NamedType effectsType
            ? Naming.ModelName(effectsType.SchemaName)
            : null;
        return TemplateRenderer.Render("cs/json", new JsonView(Namespace(_fixture), types, effects is not null, effects ?? ""));
    }

    // ---- Services/<Group>Service.g.cs ----

    private string RenderService(string group, List<OperationRecord> operations)
    {
        var pascal = Naming.Pascal(group);
        var methods = new List<IReadOnlyList<string>>();
        var dryRuns = new List<IReadOnlyList<string>>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            var method = Naming.Pascal(operation.Method) + "Async";
            Claim(names, method, operation);
            methods.Add(Method(operation, dryRun: false));
            if (operation.Cursor)
            {
                Claim(names, Naming.Pascal(operation.Method) + "AllAsync", operation);
                methods.Add(Walker(operation));
            }

            if (operation.DryRun)
            {
                dryRuns.Add(Method(operation, dryRun: true));
            }
        }

        return TemplateRenderer.Render("cs/service", new ServiceView(
            Namespace(_fixture), group, pascal + "Service", pascal + "DryRun", dryRuns.Count > 0, methods, dryRuns));

        void Claim(Dictionary<string, string> taken, string name, OperationRecord operation)
        {
            if (name is "DryRun" or "Equals" or "GetHashCode" or "ToString" or "GetType" || !taken.TryAdd(name, operation.Id))
            {
                Problem(operation.Pointer + "/x-orvano-sdk/method", $"The method {name} of {operation.Id} is taken in {pascal}Service.");
            }
        }
    }

    private sealed record Parameter(string Name, string Declaration, string Doc, bool Optional, ParameterRecord? Source, bool NullCheck = false);

    /// <summary>The parameters in C# order: path, required body, required query and headers, the rest optional.</summary>
    private List<Parameter> Parameters(OperationRecord operation, bool dryRun, bool walker)
    {
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = new List<Parameter>();
        foreach (var (text, isParameter) in CodeText.PathParts(operation.Path))
        {
            if (!isParameter)
            {
                continue;
            }

            var source = operation.PathParameters.First(p => p.Name == text);
            path.Add(Param(source, ParameterName(source.Name), required: true) with { NullCheck = true });
        }

        var body = new List<Parameter>();
        var optionalBody = new List<Parameter>();
        if (operation.BodySchema is { } bodySchema)
        {
            var type = SchemaType(bodySchema);
            if (BodyRequiresNothing(bodySchema))
            {
                optionalBody.Add(new Parameter("body", $"{type}? body = null", "The request body; leave it out to send no field.", true, null));
            }
            else
            {
                body.Add(new Parameter("body", $"{type} body", "The request body.", false, null, NullCheck: true));
            }
        }

        var others = operation.OtherParameters.Where(p => !(walker && p.Name == "cursor")).ToList();
        var required = others.Where(p => p.Required).Select(p => Param(p, OtherName(p), required: true)).ToList();
        var optional = others.Where(p => !p.Required).Select(p => Param(p, OtherName(p), required: false)).ToList();

        var all = new List<Parameter>([.. path, .. body, .. required, .. optionalBody, .. optional]);
        if (operation.IdempotencyKey && !dryRun && !walker)
        {
            all.Add(new Parameter("idempotencyKey", "string? idempotencyKey = null", "Your idempotency key; the SDK makes one when you leave it out, the same for every retry.", true, null));
        }

        all.Add(new Parameter("cancellationToken", "CancellationToken cancellationToken = default", "Cancels the call.", true, null));
        foreach (var parameter in all)
        {
            var bare = parameter.Name.TrimStart('@');
            var own = parameter.Source is null;
            if ((!own && OwnParameters.Contains(bare)) || !taken.TryAdd(bare, parameter.Source?.Name ?? parameter.Name))
            {
                Problem(parameter.Source?.Pointer ?? operation.Pointer, $"The parameter {bare} of {operation.Id} is named twice.");
            }
        }

        return all;

        Parameter Param(ParameterRecord source, string name, bool required)
        {
            var type = Type(source.Type, !required);
            var declaration = required ? $"{type} {name}" : $"{type} {name} = null";
            return new Parameter(name, declaration, OneLine(source.Description) is { Length: > 0 } d ? d : $"The <c>{Xml(source.Name)}</c> parameter.", !required, source,
                required && !IsValueType(source.Type));
        }

        static string OtherName(ParameterRecord p) =>
            ParameterName(p.Location == ParameterLocation.Header ? Naming.HeaderName(p.Name) : p.Name);
    }

    private bool BodyRequiresNothing(string schema) =>
        _model.Schemas.TryGetValue(schema, out var s) && s is ObjectSchema o && !o.Properties.Any(p => p.Required);

    private List<string> Method(OperationRecord operation, bool dryRun)
    {
        var parameters = Parameters(operation, dryRun, walker: false);
        var answer = dryRun
            ? $"DryRunResult<{DryRunAnswer(operation)}>"
            : Answer(operation);
        var lines = new List<string>();
        lines.AddRange(MethodDoc(operation, parameters, dryRun ? ["A dry run: nothing is changed."] : null));
        var returns = answer is null ? "Task" : $"Task<{answer}>";
        lines.Add($"public async {returns} {Naming.Pascal(operation.Method)}Async({string.Join(", ", parameters.Select(p => p.Declaration))})");
        lines.Add("{");
        foreach (var parameter in parameters.Where(p => p.NullCheck))
        {
            lines.Add($"    ArgumentNullException.ThrowIfNull({parameter.Name});");
        }

        lines.Add("    var answer = await _transport.SendAsync(");
        lines.Add($"        new ApiCall({Literal(operation.Id)}, HttpMethod.{HttpMethodName(operation.HttpMethod)}, {PathExpression(operation, parameters)})");
        lines.Add("        {");
        var query = parameters.Where(p => p.Source is { Location: ParameterLocation.Query }).ToList();
        if (query.Count > 0)
        {
            lines.Add($"            Query = OrvanoQuery.Of({string.Join(", ", query.Select(p => $"({Literal(p.Source!.Name)}, OrvanoQuery.Format({p.Name}))"))}),");
        }

        var headers = parameters.Where(p => p.Source is { Location: ParameterLocation.Header }).ToList();
        if (headers.Count > 0)
        {
            lines.Add($"            Headers = OrvanoQuery.Of({string.Join(", ", headers.Select(p => $"({Literal(p.Source!.Name)}, OrvanoQuery.Format({p.Name}))"))}),");
        }

        if (operation.BodySchema is { } bodySchema)
        {
            var body = BodyRequiresNothing(bodySchema) ? $"(body ?? new {SchemaType(bodySchema)}())" : "body";
            if (operation.BodyKind == BodyKind.Form)
            {
                lines.Add($"            Form = {FormExpression((ObjectSchema)_model.Schemas[bodySchema], body)},");
            }
            else
            {
                lines.Add($"            Body = OrvanoSdkJson.Encode({(body.StartsWith('(') ? body[1..^1] : body)}),");
            }
        }

        lines.Add($"            Authenticated = {Bool(operation.Authenticated)},");
        lines.Add($"            ProjectScope = ProjectScope.{operation.ProjectScope},");
        lines.Add($"            Idempotent = {Bool(operation.IdempotencyKey && !dryRun)},");
        if (operation.IdempotencyKey && !dryRun)
        {
            lines.Add("            IdempotencyKey = idempotencyKey,");
        }

        lines.Add($"            DryRun = {Bool(dryRun)},");
        lines.Add($"            SecretResponse = {Bool(operation.SecretResponse)},");
        if (operation.Response.Kind == ResponseKind.Binary && !dryRun)
        {
            lines.Add("            BinaryAnswer = true,");
        }

        lines.Add("        },");
        lines.Add("        cancellationToken).ConfigureAwait(false);");
        if (dryRun)
        {
            lines.Add(DryRunAnswer(operation) == "JsonNode?"
                ? "    return OrvanoSdkJson.DecodeDryRunNode(answer);"
                : $"    return OrvanoSdkJson.DecodeDryRun<{DryRunAnswer(operation)}>(answer);");
        }
        else
        {
            switch (operation.Response.Kind)
            {
                case ResponseKind.Model:
                    lines.Add($"    return OrvanoSdkJson.Decode<{answer}>(answer);");
                    break;
                case ResponseKind.Page:
                    lines.Add($"    return OrvanoSdkJson.DecodePage<{SchemaType(operation.Response.SchemaName!)}>(answer);");
                    break;
                case ResponseKind.Unknown:
                    lines.Add("    return OrvanoJson.DecodeNode(answer);");
                    break;
                case ResponseKind.Binary:
                    lines.Add("    return answer.Body;");
                    break;
                default:
                    lines.Add("    _ = answer;");
                    break;
            }
        }

        lines.Add("}");
        return lines;
    }

    private List<string> Walker(OperationRecord operation)
    {
        var parameters = Parameters(operation, dryRun: false, walker: true);
        var item = SchemaType(operation.Response.SchemaName!);
        var method = Naming.Pascal(operation.Method);
        var passed = parameters.Where(p => p.Name != "cancellationToken").Select(p => $"{p.Name}: {p.Name}").ToList();
        passed.Add("cursor: pageCursor");
        passed.Add("cancellationToken: pageToken");
        var lines = new List<string>();
        lines.AddRange(Doc(null, $"Every item of <see cref=\"{method}Async\"/>, page after page."));
        foreach (var parameter in parameters)
        {
            lines.Add($"/// <param name=\"{parameter.Name.TrimStart('@')}\">{parameter.Doc}</param>");
        }

        lines.Add($"public IAsyncEnumerable<{item}> {method}AllAsync({string.Join(", ", parameters.Select(p => p.Declaration))}) =>");
        lines.Add($"    Pages.WalkAsync((pageCursor, pageToken) => {method}Async({string.Join(", ", passed)}), null, cancellationToken);");
        return lines;
    }

    private string? Answer(OperationRecord operation) => operation.Response.Kind switch
    {
        ResponseKind.Model => SchemaType(operation.Response.SchemaName!),
        ResponseKind.Page => $"Page<{SchemaType(operation.Response.SchemaName!)}>",
        ResponseKind.Unknown => "JsonNode?",
        ResponseKind.Binary => "byte[]",
        _ => null,
    };

    private string DryRunAnswer(OperationRecord operation) => operation.Response.Kind == ResponseKind.Model
        ? SchemaType(operation.Response.SchemaName!)
        : "JsonNode?";

    /// <summary>The C# type of a named schema: a map schema is a <c>JsonObject</c>.</summary>
    private string SchemaType(string schema) => _model.Schemas[schema] is MapSchema ? "JsonObject" : Naming.ModelName(schema);

    /// <summary>Whether a contract type is a C# value type, which needs no null check.</summary>
    private bool IsValueType(TypeRef type) => type switch
    {
        ScalarType scalar => scalar.Kind is ScalarKind.DateTime or ScalarKind.Integer or ScalarKind.Number or ScalarKind.Boolean,
        NamedType named => _model.Schemas[named.SchemaName] is EnumSchema,
        _ => false,
    };

    private string FormExpression(ObjectSchema form, string body)
    {
        var parts = new StringBuilder("new OrvanoForm()");
        var plans = Properties(form);
        foreach (var plan in plans)
        {
            var access = $"{body}.{plan.Name}";
            var wire = Literal(plan.Source.WireName);
            var type = plan.Source.Type is NullableType n ? n.Inner : plan.Source.Type;
            var nullable = plan.Type.EndsWith('?');
            parts.Append(type switch
            {
                BinaryType => $".File({wire}, {access})",
                NamedType named when _model.Schemas[named.SchemaName] is ObjectSchema or MapSchema =>
                    $".Json({wire}, {access} is null ? null : OrvanoSdkJson.Encode({access}))",
                NamedType named when _model.Schemas[named.SchemaName] is EnumSchema =>
                    $".Text({wire}, {access}{(nullable ? "?" : "")}.Value)",
                _ => $".Text({wire}, OrvanoQuery.Format({access}))",
            });
        }

        return parts.ToString();
    }

    private static string HttpMethodName(string method) => method.ToUpperInvariant() switch
    {
        "GET" => "Get",
        "POST" => "Post",
        "PUT" => "Put",
        "PATCH" => "Patch",
        "DELETE" => "Delete",
        "HEAD" => "Head",
        _ => throw new InvalidOperationException($"No HttpMethod for {method}."),
    };

    private static string PathExpression(OperationRecord operation, List<Parameter> parameters)
    {
        var parts = CodeText.PathParts(operation.Path);
        if (parts.All(p => !p.IsParameter))
        {
            return Literal(operation.Path);
        }

        var text = new StringBuilder("$\"");
        foreach (var (part, isParameter) in parts)
        {
            if (isParameter)
            {
                var name = parameters.First(p => p.Source?.Name == part && p.Source.Location == ParameterLocation.Path).Name;
                text.Append("{Uri.EscapeDataString(").Append(name).Append(")}");
            }
            else
            {
                text.Append(Literal(part)[1..^1].Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
            }
        }

        return text.Append('"').ToString();
    }

    private static List<string> MethodDoc(OperationRecord operation, List<Parameter> parameters, IEnumerable<string>? extra)
    {
        var lines = CodeText.OperationDoc(operation, extra);
        var result = new List<string> { "/// <summary>" };
        result.AddRange(lines.Select(l => l.Length == 0 ? "/// <para/>" : "/// " + Xml(l)));
        result.Add("/// </summary>");
        foreach (var parameter in parameters)
        {
            result.Add($"/// <param name=\"{parameter.Name.TrimStart('@')}\">{parameter.Doc}</param>");
        }

        return result;
    }

    // ---- ServerServices.g.cs ----

    private string RenderServerServices(List<(string Group, List<OperationRecord> Operations)> groups)
    {
        var members = groups.Select(g => new MemberView(g.Group, Naming.Pascal(g.Group), Naming.Pascal(g.Group) + "Service")).ToList();
        return TemplateRenderer.Render("cs/services", new ServicesView(Namespace(_fixture), members));
    }

    // ---- text ----

    private static IEnumerable<string> Doc(string? description, string fallback)
    {
        var lines = CodeText.Lines(description);
        if (lines.Count == 0)
        {
            lines = fallback.Length == 0 ? [] : [fallback];
            return lines.Count == 0 ? [] : ["/// <summary>" + lines[0] + "</summary>"];
        }

        if (lines.Count == 1)
        {
            return ["/// <summary>" + Xml(lines[0]) + "</summary>"];
        }

        return ["/// <summary>", .. lines.Select(l => l.Length == 0 ? "/// <para/>" : "/// " + Xml(l)), "/// </summary>"];
    }

    /// <summary>Text inside an XML doc comment.</summary>
    public static string Xml(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static string OneLine(string? text) => Cli.CSharpCliTarget.OneLine(text);

    /// <summary>A C# string literal (spec 0073): quotes, backslashes and every control or non ASCII character escaped.</summary>
    public static string Literal(string text) => Cli.CSharpCliTarget.Literal(text);

    private static string Bool(bool value) => value ? "true" : "false";

    private void Problem(string pointer, string message) => _problems.Add(new ContractProblem(_openApiFile, pointer, message));

    // ---- views (the templates read these) ----

    internal sealed record FileView(string Namespace, IReadOnlyList<IReadOnlyList<string>> Blocks);

    internal sealed record JsonView(string Namespace, IReadOnlyList<string> Types, bool HasDryRun, string Effects);

    internal sealed record ServiceView(
        string Namespace,
        string Group,
        string Name,
        string DryRunName,
        bool HasDryRun,
        IReadOnlyList<IReadOnlyList<string>> Methods,
        IReadOnlyList<IReadOnlyList<string>> DryRuns);

    internal sealed record MemberView(string Group, string Name, string Type);

    internal sealed record ServicesView(string Namespace, IReadOnlyList<MemberView> Members);
}
