using System.Text.RegularExpressions;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The contract's pattern for an actor ID (spec 0007) takes the ID of every caller an event can name.</summary>
public sealed class ActorIdPatternTests
{
    public static TheoryData<ActorType> WithAnId => [.. Enum.GetValues<ActorType>().Where(t => t is not (ActorType.System or ActorType.Anonymous))];

    [Theory]
    [MemberData(nameof(WithAnId))]
    public void The_pattern_takes_the_id_of_every_kind_of_actor(ActorType type) =>
        Assert.Matches(new Regex(WireSchemaRules.ActorIdPattern), EventActor.From(type, Guid.CreateVersion7()).Id!);

    [Fact]
    public void The_pattern_refuses_an_id_that_names_no_actor() =>
        Assert.DoesNotMatch(new Regex(WireSchemaRules.ActorIdPattern), ProjectId.New().ToString());
}
