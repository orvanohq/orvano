@Tags(['integration'])
library;

import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:http/http.dart' as http;
import 'package:orvano/orvano.dart';
import 'package:orvano/server.dart'
    show DbTransactionOp, DbTransactionStep, OrvanoServer;
import 'package:orvano/src/client/pkce.dart' show sha256;
import 'package:test/test.dart';

// The Flutter sample's committed types, the file schema.types must equal (spec 0036, AC-16).
// ignore: avoid_relative_lib_imports
import '../../../../../examples/flutter/lib/orvano_types.dart';
import 'test_server.dart';

/// A storage the tests can read and change by hand.
final class TestStorage implements SessionStorage {
  TestStorage([this.value]);

  String? value;

  @override
  Future<String?> read() async => value;

  @override
  Future<void> write(String value) async => this.value = value;

  @override
  Future<void> delete() async => value = null;

  /// The stored session with its local access token expiry moved into the past.
  String expired() {
    final json = jsonDecode(value!) as Map<String, Object?>;
    json['access_token_expires_at'] = DateTime.now()
        .toUtc()
        .subtract(const Duration(minutes: 1))
        .toIso8601String();
    return jsonEncode(json);
  }
}

/// Sends half of the second tus chunk to the server, then fails as a dropped connection would (spec 0045).
final class DroppingClient extends http.BaseClient {
  final http.Client _inner = http.Client();
  int patches = 0;
  bool dropped = false;

  @override
  Future<http.StreamedResponse> send(http.BaseRequest request) async {
    if (request.method == 'PATCH' && ++patches == 2) {
      final body = await request.finalize().toBytes();
      final half = http.Request('PATCH', request.url)
        ..headers.addAll(request.headers)
        ..bodyBytes = body.sublist(0, body.length ~/ 2);
      await (await _inner.send(half)).stream.drain<void>();
      dropped = true;
      throw http.ClientException('The connection dropped.', request.url);
    }
    return _inner.send(request);
  }

  @override
  void close() => _inner.close();
}

/// The Dart SDK against a real Orvano (spec 0020, AC-22).
void main() {
  late TestServer server;
  final closers = <Future<void> Function()>[];

  setUpAll(() => server = TestServer.read());
  tearDown(() async {
    for (final close in closers.reversed) {
      await close();
    }
    closers.clear();
  });

  Orvano newClient([SessionStorage? storage]) {
    final orvano = Orvano(
      endpoint: server.url,
      project: server.project,
      sessionStorage: storage,
    );
    closers.add(orvano.close);
    return orvano;
  }

  OrvanoServer newServer() {
    final orvano = OrvanoServer(
      endpoint: server.url,
      project: server.project,
      apiKey: server.serverKey,
    );
    closers.add(orvano.close);
    return orvano;
  }

  Future<(Orvano, TestStorage, String, String)> signedUp(String what) async {
    final storage = TestStorage();
    final orvano = newClient(storage);
    final email = server.email(what);
    final password = server.password();
    await orvano.auth.signUpWithPassword(email: email, password: password);
    return (orvano, storage, email, password);
  }

  group('server mode', () {
    test(
      'creates a user and starts a session for them without adopting it',
      () async {
        final orvano = newServer();
        final user = await orvano.user.create(email: server.email('server'));
        final tokens = await orvano.user.createSession(user.id);

        expect(tokens.accessToken, isNotNull);
        expect(tokens.user.id, user.id);
        // Still the key: a user's access token could not read the key.
        final key = await orvano.apiKey.getCurrent();
        expect(key.projectId, server.project);
      },
    );

    test('an agent token reads itself and its own audit events', () async {
      final token = server.agentToken;
      expect(token, isNotNull, reason: 'the SDK test server mints agent_token');
      final agent = OrvanoServer(
        endpoint: server.url,
        project: server.project,
        agentToken: token,
      );
      closers.add(agent.close);
      final current = await agent.agentToken.getCurrent();
      expect(current.name, 'SDK tests');
      expect(current.project.id, server.project);
      final events = await agent.agentToken.listAuditEvents();
      for (final event in events.data) {
        expect(event.actor.id, current.id);
      }
    });

    test(
      'a transaction creates a note and changes it through a ref (spec 0038)',
      () async {
        final orvano = newServer();
        final title = 'tx ${server.email('tx')}';
        final result = await orvano.transaction.run(
          'default',
          steps: [
            DbTransactionStep(
              op: DbTransactionOp.create,
              table: 'notes',
              ref: 'note',
              data: {'title': title},
            ),
            const DbTransactionStep(
              op: DbTransactionOp.update,
              table: 'notes',
              rowRef: 'note',
              data: {'done': true},
              select: 'id,title,done',
            ),
          ],
        );

        expect(result.results.map((r) => r.op), [
          DbTransactionOp.create,
          DbTransactionOp.update,
        ]);
        final made = result.results[0].row!;
        final changed = result.results[1].row!;
        expect(changed['id'], made['id']);
        expect(changed['title'], title);
        expect(changed['done'], isTrue);
        expect(result.results[1].rows, isNull);
        await orvano.row.delete('default', 'notes', made['id']! as String);
      },
    );

    test('a dry run creates nothing', () async {
      final orvano = newServer();
      final email = server.email('dry');
      final dry = await orvano.user.dryRun.create(email: email);
      expect(dry.dryRun, isTrue);
      expect(dry.result.email, email);
      // The real create still works, so the dry run made no user.
      final user = await orvano.user.create(email: email);
      expect(user.email, email);
    });

    test('a repeated idempotency key answers the first result', () async {
      final orvano = newServer();
      final email = server.email('idem');
      final key = 'sdk-test-${DateTime.now().microsecondsSinceEpoch}';
      final first = await orvano.user.create(email: email, idempotencyKey: key);
      final second = await orvano.user.create(
        email: email,
        idempotencyKey: key,
      );
      expect(second, first);
    });

    test('an anonymous call works with no credential', () async {
      final jwks = await newServer().auth.getJwks(server.project);
      expect(jwks.keys, isNotEmpty);
    });

    test(
      'a file above 10 MiB goes over tus and resumes after a dropped chunk (spec 0045)',
      () async {
        final dropping = DroppingClient();
        final orvano = OrvanoServer(
          endpoint: server.url,
          project: server.project,
          apiKey: server.serverKey,
          httpClient: dropping,
        );
        closers.add(() async {
          await orvano.close();
          dropping.close();
        });
        const size = 12 * 1024 * 1024 + 123;
        final random = Random.secure();
        final bytes = Uint8List.fromList([
          for (var i = 0; i < size; i++) random.nextInt(256),
        ]);
        final progress = <int>[];
        final name =
            'sdk-dart-${DateTime.now().microsecondsSinceEpoch}/large.bin';

        final stored = await orvano.file.upload(
          server.bucket,
          file: OrvanoUpload.bytes(bytes, fileName: 'large.bin'),
          name: name,
          chunkSize: 4 * 1024 * 1024,
          onProgress: (sent, total) => progress.add(sent),
        );
        expect(dropping.dropped, isTrue);
        expect(stored.size, size);
        expect(
          stored.sha256,
          sha256(bytes).map((b) => b.toRadixString(16).padLeft(2, '0')).join(),
        );
        expect(progress.last, size);
        expect(await orvano.file.download(server.bucket, stored.id), bytes);
        await orvano.file.delete(server.bucket, stored.id);
      },
    );

    test('uploads, lists, downloads and deletes a file (spec 0041)', () async {
      final files = newServer().file;
      final prefix = 'sdk-dart-${DateTime.now().microsecondsSinceEpoch}/';
      final bytes = [0, 1, 2, 250, 255];

      final stored = await files.upload(
        server.bucket,
        file: OrvanoUpload.bytes(bytes, fileName: 'data.bin'),
        name: '${prefix}data.bin',
        metadata: {'suite': 'dart'},
      );
      expect(stored.name, '${prefix}data.bin');
      expect(stored.size, bytes.length);
      expect(stored.metadata, {'suite': 'dart'});

      final listed = await files.list(server.bucket, prefix: prefix);
      expect(listed.data.map((f) => f.id), [stored.id]);

      expect(await files.download(server.bucket, stored.id), bytes);

      // A stream upload with its length replaces the bytes.
      final replaced = await files.replace(
        server.bucket,
        stored.id,
        file: OrvanoUpload.stream(
          Stream.fromIterable([
            [9, 8],
            [7],
          ]),
          length: 3,
          fileName: 'data.bin',
        ),
      );
      expect(replaced.size, 3);
      expect(await files.download(server.bucket, stored.id), [9, 8, 7]);

      // Spec 0043: a signed link fetches the file with no credential, and deleting the file voids it.
      final signed = await files.signUrl(
        server.bucket,
        stored.id,
        expiresIn: 60,
      );
      expect(signed.expiresAt.isAfter(DateTime.now()), isTrue);
      final fetched = await http.get(Uri.parse(signed.url));
      expect(fetched.statusCode, 200);
      expect(fetched.bodyBytes, [9, 8, 7]);

      await files.delete(server.bucket, stored.id);
      expect((await http.get(Uri.parse(signed.url))).statusCode, 404);
      await expectLater(
        files.download(server.bucket, stored.id),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'storage.file_not_found',
          ),
        ),
      );
    });
  });

  group('client mode', () {
    test('a signed in user writes, filters, pages and deletes rows', () async {
      final (orvano, _, _, _) = await signedUp('rows');
      final one = await orvano.row.create(
        'default',
        'notes',
        values: {'title': 'one'},
      );
      expect(one['owner_id'], orvano.session.user!.id);
      expect(one['done'], false);
      final bulk = await orvano.row.createMany(
        'default',
        'notes',
        rows: [
          {'title': 'two', 'done': true},
          {'title': 'three'},
        ],
      );
      expect(bulk.data.map((r) => r['title']), ['two', 'three']);

      final done = await orvano.row.list(
        'default',
        'notes',
        filter: 'done.eq.true',
        select: 'title',
      );
      expect(done.data, [
        {'title': 'two'},
      ]);
      final titles = await orvano.row
          .listAll('default', 'notes', sort: 'title', limit: 1)
          .map((r) => r['title'])
          .toList();
      expect(titles, ['one', 'three', 'two']);
      expect((await orvano.row.count('default', 'notes')).count, 3);

      final id = one['id']! as String;
      final updated = await orvano.row.update(
        'default',
        'notes',
        id,
        values: {'done': true},
      );
      expect(updated['done'], true);
      await orvano.row.delete('default', 'notes', id);
      await expectLater(
        orvano.row.get('default', 'notes', id),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'db.row_not_found',
          ),
        ),
      );

      // Notes are read by their owner only, so another user counts none.
      final (other, _, _, _) = await signedUp('rows-other');
      expect((await other.row.count('default', 'notes')).count, 0);
    });

    test(
      'the committed Flutter sample types equal schema.types (spec 0036, AC-16)',
      () async {
        final answer = await http.get(
          Uri.parse('${server.url}/v1/db/default/types?lang=dart'),
          headers: {
            'Authorization': 'Bearer ${server.agentToken}',
            'Orvano-Project': server.project,
          },
        );
        expect(answer.statusCode, 200);
        final live =
            (jsonDecode(answer.body) as Map<String, Object?>)['content']!
                as String;
        final committed = File(
          '../../../examples/flutter/lib/orvano_types.dart',
        ).readAsStringSync();
        String afterHeader(String text) =>
            text.substring(text.indexOf('\n') + 1);
        expect(afterHeader(live), afterHeader(committed));
      },
    );

    test(
      'db.database picks another database, whose rows stay apart (spec 0094)',
      () async {
        final (orvano, _, _, _) = await signedUp('analytics');
        final analytics = orvano.db.database('analytics').table(Tables.notes);

        final row = await analytics.insert(
          const NoteInsert(title: 'in analytics'),
        );
        expect(await analytics.count(), 1);
        expect(await orvano.db.table(Tables.notes).count(), 0);
        expect((await analytics.find(row.id))?.title, 'in analytics');
        await expectLater(
          orvano.db.database('nowhere').from('notes').count(),
          throwsA(
            isA<OrvanoApiException>().having(
              (e) => e.code,
              'code',
              'db.database_not_found',
            ),
          ),
        );
      },
    );

    test(
      'a typed query reads and writes the user\'s own notes (spec 0036)',
      () async {
        final (orvano, _, _, _) = await signedUp('typed');
        final notes = orvano.db.table(Tables.notes);

        final first = await notes.insert(const NoteInsert(title: 'first'));
        expect(first.ownerId, orvano.session.user!.id);
        expect(first.done, isFalse);
        final [second, third] = await notes.insertMany(const [
          NoteInsert(title: 'second', done: true),
          NoteInsert(title: 'third'),
        ]);

        final done = await notes.where(Tables.notes.done.eq(true)).get();
        expect(done.map((note) => note.id), [second.id]);
        final titles = await notes
            .order(Tables.notes.title, desc: true)
            .limit(1)
            .all()
            .map((note) => note.title)
            .toList();
        expect(titles, ['third', 'second', 'first']);
        expect(await notes.where(Tables.notes.title.contains('ir')).count(), 2);
        expect(
          await notes
              .where(
                Tables.notes.createdAt.gt(
                  DateTime.now().subtract(const Duration(hours: 1)),
                ),
              )
              .count(),
          3,
        );

        final changed = await notes.update(
          first.id,
          const NoteUpdate(done: true),
        );
        expect(changed.done, isTrue);
        final cleared = await notes.update(
          first.id,
          NoteUpdate(clear: {Tables.notes.done}),
        );
        expect(cleared.done, isNull);
        expect((await notes.find(third.id))?.title, 'third');
        await notes.delete(first.id);
        expect(await notes.find(first.id), isNull);

        // The map builder reads the same rows.
        final maps = await orvano.db
            .from('notes')
            .select('title')
            .order('title')
            .get();
        expect(maps, [
          {'title': 'second'},
          {'title': 'third'},
        ]);

        final (other, _, _, _) = await signedUp('typed-other');
        expect(await other.db.table(Tables.notes).count(), 0);
      },
    );

    test('signs up, holds the session in storage and reads it back', () async {
      final (orvano, storage, email, _) = await signedUp('signup');
      expect(storage.value, isNotNull);
      expect(orvano.session.user!.email, email);

      final current = await orvano.auth.getSession();
      expect(current.user, orvano.session.user);
    });

    test(
      'a stored session whose local expiry passed is refreshed before the call',
      () async {
        final (orvano, storage, _, _) = await signedUp('proactive');
        final before = orvano.session.current!;

        final later = newClient(TestStorage(storage.expired()));
        final changes = <AuthEvent>[];
        later.session.changes.listen((s) => changes.add(s.event));
        final current = await later.auth.getSession();

        expect(current.user.id, before.user.id);
        expect(later.session.current!.refreshToken, isNot(before.refreshToken));
        expect(changes, contains(AuthEvent.tokenRefreshed));
      },
    );

    test('reusing an old refresh token signs that client out', () async {
      final (orvano, storage, _, _) = await signedUp('reuse');
      final stale = storage.expired();
      await orvano.auth.refreshSession();

      final thief = newClient(TestStorage(stale));
      final states = <AuthState>[];
      thief.session.changes.listen(states.add);
      await expectLater(
        thief.auth.getSession(),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'auth.refresh_token_reused',
          ),
        ),
      );
      expect(thief.session.current, isNull);
      await Future<void>.delayed(Duration.zero);
      expect(states.last.reason, 'auth.refresh_token_reused');
    });

    test(
      'a wrong password is auth.invalid_credentials with a request ID',
      () async {
        final (_, _, email, _) = await signedUp('wrong');
        final other = newClient();
        final error = await other.auth
            .signInWithPassword(email: email, password: 'not the password')
            .then<OrvanoApiException?>(
              (_) => null,
              onError: (Object e) => e as OrvanoApiException,
            );
        expect(error!.code, OrvanoErrorCodes.authInvalidCredentials);
        expect(error.status, 401);
        expect(error.requestId, isNotEmpty);
      },
    );

    test('signs out, and the old access token is refused', () async {
      final (orvano, storage, _, _) = await signedUp('signout');
      final old = orvano.session.current!;
      await orvano.session.signOut();
      expect(orvano.session.current, isNull);
      expect(storage.value, isNull);

      // Put the ended session back by hand: the server refuses it and the client signs out again.
      final other = newClient(
        TestStorage(
          jsonEncode({
            'version': 1,
            'access_token': old.accessToken,
            'access_token_expires_at': old.accessTokenExpiresAt
                .toUtc()
                .toIso8601String(),
            'refresh_token': old.refreshToken,
            'session': {
              'id': old.session.id,
              'user_id': old.session.userId,
              'sign_in_method': old.session.signInMethod,
              'ip': old.session.ip,
              'user_agent': old.session.userAgent,
              'created_at': old.session.createdAt.toUtc().toIso8601String(),
              'last_refreshed_at': old.session.lastRefreshedAt
                  .toUtc()
                  .toIso8601String(),
              'idle_expires_at': old.session.idleExpiresAt
                  .toUtc()
                  .toIso8601String(),
              'expires_at': old.session.expiresAt.toUtc().toIso8601String(),
            },
            'user': {
              'id': old.user.id,
              'project_id': old.user.projectId,
              'email': old.user.email,
              'email_verified': old.user.emailVerified,
              'email_verified_at': null,
              'has_password': old.user.hasPassword,
              'labels': old.user.labels,
              'created_at': old.user.createdAt.toUtc().toIso8601String(),
              'updated_at': old.user.updatedAt.toUtc().toIso8601String(),
            },
          }),
        ),
      );
      await expectLater(
        other.auth.getSession(),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'auth.session_ended',
          ),
        ),
      );
      expect(other.session.current, isNull);
    });

    test(
      'the verification link from the email verifies through handleLink',
      () async {
        final (orvano, _, email, _) = await signedUp('verify');
        await orvano.auth.sendEmailVerification(
          redirectUrl: server.redirectUrl,
        );
        final link = await server.linkFor(email, 'verify_email');

        final result = await orvano.session.handleLink(link);

        expect(result!.action, AuthLinkAction.verifyEmail);
        expect(result.user!.emailVerified, isTrue);
        expect(orvano.session.user!.emailVerified, isTrue);
        expect(
          result.cleanLink.queryParameters,
          isNot(contains('orvano_token')),
        );
      },
    );

    test(
      'the reset link from the email resets the password and signs in',
      () async {
        final (_, _, email, _) = await signedUp('reset');
        final orvano = newClient();
        await orvano.auth.sendPasswordReset(
          email: email,
          redirectUrl: server.redirectUrl,
        );
        final link = await server.linkFor(email, 'reset_password');

        final result = await orvano.session.handleLink(link);
        expect(result!.action, AuthLinkAction.resetPassword);
        final password = server.password();
        await orvano.auth.resetPassword(
          token: result.token,
          password: password,
        );
        expect(orvano.session.user!.email, email);

        final again = newClient();
        await again.auth.signInWithPassword(email: email, password: password);
        expect(again.session.current, isNotNull);
      },
    );

    test(
      'a Google sign in through the stub provider signs in through handleLink (spec 0022)',
      () async {
        expect(
          server.oauthProviders,
          contains('google'),
          reason:
              'This SDK test server started no stub provider; restart tools/Orvano.SdkTestServer.',
        );
        final storage = TestStorage();
        final orvano = newClient(storage);

        final started = await orvano.startOAuth(
          provider: 'google',
          redirectUrl: Uri.parse(server.redirectUrl),
        );
        expect(jsonDecode(storage.value!), contains('oauth'));
        // The browser's part: the stub approves at once, then Orvano's callback sends it to the app page.
        final landing = await server.followRedirects(
          Uri.parse(started.authorizationUrl!),
          2,
        );
        final result = await orvano.session.handleLink(landing);

        expect(result!.action, AuthLinkAction.oauth);
        expect(result.error, isNull);
        expect(
          result.user!.identities.map((i) => i.provider),
          contains('google'),
        );
        expect(orvano.session.user!.id, result.user!.id);
        expect(jsonDecode(storage.value!), isNot(contains('oauth')));
      },
    );

    test(
      'a native Google ID token signs in, the same subject signs in again, and a token works once (spec 0025)',
      () async {
        final storage = TestStorage();
        final orvano = newClient(storage);
        final subject = 'native-${server.email('sub')}';
        final email = server.email('native');
        final first = await server.nativeToken(
          'google',
          'stub-ios-client.apps.example.com',
          subject: subject,
          email: email,
        );

        final tokens = await orvano.auth.signInWithIdToken(
          'google',
          idToken: first.idToken,
          nonce: first.nonce,
        );

        expect(orvano.session.user!.id, tokens.user.id);
        expect(orvano.session.user!.email, email);
        expect(storage.value, isNotNull);

        final second = await server.nativeToken(
          'google',
          'stub-ios-client.apps.example.com',
          subject: subject,
          email: email,
        );
        final again = newClient();
        final signedIn = await again.auth.signInWithIdToken(
          'google',
          idToken: second.idToken,
          nonce: second.nonce,
        );
        expect(signedIn.user.id, tokens.user.id);

        await expectLater(
          newClient().auth.signInWithIdToken(
            'google',
            idToken: first.idToken,
            nonce: first.nonce,
          ),
          throwsA(
            isA<OrvanoApiException>()
                .having((e) => e.code, 'code', 'auth.id_token_invalid')
                .having((e) => e.detail, 'detail', 'used'),
          ),
        );
      },
    );

    test(
      'a native Apple ID token for the bundle ID signs in with the name from the app (spec 0025)',
      () async {
        final orvano = newClient();
        final token = await server.nativeToken(
          'apple',
          server.appScheme ?? 'com.orvano.example',
          subject: 'apple-${server.email('sub')}',
          email: server.email('apple'),
        );

        final tokens = await orvano.auth.signInWithIdToken(
          'apple',
          idToken: token.idToken,
          nonce: token.nonce,
          name: 'Grace Hopper',
        );

        expect(tokens.user.identities.single.provider, 'apple');
        expect(tokens.user.identities.single.name, 'Grace Hopper');
      },
    );

    test('a browser sign in may return to the app scheme (spec 0025)', () async {
      final scheme = server.appScheme;
      expect(
        scheme,
        isNotNull,
        reason:
            'This SDK test server has no app_scheme; restart tools/Orvano.SdkTestServer.',
      );
      final orvano = newClient(TestStorage());

      final started = await orvano.startOAuth(
        provider: 'google',
        redirectUrl: Uri.parse('$scheme://auth'),
      );
      final landing = await server.followRedirects(
        Uri.parse(started.authorizationUrl!),
        2,
      );
      expect(landing.scheme, scheme);
      final result = await orvano.session.handleLink(landing);

      expect(result!.action, AuthLinkAction.oauth);
      expect(result.error, isNull);
      expect(orvano.session.user!.id, result.user!.id);
    });

    test('a user subscribes to and leaves email topics (spec 0054)', () async {
      final suffix = server.email('topic').hashCode.toRadixString(36);
      final open = 'sdk-dart-open-$suffix';
      final closed = 'sdk-dart-closed-$suffix';
      final admin = newServer();
      await admin.topic.create(key: open, name: 'Open news');
      await admin.topic.create(
        key: closed,
        name: 'Closed news',
        selfService: false,
      );

      final (orvano, _, _, _) = await signedUp('topics');
      final listed = await orvano.emailSubscription.listAll().toList();
      expect(
        listed
            .where((s) => s.topic.endsWith(suffix))
            .map((s) => (s.topic, s.subscribed)),
        [(open, false)],
      );

      final joined = await orvano.emailSubscription.subscribe(topic: open);
      expect(joined.subscribed, isTrue);
      await expectLater(
        orvano.emailSubscription.subscribe(topic: closed),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'email.topic_not_found',
          ),
        ),
      );

      await orvano.emailSubscription.unsubscribe(open);
      await expectLater(
        admin.topic.addSubscriber(open, userId: orvano.session.user!.id),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'email.subscriber_opted_out',
          ),
        ),
      );
      expect(
        (await orvano.emailSubscription.subscribe(topic: open)).subscribed,
        isTrue,
      );
      await admin.topic.delete(open);
      await admin.topic.delete(closed);
    });
  });
}
