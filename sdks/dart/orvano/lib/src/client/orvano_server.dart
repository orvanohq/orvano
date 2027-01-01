import 'package:http/http.dart' as http;

import '../generated/server/server.dart';
import '../db/query.dart';
import '../realtime/auth.dart';
import '../realtime/connection.dart';
import '../realtime/realtime.dart';
import 'credentials.dart';
import 'http_transport.dart';
import 'resumable.dart';
import 'seams.dart';
import 'validation.dart';

/// The Orvano client for a Dart backend holding a server key or an agent token (spec 0020, AC-2; spec 0033,
/// AC-24): every client and server group of the API. It never adopts a user's session; `user.createSession` hands
/// the tokens to you. Never ship a server key or an agent token in an app.
final class OrvanoServer extends ServerServices {
  /// A server client for [project] with exactly one of [apiKey] (`ork_…`) and [agentToken] (`ora_…`), on the
  /// Orvano server at [endpoint]; the other parameters work as on `Orvano`. Throws [ArgumentError] unless exactly
  /// one credential is given, and [UnsupportedError] in a program compiled for the web.
  OrvanoServer({
    required String endpoint,
    required String project,
    String? apiKey,
    String? agentToken,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  }) : this._(
         _serverTransport(
           endpoint: endpoint,
           project: project,
           apiKey: apiKey,
           agentToken: agentToken,
           httpClient: httpClient,
           timeout: timeout,
           maxAttempts: maxAttempts,
           allowInsecureHttp: allowInsecureHttp,
           seams: Seams(),
         ),
         Seams(),
         (apiKey ?? agentToken)!,
       );

  OrvanoServer._(HttpTransport super.transport, Seams seams, String secret)
    : _transport = transport,
      realtime = OrvanoRealtime.internal(
        RealtimeConnection(
          endpoint: transport.endpoint,
          project: transport.project,
          auth: FixedRealtimeAuth(secret),
          seams: seams,
        ),
      );

  final HttpTransport _transport;

  /// Files (spec 0041). `upload` sends a file above 10 MiB in chunks over tus and resumes after a dropped connection
  /// (spec 0045).
  @override
  ResumableFileService get file => _file;
  late final ResumableFileService _file = ResumableFileService(
    _transport,
    eligible: _always,
  );

  static Future<bool> _always() async => true;

  /// Queries on the project's tables (spec 0036): `db.from('posts')` on maps, or `db.table(Tables.posts)` typed
  /// through the file `orvano types --lang dart` writes.
  late final OrvanoDb db = OrvanoDb(row);

  /// The endpoint, with no trailing `/`.
  String get endpoint => _transport.endpoint;

  /// The project every project call names.
  String get project => _transport.project;

  /// Live channels with the server key or agent token (spec 0048): rows, files, presence and broadcast over one
  /// socket that resumes after a drop. A key is never renewed; an agent token's end stops it.
  final OrvanoRealtime realtime;

  /// Aborts every call in flight, closes [realtime], and closes the HTTP client when the SDK made it. A call
  /// afterwards throws [StateError].
  Future<void> close() async {
    await Future.wait([realtime.close(), _transport.close()]);
  }
}

HttpTransport _serverTransport({
  required String endpoint,
  required String project,
  required String? apiKey,
  required String? agentToken,
  required http.Client? httpClient,
  required Duration timeout,
  required int maxAttempts,
  required bool allowInsecureHttp,
  required Seams seams,
}) {
  if (seams.isWeb) {
    throw UnsupportedError(
      'OrvanoServer holds a server key, which must never ship in a web app. Use Orvano in the browser.',
    );
  }
  if ((apiKey == null) == (agentToken == null)) {
    throw ArgumentError('pass exactly one of apiKey and agentToken');
  }
  return createHttpTransport(
    endpoint: checkEndpoint(endpoint, allowInsecureHttp: allowInsecureHttp),
    project: checkProject(project),
    credentials: KeyCredentials(
      agentToken != null ? checkAgentToken(agentToken) : checkApiKey(apiKey!),
    ),
    httpClient: httpClient,
    timeout: checkTimeout(timeout),
    maxAttempts: checkMaxAttempts(maxAttempts),
    seams: seams,
  );
}

/// Makes an [OrvanoServer] with test seams (spec 0020, "Test seams"). Not exported.
OrvanoServer createOrvanoServer({
  required String endpoint,
  required String project,
  String? apiKey,
  String? agentToken,
  http.Client? httpClient,
  Duration timeout = const Duration(seconds: 30),
  int maxAttempts = 3,
  bool allowInsecureHttp = false,
  Seams? seams,
}) {
  final used = seams ?? Seams();
  return OrvanoServer._(
    _serverTransport(
      endpoint: endpoint,
      project: project,
      apiKey: apiKey,
      agentToken: agentToken,
      httpClient: httpClient,
      timeout: timeout,
      maxAttempts: maxAttempts,
      allowInsecureHttp: allowInsecureHttp,
      seams: used,
    ),
    used,
    (apiKey ?? agentToken)!,
  );
}
