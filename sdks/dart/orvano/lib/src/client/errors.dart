/// Every failure of an Orvano call (spec 0020, AC-5). Switch over the subclasses, or catch [OrvanoApiException] and
/// compare its [OrvanoApiException.code] with the constants of `OrvanoErrorCodes`.
///
/// No exception holds a header, a token, a key or any part of an answer's body, so printing one is always safe.
sealed class OrvanoException implements Exception {
  const OrvanoException();
}

/// The server answered with a problem (spec 0006): an error status with an `application/problem+json` body.
final class OrvanoApiException extends OrvanoException {
  /// A problem answer.
  const OrvanoApiException({
    required this.status,
    required this.code,
    this.title,
    this.detail,
    this.hint,
    this.docsUrl,
    this.requestId,
    this.fieldErrors = const [],
    this.retryAfter,
  });

  /// The HTTP status, such as `401`.
  final int status;

  /// The stable error code, such as `auth.invalid_credentials`. Compare it with `OrvanoErrorCodes`.
  final String code;

  /// A short summary of the problem type.
  final String? title;

  /// What went wrong in this case, for people.
  final String? detail;

  /// What to do about it, for people.
  final String? hint;

  /// A page that explains the code.
  final String? docsUrl;

  /// The request ID the server logged, to quote in a bug report.
  final String? requestId;

  /// The fields that failed validation, empty when the problem has none.
  final List<OrvanoFieldError> fieldErrors;

  /// How long the server asked the caller to wait (`Retry-After` in whole seconds), or null.
  final Duration? retryAfter;

  @override
  String toString() =>
      'OrvanoApiException($status $code${detail == null ? '' : ': $detail'}'
      '${requestId == null ? '' : ', request $requestId'})';
}

/// One field that failed validation, from the `errors` list of a problem.
final class OrvanoFieldError {
  /// One field error.
  const OrvanoFieldError({
    required this.inValue,
    required this.field,
    required this.code,
    required this.detail,
  });

  /// Where the field is: `body`, `query`, `path` or `header` (wire name `in`, a reserved word in Dart).
  final String inValue;

  /// The field's wire name, such as `email`.
  final String field;

  /// The field's error code, such as `required`.
  final String code;

  /// What is wrong with it, for people.
  final String detail;

  @override
  bool operator ==(Object other) =>
      other is OrvanoFieldError &&
      inValue == other.inValue &&
      field == other.field &&
      code == other.code &&
      detail == other.detail;

  @override
  int get hashCode => Object.hash(inValue, field, code, detail);

  @override
  String toString() => 'OrvanoFieldError($inValue.$field $code: $detail)';
}

/// The server answered, but not with something this SDK can read: an error status without a readable problem, a
/// redirect (never followed, so a token never reaches another host) or a success whose body is not JSON.
final class OrvanoResponseException extends OrvanoException {
  /// An answer this SDK cannot read.
  const OrvanoResponseException({required this.status, this.requestId});

  /// The HTTP status.
  final int status;

  /// The `Orvano-Request-Id` header, when the answer had one.
  final String? requestId;

  @override
  String toString() =>
      'OrvanoResponseException($status'
      '${requestId == null ? '' : ', request $requestId'})';
}

/// No answer came: the connection failed, TLS failed, or the attempt passed the client's time limit.
final class OrvanoNetworkException extends OrvanoException {
  /// A call that got no answer.
  const OrvanoNetworkException({required this.isTimeout, required this.cause});

  /// Whether the attempt passed the client's `timeout`.
  final bool isTimeout;

  /// What the HTTP client threw, or a `TimeoutException`.
  final Object cause;

  @override
  String toString() =>
      'OrvanoNetworkException(${isTimeout ? 'timeout' : cause.runtimeType})';
}

/// The call's `abortTrigger` completed, or the client was closed, before an answer came.
final class OrvanoAbortedException extends OrvanoException {
  /// An aborted call.
  const OrvanoAbortedException();

  @override
  String toString() => 'OrvanoAbortedException()';
}

/// The call was not sent, because the user who started it is no longer the one signed in: someone else signed in, or
/// the user signed out (spec 0020, AC-12). A call that was already sent once throws the failure it had instead.
final class OrvanoUserChangedException extends OrvanoException {
  /// A call that was held back.
  const OrvanoUserChangedException();

  /// The stable error code, always `sdk.user_changed`: the SDK's own, so no server answered with it.
  String get code => 'sdk.user_changed';

  @override
  String toString() => 'OrvanoUserChangedException($code)';
}

/// The session storage failed to read, write or delete the session.
final class OrvanoSessionStorageException extends OrvanoException {
  /// A storage failure.
  const OrvanoSessionStorageException(this.cause);

  /// What the storage threw.
  final Object cause;

  @override
  String toString() => 'OrvanoSessionStorageException(${cause.runtimeType})';
}

/// A create made its row (or rows), but the caller may create and not read, so the answer holds only the IDs (spec
/// 0036, AC-11). The rows exist; a retry with the same idempotency key answers the same. Use `insertId` for tables
/// the caller writes to but cannot read. [toString] prints only the count.
final class OrvanoRowHiddenException extends OrvanoException {
  /// A hidden create.
  const OrvanoRowHiddenException(this.ids, this.results);

  /// Every new row's ID, in input order.
  final List<String> ids;

  /// Each answered row: the full row when readable, `{id}` when hidden, in input order.
  final List<Map<String, Object?>> results;

  @override
  String toString() => 'OrvanoRowHiddenException(${ids.length} created)';
}

/// A realtime failure (spec 0048, AC-15): a channel the server refused or ended, a connection that dropped or
/// stopped, or a message the SDK refused to send because it is too large.
///
/// [code] is the server's code, such as `realtime.channel_forbidden`, or one of the SDK's own (`sdk.connection_lost`,
/// `sdk.open_timeout`, `sdk.ping_timeout`, `sdk.binary_frame`, `sdk.frame_too_large`, `sdk.not_resumed`,
/// `sdk.realtime_closed`). It never holds a token.
final class OrvanoRealtimeException extends OrvanoException {
  /// A realtime failure.
  const OrvanoRealtimeException({
    required this.code,
    required this.message,
    this.hint,
    this.field,
    this.closeCode,
  });

  /// The stable error code.
  final String code;

  /// What went wrong, for people.
  final String message;

  /// What to do about it, for people.
  final String? hint;

  /// The field of the message the server refused, such as `filter`.
  final String? field;

  /// The WebSocket close code that came with it, or null.
  final int? closeCode;

  @override
  String toString() =>
      'OrvanoRealtimeException($code: $message'
      '${closeCode == null ? '' : ', close $closeCode'})';
}
