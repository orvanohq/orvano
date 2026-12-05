using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen.Model;

/// <summary>One group of one target: a service class.</summary>
/// <param name="Group">The hint's group, as it is.</param>
/// <param name="Operations">Its operations in this target, in contract order.</param>
/// <param name="Base">The client service a server service extends, or null.</param>
internal sealed record ServiceModel(string Group, IReadOnlyList<OperationRecord> Operations, ServiceModel? Base)
{
    public bool HasDryRun => Operations.Any(o => o.DryRun);

    /// <summary>Whether the class chain (this class and its base) has a dry run view.</summary>
    public bool ChainHasDryRun => HasDryRun || (Base?.HasDryRun ?? false);
}

/// <summary>The language neutral model of one target (spec 0015, "The pipeline", step 2).</summary>
internal sealed record TargetModel
{
    public required TargetSpec Spec { get; init; }

    /// <summary>The services of this target's own operations, in the order their groups first appear.</summary>
    public required IReadOnlyList<ServiceModel> Services { get; init; }

    /// <summary>For a server target, the services of its base target (the entry file builds them all).</summary>
    public required IReadOnlyList<ServiceModel> BaseServices { get; init; }

    /// <summary>Schema names this target emits, sorted by model name.</summary>
    public required IReadOnlyList<string> Models { get; init; }

    /// <summary>Schema names a server target imports from its base target.</summary>
    public required IReadOnlySet<string> ImportedModels { get; init; }

    /// <summary>Schemas a response reaches (in this target or one that imports its models): their enum fields are open.</summary>
    public required IReadOnlySet<string> ResponseReached { get; init; }

    /// <summary>Schemas reached through the fields of a request body (not the body itself): Dart gives them <c>toJson</c>.</summary>
    public required IReadOnlySet<string> RequestNested { get; init; }

    /// <summary>Schemas reached by any route other than being a top level body: Dart gives exactly these a class.</summary>
    public required IReadOnlySet<string> ClassReached { get; init; }

    /// <summary>The error codes of the target, sorted by code.</summary>
    public required IReadOnlyList<ErrorRecord> ErrorCodes { get; init; }

    /// <summary>Every schema of the contract that was read.</summary>
    public required IReadOnlyDictionary<string, SchemaRecord> Schemas { get; init; }

    /// <summary>This target's own operations, in contract order.</summary>
    public IEnumerable<OperationRecord> Operations => Services.SelectMany(s => s.Operations);
}
