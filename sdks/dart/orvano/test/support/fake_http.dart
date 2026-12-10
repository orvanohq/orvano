import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;

/// One request the fake client saw.
final class Sent {
  Sent(
    this.method,
    this.url,
    this.headers,
    this.body,
    this.abortTrigger,
    this.followRedirects, {
    this.bytes = const [],
    this.contentLength,
  });

  final String method;
  final Uri url;

  /// Header names as sent.
  final Map<String, String> headers;

  /// The body bytes, decoded as UTF-8 (bytes that are not UTF-8 become U+FFFD).
  final String body;

  /// The body bytes as sent.
  final List<int> bytes;

  /// The request's declared `Content-Length`, or null for none.
  final int? contentLength;
  final Future<void>? abortTrigger;
  final bool followRedirects;

  /// The decoded JSON body, or null for none.
  Object? get json => body.isEmpty ? null : jsonDecode(body);

  /// A header by name, ignoring case.
  String? header(String name) {
    for (final MapEntry(:key, :value) in headers.entries) {
      if (key.toLowerCase() == name.toLowerCase()) {
        return value;
      }
    }
    return null;
  }
}

/// Answers one request.
typedef Reply = Future<http.StreamedResponse> Function(Sent request);

/// An `http.Client` that records every request and answers from a queue of [Reply]s (spec 0020, "Critical test
/// scenarios"). When the queue is empty it fails the request.
final class FakeHttp extends http.BaseClient {
  FakeHttp([List<Reply> replies = const []]) : _replies = [...replies];

  final List<Reply> _replies;
  final List<Sent> sent = [];
  bool closed = false;

  void add(Reply reply) => _replies.add(reply);

  @override
  Future<http.StreamedResponse> send(http.BaseRequest request) async {
    final bytes = await request.finalize().toBytes();
    final trigger = request is http.Abortable ? request.abortTrigger : null;
    final seen = Sent(
      request.method,
      request.url,
      Map.of(request.headers),
      utf8.decode(bytes, allowMalformed: true),
      trigger,
      request.followRedirects,
      bytes: bytes,
      contentLength: request.contentLength,
    );
    sent.add(seen);
    if (_replies.isEmpty) {
      throw StateError('No reply queued for ${request.method} ${request.url}.');
    }
    return _replies.removeAt(0)(seen);
  }

  @override
  void close() => closed = true;
}

/// A JSON answer.
Reply json(
  Object? body, {
  int status = 200,
  Map<String, String> headers = const {},
}) =>
    (_) async => http.StreamedResponse(
      Stream.value(utf8.encode(jsonEncode(body))),
      status,
      headers: {'content-type': 'application/json', ...headers},
    );

/// A raw answer.
Reply raw(
  int status, {
  List<int> body = const [],
  Map<String, String> headers = const {},
}) =>
    (_) async =>
        http.StreamedResponse(Stream.value(body), status, headers: headers);

/// A problem answer (spec 0006).
Reply problem(
  int status,
  String code, {
  Map<String, String> headers = const {},
  Map<String, Object?> extra = const {},
}) =>
    (_) async => http.StreamedResponse(
      Stream.value(
        utf8.encode(
          jsonEncode({
            'type': 'https://orvano.dev/errors/$code',
            'title': 'Title of $code',
            'status': status,
            'code': code,
            'detail': 'Detail of $code',
            'hint': 'Hint of $code',
            'docs_url': 'https://orvano.dev/docs/errors/$code',
            'request_id': 'req_1',
            ...extra,
          }),
        ),
      ),
      status,
      headers: {'content-type': 'application/problem+json', ...headers},
    );

/// No answer: the connection fails.
Reply fails() =>
    (request) async =>
        throw http.ClientException('Connection refused', request.url);

/// Answers only when the request is aborted, as a real client does.
Reply hangs() => (request) {
  final done = Completer<http.StreamedResponse>();
  request.abortTrigger?.whenComplete(() {
    if (!done.isCompleted) {
      done.completeError(http.RequestAbortedException(request.url));
    }
  });
  return done.future;
};

/// Never answers, even when aborted: an HTTP client that ignores aborts.
Reply never() =>
    (_) => Completer<http.StreamedResponse>().future;

/// Runs [before] when the request arrives, then answers with [reply].
Reply then(void Function(Sent request) before, Reply reply) => (request) {
  before(request);
  return reply(request);
};
