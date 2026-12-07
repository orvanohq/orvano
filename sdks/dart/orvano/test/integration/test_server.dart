import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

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
    );
  }

  final String url;
  final String project;
  final String serverKey;
  final String mailpitUrl;
  final String redirectUrl;

  /// The providers the stub serves (spec 0022), empty when the server started none.
  final List<String> oauthProviders;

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
