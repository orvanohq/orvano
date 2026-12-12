// The runtime check function for dart3 (spec 0055, AC-3 and AC-12): its version, and outbound HTTP through a plain
// HttpClient, which must find the sandbox's proxy through the shim's HttpOverrides.
import 'dart:convert';
import 'dart:io';

Future<void> handle(HttpRequest request) async {
  final to = request.uri.queryParameters['to'];
  switch (request.uri.path) {
    case '/version':
      // Left open on purpose: the shim closes it.
      request.response.write(jsonEncode({'version': Platform.version.split(' ').first}));
      return;
    case '/fetch':
      final client = HttpClient();
      try {
        final outbound = await client.getUrl(Uri.parse(to!));
        final answer = await outbound.close();
        final body = await answer.transform(utf8.decoder).join();
        request.response.write(jsonEncode({'status': answer.statusCode, 'body': body}));
      } finally {
        client.close();
      }
      await request.response.close();
      return;
    case '/throw':
      throw StateError('runtime-check-error');
    default:
      request.response.write('hi');
      await request.response.close();
  }
}
