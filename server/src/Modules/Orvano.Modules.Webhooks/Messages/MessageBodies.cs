using System.ComponentModel.DataAnnotations;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Messages;

/// <summary>One message of a webhook's delivery log (spec 0058, AC-9).</summary>
/// <param name="Id">The message; starts with <c>msg_</c>. It is the <c>webhook-id</c> header the receiver saw on every try.</param>
/// <param name="WebhookId">The webhook it is for.</param>
/// <param name="EventId">The event it carries; a test message has its own <c>evt_</c> ID that is in no event log.</param>
/// <param name="EventType">The event's type, or <c>webhook.test</c> for a test.</param>
/// <param name="Test">Whether it is a test event, sent once and never retried.</param>
/// <param name="Status"><c>pending</c>, <c>retrying</c>, <c>succeeded</c>, <c>failed</c> or <c>canceled</c>.</param>
/// <param name="AttemptCount">How many tries it has had, at most 20.</param>
/// <param name="NextAttemptAt">When its next try is due, or null when it is final.</param>
/// <param name="ResponseStatus">The receiver's status code on the latest try, when it answered.</param>
/// <param name="Error">Why the latest try failed or the message was canceled, or null.</param>
/// <param name="DurationMs">How long the latest try took, in milliseconds, or null.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="CompletedAt">When it reached its final state, or null while open.</param>
internal sealed record WebhookMessageBody(
    WebhookMessageId Id,
    WebhookId WebhookId,
    EventId EventId,
    string EventType,
    bool Test,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? ResponseStatus,
    string? Error,
    int? DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt)
{
    public static WebhookMessageBody From(StoredMessage m) => new(
        m.Id, m.EndpointId, m.EventId, m.EventType, m.Test, m.Status, m.AttemptCount, m.NextAttemptAt, m.ResponseStatus, m.Error, m.DurationMs, m.CreatedAt, m.CompletedAt);
}

/// <summary>One header of a try's request or response.</summary>
/// <param name="Name">The header's name, lower case.</param>
/// <param name="Value">Its value; a signature shows as <c>v1,[redacted]</c> and a cookie or credential as <c>[redacted]</c>.</param>
internal sealed record WebhookHeaderBody(string Name, string Value);

/// <summary>One try of a message (spec 0058, AC-6). Never a secret or a usable signature.</summary>
/// <param name="Number">The try's number, from 1.</param>
/// <param name="Trigger"><c>first</c>, <c>retry</c> or <c>replay</c>.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="DurationMs">How long it took, in milliseconds, or null when it never left (a refused address, a missing secret).</param>
/// <param name="Status"><c>succeeded</c> or <c>failed</c>.</param>
/// <param name="ResponseStatus">The receiver's status code, when it answered.</param>
/// <param name="Error">Why it failed, or null.</param>
/// <param name="RequestMethod">Always <c>POST</c>.</param>
/// <param name="RequestUrl">The URL it went to, with any query replaced by <c>?redacted</c>.</param>
/// <param name="RequestHeaders">The headers sent, signatures redacted.</param>
/// <param name="ResponseHeaders">The answer's headers in order (at most 50 and 8 KiB), or null when there was no answer or it was withheld.</param>
/// <param name="ResponseBody">The answer's first 4,096 bytes as text, or null when there was no answer or it was withheld. Show it as plain text, never as HTML.</param>
/// <param name="ResponseTruncated">Whether more of the answer's headers or body was cut.</param>
/// <param name="ResponseWithheld">Whether the answer was withheld because the address was reached only through <c>Webhooks:AllowPrivateRanges</c>.</param>
internal sealed record WebhookAttemptBody(
    int Number,
    string Trigger,
    DateTimeOffset StartedAt,
    int? DurationMs,
    string Status,
    int? ResponseStatus,
    string? Error,
    string RequestMethod,
    string RequestUrl,
    IReadOnlyList<WebhookHeaderBody> RequestHeaders,
    IReadOnlyList<WebhookHeaderBody>? ResponseHeaders,
    string? ResponseBody,
    bool ResponseTruncated,
    bool ResponseWithheld)
{
    public static WebhookAttemptBody From(AttemptRecord a) => new(
        a.Number, a.Trigger, a.StartedAt, a.DurationMs, a.Status, a.ResponseStatus, a.Error, "POST", a.RequestUrl,
        [.. a.RequestHeaders.Select(h => new WebhookHeaderBody(h.Name, h.Value))],
        a.ResponseHeaders is { } headers ? [.. headers.Select(h => new WebhookHeaderBody(h.Name, h.Value))] : null,
        a.ResponseBody, a.ResponseTruncated, a.ResponseWithheld);
}

/// <summary>One message with its body and every try (spec 0058, AC-9).</summary>
/// <param name="Id">The message; starts with <c>msg_</c>.</param>
/// <param name="WebhookId">The webhook it is for.</param>
/// <param name="EventId">The event it carries.</param>
/// <param name="EventType">The event's type, or <c>webhook.test</c>.</param>
/// <param name="Test">Whether it is a test event.</param>
/// <param name="Status"><c>pending</c>, <c>retrying</c>, <c>succeeded</c>, <c>failed</c> or <c>canceled</c>.</param>
/// <param name="AttemptCount">How many tries it has had.</param>
/// <param name="NextAttemptAt">When its next try is due, or null when it is final.</param>
/// <param name="ResponseStatus">The receiver's status code on the latest try.</param>
/// <param name="Error">Why the latest try failed, or null.</param>
/// <param name="DurationMs">How long the latest try took, in milliseconds.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="CompletedAt">When it reached its final state, or null while open.</param>
/// <param name="Body">The exact JSON sent on every try, as a string.</param>
/// <param name="Attempts">Every try, oldest first.</param>
internal sealed record WebhookMessageDetailBody(
    WebhookMessageId Id,
    WebhookId WebhookId,
    EventId EventId,
    string EventType,
    bool Test,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? ResponseStatus,
    string? Error,
    int? DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    string Body,
    IReadOnlyList<WebhookAttemptBody> Attempts)
{
    public static WebhookMessageDetailBody From(StoredMessage m, string body, IReadOnlyList<AttemptRecord> attempts) => new(
        m.Id, m.EndpointId, m.EventId, m.EventType, m.Test, m.Status, m.AttemptCount, m.NextAttemptAt, m.ResponseStatus, m.Error, m.DurationMs,
        m.CreatedAt, m.CompletedAt, body, [.. attempts.Select(WebhookAttemptBody.From)]);
}

/// <summary>Which failed and canceled messages to send again (spec 0058, AC-11).</summary>
internal sealed class RecoverWebhookRequest
{
    /// <summary>The start of the range: messages made at or after this time.</summary>
    [Required]
    public required DateTimeOffset? Since { get; init; }

    /// <summary>The end of the range: messages made before this time. Left out: now.</summary>
    public DateTimeOffset? Until { get; init; }
}

/// <summary>What a recover reopened.</summary>
/// <param name="Replayed">How many messages it reopened for one more try, oldest first.</param>
/// <param name="Skipped">How many matching messages it left out because a cap was reached (1,000 per call, or the open message cap); call again for them.</param>
internal sealed record WebhookRecoverBody(int Replayed, int Skipped);
