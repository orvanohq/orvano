import 'dart:async';
import 'dart:convert';
import 'dart:math';

import 'package:http/http.dart' as http;

import '../core/core.dart';
import 'credentials.dart';
import 'errors.dart';
import 'seams.dart';
import 'signal.dart';
import 'validation.dart';
import 'version.dart';

/// The longest `Retry-After` a call waits for before it gives up (spec 0020, AC-6).
const Duration _longestRetryAfter = Duration(seconds: 10);

/// Implements the seam over `package:http` (spec 0020): builds each request, retries when that is safe, aborts on the
/// call's trigger, and turns every failure into an [OrvanoException]. [Orvano] and [OrvanoServer] each make one; build
/// your own only to put generated services on a client of your choice.
final class HttpTransport implements Transport {
  /// A transport that sends [apiKey] (a server key) on authenticated calls, or no credential when it is null.
  HttpTransport({
    required String endpoint,
    required String project,
    String? apiKey,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  }) : this._(
         endpoint: checkEndpoint(
           endpoint,
           allowInsecureHttp: allowInsecureHttp,
         ),
         project: checkProject(project),
         credentials: KeyCredentials(
           apiKey == null ? null : checkApiKey(apiKey),
         ),
         httpClient: httpClient,
         timeout: checkTimeout(timeout),
         maxAttempts: checkMaxAttempts(maxAttempts),
         seams: Seams(),
       );

  HttpTransport._({
    required this.endpoint,
    required this.project,
    required Credentials credentials,
    required http.Client? httpClient,
    required Duration timeout,
    required int maxAttempts,
    required Seams seams,
  }) : _credentials = credentials,
       _client = httpClient ?? http.Client(),
       _ownsClient = httpClient == null,
       _timeout = timeout,
       _maxAttempts = maxAttempts,
       _seams = seams {
    credentials.attach(_sendDirect);
  }

  /// The endpoint, such as `https://orvano.example.com`, with no trailing `/`.
  final String endpoint;

  /// The project every project call names in `Orvano-Project`.
  final String project;

  final Credentials _credentials;
  final http.Client _client;
  final bool _ownsClient;
  final Duration _timeout;
  final int _maxAttempts;
  final Seams _seams;
  final CallSignals _signals = CallSignals();

  /// The `Retry-After` of each failure that had one, for the retry wait.
  final Expando<Duration> _retryAfter = Expando<Duration>();

  /// Whether [close] was called.
  bool get isClosed => _signals.isClosed;

  @override
  Future<Object?> request(ApiCall call) async {
    if (isClosed) {
      throw StateError('This Orvano client is closed.');
    }
    checkPath(call.operation, call.path);
    final signal = CallSignal(call.abortTrigger, _signals);
    try {
      return await _request(call, signal);
    } finally {
      signal.end();
    }
  }

  Future<Object?> _request(ApiCall call, CallSignal signal) async {
    // A trigger that completed before the call fires the signal one microtask later: let it, then send nothing.
    await Future<void>.value();
    signal.check();
    final owner = CallOwner();
    await signal.race(_credentials.prepare(call, signal, owner));
    final intercepted = _credentials.intercept(call, signal);
    if (intercepted != null) {
      return signal.race(intercepted);
    }
    return _run(call, signal, owner: owner, attemptTimeout: _timeout);
  }

  /// Aborts every call in flight with [OrvanoAbortedException], waits for the credentials' pending work, and closes
  /// the HTTP client when this transport made it. A call afterwards throws [StateError].
  Future<void> close() async {
    if (isClosed) {
      return;
    }
    _signals.close();
    await _credentials.close();
    if (_ownsClient) {
      _client.close();
    }
  }

  Future<Object?> _sendDirect(
    ApiCall call, {
    required CallSignal signal,
    required Duration attemptTimeout,
    required Duration window,
  }) {
    if (isClosed) {
      throw StateError('This Orvano client is closed.');
    }
    final timeout = attemptTimeout < _timeout ? attemptTimeout : _timeout;
    return _run(call, signal, attemptTimeout: timeout, window: window);
  }

  /// Every attempt of one call (spec 0020, AC-4, AC-6, AC-12). Without an [owner] the credentials take no part.
  Future<Object?> _run(
    ApiCall call,
    CallSignal signal, {
    CallOwner? owner,
    required Duration attemptTimeout,
    Duration? window,
  }) async {
    final hooks = owner != null;
    final key = call.idempotent && !call.dryRun
        ? call.idempotencyKey ?? _makeKey()
        : null;
    // The refresh call (a window) is the one unkeyed change that repeats: inside the server's reuse grace (AC-12).
    final safe =
        window != null || call.method == 'GET' || key != null || call.dryRun;
    // A stream upload can be read once, so its call is sent once (spec 0041).
    final once = call.form != null && !call.form!.isReplayable;
    final firstAt = _seams.now();
    var attempts = 0;
    var repeated = false;
    OrvanoException? failure;
    while (true) {
      signal.check();
      final attempt = hooks ? _credentials.begin(call) : Attempt(null, null);
      if (call.authenticated) {
        owner?.check(attempt.user, failure);
      }
      attempt.sentAt = _seams.now();
      attempts++;
      try {
        final json = await _attempt(
          call,
          key,
          attempt.bearer,
          attemptTimeout,
          signal,
        );
        if (hooks) {
          await _credentials.succeeded(call, json, attempt);
        }
        return json;
      } on OrvanoAbortedException {
        rethrow;
      } on OrvanoException catch (error) {
        failure ??= error;
        if (hooks &&
            !repeated &&
            !once &&
            call.authenticated &&
            error is OrvanoApiException &&
            error.status == 401) {
          if (await signal.race(
            _credentials.unauthorized(call, attempt, error, signal),
          )) {
            repeated = true;
            attempts--;
            continue;
          }
          rethrow;
        }
        if (once ||
            !safe ||
            attempts >= _maxAttempts ||
            !isPassingFailure(error)) {
          rethrow;
        }
        final wait = _retryWait(error, attempts);
        if (wait == null) {
          rethrow;
        }
        if (window != null &&
            _seams.now().add(wait).difference(firstAt) >= window) {
          rethrow;
        }
        await signal.race(_seams.delay(wait));
      }
    }
  }

  /// `Retry-After` when the answer had one (null over 10 seconds: no retry), else equal jitter: half of
  /// `min(5 s, 500 ms × 2^(n - 1))` plus a random part up to the other half.
  Duration? _retryWait(OrvanoException error, int retry) {
    final retryAfter = _retryAfter[error];
    if (retryAfter != null) {
      return retryAfter > _longestRetryAfter ? null : retryAfter;
    }
    final ceiling = min(5000, 500 * pow(2, retry - 1)).toInt();
    final half = ceiling / 2;
    return Duration(
      microseconds: ((half + _seams.random.nextDouble() * half) * 1000).round(),
    );
  }

  /// One request and its answer (spec 0020, AC-3, AC-5, AC-7).
  Future<Object?> _attempt(
    ApiCall call,
    String? key,
    String? bearer,
    Duration timeout,
    CallSignal signal,
  ) async {
    final abort = Completer<void>();
    var timedOut = false;
    final timer = Timer(timeout, () {
      timedOut = true;
      if (!abort.isCompleted) {
        abort.complete();
      }
    });
    signal.fired.then((_) {
      if (!abort.isCompleted) {
        abort.complete();
      }
    });
    Object stopped() => timedOut && !signal.isFired
        ? OrvanoNetworkException(
            isTimeout: true,
            cause: TimeoutException('The attempt passed $timeout.', timeout),
          )
        : const OrvanoAbortedException();

    final http.BaseRequest request;
    Stream<List<int>>? upload;
    final form = call.form;
    if (form != null) {
      // Spec 0041: the multipart body streams with its exact length, which an idempotent upload needs.
      final encoded = form.encode(_makeBoundary());
      request =
          http.AbortableStreamedRequest(
              call.method,
              _url(call),
              abortTrigger: abort.future,
            )
            ..followRedirects = false
            ..headers.addAll(_headers(call, key, bearer))
            ..headers['Content-Type'] = encoded.contentType
            ..contentLength = encoded.length;
      upload = encoded.body;
    } else {
      final plain =
          http.AbortableRequest(
              call.method,
              _url(call),
              abortTrigger: abort.future,
            )
            ..followRedirects = false
            ..headers.addAll(_headers(call, key, bearer));
      if (call.body != null) {
        plain.bodyBytes = utf8.encode(jsonEncode(call.body));
      }
      request = plain;
    }

    final int status;
    final Map<String, String> headers;
    final Uint8List bytes;
    try {
      final sent = _client.send(request);
      if (upload != null && request is http.StreamedRequest) {
        // A failed read of the upload fails the send, which reports it.
        unawaited(upload.pipe(request.sink).catchError((Object _) {}));
      }
      final response = await raceAgainst(sent, abort.future, stopped);
      status = response.statusCode;
      headers = response.headers;
      bytes = await raceAgainst(
        response.stream.toBytes(),
        abort.future,
        stopped,
      );
    } on OrvanoException {
      rethrow;
    } on http.RequestAbortedException {
      throw stopped();
    } on Exception catch (cause) {
      if (abort.isCompleted) {
        throw stopped();
      }
      throw OrvanoNetworkException(isTimeout: false, cause: cause);
    } finally {
      timer.cancel();
    }
    return _read(status, headers, bytes, binary: call.binaryAnswer);
  }

  Uri _url(ApiCall call) {
    final url = Uri.parse('$endpoint${call.path}');
    return call.query.isEmpty ? url : url.replace(queryParameters: call.query);
  }

  Map<String, String> _headers(ApiCall call, String? key, String? bearer) {
    const own = {
      'authorization',
      'orvano-project',
      'idempotency-key',
      'orvano-dry-run',
    };
    final headers = <String, String>{
      for (final MapEntry(:key, :value) in call.headers.entries)
        if (!own.contains(key.toLowerCase())) key: value,
      'Accept': call.binaryAnswer ? '*/*' : 'application/json',
    };
    if (call.body != null) {
      headers['Content-Type'] = 'application/json';
    }
    if (call.projectScope != ProjectScope.none) {
      headers['Orvano-Project'] = project;
    }
    if (bearer != null) {
      headers['Authorization'] = 'Bearer $bearer';
    }
    if (key != null) {
      headers['Idempotency-Key'] = key;
    }
    if (call.dryRun) {
      headers['Orvano-Dry-Run'] = 'true';
    }
    if (!_seams.isWeb) {
      headers['User-Agent'] = 'orvano-dart/$orvanoSdkVersion';
    }
    return headers;
  }

  /// The decoded answer, or the exception it means.
  Object? _read(
    int status,
    Map<String, String> headers,
    Uint8List bytes, {
    bool binary = false,
  }) {
    final requestId = headers['orvano-request-id'];
    if (status >= 200 && status < 300) {
      if (status == 202 || status == 204) {
        return null;
      }
      if (binary) {
        return bytes;
      }
      if (bytes.isEmpty) {
        return null;
      }
      try {
        return jsonDecode(utf8.decode(bytes));
      } on FormatException {
        throw OrvanoResponseException(status: status, requestId: requestId);
      }
    }
    final retryAfter = _readRetryAfter(headers['retry-after']);
    final OrvanoException error =
        (status >= 400
            ? _readProblem(status, headers, bytes, retryAfter)
            : null) ??
        OrvanoResponseException(status: status, requestId: requestId);
    if (retryAfter != null) {
      _retryAfter[error] = retryAfter;
    }
    throw error;
  }

  OrvanoApiException? _readProblem(
    int status,
    Map<String, String> headers,
    Uint8List bytes,
    Duration? retryAfter,
  ) {
    final mediaType = (headers['content-type'] ?? '')
        .split(';')
        .first
        .trim()
        .toLowerCase();
    if (mediaType != 'application/problem+json') {
      return null;
    }
    final Object? body;
    try {
      body = jsonDecode(utf8.decode(bytes));
    } on FormatException {
      return null;
    }
    if (body is! Map<String, Object?> || body['code'] is! String) {
      return null;
    }
    String? text(Object? value) => value is String ? value : null;
    final errors = body['errors'];
    return OrvanoApiException(
      status: status,
      code: body['code']! as String,
      title: text(body['title']),
      detail: text(body['detail']),
      hint: text(body['hint']),
      docsUrl: text(body['docs_url']),
      requestId: text(body['request_id']) ?? headers['orvano-request-id'],
      fieldErrors: [
        if (errors is List<Object?>)
          for (final item in errors)
            if (item is Map<String, Object?>)
              OrvanoFieldError(
                inValue: text(item['in']) ?? '',
                field: text(item['field']) ?? '',
                code: text(item['code']) ?? '',
                detail: text(item['detail']) ?? '',
              ),
      ],
      retryAfter: retryAfter,
    );
  }

  /// A multipart boundary: `orvano-` and 24 random hex characters.
  String _makeBoundary() =>
      'orvano-${[for (var i = 0; i < 12; i++) _seams.secureRandom.nextInt(256).toRadixString(16).padLeft(2, '0')].join()}';

  /// 16 bytes of the secure random source as 32 lowercase hex characters.
  String _makeKey() => [
    for (var i = 0; i < 16; i++)
      _seams.secureRandom.nextInt(256).toRadixString(16).padLeft(2, '0'),
  ].join();
}

/// `Retry-After` as a whole number of seconds from 0 to 2,147,483,647; anything else is absent (spec 0020, AC-5).
Duration? _readRetryAfter(String? value) {
  if (value == null || !RegExp(r'^[0-9]{1,10}$').hasMatch(value.trim())) {
    return null;
  }
  final seconds = int.parse(value.trim());
  return seconds > 2147483647 ? null : Duration(seconds: seconds);
}

/// A failure that may pass if tried again (spec 0020, AC-6): no answer, a `503`, a `502` or `504` without a problem,
/// a `429` `rate_limit.exceeded` or a `409` `idempotency.in_progress`.
bool isPassingFailure(OrvanoException error) => switch (error) {
  OrvanoNetworkException() => true,
  OrvanoResponseException(:final status) =>
    status == 502 || status == 503 || status == 504,
  OrvanoApiException(:final status, :final code) =>
    status == 503 ||
        (status == 429 && code == 'rate_limit.exceeded') ||
        (status == 409 && code == 'idempotency.in_progress'),
  _ => false,
};

/// Makes a transport with test seams (spec 0020, "Test seams"). Not exported.
HttpTransport createHttpTransport({
  required String endpoint,
  required String project,
  required Credentials credentials,
  required http.Client? httpClient,
  required Duration timeout,
  required int maxAttempts,
  required Seams seams,
}) => HttpTransport._(
  endpoint: endpoint,
  project: project,
  credentials: credentials,
  httpClient: httpClient,
  timeout: timeout,
  maxAttempts: maxAttempts,
  seams: seams,
);

/// A `2xx` answer to a tus request (spec 0045): its status and headers, names in lowercase.
final class TusAnswer {
  /// An answer.
  const TusAnswer(this.status, this.headers);

  /// The status.
  final int status;

  /// The headers, names in lowercase.
  final Map<String, String> headers;
}

/// Sends one tus 1.0.0 request of a resumable upload (spec 0045, AC-21) with [transport]'s endpoint, project,
/// credentials and `401` recovery, but no retries (the upload decides what to send again) and [timeout] for the
/// attempt. A refusal throws like any call; a HEAD's refusal has no body, so it throws [OrvanoResponseException]
/// with its status. Every request of one upload shares its [owner], so none is sent as another user. Not exported: it
/// stays outside the `Transport` seam.
Future<TusAnswer> sendTus(
  HttpTransport transport, {
  required String operation,
  required String method,
  required String path,
  required Map<String, String> headers,
  Uint8List? body,
  required Duration timeout,
  required CallOwner owner,
  Future<void>? abortTrigger,
}) async {
  if (transport.isClosed) {
    throw StateError('This Orvano client is closed.');
  }
  checkPath(operation, path);
  // What the credentials see: the call this request belongs to. A HEAD reads like a GET.
  final call = ApiCall(
    operation: operation,
    method: method == 'HEAD' ? 'GET' : method,
    path: path,
    projectScope: ProjectScope.required,
  );
  final signal = CallSignal(abortTrigger, transport._signals);
  try {
    return await transport._sendTus(
      call,
      method,
      headers,
      body,
      timeout,
      owner,
      signal,
    );
  } finally {
    signal.end();
  }
}

extension on HttpTransport {
  Future<TusAnswer> _sendTus(
    ApiCall call,
    String method,
    Map<String, String> headers,
    Uint8List? body,
    Duration timeout,
    CallOwner owner,
    CallSignal signal,
  ) async {
    await Future<void>.value();
    signal.check();
    await signal.race(_credentials.prepare(call, signal, owner));
    var repeated = false;
    OrvanoException? failure;
    while (true) {
      signal.check();
      final attempt = _credentials.begin(call);
      owner.check(attempt.user, failure);
      attempt.sentAt = _seams.now();
      try {
        final answer = await _attemptTus(
          call,
          method,
          headers,
          body,
          attempt.bearer,
          timeout,
          signal,
        );
        return answer;
      } on OrvanoAbortedException {
        rethrow;
      } on OrvanoException catch (error) {
        failure = error;
        final unauthorized =
            (error is OrvanoApiException && error.status == 401) ||
            (error is OrvanoResponseException && error.status == 401);
        if (!repeated && unauthorized) {
          final problem = error is OrvanoApiException
              ? error
              : OrvanoApiException(
                  status: 401,
                  code: 'auth.token_invalid',
                  fieldErrors: const [],
                );
          if (await signal.race(
            _credentials.unauthorized(call, attempt, problem, signal),
          )) {
            repeated = true;
            continue;
          }
        }
        rethrow;
      }
    }
  }

  Future<TusAnswer> _attemptTus(
    ApiCall call,
    String method,
    Map<String, String> tusHeaders,
    Uint8List? body,
    String? bearer,
    Duration timeout,
    CallSignal signal,
  ) async {
    final abort = Completer<void>();
    var timedOut = false;
    final timer = Timer(timeout, () {
      timedOut = true;
      if (!abort.isCompleted) {
        abort.complete();
      }
    });
    signal.fired.then((_) {
      if (!abort.isCompleted) {
        abort.complete();
      }
    });
    Object stopped() => timedOut && !signal.isFired
        ? OrvanoNetworkException(
            isTimeout: true,
            cause: TimeoutException('The attempt passed $timeout.', timeout),
          )
        : const OrvanoAbortedException();

    final request =
        http.AbortableRequest(
            method,
            Uri.parse('$endpoint${call.path}'),
            abortTrigger: abort.future,
          )
          ..followRedirects = false
          ..headers.addAll(_headers(call, null, bearer))
          ..headers.addAll(tusHeaders)
          ..headers['Tus-Resumable'] = '1.0.0';
    if (body != null) {
      request
        ..headers['Content-Type'] = 'application/offset+octet-stream'
        ..bodyBytes = body;
    }

    final int status;
    final Map<String, String> headers;
    final Uint8List bytes;
    try {
      final response = await raceAgainst(
        _client.send(request),
        abort.future,
        stopped,
      );
      status = response.statusCode;
      headers = response.headers;
      bytes = await raceAgainst(
        response.stream.toBytes(),
        abort.future,
        stopped,
      );
    } on OrvanoException {
      rethrow;
    } on http.RequestAbortedException {
      throw stopped();
    } on Exception catch (cause) {
      if (abort.isCompleted) {
        throw stopped();
      }
      throw OrvanoNetworkException(isTimeout: false, cause: cause);
    } finally {
      timer.cancel();
    }
    if (status >= 200 && status < 300) {
      return TusAnswer(status, {
        for (final MapEntry(:key, :value) in headers.entries)
          key.toLowerCase(): value,
      });
    }
    _read(status, headers, bytes);
    throw OrvanoResponseException(
      status: status,
      requestId: headers['orvano-request-id'],
    );
  }
}

/// [transport]'s attempt timeout, for the tus chunk timeouts. Not exported.
Duration attemptTimeoutOf(HttpTransport transport) => transport._timeout;

/// [transport]'s test seams, for the waits between tus attempts. Not exported.
Seams seamsOf(HttpTransport transport) => transport._seams;
