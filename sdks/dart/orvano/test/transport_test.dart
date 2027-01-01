import 'dart:convert';
import 'dart:io';

import 'package:orvano/orvano.dart';
import 'package:orvano/src/client/orvano_server.dart';
import 'package:orvano/src/client/version.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// Construction, request shape, errors, idempotency keys, retries and timeouts (spec 0020, AC-1 to AC-7).
void main() {
  group('construction', () {
    Orvano build(
      String endpoint, {
      bool insecure = false,
      String project = project,
    }) => Orvano(
      endpoint: endpoint,
      project: project,
      allowInsecureHttp: insecure,
    );

    test('a good endpoint loses its trailing slash', () {
      expect(
        build('https://orvano.example.com/').endpoint,
        'https://orvano.example.com',
      );
      expect(
        build('https://orvano.example.com:8443').endpoint,
        'https://orvano.example.com:8443',
      );
      expect(build('https://orvano.example.com').project, project);
    });

    for (final bad in [
      'orvano.example.com',
      '/v1',
      'ftp://orvano.example.com',
      'https://orvano.example.com/api',
      'https://orvano.example.com?x=1',
      'https://orvano.example.com#top',
      'https://user:pass@orvano.example.com',
      'http://orvano.example.com',
      'http://10.0.2.2:8080',
    ]) {
      test('$bad is refused', () {
        expect(
          () => build(bad),
          throwsA(
            isA<ArgumentError>().having((e) => e.name, 'name', 'endpoint'),
          ),
        );
      });
    }

    for (final loopback in [
      'http://127.0.0.1:8080',
      'http://[::1]:8080',
      'http://localhost:8080',
      'http://app.localhost',
    ]) {
      test(
        '$loopback is allowed over http',
        () => expect(build(loopback).endpoint, loopback),
      );
    }

    test('allowInsecureHttp allows http to any host', () {
      expect(
        build('http://10.0.2.2:8080', insecure: true).endpoint,
        'http://10.0.2.2:8080',
      );
    });

    test('a bad project, timeout or attempt count is refused', () {
      expect(
        () => build(endpoint, project: 'prj_short'),
        throwsA(isA<ArgumentError>().having((e) => e.name, 'name', 'project')),
      );
      expect(
        () => Orvano(
          endpoint: endpoint,
          project: project,
          timeout: Duration.zero,
        ),
        throwsA(isA<ArgumentError>().having((e) => e.name, 'name', 'timeout')),
      );
      expect(
        () => Orvano(endpoint: endpoint, project: project, maxAttempts: 0),
        throwsA(
          isA<ArgumentError>().having((e) => e.name, 'name', 'maxAttempts'),
        ),
      );
    });

    test('a bad server key is refused without repeating it', () {
      expect(
        () => OrvanoServer(
          endpoint: endpoint,
          project: project,
          apiKey: 'ork_secret',
        ),
        throwsA(
          isA<ArgumentError>()
              .having((e) => e.name, 'name', 'apiKey')
              .having(
                (e) => e.toString(),
                'text',
                isNot(contains('ork_secret')),
              ),
        ),
      );
    });

    test('a bad agent token is refused without repeating it', () {
      expect(
        () => OrvanoServer(
          endpoint: endpoint,
          project: project,
          agentToken: 'ora_secret',
        ),
        throwsA(
          isA<ArgumentError>()
              .having((e) => e.name, 'name', 'agentToken')
              .having(
                (e) => e.toString(),
                'text',
                isNot(contains('ora_secret')),
              ),
        ),
      );
    });

    test('a server client takes exactly one of a key and an agent token', () {
      expect(
        () => OrvanoServer(endpoint: endpoint, project: project),
        throwsArgumentError,
      );
      expect(
        () => OrvanoServer(
          endpoint: endpoint,
          project: project,
          apiKey: serverKey,
          agentToken: 'ora_${'a' * 48}',
        ),
        throwsArgumentError,
      );
    });

    test('a server client sends an agent token as a bearer token', () async {
      final http = FakeHttp([raw(204)]);
      final agentToken = 'ora_${'a' * 48}';
      final agent = createOrvanoServer(
        endpoint: endpoint,
        project: project,
        agentToken: agentToken,
        httpClient: http,
        seams: TestWorld().seams(),
      );
      await agent.agentToken.revokeCurrent();
      expect(http.sent.single.header('authorization'), 'Bearer $agentToken');
      await agent.close();
    });

    test('a server client on the web is refused', () {
      expect(
        () => createOrvanoServer(
          endpoint: endpoint,
          project: project,
          apiKey: serverKey,
          seams: TestWorld().seams(isWeb: true),
        ),
        throwsUnsupportedError,
      );
    });

    test('the version constant matches pubspec.yaml', () {
      final pubspec = File('pubspec.yaml').readAsStringSync();
      final version = RegExp(
        r'^version: (.+)$',
        multiLine: true,
      ).firstMatch(pubspec)!.group(1);
      expect(orvanoSdkVersion, version);
    });
  });

  group('request shape', () {
    test(
      'a server call sends the key, the project, the body and the version',
      () async {
        final http = FakeHttp([json(userJson(), status: 201)]);
        final orvano = server(http);

        final user = await orvano.user.create(
          email: 'a@example.com',
          idempotencyKey: 'key-1',
        );

        expect(user.id, 'usr_1');
        final sent = http.sent.single;
        expect(sent.method, 'POST');
        expect(sent.url.toString(), '$endpoint/v1/users');
        expect(sent.header('Authorization'), 'Bearer $serverKey');
        expect(sent.header('Orvano-Project'), project);
        expect(sent.header('Accept'), 'application/json');
        expect(sent.header('Content-Type'), 'application/json');
        expect(sent.header('Idempotency-Key'), 'key-1');
        expect(sent.header('Orvano-Dry-Run'), isNull);
        expect(sent.header('User-Agent'), 'orvano-dart/$orvanoSdkVersion');
        expect(sent.json, {'email': 'a@example.com'});
        expect(sent.followRedirects, isFalse);
      },
    );

    test(
      'an anonymous call sends no Authorization and a GET no body or Content-Type',
      () async {
        final http = FakeHttp([
          json({'keys': <Object?>[]}),
        ]);
        await server(http).auth.getJwks(project);

        final sent = http.sent.single;
        expect(sent.header('Authorization'), isNull);
        expect(sent.header('Content-Type'), isNull);
        expect(sent.body, isEmpty);
        expect(sent.url.path, '/v1/auth/projects/$project/jwks');
      },
    );

    for (final value in ['', '.', '..']) {
      test('an ID of "$value" is refused and sends nothing', () async {
        final http = FakeHttp();
        final api = server(http);
        final refused = throwsA(
          isA<ArgumentError>().having((e) => e.name, 'name', 'path'),
        );

        await expectLater(api.user.endSession('usr_1', value), refused);
        await expectLater(api.user.endSession(value, 'ses_1'), refused);
        await expectLater(api.db.from('posts').find(value), refused);
        await expectLater(
          api.file.upload(
            value,
            file: OrvanoUpload.bytes([1], fileName: 'a.txt'),
            resumable: OrvanoResumable.always,
          ),
          refused,
        );
        expect(http.sent, isEmpty);
      });
    }

    test('an ID of dots and a slash stays one part of the path', () async {
      final http = FakeHttp([json(null, status: 204), json(null, status: 204)]);
      final api = server(http);
      await api.user.endSession('usr_1', '../x');
      await api.user.endSession('usr_1', '...');

      expect(http.sent.map((s) => s.url.toString()), [
        '$endpoint/v1/users/usr_1/sessions/..%2Fx',
        '$endpoint/v1/users/usr_1/sessions/...',
      ]);
    });

    test('a client without a session sends no Authorization', () async {
      final http = FakeHttp([problem(401, 'auth.required')]);
      await expectLater(
        client(http).auth.getSession(),
        throwsA(isA<OrvanoApiException>()),
      );
      expect(http.sent.single.header('Authorization'), isNull);
    });

    test('a dry run sends Orvano-Dry-Run and no key', () async {
      final http = FakeHttp([
        json({
          'dry_run': true,
          'status': 201,
          'result': userJson(),
          'effects': {
            'events': <Object?>[],
            'sql': <Object?>[],
            'files': <Object?>[],
          },
        }),
      ]);
      await server(http).user.dryRun.create(email: 'a@example.com');

      final sent = http.sent.single;
      expect(sent.header('Orvano-Dry-Run'), 'true');
      expect(sent.header('Idempotency-Key'), isNull);
    });

    test('the query is encoded and 204 and 202 answer null', () async {
      final http = FakeHttp([
        json({'data': <Object?>[], 'next_cursor': null}),
        raw(204),
        raw(202),
      ]);
      final transport = HttpTransport(
        endpoint: endpoint,
        project: project,
        apiKey: serverKey,
        httpClient: http,
      );
      await transport.request(
        const ApiCall(
          operation: 'x.list',
          method: 'GET',
          path: '/v1/x/a%2Fb',
          query: {'email': 'a+b@example.com', 'limit': '5'},
        ),
      );
      final orvano = server(http);
      await orvano.user.endSessions('usr_1');
      await expectLater(
        orvano.auth.sendPasswordReset(
          email: 'a@example.com',
          redirectUrl: 'http://app.localhost',
        ),
        completes,
      );

      expect(http.sent[0].url.queryParameters, {
        'email': 'a+b@example.com',
        'limit': '5',
      });
      expect(http.sent[0].url.query, contains('a%2Bb%40example.com'));
      expect(http.sent[0].url.path, '/v1/x/a%2Fb');
    });

    test('a body is decoded as UTF-8 whatever its charset says', () async {
      final http = FakeHttp([
        raw(
          200,
          body: utf8.encode(jsonEncode(userJson(email: 'ünïcødé@example.com'))),
          headers: {'content-type': 'application/json; charset=latin1'},
        ),
      ]);
      final user = await server(http).user.get('usr_1');
      expect(user.email, 'ünïcødé@example.com');
    });
  });

  group('idempotency keys', () {
    test(
      'a made key is 32 hex characters and the same on every retry',
      () async {
        final http = FakeHttp([
          fails(),
          raw(503),
          json(userJson(), status: 201),
        ]);
        await server(http).user.create(email: 'a@example.com');

        final keys = http.sent.map((s) => s.header('Idempotency-Key')).toSet();
        expect(keys, hasLength(1));
        expect(keys.single, matches(RegExp(r'^[0-9a-f]{32}$')));
      },
    );

    test('each call makes its own key', () async {
      final http = FakeHttp([
        json(userJson(), status: 201),
        json(userJson(), status: 201),
      ]);
      final orvano = server(http);
      await orvano.user.create(email: 'a@example.com');
      await orvano.user.create(email: 'a@example.com');
      expect(
        http.sent[0].header('Idempotency-Key'),
        isNot(http.sent[1].header('Idempotency-Key')),
      );
    });

    test('the core’s headers win over operation headers', () async {
      // No generated call sets these, so build the call by hand.
      final http = FakeHttp();
      final transport = HttpTransport(
        endpoint: endpoint,
        project: project,
        apiKey: serverKey,
        httpClient: http,
      );
      http.add(json({}));
      await transport.request(
        const ApiCall(
          operation: 'x.y',
          method: 'GET',
          path: '/v1/x',
          headers: {
            'authorization': 'Bearer other',
            'Orvano-Project': 'prj_other',
            'X-Trace': 't',
          },
          projectScope: ProjectScope.required,
        ),
      );
      final sent = http.sent.last;
      expect(sent.header('Authorization'), 'Bearer $serverKey');
      expect(sent.header('Orvano-Project'), project);
      expect(sent.header('X-Trace'), 't');
    });
  });

  group('errors', () {
    test('a problem becomes an OrvanoApiException with every field', () async {
      final http = FakeHttp([
        problem(
          422,
          'validation.failed',
          headers: {
            'retry-after': '3',
            'content-type': 'Application/Problem+JSON; charset=utf-8',
          },
          extra: {
            'errors': [
              {
                'in': 'body',
                'field': 'email',
                'code': 'required',
                'detail': 'Email is required.',
              },
            ],
          },
        ),
      ]);
      final error = await _failure<OrvanoApiException>(
        server(http).user.create(email: ''),
      );

      expect(error.status, 422);
      expect(error.code, 'validation.failed');
      expect(error.title, 'Title of validation.failed');
      expect(error.detail, 'Detail of validation.failed');
      expect(error.hint, 'Hint of validation.failed');
      expect(error.docsUrl, 'https://orvano.dev/docs/errors/validation.failed');
      expect(error.requestId, 'req_1');
      expect(error.retryAfter, const Duration(seconds: 3));
      expect(error.fieldErrors, [
        const OrvanoFieldError(
          inValue: 'body',
          field: 'email',
          code: 'required',
          detail: 'Email is required.',
        ),
      ]);
      expect(
        error.toString(),
        'OrvanoApiException(422 validation.failed: Detail of validation.failed, request req_1)',
      );
    });

    for (final (value, expected) in [
      ('Wed, 21 Oct 2026 07:28:00 GMT', null),
      ('-1', null),
      ('', null),
      ('99999999999', null),
      ('2147483647', const Duration(seconds: 2147483647)),
      ('0', Duration.zero),
    ]) {
      test('Retry-After "$value" reads as $expected', () async {
        final http = FakeHttp([
          problem(400, 'x.bad', headers: {'retry-after': value}),
        ]);
        final error = await _failure<OrvanoApiException>(
          server(http).user.get('usr_1'),
        );
        expect(error.retryAfter, expected);
      });
    }

    test(
      'an HTML 502 is an OrvanoResponseException with the request ID and no body',
      () async {
        final http = FakeHttp([
          raw(
            502,
            body: utf8.encode('<html>secret</html>'),
            headers: {
              'content-type': 'text/html',
              'orvano-request-id': 'req_9',
            },
          ),
        ]);
        final error = await _failure<OrvanoResponseException>(
          server(http, maxAttempts: 1).user.get('usr_1'),
        );
        expect(error.status, 502);
        expect(error.requestId, 'req_9');
        expect(error.toString(), isNot(contains('secret')));
      },
    );

    test(
      'a problem body with JSON media type but no code is not a problem',
      () async {
        final http = FakeHttp([
          raw(
            400,
            body: utf8.encode('{"code": 5}'),
            headers: {'content-type': 'application/problem+json'},
          ),
        ]);
        await _failure<OrvanoResponseException>(server(http).user.get('usr_1'));
      },
    );

    test('a redirect is not followed', () async {
      final http = FakeHttp([
        raw(302, headers: {'location': 'https://evil.example.com'}),
      ]);
      final error = await _failure<OrvanoResponseException>(
        server(http).user.get('usr_1'),
      );
      expect(error.status, 302);
      expect(http.sent, hasLength(1));
    });

    test('a 200 that is not JSON is an OrvanoResponseException', () async {
      final http = FakeHttp([raw(200, body: utf8.encode('not json'))]);
      await _failure<OrvanoResponseException>(server(http).user.get('usr_1'));
    });

    test(
      'a connection failure is an OrvanoNetworkException that names no secret',
      () async {
        final http = FakeHttp([fails()]);
        final error = await _failure<OrvanoNetworkException>(
          server(http, maxAttempts: 1).user.get('usr_1'),
        );
        expect(error.isTimeout, isFalse);
        expect(error.toString(), isNot(contains(serverKey)));
      },
    );
  });

  group('retries', () {
    test(
      'each passing failure of a safe call is retried after equal jitter',
      () async {
        for (final failure in [
          fails(),
          raw(503),
          problem(503, 'service.unavailable'),
          raw(502),
          raw(504),
          problem(429, 'rate_limit.exceeded'),
          problem(409, 'idempotency.in_progress'),
        ]) {
          final world = TestWorld();
          final http = FakeHttp([failure, failure, json(userJson())]);
          await server(http, world: world).user.get('usr_1');
          expect(http.sent, hasLength(3));
          expect(world.waits, hasLength(2));
          expect(
            world.waits[0],
            _between(
              const Duration(milliseconds: 250),
              const Duration(milliseconds: 500),
            ),
          );
          expect(
            world.waits[1],
            _between(
              const Duration(milliseconds: 500),
              const Duration(milliseconds: 1000),
            ),
          );
        }
      },
    );

    test('a failure that does not pass is thrown at once', () async {
      for (final failure in [
        problem(502, 'upstream.bad'),
        problem(429, 'other.limit'),
        problem(409, 'conflict.other'),
        problem(500, 'internal'),
        raw(500),
      ]) {
        final http = FakeHttp([failure]);
        await expectLater(
          server(http).user.get('usr_1'),
          throwsA(isA<OrvanoException>()),
        );
        expect(http.sent, hasLength(1));
      }
    });

    test(
      'Retry-After sets the wait, 0 retries at once, and over 10 seconds is not retried',
      () async {
        final world = TestWorld();
        final http = FakeHttp([
          problem(503, 'service.unavailable', headers: {'retry-after': '2'}),
          problem(503, 'service.unavailable', headers: {'retry-after': '0'}),
          json(userJson()),
        ]);
        await server(http, world: world).user.get('usr_1');
        expect(world.waits, [const Duration(seconds: 2), Duration.zero]);

        final slow = FakeHttp([
          problem(503, 'service.unavailable', headers: {'retry-after': '31'}),
        ]);
        await expectLater(
          server(slow).user.get('usr_1'),
          throwsA(isA<OrvanoApiException>()),
        );
        expect(slow.sent, hasLength(1));
      },
    );

    test('an unsafe call is never retried', () async {
      // refreshSession with a token: a POST with no idempotency key.
      final http = FakeHttp([fails()]);
      await expectLater(
        server(http).auth.refreshSession(refreshToken: 'orr_x'),
        throwsA(isA<OrvanoNetworkException>()),
      );
      expect(http.sent, hasLength(1));
    });

    test('a dry run is retried', () async {
      final http = FakeHttp([
        raw(503),
        json({
          'dry_run': true,
          'status': 201,
          'result': userJson(),
          'effects': {
            'events': <Object?>[],
            'sql': <Object?>[],
            'files': <Object?>[],
          },
        }),
      ]);
      await server(http).user.dryRun.create(email: 'a@example.com');
      expect(http.sent, hasLength(2));
    });

    test('attempts stop at maxAttempts', () async {
      final http = FakeHttp([raw(503), raw(503), raw(503), raw(503)]);
      await expectLater(
        server(http, maxAttempts: 2).user.get('usr_1'),
        throwsA(isA<OrvanoResponseException>()),
      );
      expect(http.sent, hasLength(2));
    });

    test('the backoff is capped at five seconds', () async {
      final world = TestWorld();
      final http = FakeHttp([
        for (var i = 0; i < 6; i++) raw(503),
        json(userJson()),
      ]);
      await server(http, world: world, maxAttempts: 7).user.get('usr_1');
      expect(
        world.waits.last,
        _between(
          const Duration(milliseconds: 2500),
          const Duration(seconds: 5),
        ),
      );
    });
  });

  group('timeouts', () {
    test('an attempt over the time limit is a retried timeout', () async {
      final http = FakeHttp([hangs(), json(userJson())]);
      final orvano = HttpTransport(
        endpoint: endpoint,
        project: project,
        apiKey: serverKey,
        httpClient: http,
        timeout: const Duration(milliseconds: 20),
      );
      final answer = await orvano.request(
        const ApiCall(
          operation: 'user.get',
          method: 'GET',
          path: '/v1/users/usr_1',
        ),
      );
      expect(answer, isA<Map<String, Object?>>());
      expect(http.sent, hasLength(2));
    });

    test(
      'a timeout on a client that ignores aborts still ends the call',
      () async {
        final http = FakeHttp([never()]);
        final orvano = HttpTransport(
          endpoint: endpoint,
          project: project,
          apiKey: serverKey,
          httpClient: http,
          timeout: const Duration(milliseconds: 20),
          maxAttempts: 1,
        );
        final error = await _failure<OrvanoNetworkException>(
          orvano.request(
            const ApiCall(
              operation: 'user.get',
              method: 'GET',
              path: '/v1/users/usr_1',
            ),
          ),
        );
        expect(error.isTimeout, isTrue);
      },
    );
  });
}

Future<T> _failure<T extends OrvanoException>(Future<Object?> call) async {
  try {
    await call;
  } on T catch (error) {
    return error;
  }
  fail('Expected $T.');
}

Matcher _between(Duration low, Duration high) =>
    predicate<Duration>((d) => d >= low && d <= high, 'between $low and $high');
