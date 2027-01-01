import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:orvano/orvano.dart';
import 'package:orvano/src/client/session.dart'
    show userSessionToJson, userToJson;
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// A storage that records what it holds and can be made to fail.
final class TestStorage implements SessionStorage {
  TestStorage([this.value]);

  String? value;
  int reads = 0;
  Object? readError;
  Object? writeError;
  final List<String?> writes = [];

  /// When set, each write waits for it.
  Completer<void>? holdWrites;

  @override
  Future<String?> read() async {
    reads++;
    if (readError != null) {
      throw readError!;
    }
    return value;
  }

  @override
  Future<void> write(String value) async {
    await holdWrites?.future;
    if (writeError != null) {
      throw writeError!;
    }
    this.value = value;
    writes.add(value);
  }

  @override
  Future<void> delete() async {
    if (writeError != null) {
      throw writeError!;
    }
    value = null;
    writes.add(null);
  }

  Map<String, Object?> get json => jsonDecode(value!) as Map<String, Object?>;
}

/// A stored session whose access token is valid until [expiresAt].
String stored(int n, DateTime expiresAt) => jsonEncode({
  'version': 1,
  'access_token': 'access_$n',
  'access_token_expires_at': expiresAt.toUtc().toIso8601String(),
  'refresh_token': 'orr_refresh_$n',
  'session': sessionJson(),
  'user': userJson(),
});

/// Sessions: adopt, storage, refresh, sign out, state (spec 0020, AC-9 to AC-15).
void main() {
  late TestWorld world;

  setUp(() => world = TestWorld());

  Future<List<AuthState>> listen(Orvano orvano) async {
    final states = <AuthState>[];
    orvano.session.changes.listen(states.add);
    await Future<void>.delayed(Duration.zero);
    return states;
  }

  group('adopt', () {
    test('a sign in is adopted, stored and sent on the next call', () async {
      final storage = TestStorage();
      final http = FakeHttp([
        json(tokens(1), status: 201),
        json({'session': sessionJson(), 'user': userJson()}),
      ]);
      final orvano = client(http, world: world, storage: storage);
      final states = await listen(orvano);

      await orvano.auth.signUpWithPassword(
        email: 'a@example.com',
        password: 'pw-pw-pw-pw',
      );

      expect(orvano.session.current!.accessToken, 'access_1');
      expect(
        orvano.session.current!.accessTokenExpiresAt,
        world.now.add(const Duration(seconds: 900)),
      );
      expect(orvano.session.user!.id, 'usr_1');
      expect(storage.json['refresh_token'], 'orr_refresh_1');
      expect(storage.json['version'], 1);
      expect(states.map((s) => s.event), [
        AuthEvent.initial,
        AuthEvent.signedIn,
      ]);

      await orvano.auth.getSession();
      expect(http.sent[1].header('Authorization'), 'Bearer access_1');
      expect(http.sent[1].header('Orvano-Project'), project);
    });

    test('each sign in shape is adopted, and a dry run is not', () async {
      final http = FakeHttp([
        json(tokens(1)),
        json(tokens(2)),
        json({
          'dry_run': true,
          'status': 201,
          'result': {...tokens(3), 'access_token': null, 'refresh_token': null},
          'effects': {
            'events': <Object?>[],
            'sql': <Object?>[],
            'files': <Object?>[],
          },
        }),
      ]);
      final orvano = client(http, world: world);
      await orvano.auth.signInWithPassword(
        email: 'a@example.com',
        password: 'pw',
      );
      expect(orvano.session.current!.accessToken, 'access_1');
      await orvano.auth.resetPassword(token: 't', password: 'pw2');
      expect(orvano.session.current!.accessToken, 'access_2');
      await orvano.auth.dryRun.signUpWithPassword(
        email: 'b@example.com',
        password: 'pw',
      );
      expect(orvano.session.current!.accessToken, 'access_2');
    });

    test(
      'get_session updates the user and emits userUpdated only when it changed',
      () async {
        final http = FakeHttp([
          json(tokens(1)),
          json({'session': sessionJson(), 'user': userJson()}),
          json({'session': sessionJson(), 'user': userJson(verified: true)}),
        ]);
        final orvano = client(http, world: world);
        final states = await listen(orvano);
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        await orvano.auth.getSession();
        await orvano.auth.getSession();
        expect(states.map((s) => s.event), [
          AuthEvent.initial,
          AuthEvent.signedIn,
          AuthEvent.userUpdated,
        ]);
        expect(orvano.session.user!.emailVerified, isTrue);
      },
    );

    test(
      'verify_email for the current user replaces it; for another user it does not',
      () async {
        final http = FakeHttp([
          json(tokens(1)),
          json(userJson(id: 'usr_2', verified: true)),
          json(userJson(verified: true)),
        ]);
        final orvano = client(http, world: world);
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        await orvano.auth.verifyEmail(token: 'x');
        expect(orvano.session.user!.emailVerified, isFalse);
        await orvano.auth.verifyEmail(token: 'y');
        expect(orvano.session.user!.emailVerified, isTrue);
      },
    );

    test('a server client never adopts tokens', () async {
      final http = FakeHttp([json(tokens(1)), json(userJson())]);
      final orvano = server(http);
      await orvano.user.createSession('usr_1');
      await orvano.user.get('usr_1');
      expect(http.sent[1].header('Authorization'), 'Bearer $serverKey');
    });
  });

  group('storage', () {
    test(
      'the stored session is read once, lazily, and restores the client',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        );
        final http = FakeHttp([
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        final orvano = client(http, world: world, storage: storage);
        expect(orvano.session.current, isNull);
        expect(storage.reads, 0);

        await orvano.auth.getSession();
        await orvano.session.restore();

        expect(storage.reads, 1);
        expect(http.sent.single.header('Authorization'), 'Bearer access_1');
        expect(orvano.session.current!.refreshToken, 'orr_refresh_1');
      },
    );

    for (final (name, value) in [
      ('not JSON', 'nope'),
      ('another version', jsonEncode({'version': 2})),
      ('a missing field', jsonEncode({'version': 1, 'access_token': 'a'})),
      (
        'a wrong type inside the user',
        jsonEncode({
          'version': 1,
          'access_token': 'a',
          'access_token_expires_at': '2026-12-06T13:00:00Z',
          'refresh_token': 'r',
          'session': sessionJson(),
          'user': {...userJson(), 'labels': 5},
        }),
      ),
    ]) {
      test(
        'a stored value with $name counts as signed out and is deleted',
        () async {
          final storage = TestStorage(value);
          final orvano = client(FakeHttp(), world: world, storage: storage);
          final state = await orvano.session.restore();
          expect(state.session, isNull);
          expect(storage.value, isNull);
        },
      );
    }

    test(
      'a read that throws is thrown, and the next call reads again',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        )..readError = const FileSystemException('locked');
        final http = FakeHttp([
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        final orvano = client(http, world: world, storage: storage);

        await expectLater(
          orvano.auth.getSession(),
          throwsA(isA<OrvanoSessionStorageException>()),
        );
        expect(http.sent, isEmpty);
        storage.readError = null;
        await orvano.auth.getSession();
        expect(storage.reads, 2);
        expect(http.sent.single.header('Authorization'), 'Bearer access_1');
      },
    );

    test(
      'a failing write keeps the session, returns normally and emits storageFailed',
      () async {
        final storage = TestStorage()
          ..writeError = const FileSystemException('full');
        final http = FakeHttp([json(tokens(1))]);
        final orvano = client(http, world: world, storage: storage);
        final states = await listen(orvano);

        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );

        expect(orvano.session.current, isNotNull);
        await Future<void>.delayed(Duration.zero);
        expect(states.last.event, AuthEvent.storageFailed);
        expect(states.last.error, isA<FileSystemException>());
      },
    );

    test('setSession throws a failing write', () async {
      final storage = TestStorage()
        ..writeError = const FileSystemException('full');
      final orvano = client(FakeHttp(), world: world, storage: storage);
      await expectLater(
        orvano.session.setSession(UserTokens.fromJson(tokens(1))),
        throwsA(isA<OrvanoSessionStorageException>()),
      );
      expect(orvano.session.current, isNotNull);
    });

    test('writes land in order', () async {
      final storage = TestStorage()..holdWrites = Completer<void>();
      final http = FakeHttp([json(tokens(1)), json(tokens(2))]);
      final orvano = client(http, world: world, storage: storage);
      final first = orvano.auth.signInWithPassword(
        email: 'a@example.com',
        password: 'pw',
      );
      final second = orvano.auth.signInWithPassword(
        email: 'a@example.com',
        password: 'pw',
      );
      await Future<void>.delayed(const Duration(milliseconds: 5));
      storage.holdWrites!.complete();
      await Future.wait([first, second]);
      expect(
        storage.writes.map((w) => (jsonDecode(w!) as Map)['access_token']),
        ['access_1', 'access_2'],
      );
    });

    test('the stored session survives a new client', () async {
      final storage = TestStorage();
      await client(
        FakeHttp([json(tokens(1))]),
        world: world,
        storage: storage,
      ).auth.signInWithPassword(email: 'a@example.com', password: 'pw');
      final later = client(FakeHttp(), world: world, storage: storage);
      final state = await later.session.restore();
      expect(state.session!.accessToken, 'access_1');
      expect(state.session!.user.id, 'usr_1');
    });
  });

  group('refresh', () {
    test(
      'a token under 60 seconds from expiry is refreshed first; over 60 it is not',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(seconds: 61))),
        );
        final http = FakeHttp([json(userJson())]);
        final orvano = client(http, world: world, storage: storage);
        await orvano.auth.getSession().then<void>(
          (_) {},
          onError: (Object _) {},
        );
        expect(http.sent.single.url.path, '/v1/auth/session');

        final soon = TestStorage(
          stored(1, world.now.add(const Duration(seconds: 59))),
        );
        final http2 = FakeHttp([
          json(tokens(2)),
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        final orvano2 = client(http2, world: world, storage: soon);
        await orvano2.auth.getSession();
        expect(http2.sent[0].url.path, '/v1/auth/sessions/refresh');
        expect(http2.sent[0].json, {'refresh_token': 'orr_refresh_1'});
        expect(http2.sent[0].header('Authorization'), isNull);
        expect(http2.sent[0].header('Orvano-Project'), project);
        expect(http2.sent[0].header('Idempotency-Key'), isNull);
        expect(http2.sent[1].header('Authorization'), 'Bearer access_2');
        expect(soon.json['refresh_token'], 'orr_refresh_2');
      },
    );

    test(
      'ten parallel calls share one refresh, and each gets its failure',
      () async {
        final storage = TestStorage(
          stored(1, world.now.subtract(const Duration(seconds: 1))),
        );
        final http = FakeHttp([problem(401, 'auth.refresh_token_invalid')]);
        final orvano = client(http, world: world, storage: storage);
        final calls = [for (var i = 0; i < 10; i++) orvano.auth.getSession()];
        for (final call in calls) {
          await expectLater(
            call,
            throwsA(
              isA<OrvanoApiException>().having(
                (e) => e.code,
                'code',
                'auth.refresh_token_invalid',
              ),
            ),
          );
        }
        expect(http.sent, hasLength(1));
      },
    );

    test(
      'token_expired and token_invalid refresh once and repeat once with the same key',
      () async {
        for (final code in ['auth.token_expired', 'auth.token_invalid']) {
          final storage = TestStorage(
            stored(1, world.now.add(const Duration(minutes: 10))),
          );
          final http = FakeHttp([
            problem(401, code),
            json(tokens(2)),
            raw(204),
          ]);
          final orvano = client(http, world: world, storage: storage);
          await orvano.auth.changePassword(
            currentPassword: 'a',
            newPassword: 'b',
          );
          expect(http.sent.map((s) => s.url.path), [
            '/v1/auth/password/change',
            '/v1/auth/sessions/refresh',
            '/v1/auth/password/change',
          ]);
          expect(http.sent[2].header('Authorization'), 'Bearer access_2');
          expect(
            http.sent[2].header('Idempotency-Key'),
            http.sent[0].header('Idempotency-Key'),
          );
        }
      },
    );

    test('a second 401 is thrown', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final http = FakeHttp([
        problem(401, 'auth.token_expired'),
        json(tokens(2)),
        problem(401, 'auth.token_expired'),
      ]);
      final orvano = client(http, world: world, storage: storage);
      await expectLater(
        orvano.auth.getSession(),
        throwsA(isA<OrvanoApiException>()),
      );
      expect(http.sent, hasLength(3));
    });

    test(
      'a 401 for a token that is no longer current repeats with the current one, refreshing nothing',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        );
        final gate = Completer<void>();
        late Orvano orvano;
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return problem(401, 'auth.token_expired')(request);
          },
          json(tokens(2)),
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        orvano = client(http, world: world, storage: storage);
        final slow = orvano.auth.getSession();
        await Future<void>.delayed(Duration.zero);
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        gate.complete();
        await slow;
        expect(http.sent.map((s) => s.url.path), [
          '/v1/auth/session',
          '/v1/auth/password/sign_in',
          '/v1/auth/session',
        ]);
        expect(http.sent[2].header('Authorization'), 'Bearer access_2');
      },
    );

    test(
      'a timed out refresh is retried inside 8 seconds and not after',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(seconds: 30))),
        );
        final http = FakeHttp([
          raw(503, headers: {'retry-after': '3'}),
          raw(503, headers: {'retry-after': '3'}),
          raw(503, headers: {'retry-after': '3'}),
          json(userJson()),
        ]);
        final orvano = client(
          http,
          world: world,
          storage: storage,
          maxAttempts: 5,
        );
        // The proactive refresh fails (twice, then the window closes) with time left, so the call goes ahead.
        await orvano.auth.getSession().then<void>(
          (_) {},
          onError: (Object _) {},
        );
        final refreshes = http.sent.where(
          (s) => s.url.path == '/v1/auth/sessions/refresh',
        );
        expect(refreshes, hasLength(3));
        expect(world.waits, [
          const Duration(seconds: 3),
          const Duration(seconds: 3),
        ]);
      },
    );

    test(
      'a failed proactive refresh with time left goes ahead; with none left it throws',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(seconds: 30))),
        );
        final http = FakeHttp([
          fails(),
          fails(),
          fails(),
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        final orvano = client(http, world: world, storage: storage);
        await orvano.auth.getSession();
        expect(http.sent.last.header('Authorization'), 'Bearer access_1');

        final expired = TestStorage(
          stored(1, world.now.subtract(const Duration(seconds: 1))),
        );
        final http2 = FakeHttp([fails(), fails(), fails()]);
        await expectLater(
          client(http2, world: world, storage: expired).auth.getSession(),
          throwsA(isA<OrvanoNetworkException>()),
        );
      },
    );

    test('refreshSession() with no token joins the flight', () async {
      final storage = TestStorage(
        stored(1, world.now.subtract(const Duration(seconds: 1))),
      );
      final http = FakeHttp([
        json(tokens(2)),
        json({'session': sessionJson(), 'user': userJson()}),
      ]);
      final orvano = client(http, world: world, storage: storage);
      final states = await listen(orvano);
      final both = await Future.wait([
        orvano.auth.refreshSession(),
        orvano.auth.getSession(),
      ]);
      expect((both[0] as UserTokens).accessToken, 'access_2');
      expect(
        http.sent.where((s) => s.url.path == '/v1/auth/sessions/refresh'),
        hasLength(1),
      );
      expect(states.map((s) => s.event), [
        AuthEvent.initial,
        AuthEvent.tokenRefreshed,
      ]);
    });

    test(
      'a slow refresh that finishes after a new sign in does not replace it',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(seconds: 30))),
        );
        final gate = Completer<void>();
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return json(tokens(2))(request);
          },
          json(tokens(3)),
        ]);
        final orvano = client(http, world: world, storage: storage);
        final refresh = orvano.auth.refreshSession();
        await Future<void>.delayed(Duration.zero);
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        gate.complete();
        await refresh;
        expect(orvano.session.current!.accessToken, 'access_3');
      },
    );
  });

  group('sign out rules', () {
    for (final code in [
      'auth.session_ended',
      'auth.refresh_token_invalid',
      'auth.refresh_token_reused',
    ]) {
      test('a refresh answering $code signs out with that reason', () async {
        final storage = TestStorage(
          stored(1, world.now.subtract(const Duration(seconds: 1))),
        );
        final orvano = client(
          FakeHttp([problem(401, code)]),
          world: world,
          storage: storage,
        );
        final states = await listen(orvano);
        await expectLater(
          orvano.auth.getSession(),
          throwsA(isA<OrvanoApiException>()),
        );
        expect(orvano.session.current, isNull);
        expect(storage.value, isNull);
        expect(states.last.event, AuthEvent.signedOut);
        expect(states.last.reason, code);
      });
    }

    test(
      'a call answering session_ended with the current token signs out',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        );
        final orvano = client(
          FakeHttp([problem(401, 'auth.session_ended')]),
          world: world,
          storage: storage,
        );
        final states = await listen(orvano);
        await expectLater(
          orvano.auth.getSession(),
          throwsA(isA<OrvanoApiException>()),
        );
        expect(orvano.session.current, isNull);
        expect(states.last.reason, 'auth.session_ended');
      },
    );

    test('a stale session_ended leaves the new session alone', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final gate = Completer<void>();
      final http = FakeHttp([
        (request) async {
          await gate.future;
          return problem(401, 'auth.session_ended')(request);
        },
        json(tokens(2)),
      ]);
      final orvano = client(http, world: world, storage: storage);
      final slow = orvano.auth.getSession();
      await Future<void>.delayed(Duration.zero);
      await orvano.auth.signInWithPassword(
        email: 'a@example.com',
        password: 'pw',
      );
      gate.complete();
      await expectLater(slow, throwsA(isA<OrvanoApiException>()));
      expect(orvano.session.current!.accessToken, 'access_2');
    });

    test('a refresh failing on the network keeps the session', () async {
      final storage = TestStorage(
        stored(1, world.now.subtract(const Duration(seconds: 1))),
      );
      final orvano = client(
        FakeHttp([fails(), fails(), fails()]),
        world: world,
        storage: storage,
      );
      await expectLater(
        orvano.auth.getSession(),
        throwsA(isA<OrvanoNetworkException>()),
      );
      expect(orvano.session.current, isNotNull);
    });
  });

  group('state', () {
    test(
      'a late listener gets initial with the current session, not a replay',
      () async {
        final orvano = client(FakeHttp([json(tokens(1))]), world: world);
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        final states = await listen(orvano);
        expect(states, [AuthState(AuthEvent.initial, orvano.session.current)]);
      },
    );

    test('state and session have value equality and print no token', () {
      final a = AuthSession(
        accessToken: 'access_secret',
        accessTokenExpiresAt: DateTime.utc(2026),
        refreshToken: 'orr_secret',
        session: UserSession.fromJson(sessionJson()),
        user: User.fromJson(userJson()),
      );
      final b = AuthSession(
        accessToken: 'access_secret',
        accessTokenExpiresAt: DateTime.utc(2026).toLocal(),
        refreshToken: 'orr_secret',
        session: UserSession.fromJson(sessionJson()),
        user: User.fromJson(userJson()),
      );
      expect(a, b);
      expect(a.hashCode, b.hashCode);
      expect(
        AuthState(AuthEvent.signedIn, a),
        AuthState(AuthEvent.signedIn, b),
      );
      for (final text in [
        a.toString(),
        AuthState(AuthEvent.signedIn, a).toString(),
      ]) {
        expect(text, isNot(contains('secret')));
      }
    });

    test(
      'a listener that heard a failed read gets initial once a read works',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        )..readError = const FileSystemException('locked');
        final orvano = client(FakeHttp(), world: world, storage: storage);
        final heard = <Object>[];
        orvano.session.changes.listen(heard.add, onError: heard.add);
        await pumpEventQueue();
        expect(heard.single, isA<OrvanoSessionStorageException>());

        storage.readError = null;
        final late = await listen(orvano);
        await orvano.session.restore();
        await pumpEventQueue();
        final initial = AuthState(AuthEvent.initial, orvano.session.current);
        expect(initial.session, isNotNull);
        expect(heard.skip(1), [initial]);
        expect(late, [initial]);
      },
    );

    test('close closes the stream', () async {
      final orvano = client(FakeHttp(), world: world);
      final done = Completer<void>();
      orvano.session.changes.listen(null, onDone: done.complete);
      await Future<void>.delayed(Duration.zero);
      await orvano.close();
      await done.future;
    });
  });

  group('a call stays with the user who started it', () {
    Map<String, Object?> second(int n) => tokens(
      n,
      user: userJson(id: 'usr_2', email: 'b@example.com'),
      session: sessionJson(id: 'ses_2', userId: 'usr_2'),
    );

    Future<void> signInSecond(Orvano orvano) =>
        orvano.auth.signInWithPassword(email: 'b@example.com', password: 'pw');

    test(
      'a change is not sent again once another user signed in meanwhile',
      () async {
        final refusals = <String, (Reply, Matcher)>{
          'a 503': (
            raw(503),
            isA<OrvanoResponseException>().having(
              (e) => e.status,
              'status',
              503,
            ),
          ),
          'no answer': (fails(), isA<OrvanoNetworkException>()),
          'an expired token': (
            problem(401, 'auth.token_expired'),
            isA<OrvanoApiException>().having(
              (e) => e.code,
              'code',
              'auth.token_expired',
            ),
          ),
        };
        for (final MapEntry(key: name, value: (refusal, error))
            in refusals.entries) {
          final gate = Completer<void>();
          final http = FakeHttp([
            (request) async {
              await gate.future;
              return refusal(request);
            },
            json(second(2)),
            json({'id': 'row_1'}, status: 201),
          ]);
          final orvano = client(
            http,
            world: world,
            storage: TestStorage(
              stored(1, world.now.add(const Duration(minutes: 10))),
            ),
          );
          final insert = expectLater(
            orvano.db.from('posts').insert({'title': 'mine'}),
            throwsA(error),
            reason: name,
          );
          await Future<void>.delayed(Duration.zero);
          await signInSecond(orvano);
          gate.complete();
          await insert;
          expect(
            http.sent.where((s) => s.url.path.startsWith('/v1/db/')),
            hasLength(1),
            reason: name,
          );
        }
      },
    );

    test('a change is not sent again as a guest after a sign out', () async {
      world.holdWaits = Completer<void>();
      final http = FakeHttp([
        raw(503),
        raw(204),
        json({'id': 'row_1'}),
      ]);
      final orvano = client(
        http,
        world: world,
        storage: TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        ),
      );
      final insert = expectLater(
        orvano.db.from('posts').insert({'title': 'mine'}),
        throwsA(isA<OrvanoResponseException>()),
      );
      await Future<void>.delayed(Duration.zero);
      await orvano.session.signOut();
      world.holdWaits!.complete();
      await insert;
      expect(http.sent, hasLength(2));
    });

    test(
      'a call that waited for a refresh is not sent as the user who signed in meanwhile',
      () async {
        final gate = Completer<void>();
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return json(tokens(2))(request);
          },
          json(second(3)),
          json({'id': 'row_1'}, status: 201),
        ]);
        final orvano = client(
          http,
          world: world,
          storage: TestStorage(
            stored(1, world.now.subtract(const Duration(seconds: 1))),
          ),
        );
        final insert = expectLater(
          orvano.db.from('posts').insert({'title': 'mine'}),
          throwsA(
            isA<OrvanoUserChangedException>().having(
              (e) => e.code,
              'code',
              'sdk.user_changed',
            ),
          ),
        );
        await Future<void>.delayed(Duration.zero);
        await signInSecond(orvano);
        gate.complete();
        await insert;
        expect(http.sent.map((s) => s.url.path), [
          '/v1/auth/sessions/refresh',
          '/v1/auth/password/sign_in',
        ]);
        expect(orvano.session.user!.id, 'usr_2');
      },
    );

    test(
      'a sign out that was not sent, as someone else signed in, does not throw',
      () async {
        final gate = Completer<void>();
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return json(tokens(2))(request);
          },
          json(second(3)),
        ]);
        final orvano = client(
          http,
          world: world,
          storage: TestStorage(
            stored(1, world.now.subtract(const Duration(seconds: 1))),
          ),
        );
        final signOut = orvano.session.signOut();
        await Future<void>.delayed(Duration.zero);
        await signInSecond(orvano);
        gate.complete();
        await signOut;
        expect(http.sent, hasLength(2));
        expect(orvano.session.user!.id, 'usr_2');
      },
    );

    test('a sign out never ends the session of the next user', () async {
      world.holdWaits = Completer<void>();
      final http = FakeHttp([raw(503), json(second(2)), raw(204)]);
      final orvano = client(
        http,
        world: world,
        storage: TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        ),
      );
      final signOut = expectLater(
        orvano.session.signOut(),
        throwsA(isA<OrvanoResponseException>()),
      );
      await Future<void>.delayed(Duration.zero);
      await signInSecond(orvano);
      world.holdWaits!.complete();
      await signOut;
      expect(http.sent, hasLength(2));
      expect(orvano.session.user!.id, 'usr_2');
    });
  });

  group('overlapping changes', () {
    test(
      'a refresh that ends after a user update keeps its tokens and the newer user',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        );
        final gate = Completer<void>();
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return json(tokens(2))(request);
          },
          json(userJson(verified: true, updatedAt: '2026-12-06T12:05:00Z')),
        ]);
        final orvano = client(http, world: world, storage: storage);
        final refresh = orvano.auth.refreshSession();
        await Future<void>.delayed(Duration.zero);
        await orvano.auth.verifyEmail(token: 't');
        expect(orvano.session.user!.emailVerified, isTrue);
        gate.complete();
        await refresh;
        expect(orvano.session.current!.refreshToken, 'orr_refresh_2');
        expect(orvano.session.user!.emailVerified, isTrue);
        expect(storage.json['refresh_token'], 'orr_refresh_2');
        expect(
          (storage.json['user']! as Map<String, Object?>)['email_verified'],
          isTrue,
        );
      },
    );

    test('a user update that ends after a refresh is stored', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final gate = Completer<void>();
      final http = FakeHttp([
        (request) async {
          await gate.future;
          return json(
            userJson(verified: true, updatedAt: '2026-12-06T12:05:00Z'),
          )(request);
        },
        json(tokens(2)),
      ]);
      final orvano = client(http, world: world, storage: storage);
      final states = await listen(orvano);
      final verify = orvano.auth.verifyEmail(token: 't');
      await Future<void>.delayed(Duration.zero);
      await orvano.auth.refreshSession();
      gate.complete();
      await verify;
      expect(orvano.session.user!.emailVerified, isTrue);
      expect(orvano.session.current!.accessToken, 'access_2');
      expect(storage.json['refresh_token'], 'orr_refresh_2');
      await Future<void>.delayed(Duration.zero);
      expect(states.last.event, AuthEvent.userUpdated);
    });

    test('an older answer never takes a newer user or session back', () async {
      final gate = Completer<void>();
      final newer = {
        ...sessionJson(),
        'last_refreshed_at': '2026-12-06T12:10:00Z',
      };
      final http = FakeHttp([
        (request) async {
          await gate.future;
          return json({'session': sessionJson(), 'user': userJson()})(request);
        },
        json(
          tokens(
            2,
            user: userJson(verified: true, updatedAt: '2026-12-06T12:05:00Z'),
            session: newer,
          ),
        ),
      ]);
      final orvano = client(
        http,
        world: world,
        storage: TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        ),
      );
      final read = orvano.auth.getSession();
      await Future<void>.delayed(Duration.zero);
      await orvano.auth.refreshSession();
      gate.complete();
      await read;
      expect(orvano.session.user!.emailVerified, isTrue);
      expect(orvano.session.current!.session, UserSession.fromJson(newer));
    });

    test(
      'a refresh that finds the session ended signs out after a user update too',
      () async {
        final gate = Completer<void>();
        final http = FakeHttp([
          (request) async {
            await gate.future;
            return problem(401, 'auth.session_ended')(request);
          },
          json(userJson(verified: true, updatedAt: '2026-12-06T12:05:00Z')),
        ]);
        final orvano = client(
          http,
          world: world,
          storage: TestStorage(
            stored(1, world.now.add(const Duration(minutes: 10))),
          ),
        );
        final refresh = expectLater(
          orvano.auth.refreshSession(),
          throwsA(isA<OrvanoApiException>()),
        );
        await Future<void>.delayed(Duration.zero);
        await orvano.auth.verifyEmail(token: 't');
        gate.complete();
        await refresh;
        expect(orvano.session.current, isNull);
      },
    );
  });

  group('signOut and setSession', () {
    test(
      'signOut that refreshed first signs out locally, whatever the answer',
      () async {
        final refusals = <String, List<Reply>>{
          'no answer': [fails(), fails(), fails()],
          'a 503': [raw(503), raw(503), raw(503)],
          'a 500': [raw(500)],
        };
        for (final MapEntry(key: name, value: replies) in refusals.entries) {
          final storage = TestStorage(
            stored(1, world.now.subtract(const Duration(seconds: 1))),
          );
          final orvano = client(
            FakeHttp([json(tokens(2)), ...replies]),
            world: world,
            storage: storage,
          );
          final states = await listen(orvano);
          await expectLater(
            orvano.session.signOut(),
            throwsA(isA<OrvanoException>()),
            reason: name,
          );
          expect(orvano.session.current, isNull, reason: name);
          expect(storage.value, isNull, reason: name);
          await Future<void>.delayed(Duration.zero);
          expect(states.last.event, AuthEvent.signedOut, reason: name);
          expect(states.last.reason, 'signed_out', reason: name);
        }
      },
    );

    test('a refresh that ends during signOut does not undo it', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final refreshed = Completer<void>();
      final ended = Completer<void>();
      final http = FakeHttp([
        (request) async {
          await refreshed.future;
          return json(tokens(2))(request);
        },
        (request) async {
          await ended.future;
          return raw(204)(request);
        },
      ]);
      final orvano = client(http, world: world, storage: storage);
      final refresh = orvano.auth.refreshSession();
      await Future<void>.delayed(Duration.zero);
      final signOut = orvano.session.signOut();
      await Future<void>.delayed(Duration.zero);
      refreshed.complete();
      await refresh;
      ended.complete();
      await signOut;
      expect(orvano.session.current, isNull);
      expect(storage.value, isNull);
    });

    test('a direct endSession during a refresh clears the session', () async {
      final refreshed = Completer<void>();
      final ended = Completer<void>();
      final http = FakeHttp([
        (request) async {
          await refreshed.future;
          return json(tokens(2))(request);
        },
        (request) async {
          await ended.future;
          return raw(204)(request);
        },
      ]);
      final orvano = client(
        http,
        world: world,
        storage: TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        ),
      );
      final refresh = orvano.auth.refreshSession();
      await Future<void>.delayed(Duration.zero);
      final end = orvano.auth.endSession();
      await Future<void>.delayed(Duration.zero);
      refreshed.complete();
      await refresh;
      ended.complete();
      await end;
      expect(orvano.session.current, isNull);
    });

    test('signOut ends the session online and clears it', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final http = FakeHttp([raw(204)]);
      final orvano = client(http, world: world, storage: storage);
      final states = await listen(orvano);
      await orvano.session.signOut();
      expect(http.sent.single.method, 'DELETE');
      expect(http.sent.single.url.path, '/v1/auth/session');
      expect(orvano.session.current, isNull);
      expect(storage.value, isNull);
      expect(
        states.where((s) => s.event == AuthEvent.signedOut).single.reason,
        'signed_out',
      );
    });

    test('signOut everywhere calls end_sessions', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final http = FakeHttp([raw(204)]);
      await client(
        http,
        world: world,
        storage: storage,
      ).session.signOut(everywhere: true);
      expect(http.sent.single.url.path, '/v1/auth/sessions');
    });

    test('signOut offline signs out locally, then throws', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final orvano = client(
        FakeHttp([fails(), fails(), fails()]),
        world: world,
        storage: storage,
      );
      await expectLater(
        orvano.session.signOut(),
        throwsA(isA<OrvanoNetworkException>()),
      );
      expect(orvano.session.current, isNull);
    });

    test(
      'signOut after the session ended on the server does not throw',
      () async {
        final storage = TestStorage(
          stored(1, world.now.add(const Duration(minutes: 10))),
        );
        final orvano = client(
          FakeHttp([problem(401, 'auth.session_ended')]),
          world: world,
          storage: storage,
        );
        await orvano.session.signOut();
        expect(orvano.session.current, isNull);
      },
    );

    test('a failed delete in signOut emits storageFailed and throws', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final orvano = client(
        FakeHttp([raw(204)]),
        world: world,
        storage: storage,
      );
      await orvano.session.restore();
      storage.writeError = const FileSystemException('locked');
      final states = await listen(orvano);
      await expectLater(
        orvano.session.signOut(),
        throwsA(isA<OrvanoSessionStorageException>()),
      );
      expect(orvano.session.current, isNull);
      await Future<void>.delayed(Duration.zero);
      expect(states.last.event, AuthEvent.storageFailed);
    });

    test('a direct endSession clears the session', () async {
      final storage = TestStorage(
        stored(1, world.now.add(const Duration(minutes: 10))),
      );
      final orvano = client(
        FakeHttp([raw(204)]),
        world: world,
        storage: storage,
      );
      await orvano.auth.endSession();
      expect(orvano.session.current, isNull);
    });

    test(
      'setSession adopts tokens from elsewhere; a dry run answer is refused',
      () async {
        final storage = TestStorage();
        final http = FakeHttp([
          json({'session': sessionJson(), 'user': userJson()}),
        ]);
        final orvano = client(http, world: world, storage: storage);
        await orvano.session.setSession(UserTokens.fromJson(tokens(5)));
        expect(
          orvano.session.current!.accessTokenExpiresAt,
          world.now.add(const Duration(seconds: 900)),
        );
        await orvano.auth.getSession();
        expect(http.sent.single.header('Authorization'), 'Bearer access_5');
        expect(
          User.fromJson(storage.json['user']! as Map<String, Object?>),
          User.fromJson(userJson()),
        );
        expect(
          UserSession.fromJson(
            storage.json['session']! as Map<String, Object?>,
          ),
          UserSession.fromJson(sessionJson()),
        );

        expect(
          () => orvano.session.setSession(
            UserTokens.fromJson({
              ...tokens(6),
              'access_token': null,
              'refresh_token': null,
            }),
          ),
          throwsArgumentError,
        );
      },
    );
  });

  test(
    'the hand written user and session JSON name every property of the contract',
    () {
      final contract =
          jsonDecode(File('../../../contract/openapi.json').readAsStringSync())
              as Map<String, Object?>;
      final schemas =
          (contract['components']! as Map<String, Object?>)['schemas']!
              as Map<String, Object?>;
      Set<String> properties(String name) =>
          ((schemas[name]! as Map<String, Object?>)['properties']!
                  as Map<String, Object?>)
              .keys
              .toSet();

      expect(
        userToJson(User.fromJson(userJson())).keys.toSet(),
        properties('UserBody'),
      );
      expect(
        userSessionToJson(UserSession.fromJson(sessionJson())).keys.toSet(),
        properties('UserSessionBody'),
      );
    },
  );
}
