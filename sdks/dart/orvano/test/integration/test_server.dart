import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:crypto/crypto.dart';
import 'package:http/http.dart' as http;

/// The provisioned server `tools/Orvano.SdkTestServer` started (spec 0020, "Test server file").
final class TestServer {
  TestServer._(
    this.url,
    this.project,
    this.serverKey,
    this.mailpitUrl,
    this.redirectUrl,
    this.oauthProviders,
    this.oidcUrl,
    this.appScheme,
    this.agentToken,
    this.bucket,
  );

  /// Reads the file named by `ORVANO_TEST_SERVER`, else `.sdk-test-server.json` at the repo root.
  factory TestServer.read() {
    final path =
        Platform.environment['ORVANO_TEST_SERVER'] ??
        '../../../.sdk-test-server.json';
    final file = File(path);
    if (!file.existsSync()) {
      throw StateError(
        'No test server file at ${file.absolute.path}. Start one from the repo root with '
        '`dotnet run --project tools/Orvano.SdkTestServer` and wait for "Ready", or set ORVANO_TEST_SERVER.',
      );
    }
    final json = jsonDecode(file.readAsStringSync()) as Map<String, Object?>;
    return TestServer._(
      json['url']! as String,
      json['project']! as String,
      json['server_key']! as String,
      json['mailpit_url']! as String,
      json['redirect_url']! as String,
      (json['oauth_providers'] as String? ?? '').split(' '),
      json['oidc_url'] as String?,
      json['app_scheme'] as String?,
      json['agent_token'] as String?,
      json['bucket'] as String? ?? 'sdk-files',
    );
  }

  final String url;
  final String project;
  final String serverKey;

  /// An agent token holding `database.read` (spec 0033), when the server minted one.
  final String? agentToken;

  /// The bucket the server key uploads to (spec 0041). Every suite shares it: use unique names, never count the list.
  final String bucket;
  final String mailpitUrl;
  final String redirectUrl;

  /// The providers the stub serves (spec 0022), empty when the server started none.
  final List<String> oauthProviders;

  /// The stub provider's base address (spec 0025), null when the server predates it.
  final String? oidcUrl;

  /// The app scheme the project's ios and android platforms register (spec 0025).
  final String? appScheme;

  /// Spec 0025: an ID token as a native sign in sheet would give it, minted by the stub for [audience], with the raw
  /// nonce the app sends to Orvano. The stub is given the lowercase hex SHA-256 of that nonce, as the sheet would be.
  Future<({String idToken, String nonce})> nativeToken(
    String provider,
    String audience, {
    String? subject,
    String? email,
  }) async {
    final base = oidcUrl;
    if (base == null) {
      throw StateError(
        'This SDK test server has no oidc_url; restart tools/Orvano.SdkTestServer.',
      );
    }
    final nonce = base64Url
        .encode(List<int>.generate(32, (_) => _random.nextInt(256)))
        .replaceAll('=', '');
    final response = await http.post(
      Uri.parse('$base/$provider/native_token'),
      body: {
        'aud': audience,
        'nonce': sha256.convert(utf8.encode(nonce)).toString(),
        'sub': ?subject,
        'email': ?email,
      },
    );
    if (response.statusCode != 200) {
      throw StateError('The stub answered ${response.statusCode}.');
    }
    final json = jsonDecode(response.body) as Map<String, Object?>;
    return (idToken: json['id_token']! as String, nonce: nonce);
  }

  /// Follows [hops] `303` redirects by hand, as a browser would, and answers where the last one points.
  Future<Uri> followRedirects(Uri start, int hops) async {
    final client = http.Client();
    try {
      var next = start;
      for (var hop = 0; hop < hops; hop++) {
        final request = http.Request('GET', next)..followRedirects = false;
        final response = await client.send(request);
        await response.stream.drain<void>();
        final location = response.headers['location'];
        if (response.statusCode != 303 || location == null) {
          throw StateError('$next answered ${response.statusCode}.');
        }
        next = next.resolve(location);
      }
      return next;
    } finally {
      client.close();
    }
  }

  /// A fresh address for one test.
  String email(String what) =>
      '$what-${_random.nextInt(1 << 32).toRadixString(36)}@users.sdk-tests.localhost';

  /// A password the server accepts.
  String password() =>
      'pw ${_random.nextInt(1 << 32).toRadixString(36)} ${_random.nextInt(1 << 32)}';

  /// The link in the newest email to [to] whose text holds [action], waiting up to 15 seconds.
  Future<Uri> linkFor(String to, String action) async {
    final deadline = DateTime.now().add(const Duration(seconds: 15));
    while (DateTime.now().isBefore(deadline)) {
      final list =
          jsonDecode(await http.read(Uri.parse('$mailpitUrl/api/v1/messages')))
              as Map<String, Object?>;
      for (final message
          in (list['messages'] as List<Object?>? ?? const [])
              .cast<Map<String, Object?>>()) {
        final recipients = (message['To'] as List<Object?>? ?? const [])
            .cast<Map<String, Object?>>();
        if (!recipients.any((r) => r['Address'] == to)) {
          continue;
        }
        final full =
            jsonDecode(
                  await http.read(
                    Uri.parse('$mailpitUrl/api/v1/message/${message['ID']}'),
                  ),
                )
                as Map<String, Object?>;
        final match = RegExp(
          r'''https?://[^\s"'<>]+orvano_token=[^\s"'<>]+''',
        ).firstMatch(full['Text']! as String);
        if (match != null &&
            match.group(0)!.contains('orvano_action=$action')) {
          return Uri.parse(match.group(0)!);
        }
      }
      await Future<void>.delayed(const Duration(milliseconds: 250));
    }
    throw StateError('No $action email reached $to within 15 seconds.');
  }

  static final Random _random = Random.secure();
}
