using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// Whose data key protects a secret: the instance, or one project (spec 0009, "Keys and formats"). Each scope has its
/// own data key, and a value protected under one scope never opens under another. <c>default(SecretScope)</c> is
/// invalid, and every protector call refuses it, so a forgotten scope never lands in the wrong one.
/// </summary>
public readonly record struct SecretScope
{
    private readonly ScopeKind _kind;
    private readonly ProjectId _project;

    private SecretScope(ScopeKind kind, ProjectId project)
    {
        _kind = kind;
        _project = project;
    }

    private enum ScopeKind
    {
        Invalid,
        Instance,
        Project,
    }

    /// <summary>The instance scope, for secrets that belong to no project (SMTP, the console's own keys).</summary>
    public static SecretScope Instance { get; } = new(ScopeKind.Instance, default);

    /// <summary>The scope of one project.</summary>
    public static SecretScope ForProject(ProjectId projectId)
    {
        if (projectId.Value == Guid.Empty)
        {
            throw new ArgumentException("A project scope needs a project ID.", nameof(projectId));
        }

        return new SecretScope(ScopeKind.Project, projectId);
    }

    /// <summary>Whether this is the instance scope.</summary>
    public bool IsInstance => _kind == ScopeKind.Instance;

    /// <summary>The project, for a project scope; else <see langword="null"/>.</summary>
    public ProjectId? ProjectId => _kind == ScopeKind.Project ? _project : null;

    internal bool IsValid => _kind != ScopeKind.Invalid;

    /// <summary><c>instance</c>, or <c>project/</c> and the project's UUID in lowercase <c>D</c> format: the bytes bound into every value.</summary>
    internal string Text => _kind switch
    {
        ScopeKind.Instance => "instance",
        ScopeKind.Project => "project/" + _project.Value.ToString("D"),
        _ => throw new ArgumentException("The secret scope is not set. Use SecretScope.Instance or SecretScope.ForProject."),
    };

    /// <summary>The name used in audit rows and metrics: <c>instance</c> or <c>project</c>.</summary>
    internal string KindName => _kind == ScopeKind.Project ? "project" : "instance";

    internal static SecretScope FromProjectColumn(Guid? projectId) =>
        projectId is { } id ? ForProject(Wire.Ids.ProjectId.From(id)) : Instance;

    /// <summary>The text form, or <c>invalid</c>. Never secret.</summary>
    public override string ToString() => IsValid ? Text : "invalid";
}
