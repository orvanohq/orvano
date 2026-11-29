namespace Orvano.Wire.Ids;

/// <summary>Any Orvano ID: a UUIDv7 with a type prefix. Lets code that does not know the type read the UUID.</summary>
public interface IOrvanoId
{
    /// <summary>The UUID the ID wraps. Stored in Postgres as <c>uuid</c>.</summary>
    Guid Value { get; }
}

/// <summary>One kind of Orvano ID, with its prefix and how it reads in an error message.</summary>
/// <typeparam name="TSelf">The ID type itself.</typeparam>
public interface IOrvanoId<TSelf> : IOrvanoId, ISpanParsable<TSelf>
    where TSelf : struct, IOrvanoId<TSelf>
{
    /// <summary>Three lowercase letters, decided only in the registry in <see cref="OrvanoId.Kinds"/>.</summary>
    static abstract string Prefix { get; }

    /// <summary>What the ID names, such as <c>project</c>.</summary>
    static abstract string Kind { get; }

    /// <summary>The kind with its article, such as <c>a project</c>.</summary>
    static abstract string KindWithArticle { get; }

    /// <summary>Makes a new ID from <see cref="Guid.CreateVersion7()"/>.</summary>
#pragma warning disable CA1716 // Spec 0005 names it New(). Static abstract members cannot be overridden from other languages anyway.
    static abstract TSelf New();
#pragma warning restore CA1716

    /// <summary>Wraps an existing UUID. The all zero UUID is refused.</summary>
    static abstract TSelf From(Guid value);
}
