import '../core/core.dart';
import 'errors.dart';
import 'signal.dart';

/// Sends a call with no session handling: no proactive refresh, no `401` handling, no adopting. The session manager
/// uses it for the refresh call (spec 0020, AC-12), with its own time limit and retry window.
typedef DirectSender =
    Future<Object?> Function(
      ApiCall call, {
      required CallSignal signal,
      required Duration attemptTimeout,
      required Duration window,
    });

/// What one attempt sent, handed back to the credentials with its answer.
final class Attempt {
  /// One attempt.
  Attempt(this.bearer, this.marker);

  /// The token or key sent in `Authorization`, or null.
  final String? bearer;

  /// The credentials' own note of the state at send time (client mode: the session then current).
  final Object? marker;

  /// The local time the attempt was sent.
  late DateTime sentAt;
}

/// How a mode signs a call and reacts to its answer (spec 0020, "Wiring"). Server mode sends a key; client mode keeps
/// the user's session. Not exported.
abstract interface class Credentials {
  /// Called once by the transport it belongs to.
  void attach(DirectSender send);

  /// Before the first attempt of a call (client mode: read the storage once, refresh when the token is near expiry).
  Future<void> prepare(ApiCall call, CallSignal signal);

  /// Answers the call without sending it, or null to send it (client mode: `refreshSession()` with no token joins
  /// the refresh in flight).
  Future<Object?>? intercept(ApiCall call, CallSignal signal);

  /// What this attempt sends.
  Attempt begin(ApiCall call);

  /// A `401` on an authenticated call that was not repeated yet: true to repeat it once.
  Future<bool> unauthorized(
    ApiCall call,
    Attempt attempt,
    OrvanoApiException error,
    CallSignal signal,
  );

  /// After a successful answer, before the call returns.
  Future<void> succeeded(ApiCall call, Object? json, Attempt attempt);

  /// After the transport closed: wait for pending work.
  Future<void> close();
}

/// Server mode: `Authorization: Bearer <key>` on every authenticated call, nothing else (spec 0020, AC-2).
final class KeyCredentials implements Credentials {
  /// Signs with [apiKey].
  KeyCredentials(this._apiKey);

  final String? _apiKey;

  @override
  void attach(DirectSender send) {}

  @override
  Future<void> prepare(ApiCall call, CallSignal signal) async {}

  @override
  Future<Object?>? intercept(ApiCall call, CallSignal signal) => null;

  @override
  Attempt begin(ApiCall call) =>
      Attempt(call.authenticated ? _apiKey : null, null);

  @override
  Future<bool> unauthorized(
    ApiCall call,
    Attempt attempt,
    OrvanoApiException error,
    CallSignal signal,
  ) async => false;

  @override
  Future<void> succeeded(ApiCall call, Object? json, Attempt attempt) async {}

  @override
  Future<void> close() async {}
}
