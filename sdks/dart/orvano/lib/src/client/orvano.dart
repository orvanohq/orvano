import 'package:http/http.dart' as http;

import '../generated/client/client.dart';
import 'http_transport.dart';
import 'seams.dart';
import 'session.dart';
import 'session_storage.dart';
import 'validation.dart';

/// The Orvano client for apps acting as a signed in user (spec 0020, AC-1): every client group of the API, such as
/// [auth], plus the user's [session], kept in [SessionStorage] and refreshed on its own.
///
/// ```dart
/// final orvano = Orvano(endpoint: 'https://orvano.example.com', project: 'prj_…');
/// await orvano.auth.signInWithPassword(email: email, password: password);
/// ```
final class Orvano extends ClientServices {
  /// A client for [project] on the Orvano server at [endpoint] (`https`, or `http` on a loopback host unless
  /// [allowInsecureHttp]). [sessionStorage] keeps the session between runs (memory by default); [httpClient] sends
  /// the requests (the SDK makes one, and closes it in [close], when it is null). Each attempt may take [timeout];
  /// a safe call is tried up to [maxAttempts] times.
  Orvano({
    required String endpoint,
    required String project,
    SessionStorage? sessionStorage,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  }) : this._(
         _Parts(
           endpoint: checkEndpoint(
             endpoint,
             allowInsecureHttp: allowInsecureHttp,
           ),
           project: checkProject(project),
           sessionStorage: sessionStorage,
           httpClient: httpClient,
           timeout: checkTimeout(timeout),
           maxAttempts: checkMaxAttempts(maxAttempts),
           seams: Seams(),
         ),
       );

  Orvano._(_Parts parts)
    : _transport = parts.transport,
      session = OrvanoSession.internal(parts.manager),
      super(parts.transport) {
    parts.manager.auth = auth;
  }

  final HttpTransport _transport;

  /// The user's session: read it, listen to it, sign out, read emailed links.
  final OrvanoSession session;

  /// The endpoint, with no trailing `/`.
  String get endpoint => _transport.endpoint;

  /// The project every project call names.
  String get project => _transport.project;

  /// Aborts every call in flight with `OrvanoAbortedException`, waits for pending storage writes, closes
  /// [OrvanoSession.changes], and closes the HTTP client when the SDK made it. A call afterwards throws [StateError].
  Future<void> close() => _transport.close();
}

final class _Parts {
  _Parts({
    required String endpoint,
    required String project,
    required SessionStorage? sessionStorage,
    required http.Client? httpClient,
    required Duration timeout,
    required int maxAttempts,
    required Seams seams,
  }) : manager = SessionManager(
         sessionStorage ?? MemorySessionStorage(),
         seams,
       ) {
    transport = createHttpTransport(
      endpoint: endpoint,
      project: project,
      credentials: manager,
      httpClient: httpClient,
      timeout: timeout,
      maxAttempts: maxAttempts,
      seams: seams,
    );
  }

  final SessionManager manager;
  late final HttpTransport transport;
}

/// Makes an [Orvano] with test seams (spec 0020, "Test seams"). Not exported.
Orvano createOrvano({
  required String endpoint,
  required String project,
  SessionStorage? sessionStorage,
  http.Client? httpClient,
  Duration timeout = const Duration(seconds: 30),
  int maxAttempts = 3,
  bool allowInsecureHttp = false,
  Seams? seams,
}) => Orvano._(
  _Parts(
    endpoint: checkEndpoint(endpoint, allowInsecureHttp: allowInsecureHttp),
    project: checkProject(project),
    sessionStorage: sessionStorage,
    httpClient: httpClient,
    timeout: checkTimeout(timeout),
    maxAttempts: checkMaxAttempts(maxAttempts),
    seams: seams ?? Seams(),
  ),
);
