import 'package:http/http.dart' as http;

import '../db/query.dart';
import '../realtime/connection.dart';
import '../realtime/realtime.dart';
import '../generated/client/client.dart';
import 'http_transport.dart';
import 'image_transform.dart';
import 'pkce.dart';
import 'resumable.dart';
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
      _manager = parts.manager,
      _seams = parts.seams,
      session = OrvanoSession.internal(parts.manager),
      super(parts.transport) {
    parts.manager.auth = auth;
    realtime = OrvanoRealtime.internal(
      RealtimeConnection(
        endpoint: _transport.endpoint,
        project: _transport.project,
        auth: parts.manager.realtimeAuth(),
        seams: parts.seams,
      ),
    );
  }

  final HttpTransport _transport;
  final SessionManager _manager;
  final Seams _seams;

  /// The user's session: read it, listen to it, sign out, read emailed links.
  final OrvanoSession session;

  /// Live channels as the signed in user, or a guest (spec 0048): rows, files, account events, presence and
  /// broadcast over one socket that renews the session's token and resumes after a drop.
  late final OrvanoRealtime realtime;

  /// Files (spec 0041). `upload` sends a file above 10 MiB in chunks over tus when a user is signed in, and resumes
  /// after a dropped connection (spec 0045); a guest uploads in one request.
  @override
  ResumableFileService get file => _file;
  late final ResumableFileService _file = ResumableFileService(
    _transport,
    eligible: _manager.isSignedIn,
  );

  /// Queries on the project's tables (spec 0036): `db.from('posts')` on maps, or `db.table(Tables.posts)` typed
  /// through the file `orvano types --lang dart` writes.
  late final OrvanoDb db = OrvanoDb(row);

  /// The endpoint, with no trailing `/`.
  String get endpoint => _transport.endpoint;

  /// The project every project call names.
  String get project => _transport.project;

  /// The plain link to a file in a public bucket (spec 0043), such as for `Image.network`: anyone may fetch it with
  /// no credential while the bucket is public. It only builds the address and sends nothing. For a file in a
  /// private bucket, sign a link with `file.signUrl` instead. With a [transform] (spec 0049) the link serves a
  /// resized or converted copy of an image, such as a square WebP thumbnail:
  /// `OrvanoImageTransform(width: 200, height: 200, format: OrvanoImageFormat.webp)`. A bad value throws a
  /// [RangeError] before the link is built.
  Uri publicFileUrl(
    String bucket,
    String fileId, {
    OrvanoImageTransform? transform,
  }) {
    final query = transform?.query ?? const <String, String>{};
    final path =
        '$endpoint/v1/storage/files/$project/${Uri.encodeComponent(bucket)}/${Uri.encodeComponent(fileId)}';
    return Uri.parse(
      query.isEmpty
          ? path
          : '$path?${query.entries.map((e) => '${e.key}=${e.value}').join('&')}',
    );
  }

  /// Starts a Google or Apple sign in (spec 0022, AC-17) and answers the provider's sign in page; it never opens it.
  ///
  /// It makes a PKCE verifier, keeps it in the client's session storage (one per client, so a second start replaces the first),
  /// and sends its `S256` challenge. Open [OAuthStart.authorizationUrl] in the browser (a Flutter app uses an auth
  /// session that returns to [redirectUrl]); when the person comes back to [redirectUrl], pass that address to
  /// [OrvanoSession.handleLink], which signs them in. [redirectUrl] may be a web page on one of the project's web
  /// platforms, or an app scheme address `<scheme>://<host>` whose scheme is the identifier of one of the project's
  /// `ios` or `android` platforms (spec 0025; `orvano_flutter` uses `<appScheme>://auth`).
  /// With [createUser] false, only people who already have a user may sign in.
  ///
  /// The answer holds a one time secret: open it, never log or share it.
  Future<OAuthStart> startOAuth({
    required String provider,
    required Uri redirectUrl,
    bool? createUser,
    Future<void>? abortTrigger,
  }) async {
    if (provider.isEmpty) {
      throw ArgumentError.value(
        provider,
        'provider',
        'Use "google" or "apple".',
      );
    }
    final verifier = makeVerifier(_seams.secureRandom);
    await _manager.keepVerifier(provider, verifier);
    final started = await auth.startOauth(
      provider,
      redirectUrl: redirectUrl.toString(),
      codeChallenge: challengeOf(verifier),
      codeChallengeMethod: 'S256',
      createUser: createUser,
      abortTrigger: abortTrigger,
    );
    if (started.authorizationUrl == null) {
      throw StateError(
        'startOAuth got no address; it cannot run as a dry run.',
      );
    }
    return started;
  }

  /// Aborts every call in flight with `OrvanoAbortedException`, waits for pending storage writes, closes
  /// [OrvanoSession.changes] and [realtime], and closes the HTTP client when the SDK made it. A call afterwards throws
  /// [StateError].
  Future<void> close() async {
    await Future.wait([realtime.close(), _transport.close()]);
  }
}

final class _Parts {
  _Parts({
    required String endpoint,
    required String project,
    required SessionStorage? sessionStorage,
    required http.Client? httpClient,
    required Duration timeout,
    required int maxAttempts,
    required this.seams,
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
  final Seams seams;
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
