using Microsoft.AspNetCore.Http;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>What an endpoint decided before stage 9 reads its body: a refusal, or the budget and the time the body gets.</summary>
public sealed class BodyAdmission
{
    private BodyAdmission(IResult? refusal, IBodyReservation? reservation, TimeSpan? timeout, IResult? noRoom) =>
        (Refusal, Reservation, Timeout, NoRoom) = (refusal, reservation, timeout, noRoom);

    /// <summary>The answer to a request refused before its body is read.</summary>
    public IResult? Refusal { get; }

    /// <summary>Where the body's bytes are taken from as they arrive; stage 9 gives them back when the request ends.</summary>
    public IBodyReservation? Reservation { get; }

    /// <summary>How long the whole body may take.</summary>
    public TimeSpan? Timeout { get; }

    /// <summary>The answer when the budget has no room for the body.</summary>
    public IResult? NoRoom { get; }

    /// <summary>Refuses the request with <paramref name="answer"/>; its body is not read.</summary>
    public static BodyAdmission Refuse(IResult answer) => new(answer, null, null, null);

    /// <summary>Reads the body within <paramref name="timeout"/> from <paramref name="reservation"/>, or answers <paramref name="noRoom"/>.</summary>
    public static BodyAdmission Admit(IBodyReservation reservation, TimeSpan timeout, IResult noRoom) => new(null, reservation, timeout, noRoom);
}

/// <summary>Marks a JSON endpoint that decides, before its body is read, whether and how stage 9 reads it (spec 0062, AC-9).</summary>
public sealed class BodyAdmissionMetadata(Func<HttpContext, Task<BodyAdmission>> admit)
{
    /// <summary>The decision for one request.</summary>
    public Func<HttpContext, Task<BodyAdmission>> Admit { get; } = admit;
}
