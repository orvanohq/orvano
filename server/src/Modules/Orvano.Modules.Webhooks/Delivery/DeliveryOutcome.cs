namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// How one message ended (spec 0057, AC-12): <c>succeeded</c>, or <c>failed</c> with one error code, or
/// <c>canceled</c>. Feature 63 retries the outcomes <see cref="Retryable"/> answers true for.
/// </summary>
/// <param name="Status">The message's final status.</param>
/// <param name="ResponseStatus">The answer's status code, when one came.</param>
/// <param name="Error">The error code, or null on success.</param>
/// <param name="Duration">The request's time, or null when no request was made.</param>
internal sealed record DeliveryOutcome(string Status, int? ResponseStatus, string? Error, TimeSpan? Duration)
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    public const string AddressNotAllowed = "address_not_allowed";
    public const string DnsFailed = "dns_failed";
    public const string ConnectFailed = "connect_failed";
    public const string TlsFailed = "tls_failed";
    public const string Timeout = "timeout";
    public const string Redirect = "redirect";
    public const string HttpStatus = "http_status";
    public const string SecretUnavailable = "secret_unavailable";
    public const string EndpointDisabled = "endpoint_disabled";
    public const string Backlog = "backlog";
    public const string Internal = "internal";

    /// <summary>The label metrics and logs use: the status on success or cancel, else the error.</summary>
    public string Label => Error ?? Status;

    /// <summary>Whether a later try could change the result (feature 63's seam).</summary>
    public bool Retryable => Error is ConnectFailed or DnsFailed or Timeout or HttpStatus or TlsFailed;

    public static DeliveryOutcome Ok(int status, TimeSpan duration) => new(Succeeded, status, null, duration);

    public static DeliveryOutcome Fail(string error, int? status = null, TimeSpan? duration = null) => new(Failed, status, error, duration);
}
