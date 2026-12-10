// The credential source of the realtime client (spec 0048, *A credential source seam*): the session for a user
// client, the key or agent token for a server client. Not exported.

/// What the source reports.
enum RealtimeAuthKind {
  /// The access token was refreshed for the same user.
  refreshed,

  /// A user signed in.
  signedIn,

  /// The session ended.
  signedOut,

  /// The server gave a newer user record.
  updated,
}

/// One change of the source.
typedef RealtimeAuthChange = ({RealtimeAuthKind kind, String? userId});

/// Where the realtime client gets its credential.
abstract interface class RealtimeAuth {
  /// The credential to send in `auth` now, or null for a guest. It may refresh one that ran out.
  Future<String?> token();

  /// Another credential after [refused] was refused with [code] (`4001`) or ran near its end: a user session
  /// refreshes unless it already holds a newer token. Answers [refused] when there is no other, null when the
  /// session ended. Throws when the refresh could not reach the server.
  Future<String?> renew(String? refused, String code);

  /// Calls [listener] on every change; answers a function that stops it.
  void Function() onChange(void Function(RealtimeAuthChange change) listener);
}

/// A source with one fixed credential: a server key or an agent token, never renewed (AC-8).
final class FixedRealtimeAuth implements RealtimeAuth {
  /// Always [secret].
  const FixedRealtimeAuth(this._secret);

  final String _secret;

  @override
  Future<String?> token() async => _secret;

  @override
  Future<String?> renew(String? refused, String code) async => _secret;

  @override
  void Function() onChange(void Function(RealtimeAuthChange change) listener) =>
      () {};
}
