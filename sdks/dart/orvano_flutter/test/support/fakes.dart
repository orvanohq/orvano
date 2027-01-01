import 'dart:async';
import 'dart:convert';

import 'package:flutter/services.dart';
import 'package:flutter_secure_storage_platform_interface/flutter_secure_storage_platform_interface.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:google_sign_in_platform_interface/google_sign_in_platform_interface.dart';
import 'package:http/http.dart' as http;
import 'package:sign_in_with_apple/sign_in_with_apple.dart';

const String endpoint = 'https://orvano.example.com';
const String project = 'prj_0123456789abcdefghjkmnpqrs';
const String scheme = 'com.example.app';

/// One request the fake server got.
final class Seen {
  Seen(this.method, this.path, this.json);

  final String method;
  final String path;
  final Map<String, Object?>? json;
}

/// What the fake server answers: a status and a JSON body.
typedef Answer = (int, Object?);

/// A fake Orvano behind an `http.Client`: each request goes to [route].
final class FakeServer extends http.BaseClient {
  FakeServer([Answer Function(Seen request)? route])
    : route = route ?? defaultRoute;

  Answer Function(Seen request) route;
  final List<Seen> seen = <Seen>[];

  List<Seen> to(String path) =>
      seen.where((request) => request.path == path).toList();

  @override
  Future<http.StreamedResponse> send(http.BaseRequest request) async {
    final bytes = await request.finalize().toBytes();
    final text = utf8.decode(bytes);
    final request0 = Seen(
      request.method,
      request.url.path,
      text.isEmpty ? null : jsonDecode(text) as Map<String, Object?>,
    );
    seen.add(request0);
    final (status, body) = route(request0);
    final out = body == null ? <int>[] : utf8.encode(jsonEncode(body));
    return http.StreamedResponse(
      Stream<List<int>>.value(out),
      status,
      headers: <String, String>{
        if (body != null)
          'content-type': status >= 400
              ? 'application/problem+json'
              : 'application/json',
      },
    );
  }

  static Answer defaultRoute(Seen request) {
    final path = request.path;
    if (path.endsWith('/id_token')) {
      return (201, tokens(1));
    }
    if (path == '/v1/auth/oauth/sign_in') {
      return (201, tokens(2, user: userJson(id: 'usr_oauth')));
    }
    if (path.startsWith('/v1/auth/oauth/')) {
      return (
        201,
        <String, Object?>{
          'authorization_url': 'https://accounts.example.test/authorize?s=1',
          'expires_at': '2099-01-01T00:00:00Z',
        },
      );
    }
    if (path == '/v1/auth/email/verify') {
      return (200, userJson(id: 'usr_verified', verified: true));
    }
    if (path == '/v1/auth/magic_link/sign_in') {
      return (201, tokens(3, user: userJson(id: 'usr_magic')));
    }
    if (path == '/v1/auth/session' && request.method == 'DELETE') {
      return (204, null);
    }
    return (404, problem('not_found'));
  }
}

Map<String, Object?> problem(String code, {String? detail}) => {
  'type': 'about:blank',
  'title': 'Refused',
  'status': 400,
  'code': code,
  'detail': ?detail,
  'hint': 'A hint.',
};

Map<String, Object?> userJson({
  String id = 'usr_1',
  String email = 'a@example.com',
  bool verified = true,
}) => {
  'id': id,
  'project_id': project,
  'email': email,
  'email_verified': verified,
  'email_verified_at': verified ? '2026-12-06T12:00:00Z' : null,
  'has_password': false,
  'labels': <String>[],
  'created_at': '2026-12-06T12:00:00Z',
  'updated_at': '2026-12-06T12:00:00Z',
  'identities': <Object?>[],
  'blocked': false,
  'blocked_at': null,
  'last_sign_in_at': null,
  'password_changed_at': null,
};

Map<String, Object?> tokens(int n, {Map<String, Object?>? user}) => {
  'access_token': 'access_$n',
  'token_type': 'Bearer',
  'expires_in': 900,
  'access_token_expires_at': '2099-01-01T00:15:00Z',
  'refresh_token': 'orr_refresh_$n',
  'session': {
    'id': 'ses_$n',
    'user_id': user?['id'] ?? 'usr_1',
    'sign_in_method': 'google',
    'ip': '127.0.0.1',
    'user_agent': 'test',
    'created_at': '2026-12-06T12:00:00Z',
    'last_refreshed_at': '2026-12-06T12:00:00Z',
    'idle_expires_at': '2099-01-01T00:00:00Z',
    'expires_at': '2099-01-01T00:00:00Z',
  },
  'user': user ?? userJson(),
};

/// The stored session value for [tokens] `n`, as the Dart core writes it.
String storedSession(int n, {Map<String, Object?>? user}) {
  final t = tokens(n, user: user);
  return jsonEncode({
    'version': 1,
    'access_token': t['access_token'],
    'access_token_expires_at': t['access_token_expires_at'],
    'refresh_token': t['refresh_token'],
    'session': t['session'],
    'user': t['user'],
  });
}

/// Secure storage in memory: records the options of every call and can fail.
final class FakeSecureStorage extends FlutterSecureStoragePlatform {
  final Map<String, String> data = <String, String>{};
  final List<(String, String, Map<String, String>)> calls = [];
  PlatformException? failReads;

  /// How many reads fail with [failReads]; null for all of them.
  int? failedReads;
  PlatformException? failDeletes;

  @override
  Future<String?> read({
    required String key,
    required Map<String, String> options,
  }) async {
    calls.add(('read', key, options));
    final fail = failReads;
    final left = failedReads;
    if (fail != null && left != 0) {
      failedReads = left == null ? null : left - 1;
      throw fail;
    }
    return data[key];
  }

  @override
  Future<void> write({
    required String key,
    required String value,
    required Map<String, String> options,
  }) async {
    calls.add(('write', key, options));
    data[key] = value;
  }

  @override
  Future<void> delete({
    required String key,
    required Map<String, String> options,
  }) async {
    calls.add(('delete', key, options));
    final fail = failDeletes;
    if (fail != null) {
      throw fail;
    }
    data.remove(key);
  }

  @override
  Future<bool> containsKey({
    required String key,
    required Map<String, String> options,
  }) async => data.containsKey(key);

  @override
  Future<Map<String, String>> readAll({
    required Map<String, String> options,
  }) async => Map<String, String>.of(data);

  @override
  Future<void> deleteAll({required Map<String, String> options}) async =>
      data.clear();
}

/// Google's platform implementation, faked.
final class FakeGoogle extends Fake implements GoogleSignInPlatform {
  final List<InitParameters> inits = <InitParameters>[];
  int signOuts = 0;
  String? idToken = 'google.id.token';
  GoogleSignInException? fail;
  Completer<void>? hold;

  @override
  Future<void> init(InitParameters params) async => inits.add(params);

  @override
  Future<AuthenticationResults> authenticate(
    AuthenticateParameters params,
  ) async {
    await hold?.future;
    final error = fail;
    if (error != null) {
      throw error;
    }
    return AuthenticationResults(
      user: const GoogleSignInUserData(email: 'a@example.com', id: 'g1'),
      authenticationTokens: AuthenticationTokenData(idToken: idToken),
    );
  }

  @override
  Future<void> signOut(SignOutParams params) async => signOuts++;
}

/// Apple's sign in sheet, faked.
final class FakeApple {
  final List<String> nonces = <String>[];
  final List<List<AppleIDAuthorizationScopes>> scopes = [];
  String? identityToken = 'apple.id.token';
  String? givenName = 'Grace';
  String? familyName = 'Hopper';
  Object? fail;

  Future<AuthorizationCredentialAppleID> call({
    required List<AppleIDAuthorizationScopes> scopes,
    required String nonce,
  }) async {
    this.scopes.add(scopes);
    nonces.add(nonce);
    final error = fail;
    if (error != null) {
      throw error;
    }
    return AuthorizationCredentialAppleID(
      userIdentifier: 'a1',
      givenName: givenName,
      familyName: familyName,
      authorizationCode: 'code',
      email: null,
      identityToken: identityToken,
      state: null,
    );
  }
}

/// The browser tab, faked: answers [returned] or throws [fail].
final class FakeBrowser {
  final List<(String, String)> opened = <(String, String)>[];
  String returned = '$scheme://auth/?orvano_token=orc_code&orvano_action=oauth';
  Object? fail;

  Future<String> call({
    required String url,
    required String callbackUrlScheme,
  }) async {
    opened.add((url, callbackUrlScheme));
    final error = fail;
    if (error != null) {
      throw error;
    }
    return returned;
  }
}
