// The seam between generated code and the hand written core (spec 0015, "The seam"). Every generated method
// describes its call as one ApiCall and hands it to Transport.request. Generated code uses nothing else from the
// core. Change this file only through an amendment to spec 0015: three cores and every template depend on it.

import 'upload.dart';

/// Whether `Orvano-Project` applies to a call.
enum ProjectScope { none, optional, required }

/// One call, as a generated method describes it.
final class ApiCall {
  /// Describes one call.
  const ApiCall({
    required this.operation,
    required this.method,
    required this.path,
    this.query = const {},
    this.headers = const {},
    this.body,
    this.form,
    this.authenticated = true,
    this.projectScope = ProjectScope.none,
    this.idempotent = false,
    this.idempotencyKey,
    this.dryRun = false,
    this.secretResponse = false,
    this.abortTrigger,
    this.binaryAnswer = false,
  });

  /// The operation ID, such as `project.create`.
  final String operation;

  /// `GET`, `POST`, `PUT`, `PATCH` or `DELETE`.
  final String method;

  /// The path, such as `/v1/projects/prj_...`, with its IDs already encoded.
  final String path;

  /// Query parameters by wire name. A parameter left out is not in the map.
  final Map<String, String> query;

  /// Operation header parameters only, by their exact header name.
  final Map<String, String> headers;

  /// The JSON body, or null for none.
  final Object? body;

  /// A `multipart/form-data` body (spec 0041), or null for none. A call has a [body] or a [form], never both.
  final OrvanoForm? form;

  /// A success answer is the bytes (spec 0041): the transport answers them as a `Uint8List`, whatever their type.
  final bool binaryAnswer;

  /// False means the call must work with no credential.
  final bool authenticated;

  /// Whether `Orvano-Project` applies.
  final ProjectScope projectScope;

  /// The call accepts `Idempotency-Key`: the transport sends [idempotencyKey] or makes one.
  final bool idempotent;

  /// The caller's idempotency key, or null to let the transport make one.
  final String? idempotencyKey;

  /// Send `Orvano-Dry-Run: true` and no idempotency key.
  final bool dryRun;

  /// The answer holds a secret: do not log or cache it.
  final bool secretResponse;

  /// Aborts the call when it completes, with a value or an error (spec 0020, AC-8). Null for a call that cannot be
  /// cancelled.
  final Future<void>? abortTrigger;
}

/// Sends calls. The hand written core implements it (feature 22).
abstract interface class Transport {
  /// Answers the decoded JSON body (a `Uint8List` for a [ApiCall.binaryAnswer]), or null for 204 and 202.
  Future<Object?> request(ApiCall call);
}
