import 'dart:async';
import 'dart:math';

import 'package:orvano/src/client/orvano.dart';
import 'package:orvano/src/client/orvano_server.dart';
import 'package:orvano/src/client/seams.dart';
import 'package:orvano/src/client/session_storage.dart';

import 'fake_http.dart';

const String project = 'prj_0123456789abcdefghjkmnpqrs';
const String serverKey = 'ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef';
const String endpoint = 'https://orvano.example.com';

/// A clock tests move by hand, and the waits the core asked for.
final class TestWorld {
  TestWorld({DateTime? start}) : now = start ?? DateTime.utc(2026, 12, 6, 12);

  DateTime now;
  final List<Duration> waits = [];

  /// When set, a retry wait blocks until it completes.
  Completer<void>? holdWaits;

  Seams seams({bool isWeb = false}) => Seams(
    now: () => now,
    random: Random(7),
    secureRandom: Random(9),
    delay: (wait) {
      waits.add(wait);
      now = now.add(wait);
      return holdWaits?.future ?? Future<void>.value();
    },
    isWeb: isWeb,
  );
}

Orvano client(
  FakeHttp http, {
  TestWorld? world,
  SessionStorage? storage,
  Duration timeout = const Duration(seconds: 30),
  int maxAttempts = 3,
}) => createOrvano(
  endpoint: endpoint,
  project: project,
  httpClient: http,
  sessionStorage: storage,
  timeout: timeout,
  maxAttempts: maxAttempts,
  seams: (world ?? TestWorld()).seams(),
);

OrvanoServer server(FakeHttp http, {TestWorld? world, int maxAttempts = 3}) =>
    createOrvanoServer(
      endpoint: endpoint,
      project: project,
      apiKey: serverKey,
      httpClient: http,
      maxAttempts: maxAttempts,
      seams: (world ?? TestWorld()).seams(),
    );

Map<String, Object?> userJson({
  String id = 'usr_1',
  String? email = 'a@example.com',
  bool verified = false,
  String updatedAt = '2026-12-06T12:00:00Z',
}) => {
  'id': id,
  'project_id': project,
  'email': email,
  'email_verified': verified,
  'email_verified_at': verified ? '2026-12-06T12:00:00Z' : null,
  'has_password': true,
  'labels': <String>[],
  'created_at': '2026-12-06T12:00:00Z',
  'updated_at': updatedAt,
  'identities': <Object?>[],
  'blocked': false,
  'blocked_at': null,
  'last_sign_in_at': null,
  'password_changed_at': null,
};

Map<String, Object?> sessionJson({
  String id = 'ses_1',
  String userId = 'usr_1',
}) => {
  'id': id,
  'user_id': userId,
  'sign_in_method': 'password',
  'ip': '127.0.0.1',
  'user_agent': 'test',
  'created_at': '2026-12-06T12:00:00Z',
  'last_refreshed_at': '2026-12-06T12:00:00Z',
  'idle_expires_at': '2026-12-20T12:00:00Z',
  'expires_at': '2027-03-06T12:00:00Z',
};

/// A token answer (`UserTokens`), with tokens numbered [n].
Map<String, Object?> tokens(
  int n, {
  int expiresIn = 900,
  Map<String, Object?>? user,
  Map<String, Object?>? session,
}) => {
  'access_token': 'access_$n',
  'token_type': 'Bearer',
  'expires_in': expiresIn,
  'access_token_expires_at': '2026-12-06T12:15:00Z',
  'refresh_token': 'orr_refresh_$n',
  'session': session ?? sessionJson(),
  'user': user ?? userJson(),
};
