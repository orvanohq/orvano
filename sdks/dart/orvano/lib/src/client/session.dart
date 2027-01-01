import 'dart:async';
import 'dart:convert';

import '../core/core.dart';
import '../generated/client/models.dart';
import '../generated/client/services/auth.dart';
import '../realtime/auth.dart';
import 'auth_link.dart';
import 'credentials.dart';
import 'errors.dart';
import 'http_transport.dart';
import 'seams.dart';
import 'session_storage.dart';
import 'signal.dart';

/// What changed in the user's session (spec 0020, AC-14).
enum AuthEvent {
  /// The first state a new listener of [OrvanoSession.changes] gets.
  initial,

  /// A sign in or [OrvanoSession.setSession] started a session.
  signedIn,

  /// The access token was refreshed.
  tokenRefreshed,

  /// The server gave a newer user.
  userUpdated,

  /// The session ended: [AuthState.reason] says why.
  signedOut,

  /// The session storage failed: [AuthState.error] holds what it threw. The session in memory is still right.
  storageFailed,
}

/// The user's session as the client holds it. `toString` never shows a token.
final class AuthSession {
  /// A session.
  const AuthSession({
    required this.accessToken,
    required this.accessTokenExpiresAt,
    required this.refreshToken,
    required this.session,
    required this.user,
  });

  /// The short lived token sent in `Authorization`.
  final String accessToken;

  /// When the access token expires, measured on this device's clock: the local time the request that got it was
  /// sent plus `expires_in`, so a wrong device clock does not matter.
  final DateTime accessTokenExpiresAt;

  /// The token that gets a new access token. It changes on every refresh.
  final String refreshToken;

  /// The session on the server.
  final UserSession session;

  /// The signed in user.
  final User user;

  @override
  bool operator ==(Object other) =>
      other is AuthSession &&
      accessToken == other.accessToken &&
      accessTokenExpiresAt.microsecondsSinceEpoch ==
          other.accessTokenExpiresAt.microsecondsSinceEpoch &&
      refreshToken == other.refreshToken &&
      session == other.session &&
      user == other.user;

  @override
  int get hashCode => Object.hash(
    accessToken,
    accessTokenExpiresAt.microsecondsSinceEpoch,
    refreshToken,
    session,
    user,
  );

  @override
  String toString() =>
      'AuthSession(user ${user.id}, session ${session.id}, access token until ${accessTokenExpiresAt.toUtc().toIso8601String()})';
}

/// One state of the user's session, as [OrvanoSession.changes] emits it. `toString` never shows a token.
final class AuthState {
  /// A state.
  const AuthState(this.event, this.session, {this.reason, this.error});

  /// What changed.
  final AuthEvent event;

  /// The session after the change, or null when signed out.
  final AuthSession? session;

  /// For [AuthEvent.signedOut]: `signed_out` for a sign out, else the error code that ended the session.
  final String? reason;

  /// For [AuthEvent.storageFailed]: what the storage threw.
  final Object? error;

  @override
  bool operator ==(Object other) =>
      other is AuthState &&
      event == other.event &&
      session == other.session &&
      reason == other.reason &&
      error == other.error;

  @override
  int get hashCode => Object.hash(event, session, reason, error);

  @override
  String toString() =>
      'AuthState(${event.name}'
      '${session == null ? ', signed out' : ', user ${session!.user.id}'}'
      '${reason == null ? '' : ', reason $reason'}'
      '${error == null ? '' : ', error ${error.runtimeType}'})';
}

/// The user's session in client mode (spec 0020, AC-9 to AC-16): read it, listen to it, set it, end it and read
/// the links Orvano emails.
final class OrvanoSession {
  /// Made by [Orvano]; not for direct use.
  OrvanoSession.internal(this._manager);

  final SessionManager _manager;

  /// Every change of the session. A new listener first gets [AuthEvent.initial] with the current session (after
  /// the storage is read once), then each change.
  Stream<AuthState> get changes => _manager.changes;

  /// The current session, or null when signed out or before the storage was read.
  AuthSession? get current => _manager.current;

  /// The signed in user, or null.
  User? get user => _manager.current?.user;

  /// Reads the storage when no call has yet, and answers the current state. Throws [OrvanoSessionStorageException]
  /// when the storage cannot be read.
  Future<AuthState> restore() => _manager.restore();

  /// Adopts tokens obtained elsewhere, such as from your backend's `user.createSession`, stores them and emits
  /// [AuthEvent.signedIn]. Throws [ArgumentError] for tokens without values (a dry run's) and
  /// [OrvanoSessionStorageException] when the storage fails.
  Future<void> setSession(UserTokens tokens) => _manager.setSession(tokens);

  /// Ends the session on the server (all of the user's sessions with [everywhere]) and always signs out locally.
  /// Throws only an error other than `401`, after the local sign out.
  Future<void> signOut({bool everywhere = false}) =>
      _manager.signOut(everywhere: everywhere);

  /// Reads an emailed Orvano link (`orvano_token` and `orvano_action`): verifies an email at once, hands back a
  /// reset token, and answers null for a link that is not one.
  Future<AuthLinkResult?> handleLink(Uri link, {Future<void>? abortTrigger}) =>
      _manager.handleLink(link, abortTrigger: abortTrigger);
}

/// The session with what storage needs: the raw wire JSON of `session` and `user`.
final class _Held {
  _Held(this.session, this.rawSession, this.rawUser);

  final AuthSession session;
  final Map<String, Object?> rawSession;
  final Map<String, Object?> rawUser;

  /// Whether [other] is the same session on the server: a refresh and a newer user keep it, a sign in does not.
  bool isSameLogin(_Held? other) =>
      other?.session.session.id == session.session.id;

  /// Whether [other] holds the same tokens, whatever its user.
  bool hasSameTokens(_Held? other) =>
      other?.session.refreshToken == session.refreshToken;

  Map<String, Object?> toJson() => <String, Object?>{
    'version': 1,
    'access_token': session.accessToken,
    'access_token_expires_at': session.accessTokenExpiresAt
        .toUtc()
        .toIso8601String(),
    'refresh_token': session.refreshToken,
    'session': rawSession,
    'user': rawUser,
  };

  static _Held? fromJson(Map<String, Object?> json) {
    final rawSession = json['session'];
    final rawUser = json['user'];
    final accessToken = json['access_token'];
    final refreshToken = json['refresh_token'];
    final expiresAt = json['access_token_expires_at'];
    if (rawSession is! Map<String, Object?> ||
        rawUser is! Map<String, Object?> ||
        accessToken is! String ||
        refreshToken is! String ||
        expiresAt is! String) {
      return null;
    }
    // A user stored before spec 0022 has no identities; the list is only display data.
    rawUser.putIfAbsent('identities', () => <Object?>[]);
    // A user stored before spec 0027 has no block state; a blocked user's session ends, so a held one is not blocked.
    rawUser.putIfAbsent('blocked', () => false);
    return _Held(
      AuthSession(
        accessToken: accessToken,
        accessTokenExpiresAt: DateTime.parse(expiresAt),
        refreshToken: refreshToken,
        session: UserSession.fromJson(rawSession),
        user: User.fromJson(rawUser),
      ),
      rawSession,
      rawUser,
    );
  }
}

/// The verifier a started Google or Apple sign in keeps until its link comes back (spec 0022, AC-17).
final class _KeptVerifier {
  _KeptVerifier(this.provider, this.verifier);

  final String provider;
  final String verifier;

  Map<String, Object?> toJson() => <String, Object?>{
    'provider': provider,
    'verifier': verifier,
  };

  static _KeptVerifier? fromJson(Object? json) {
    if (json is! Map<String, Object?>) {
      return null;
    }
    final provider = json['provider'];
    final verifier = json['verifier'];
    if (provider is! String || verifier is! String) {
      return null;
    }
    return _KeptVerifier(provider, verifier);
  }
}

/// The one stored value (spec 0020, AC-10): version 1, the session's fields when there is one, and since spec 0022
/// an `oauth` field with a kept verifier.
String? _encodeStored(_Held? held, _KeptVerifier? oauth) {
  if (held == null && oauth == null) {
    return null;
  }
  final json = held?.toJson() ?? <String, Object?>{'version': 1};
  if (oauth != null) {
    json['oauth'] = oauth.toJson();
  }
  return jsonEncode(json);
}

/// Codes of a refresh answer that end the session (spec 0020, AC-13).
const Set<String> _endingRefreshCodes = {
  'auth.session_ended',
  'auth.refresh_token_invalid',
  'auth.refresh_token_reused',
};

const Duration _refreshMargin = Duration(seconds: 60);
const Duration _refreshAttempt = Duration(seconds: 4);
const Duration _refreshWindow = Duration(seconds: 8);

/// Client mode's credentials and session (spec 0020, AC-9 to AC-16). Not exported.
final class SessionManager implements Credentials {
  /// Keeps the session in [storage].
  SessionManager(this._storage, this._seams);

  final SessionStorage _storage;
  final Seams _seams;
  late DirectSender _send;

  /// The client's auth service, for sign out and links. Set by [Orvano] once it exists.
  late AuthService auth;

  final CallSignals _signals = CallSignals();
  final Set<MultiStreamController<AuthState>> _listeners = {};

  /// Listeners that heard a failed read instead of a first state.
  final Set<MultiStreamController<AuthState>> _unheard = {};
  final Set<void Function(AuthState state)> _watchers = {};
  _Held? _held;
  _KeptVerifier? _oauth;

  /// The verifier an exchange in flight uses, so a second link starts none beside it.
  _KeptVerifier? _exchanging;
  bool _restored = false;
  Future<void>? _restoring;
  Future<Map<String, Object?>>? _flight;
  Future<void> _writes = Future<void>.value();
  _Held? _signingOut;

  /// The current session, or null.
  AuthSession? get current => _held?.session;

  @override
  void attach(DirectSender send) => _send = send;

  // ---- storage ----

  Future<void> _ensureRestored() {
    if (_restored) {
      return Future<void>.value();
    }
    return _restoring ??= _read().whenComplete(() => _restoring = null);
  }

  Future<void> _read() async {
    final String? value;
    try {
      value = await _storage.read();
    } on Object catch (error) {
      throw OrvanoSessionStorageException(error);
    }
    if (_restored) {
      return;
    }
    _restored = true;
    _Held? held;
    _KeptVerifier? oauth;
    try {
      final json = value == null ? null : jsonDecode(value);
      if (json is Map<String, Object?> && json['version'] == 1) {
        oauth = _KeptVerifier.fromJson(json['oauth']);
        held = json.containsKey('access_token') ? _Held.fromJson(json) : null;
      }
    } on Object {
      held = null;
    }
    _held = held;
    _oauth = oauth;
    // Who heard an earlier read fail gets the first state now.
    for (final listener in _unheard) {
      listener.add(AuthState(AuthEvent.initial, held?.session));
    }
    _unheard.clear();
    if (value != null && held == null && oauth == null) {
      await _persist(throwing: false);
    }
  }

  /// Writes the session in memory (or deletes it), after every earlier write. Answers what the storage threw.
  Future<Object?> _write() {
    final value = _encodeStored(_held, _oauth);
    final result = _writes.then((_) async {
      try {
        if (value == null) {
          await _storage.delete();
        } else {
          await _storage.write(value);
        }
        return null;
      } on Object catch (error) {
        return error;
      }
    });
    _writes = result.then((_) {});
    return result;
  }

  Future<void> _persist({required bool throwing}) async {
    final error = await _write();
    if (error != null) {
      _emit(AuthState(AuthEvent.storageFailed, _held?.session, error: error));
      if (throwing) {
        throw OrvanoSessionStorageException(error);
      }
    }
  }

  // ---- state ----

  Stream<AuthState> get changes => Stream<AuthState>.multi((controller) {
    if (_signals.isClosed) {
      controller.closeSync();
      return;
    }
    controller.onCancel = () {
      _listeners.remove(controller);
      _unheard.remove(controller);
    };
    _ensureRestored().then(
      (_) {
        if (_signals.isClosed) {
          controller.closeSync();
          return;
        }
        controller.add(AuthState(AuthEvent.initial, _held?.session));
        _listeners.add(controller);
      },
      onError: (Object error) {
        controller.addError(error);
        _listeners.add(controller);
        _unheard.add(controller);
      },
    );
  }, isBroadcast: true);

  void _emit(AuthState state) {
    for (final listener in _listeners.toList()) {
      listener.add(state);
    }
    for (final watcher in _watchers.toList()) {
      watcher(state);
    }
  }

  Future<AuthState> restore() async {
    await _ensureRestored();
    return AuthState(AuthEvent.initial, _held?.session);
  }

  /// Adopts a token answer (spec 0020, AC-9, AC-10).
  Future<void> _adopt(
    Map<String, Object?> json,
    DateTime sentAt,
    AuthEvent event, {
    bool throwing = false,
  }) async {
    final rawSession = json['session']! as Map<String, Object?>;
    var rawUser = json['user']! as Map<String, Object?>;
    var user = User.fromJson(rawUser);
    final before = _held;
    if (event == AuthEvent.tokenRefreshed &&
        before != null &&
        _isOlder(user, before.session.user)) {
      user = before.session.user;
      rawUser = before.rawUser;
    }
    _held = _Held(
      AuthSession(
        accessToken: json['access_token']! as String,
        accessTokenExpiresAt: sentAt.add(
          Duration(seconds: json['expires_in']! as int),
        ),
        refreshToken: json['refresh_token']! as String,
        session: UserSession.fromJson(rawSession),
        user: user,
      ),
      rawSession,
      rawUser,
    );
    _emit(AuthState(event, _held!.session));
    await _persist(throwing: throwing);
  }

  /// Whether [user] was read before [other], the same user: answers of calls that overlap may come in any order.
  static bool _isOlder(User user, User other) =>
      user.id == other.id && user.updatedAt.isBefore(other.updatedAt);

  Future<void> _clear(String reason, {bool throwing = false}) async {
    _held = null;
    _emit(AuthState(AuthEvent.signedOut, null, reason: reason));
    await _persist(throwing: throwing);
  }

  /// Puts a newer session or user from an answer beside the tokens held now (spec 0020, AC-9).
  Future<void> _update(
    _Held held, {
    Map<String, Object?>? rawSession,
    required Map<String, Object?> rawUser,
  }) async {
    var user = User.fromJson(rawUser);
    if (_isOlder(user, held.session.user)) {
      user = held.session.user;
      rawUser = held.rawUser;
    }
    var session = held.session.session;
    if (rawSession != null) {
      final read = UserSession.fromJson(rawSession);
      if (read.lastRefreshedAt.isBefore(session.lastRefreshedAt)) {
        rawSession = null;
      } else {
        session = read;
      }
    }
    final changedUser = user != held.session.user;
    if (!changedUser && session == held.session.session) {
      return;
    }
    _held = _Held(
      AuthSession(
        accessToken: held.session.accessToken,
        accessTokenExpiresAt: held.session.accessTokenExpiresAt,
        refreshToken: held.session.refreshToken,
        session: session,
        user: user,
      ),
      rawSession ?? held.rawSession,
      rawUser,
    );
    if (changedUser) {
      _emit(AuthState(AuthEvent.userUpdated, _held!.session));
    }
    await _persist(throwing: false);
  }

  static bool _isTokens(Object? json) =>
      json is Map<String, Object?> &&
      json['access_token'] is String &&
      json['refresh_token'] is String &&
      json['expires_in'] is int &&
      json['session'] is Map<String, Object?> &&
      json['user'] is Map<String, Object?>;

  // ---- refresh ----

  /// Joins the refresh in flight or starts one (spec 0020, AC-12). A caller's abort ends only its own wait.
  Future<Map<String, Object?>> _refresh(CallSignal signal) {
    var flight = _flight;
    if (flight == null) {
      final started = _runRefresh();
      _flight = flight = started;
      started.then((_) {}, onError: (Object _) {}).whenComplete(() {
        if (identical(_flight, started)) {
          _flight = null;
        }
      });
    }
    return signal.race(flight);
  }

  /// A refresh the client itself asks for, with no caller to abort it.
  Future<void> _refreshOwn() async {
    final signal = CallSignal(null, _signals);
    try {
      await _refresh(signal);
    } finally {
      signal.end();
    }
  }

  Future<Map<String, Object?>> _runRefresh() async {
    final held = _held;
    if (held == null) {
      throw const OrvanoApiException(status: 401, code: 'auth.required');
    }
    final sentAt = _seams.now();
    final signal = CallSignal(null, _signals);
    try {
      final json = await _send(
        ApiCall(
          operation: 'auth.refresh_session',
          method: 'POST',
          path: '/v1/auth/sessions/refresh',
          body: <String, Object?>{'refresh_token': held.session.refreshToken},
          authenticated: false,
          projectScope: ProjectScope.required,
          secretResponse: true,
        ),
        signal: signal,
        attemptTimeout: _refreshAttempt,
        window: _refreshWindow,
      );
      if (!_isTokens(json)) {
        throw const OrvanoResponseException(status: 200);
      }
      final tokens = json! as Map<String, Object?>;
      // A sign in or sign out that finished meanwhile wins over this answer; a newer user does not.
      if (held.hasSameTokens(_held)) {
        await _adopt(tokens, sentAt, AuthEvent.tokenRefreshed);
      }
      return tokens;
    } on OrvanoApiException catch (error) {
      if (_endingRefreshCodes.contains(error.code) &&
          held.hasSameTokens(_held)) {
        await _clear(error.code);
      }
      rethrow;
    } finally {
      signal.end();
    }
  }

  /// The realtime client's credential source (spec 0048, AC-6, AC-8): the access token, refreshed through the one
  /// refresh flight, and every change of the session's user.
  RealtimeAuth realtimeAuth() => _SessionRealtimeAuth(this);

  /// The access token for a realtime `auth`, refreshed first when it is near its end; null when signed out.
  Future<String?> _realtimeToken() async {
    await _ensureRestored();
    final held = _held;
    if (held == null) {
      return null;
    }
    if (held.session.accessTokenExpiresAt.difference(_seams.now()) >=
        _refreshMargin) {
      return held.session.accessToken;
    }
    try {
      await _refreshOwn();
    } on OrvanoException catch (error) {
      if (_held == null) {
        return null;
      }
      final stillValid = _seams.now().isBefore(
        held.session.accessTokenExpiresAt,
      );
      if (held.hasSameTokens(_held) && stillValid && isPassingFailure(error)) {
        return held.session.accessToken;
      }
      rethrow;
    }
    return _held?.session.accessToken;
  }

  /// Another access token after [refused]: the one held when it is newer and not near its end, else a refresh.
  Future<String?> _realtimeRenew(String? refused) async {
    await _ensureRestored();
    final held = _held;
    if (held == null) {
      return null;
    }
    final left = held.session.accessTokenExpiresAt.difference(_seams.now());
    if (held.session.accessToken != refused && left >= _refreshMargin) {
      return held.session.accessToken;
    }
    try {
      await _refreshOwn();
    } on OrvanoApiException {
      if (_held == null) {
        return null;
      }
      rethrow;
    }
    return _held?.session.accessToken;
  }

  void Function() _watch(void Function(RealtimeAuthChange change) listener) {
    void watcher(AuthState state) {
      final kind = switch (state.event) {
        AuthEvent.signedIn => RealtimeAuthKind.signedIn,
        AuthEvent.tokenRefreshed => RealtimeAuthKind.refreshed,
        AuthEvent.userUpdated => RealtimeAuthKind.updated,
        AuthEvent.signedOut => RealtimeAuthKind.signedOut,
        AuthEvent.initial || AuthEvent.storageFailed => null,
      };
      if (kind != null) {
        listener((kind: kind, userId: state.session?.user.id));
      }
    }

    _watchers.add(watcher);
    return () => _watchers.remove(watcher);
  }

  /// Whether a user is signed in, once the storage was read (spec 0045: only a signed in user uploads over tus).
  Future<bool> isSignedIn() async {
    await _ensureRestored();
    return _held != null;
  }

  // ---- credentials ----

  @override
  Future<void> prepare(ApiCall call, CallSignal signal, CallOwner owner) async {
    await _ensureRestored();
    final held = _held;
    owner.start(held?.session.user.id);
    if (!call.authenticated || held == null) {
      return;
    }
    final left = held.session.accessTokenExpiresAt.difference(_seams.now());
    if (left >= _refreshMargin) {
      return;
    }
    try {
      await _refresh(signal);
    } on OrvanoAbortedException {
      rethrow;
    } on OrvanoException catch (error) {
      final stillValid = _seams.now().isBefore(
        held.session.accessTokenExpiresAt,
      );
      if (held.hasSameTokens(_held) && stillValid && isPassingFailure(error)) {
        return;
      }
      rethrow;
    }
  }

  @override
  Future<Object?>? intercept(ApiCall call, CallSignal signal) {
    final body = call.body;
    if (call.operation != 'auth.refresh_session' ||
        call.dryRun ||
        _held == null ||
        (body is Map<String, Object?> && body.containsKey('refresh_token'))) {
      return null;
    }
    return _refresh(signal);
  }

  @override
  Attempt begin(ApiCall call) => Attempt(
    call.authenticated ? _held?.session.accessToken : null,
    _held,
    user: _held?.session.user.id,
  );

  @override
  Future<bool> unauthorized(
    ApiCall call,
    Attempt attempt,
    OrvanoApiException error,
    CallSignal signal,
  ) async {
    final held = _held;
    if (held == null || attempt.bearer == null) {
      return false;
    }
    switch (error.code) {
      case 'auth.token_expired' || 'auth.token_invalid':
        if (attempt.bearer != held.session.accessToken) {
          return true;
        }
        await _refresh(signal);
        return _held != null;
      case 'auth.session_ended':
        if (attempt.bearer == held.session.accessToken) {
          await _clear(error.code);
        }
        return false;
      default:
        return false;
    }
  }

  @override
  Future<void> succeeded(ApiCall call, Object? json, Attempt attempt) async {
    if (call.dryRun) {
      return;
    }
    final sent = attempt.marker as _Held?;
    if (_isTokens(json)) {
      if (call.operation == 'auth.refresh_session' &&
          _held?.session.refreshToken != sent?.session.refreshToken) {
        return;
      }
      await _adopt(
        json! as Map<String, Object?>,
        attempt.sentAt,
        call.operation == 'auth.refresh_session'
            ? AuthEvent.tokenRefreshed
            : AuthEvent.signedIn,
      );
      return;
    }
    final held = _held;
    if (held == null) {
      return;
    }
    // The tokens may have been refreshed since this call was sent, so what counts is the session and the user.
    switch (call.operation) {
      case 'auth.get_session':
        if (json case {
          'session': final Map<String, Object?> rawSession,
          'user': final Map<String, Object?> rawUser,
        } when rawSession['id'] == held.session.session.id) {
          await _update(held, rawSession: rawSession, rawUser: rawUser);
        }
      case 'auth.verify_email':
        if (json is Map<String, Object?> &&
            json['id'] == held.session.user.id) {
          await _update(held, rawUser: json);
        }
      case 'auth.end_session' || 'auth.end_sessions':
        if (held.isSameLogin(sent) && !held.isSameLogin(_signingOut)) {
          await _clear('signed_out');
        }
    }
  }

  @override
  Future<void> close() async {
    if (_signals.isClosed) {
      return;
    }
    _signals.close();
    await _writes;
    for (final listener in _listeners.toList()) {
      listener.closeSync();
    }
    _listeners.clear();
  }

  // ---- the public session ----

  Future<void> setSession(UserTokens tokens) async {
    final accessToken = tokens.accessToken;
    final refreshToken = tokens.refreshToken;
    if (accessToken == null || refreshToken == null) {
      throw ArgumentError(
        'must hold an access and a refresh token, not a dry run answer',
        'tokens',
      );
    }
    final now = _seams.now();
    await _ensureRestored();
    await _adopt(
      <String, Object?>{
        'access_token': accessToken,
        'refresh_token': refreshToken,
        'expires_in': tokens.expiresIn,
        'session': userSessionToJson(tokens.session),
        'user': userToJson(tokens.user),
      },
      now,
      AuthEvent.signedIn,
      throwing: true,
    );
  }

  Future<void> signOut({required bool everywhere}) async {
    await _ensureRestored();
    final held = _held;
    if (held == null) {
      return;
    }
    OrvanoException? failure;
    _signingOut = held;
    try {
      if (everywhere) {
        await auth.endSessions();
      } else {
        await auth.endSession();
      }
    } on OrvanoApiException catch (error) {
      if (error.status != 401) {
        failure = error;
      }
    } on OrvanoUserChangedException {
      // Someone else signed in, or the session ended, before this was sent: the user is signed out here.
    } on OrvanoException catch (error) {
      failure = error;
    } finally {
      _signingOut = null;
    }
    // A 401 session_ended already signed out with its own reason; anything else ends here, also when the tokens were
    // refreshed meanwhile. A session someone signed in to meanwhile stays.
    if (held.isSameLogin(_held)) {
      await _clear('signed_out', throwing: true);
    }
    if (failure != null) {
      throw failure;
    }
  }

  /// Keeps [verifier] for a sign in with [provider], replacing any earlier one (spec 0022, AC-17).
  Future<void> keepVerifier(String provider, String verifier) async {
    await _ensureRestored();
    _oauth = _KeptVerifier(provider, verifier);
    await _persist(throwing: true);
  }

  /// Removes [kept], unless a newer start replaced it.
  Future<void> _dropVerifier(_KeptVerifier kept) async {
    if (identical(_oauth, kept)) {
      _oauth = null;
      await _persist(throwing: false);
    }
  }

  /// Trades [code] and [kept] for a session. The verifier is removed after a success or an answer that refused it, and
  /// stays after no answer or an abort, so the same link can be tried again (spec 0022, AC-17).
  Future<User> _exchange(
    String code,
    _KeptVerifier kept,
    Future<void>? abortTrigger,
  ) async {
    _exchanging = kept;
    try {
      // The answer holds new tokens, so the session adopts it before this returns.
      final signedIn = await auth.signInWithOauth(
        code: code,
        codeVerifier: kept.verifier,
        abortTrigger: abortTrigger,
      );
      await _dropVerifier(kept);
      return signedIn.user;
    } on OrvanoNetworkException {
      rethrow;
    } on OrvanoAbortedException {
      rethrow;
    } on OrvanoException {
      await _dropVerifier(kept);
      rethrow;
    } finally {
      _exchanging = null;
    }
  }

  Future<AuthLinkResult?> handleLink(
    Uri link, {
    Future<void>? abortTrigger,
  }) async {
    final read = readAuthLink(link);
    if (read == null) {
      return null;
    }
    if (read.action == AuthLinkAction.oauth) {
      await _ensureRestored();
      final kept = identical(_oauth, _exchanging) ? null : _oauth;
      if (read.error != null || kept == null) {
        if (kept != null) {
          await _dropVerifier(kept);
        }
        return AuthLinkResult(
          action: read.action,
          actionName: read.actionName,
          token: read.token,
          error: read.error ?? oauthVerifierMissing,
          cleanLink: read.cleanLink,
        );
      }
      final user = await _exchange(read.token, kept, abortTrigger);
      return AuthLinkResult(
        action: read.action,
        actionName: read.actionName,
        token: read.token,
        user: user,
        cleanLink: read.cleanLink,
      );
    }
    if (read.action == AuthLinkAction.verifyEmail) {
      final user = await auth.verifyEmail(
        token: read.token,
        abortTrigger: abortTrigger,
      );
      return AuthLinkResult(
        action: read.action,
        actionName: read.actionName,
        token: read.token,
        user: user,
        cleanLink: read.cleanLink,
      );
    }
    if (read.action == AuthLinkAction.magicLink) {
      // The answer holds new tokens, so the session adopts it before this returns (spec 0021).
      final signedIn = await auth.signInWithMagicLink(
        token: read.token,
        abortTrigger: abortTrigger,
      );
      return AuthLinkResult(
        action: read.action,
        actionName: read.actionName,
        token: read.token,
        user: signedIn.user,
        cleanLink: read.cleanLink,
      );
    }
    return read;
  }
}

/// The wire JSON of a [User], for [OrvanoSession.setSession], which gets models rather than JSON. A unit test
/// checks it names every property of the contract's user schema.
Map<String, Object?> userToJson(User user) => <String, Object?>{
  'id': user.id,
  'project_id': user.projectId,
  'email': user.email,
  'email_verified': user.emailVerified,
  'email_verified_at': user.emailVerifiedAt?.toUtc().toIso8601String(),
  'has_password': user.hasPassword,
  'labels': user.labels,
  'created_at': user.createdAt.toUtc().toIso8601String(),
  'updated_at': user.updatedAt.toUtc().toIso8601String(),
  'identities': [
    for (final identity in user.identities)
      <String, Object?>{
        'id': identity.id,
        'provider': identity.provider,
        'email': identity.email,
        'name': identity.name,
        'created_at': identity.createdAt.toUtc().toIso8601String(),
        'last_sign_in_at': identity.lastSignInAt.toUtc().toIso8601String(),
      },
  ],
  'blocked': user.blocked,
  'blocked_at': user.blockedAt?.toUtc().toIso8601String(),
  'last_sign_in_at': user.lastSignInAt?.toUtc().toIso8601String(),
  'password_changed_at': user.passwordChangedAt?.toUtc().toIso8601String(),
};

/// The wire JSON of a [UserSession], as [userToJson].
Map<String, Object?> userSessionToJson(UserSession session) =>
    <String, Object?>{
      'id': session.id,
      'user_id': session.userId,
      'sign_in_method': session.signInMethod,
      'ip': session.ip,
      'user_agent': session.userAgent,
      'created_at': session.createdAt.toUtc().toIso8601String(),
      'last_refreshed_at': session.lastRefreshedAt.toUtc().toIso8601String(),
      'idle_expires_at': session.idleExpiresAt.toUtc().toIso8601String(),
      'expires_at': session.expiresAt.toUtc().toIso8601String(),
    };

final class _SessionRealtimeAuth implements RealtimeAuth {
  _SessionRealtimeAuth(this._manager);

  final SessionManager _manager;

  @override
  Future<String?> token() => _manager._realtimeToken();

  @override
  Future<String?> renew(String? refused, String code) =>
      _manager._realtimeRenew(refused);

  @override
  void Function() onChange(void Function(RealtimeAuthChange change) listener) =>
      _manager._watch(listener);
}
