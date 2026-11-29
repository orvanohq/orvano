using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>Stores an ID as Postgres <c>uuid</c>. Reading the all zero UUID throws, because it is never a valid ID.</summary>
/// <typeparam name="T">The ID type.</typeparam>
public sealed class OrvanoIdValueConverter<T>() : ValueConverter<T, Guid>(id => ToGuid(id), value => FromGuid(value))
    where T : struct, IOrvanoId<T>
{
    private static Guid ToGuid(T id) => OrvanoId.RequireNonEmpty(id.Value, T.Prefix);

    private static T FromGuid(Guid value) => T.From(value);
}

/// <summary>Stores <see cref="ActorType"/> as its lowercase snake_case name.</summary>
public sealed class ActorTypeValueConverter() : ValueConverter<ActorType, string>(type => type.ToName(), name => ActorTypeNames.FromName(name));
