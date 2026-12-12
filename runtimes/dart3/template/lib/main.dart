import 'dart:convert';
import 'dart:io';

/// An Orvano function on Dart 3. Orvano calls handle for every request; answer on request.response.
/// Outbound HttpClient calls go through the sandbox's proxy on their own.
Future<void> handle(HttpRequest request) async {
  request.response.headers.contentType = ContentType.json;
  request.response.write(jsonEncode({
    'message': 'Hello from Orvano',
    'method': request.method,
    'path': request.uri.path,
  }));
  await request.response.close();
}
