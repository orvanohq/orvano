import 'package:http/http.dart' as http;

import '../generated/server/server.dart';
import 'credentials.dart';
import 'http_transport.dart';
import 'seams.dart';
import 'validation.dart';

/// The Orvano client for a Dart backend holding a server key (spec 0020, AC-2): every client and server group of
/// the API. It never adopts a user's session; `user.createSession` hands the tokens to you. Never ship a server key
/// in an app.
final class OrvanoServer extends ServerServices {
  /// A server client for [project] with [apiKey] (`ork_…`), on the Orvano server at [endpoint]; the other
  /// parameters work as on `Orvano`. Throws [UnsupportedError] in a program compiled for the web.
  OrvanoServer({
    required String endpoint,
    required String project,
    required String apiKey,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  }) : this._(
         _serverTransport(
           endpoint: endpoint,
           project: project,
           apiKey: apiKey,
           httpClient: httpClient,
           timeout: timeout,
           maxAttempts: maxAttempts,
           allowInsecureHttp: allowInsecureHttp,
           seams: Seams(),
         ),
       );

  OrvanoServer._(HttpTransport super.transport) : _transport = transport;

  final HttpTransport _transport;

  /// The endpoint, with no trailing `/`.
  String get endpoint => _transport.endpoint;

  /// The project every project call names.
  String get project => _transport.project;

  /// Aborts every call in flight and closes the HTTP client when the SDK made it. A call afterwards throws
  /// [StateError].
  Future<void> close() => _transport.close();
}

HttpTransport _serverTransport({
  required String endpoint,
  required String project,
  required String apiKey,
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
  return createHttpTransport(
    endpoint: checkEndpoint(endpoint, allowInsecureHttp: allowInsecureHttp),
    project: checkProject(project),
    credentials: KeyCredentials(checkApiKey(apiKey)),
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
  required String apiKey,
  http.Client? httpClient,
  Duration timeout = const Duration(seconds: 30),
  int maxAttempts = 3,
  bool allowInsecureHttp = false,
  Seams? seams,
}) => OrvanoServer._(
  _serverTransport(
    endpoint: endpoint,
    project: project,
    apiKey: apiKey,
    httpClient: httpClient,
    timeout: timeout,
    maxAttempts: maxAttempts,
    allowInsecureHttp: allowInsecureHttp,
    seams: seams ?? Seams(),
  ),
);
