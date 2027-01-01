import 'package:orvano/orvano.dart';
import 'package:orvano/src/client/orvano.dart' show createOrvano;
import 'package:orvano/src/client/orvano_server.dart' show createOrvanoServer;
import 'package:orvano/src/realtime/auth.dart';
import 'package:test/test.dart';

import '../support/clients.dart' as clients;
import '../support/clients.dart' show tokens;
import '../support/fake_http.dart';
import 'support.dart';

/// The Dart realtime client on a fake socket and a fake clock (spec 0048).
void main() {
  setUp(() => FakeSocket.autoPong = false);

  group('the connection', () {
    test(
      'opens nothing before the first channel, then wss with orvano.v1 and auth first (AC-1)',
      () async {
        final rig = Rig();
        await pumpEventQueue();
        expect(rig.connector.all, isEmpty);
        expect(rig.realtime.status, RealtimeStatus.idle);

        rig.realtime.channel('db.default.notes');
        await pumpEventQueue();
        final s = rig.socket;
        expect(
          s.url.toString(),
          'wss://orvano.example.com/v1/realtime?project=prj_1',
        );
        expect(s.protocols, ['orvano.v1']);
        expect(s.frames.first, {'type': 'auth', 'token': 'tok_1'});
        expect(rig.realtime.status, RealtimeStatus.connecting);
      },
    );

    test('a guest sends auth with no token', () async {
      final rig = Rig(token: null);
      rig.realtime.channel('db.default.notes');
      await pumpEventQueue();
      expect(rig.socket.frames.first, {'type': 'auth'});
    });

    test(
      'bad names, rooms and filters throw ArgumentError and send nothing (AC-2)',
      () async {
        final rig = Rig();
        for (final open in <void Function()>[
          () => rig.realtime.channel('notes'),
          () => rig.realtime.channel('db.Notes'),
          () => rig.realtime.channel('account', filter: {'a': 1}),
          () => rig.realtime.channel('db.default.notes', filter: {}),
          for (final odd in [
            double.nan,
            double.infinity,
            double.negativeInfinity,
          ])
            () => rig.realtime.channel('db.default.notes', filter: {'a': odd}),
          () =>
              rig.realtime.channel('db.default.notes', filter: {'a': <int>[]}),
          () => rig.realtime.presence('a..b'),
          () => rig.realtime.broadcast(''),
        ]) {
          expect(open, throwsArgumentError);
        }
        await pumpEventQueue();
        expect(rig.connector.all, isEmpty);
      },
    );

    test(
      'subscribes after ready and delivers each event once, also when one frame names it twice (AC-3, AC-11)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel(
          'db.default.notes',
          filter: {'done': false},
        );
        final got = <RealtimeMessage>[];
        notes.stream.listen(got.add);
        final s = await rig.connect();
        expect(s.take().skip(1).toList(), [
          {
            'type': 'subscribe',
            'id': 's1',
            'channel': 'db.default.notes',
            'filter': {'done': false},
          },
        ]);
        expect(rig.realtime.status, RealtimeStatus.connected);
        s.receive({'type': 'subscribed', 'id': 's1'});
        await pumpEventQueue();
        expect(notes.status, ChannelStatus.subscribed);

        s.receive(event('evt_1', ['s1', 's1']));
        s.receive(event('evt_1', ['s1']));
        s.receive(event('evt_2', ['s1']));
        await pumpEventQueue();
        expect(got.map((m) => (m as RealtimeEvent).id), ['evt_1', 'evt_2']);
        final first = got.first as RealtimeEvent;
        expect(first.type, 'db.row.created');
        expect(first.topic, 'db.default.notes.created');
        expect(first.occurredAt, DateTime.utc(2026, 12, 10, 12));
        expect(first.data, {
          'table': 'notes',
          'row': {'id': 'evt_1'},
        });
        expect(first.truncated, isFalse);
      },
    );

    test(
      'the socket closes with 1000 a second after the last channel closes (AC-16)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        await rig.subscribeAll(s);
        await notes.close();
        expect(s.take(), [
          {'type': 'unsubscribe', 'id': 's1'},
        ]);
        await rig.clock.advance(const Duration(milliseconds: 999));
        expect(s.closedWith, isNull);
        await rig.clock.advance(const Duration(milliseconds: 1));
        expect(s.closedWith, (1000, 'sdk.idle'));
        expect(rig.realtime.status, RealtimeStatus.idle);
      },
    );

    test(
      'a refused subscribe fails the channel: an error on the stream, then done (AC-3, AC-15)',
      () async {
        final rig = Rig();
        final files = rig.realtime.channel('storage.private');
        final errors = <Object>[];
        var done = false;
        files.stream.listen(
          (_) {},
          onError: errors.add,
          onDone: () => done = true,
        );
        final s = await rig.connect();
        s.receive({
          'type': 'error',
          'id': 's1',
          'code': 'realtime.filter_invalid',
          'message': 'Bad filter.',
          'hint': 'Fix it.',
          'field': 'filter',
        });
        await pumpEventQueue();
        expect(files.status, ChannelStatus.failed);
        final error = errors.single as OrvanoRealtimeException;
        expect(error.code, 'realtime.filter_invalid');
        expect(error.field, 'filter');
        expect(done, isTrue);
      },
    );

    test('an unsubscribed with a reason fails the channel with it', () async {
      final rig = Rig();
      final notes = rig.realtime.channel('db.default.notes');
      final s = await rig.connect();
      await rig.subscribeAll(s);
      s.receive({
        'type': 'unsubscribed',
        'id': 's1',
        'reason': 'realtime.channel_gone',
      });
      await pumpEventQueue();
      expect(notes.error?.code, 'realtime.channel_gone');
    });

    test(
      'pings every 20 to 25 seconds and drops a socket that stops answering (AC-5)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        s.take();
        await rig.clock.advance(const Duration(milliseconds: 22499));
        expect(s.take(), isEmpty);
        await rig.clock.advance(const Duration(milliseconds: 1));
        expect(s.take(), [
          {'type': 'ping'},
        ]);
        s.receive({'type': 'pong', 'cursor': 'c9'});
        await rig.clock.advance(const Duration(milliseconds: 22500));
        expect(s.take(), [
          {'type': 'ping'},
        ]);
        await rig.clock.advance(const Duration(seconds: 25));
        expect(s.closedWith, (4000, 'sdk.ping_timeout'));
        expect(rig.realtime.status, RealtimeStatus.reconnecting);
        expect(rig.realtime.error?.code, 'sdk.ping_timeout');
      },
    );

    test(
      'a socket that does not open within 10 seconds is dropped (AC-7)',
      () async {
        final rig = Rig();
        rig.connector.hold = true;
        rig.realtime.channel('db.default.notes');
        await pumpEventQueue();
        await rig.clock.advance(const Duration(seconds: 10));
        expect(rig.realtime.error?.code, 'sdk.open_timeout');
        expect(rig.realtime.status, RealtimeStatus.reconnecting);
        // The late socket is closed at once.
        rig.connector.held.single.complete(rig.connector.all.first);
        await pumpEventQueue();
        expect(rig.connector.all.first.closedWith, (1000, 'sdk.abandoned'));
      },
    );

    test(
      'a socket that opens but is not ready within 25 seconds is dropped (AC-5)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        await pumpEventQueue();
        final dead = rig.socket;
        await rig.clock.advance(const Duration(milliseconds: 24999));
        expect(rig.realtime.status, RealtimeStatus.connecting);
        await rig.clock.advance(const Duration(milliseconds: 1));
        expect(rig.realtime.status, RealtimeStatus.reconnecting);
        expect(rig.realtime.error?.code, 'sdk.open_timeout');
        expect(dead.closedWith, (1000, 'sdk.open_timeout'));

        await rig.clock.advance(const Duration(seconds: 1));
        final s = await rig.connect();
        expect(s, isNot(same(dead)));
        expect(rig.realtime.status, RealtimeStatus.connected);
        FakeSocket.autoPong = true;
        await rig.clock.advance(const Duration(minutes: 1));
        expect(rig.socket, same(s));
      },
    );

    test(
      'backs off 50 to 100% of 1 s doubling to 30 s, at least 5 s after 4029 (AC-7)',
      () async {
        final rig = Rig();
        rig.clock.fraction = 0;
        rig.connector.refuse = true;
        rig.realtime.channel('db.default.notes');
        await pumpEventQueue();
        final waits = <Duration>[];
        for (var i = 0; i < 7; i++) {
          final before = rig.clock.started.length;
          await pumpEventQueue();
          final retry = rig.clock.started
              .skip(before - 1)
              .lastWhere((d) => d != const Duration(seconds: 10));
          waits.add(retry);
          await rig.clock.advance(retry);
        }
        expect(waits.map((d) => d.inMilliseconds), [
          500,
          1000,
          2000,
          4000,
          8000,
          15000,
          15000,
        ]);

        rig.connector.refuse = false;
        await rig.clock.advance(const Duration(seconds: 15));
        final s = await rig.connect();
        await rig.clock.advance(const Duration(seconds: 10));
        s.serverClose(4029);
        await pumpEventQueue();
        expect(rig.clock.started.last, const Duration(seconds: 5));
        expect(rig.realtime.error?.code, 'realtime.rate_limited');
      },
    );

    test('connect() skips the running backoff wait', () async {
      final rig = Rig();
      rig.realtime.channel('db.default.notes');
      final s = await rig.connect();
      s.serverClose(1006);
      await pumpEventQueue();
      expect(rig.realtime.status, RealtimeStatus.reconnecting);
      rig.realtime.connect();
      await pumpEventQueue();
      expect(rig.connector.all, hasLength(2));
    });

    test('1003 and 1009 reach errors and reconnect', () async {
      final rig = Rig();
      final errors = <OrvanoRealtimeException>[];
      rig.realtime.errors.listen(errors.add);
      rig.realtime.channel('db.default.notes');
      final s = await rig.connect();
      s.serverClose(1009);
      await pumpEventQueue();
      expect(errors.single.code, 'sdk.frame_too_large');
      expect(errors.single.closeCode, 1009);
      expect(rig.realtime.status, RealtimeStatus.reconnecting);
    });

    test(
      'an error frame with no id names the close that follows; with no close it reaches errors (AC-7, AC-15)',
      () async {
        final rig = Rig();
        final errors = <OrvanoRealtimeException>[];
        rig.realtime.errors.listen(errors.add);
        rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        s.receive({
          'type': 'error',
          'code': 'realtime.message_invalid',
          'message': 'Bad.',
        });
        await rig.clock.advance(Duration.zero);
        expect(errors.single.code, 'realtime.message_invalid');

        s.receive({
          'type': 'error',
          'code': 'realtime.too_slow',
          'message': 'Slow.',
        });
        s.serverClose(4008);
        await rig.clock.advance(Duration.zero);
        expect(errors, hasLength(1));
        expect(rig.realtime.error?.code, 'realtime.too_slow');
        expect(rig.realtime.error?.closeCode, 4008);
      },
    );

    test('4004 stops for good and fails every channel (AC-8)', () async {
      final rig = Rig();
      final notes = rig.realtime.channel('db.default.notes');
      final s = await rig.connect();
      s.serverClose(4004);
      await pumpEventQueue();
      expect(rig.realtime.status, RealtimeStatus.failed);
      expect(notes.error?.code, 'realtime.project_gone');
      await rig.clock.advance(const Duration(minutes: 5));
      expect(rig.connector.all, hasLength(1));
    });

    test(
      '4001 renews and connects at once; the same credential stops (AC-8)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        var s = await rig.connect();
        rig.auth.renewWith = (_) async => 'tok_2';
        s.serverClose(4001);
        await pumpEventQueue();
        expect(rig.auth.renewCalls.single, ('tok_1', 'realtime.token_invalid'));
        s = rig.socket;
        expect(rig.connector.all, hasLength(2));
        expect(s.frames.first, {'type': 'auth', 'token': 'tok_2'});

        rig.auth.current = 'tok_2';
        rig.auth.renewWith = null;
        s.serverClose(4001);
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.failed);
        expect(rig.realtime.error?.code, 'realtime.token_invalid');
      },
    );

    test(
      'a renewal that could not reach the server is asked for again (AC-8)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        rig.auth.renewWith = (_) async => throw StateError('offline');
        s.serverClose(4001);
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.reconnecting);

        rig.auth.renewWith = (_) async => 'tok_2';
        await rig.clock.advance(const Duration(seconds: 1));
        expect(rig.socket, isNot(same(s)));
        rig.socket.serverClose(4001);
        await pumpEventQueue();
        expect(rig.auth.renewCalls, hasLength(2));
        expect(rig.connector.all, hasLength(3));
        expect(rig.socket.frames.first, {'type': 'auth', 'token': 'tok_2'});
      },
    );

    for (final wasReady in [true, false]) {
      test('a stopped client connects again when the session is refreshed, '
          '${wasReady ? 'after' : 'before'} its first ready (AC-8)', () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        if (wasReady) {
          await rig.connect();
        } else {
          await pumpEventQueue();
        }
        rig.socket.serverClose(4001);
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.failed);

        rig.auth.current = 'tok_2';
        rig.auth.emit(RealtimeAuthKind.refreshed, 'usr_1');
        await pumpEventQueue();
        expect(rig.connector.all, hasLength(2));
        expect(rig.socket.frames.first, {'type': 'auth', 'token': 'tok_2'});
        await rig.connect();
        expect(rig.realtime.status, RealtimeStatus.connected);
      });
    }

    test('a refresh leaves a stopped, disconnected client offline', () async {
      final rig = Rig();
      rig.realtime.channel('db.default.notes');
      final s = await rig.connect();
      s.serverClose(4001);
      await pumpEventQueue();
      rig.realtime.disconnect();
      rig.auth.emit(RealtimeAuthKind.refreshed, 'usr_1');
      await pumpEventQueue();
      expect(rig.realtime.status, RealtimeStatus.disconnected);
      expect(rig.connector.all, hasLength(1));
    });

    test(
      '4003 retries once; a second refusal before 10 stable seconds stops (AC-8)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        s.serverClose(4003);
        await pumpEventQueue();
        expect(rig.connector.all, hasLength(2));
        rig.socket.serverClose(4003);
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.failed);
        rig.realtime.connect();
        await pumpEventQueue();
        expect(rig.connector.all, hasLength(3));
      },
    );
  });

  group('resume', () {
    test(
      'a drop resumes from the cursor: missed events once, no resync, then new channels subscribe (AC-4, AC-9)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel('db.default.notes');
        final got = <RealtimeMessage>[];
        notes.stream.listen(got.add);
        var s = await rig.connect();
        await rig.subscribeAll(s);
        s.receive(event('evt_1', ['s1'], cursor: 'c1'));
        s.serverClose(1006);
        await pumpEventQueue();
        final late = rig.realtime.channel('account');
        await rig.clock.advance(const Duration(seconds: 1));
        s = await rig.connect(cursor: 'c_new');
        expect(s.take(), [
          {'type': 'auth', 'token': 'tok_1'},
          {
            'type': 'resume',
            'cursor': 'c1',
            'subscriptions': [
              {'id': 's1', 'channel': 'db.default.notes'},
            ],
          },
        ]);
        expect(rig.realtime.status, RealtimeStatus.connecting);
        s.receive({'type': 'subscribed', 'id': 's1'});
        s.receive(event('evt_1', ['s1'], cursor: 'c1'));
        s.receive(event('evt_2', ['s1'], cursor: 'c2'));
        s.receive({'type': 'resumed', 'complete': true, 'cursor': 'c2'});
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.connected);
        expect(s.take(), [
          {'type': 'subscribe', 'id': 's2', 'channel': 'account'},
        ]);
        expect(late.status, ChannelStatus.pending);
        expect(got.map((m) => (m as RealtimeEvent).id), ['evt_1', 'evt_2']);
      },
    );

    test(
      'an incomplete resume sends one resync with its reason (AC-10)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel('db.default.notes');
        final got = <RealtimeMessage>[];
        notes.stream.listen(got.add);
        var s = await rig.connect();
        await rig.subscribeAll(s);
        s.receive(event('evt_1', ['s1']));
        s.serverClose(1011);
        await rig.clock.advance(const Duration(seconds: 1));
        s = await rig.connect();
        s.receive({'type': 'subscribed', 'id': 's1'});
        s.receive({
          'type': 'resumed',
          'complete': false,
          'reason': 'realtime.resume_expired',
          'cursor': 'c5',
        });
        await pumpEventQueue();
        expect(got.last, isA<RealtimeResync>());
        expect((got.last as RealtimeResync).reason, 'realtime.resume_expired');
      },
    );

    test(
      'a resume over max_message_bytes subscribes again and resyncs sdk.not_resumed (AC-9, AC-10)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel(
          'db.default.notes',
          filter: {'title': 'x' * 200},
        );
        final got = <RealtimeMessage>[];
        notes.stream.listen(got.add);
        var s = await rig.connect(limits: {'max_message_bytes': 300});
        await rig.subscribeAll(s);
        s.receive(event('evt_1', ['s1']));
        s.serverClose(1006);
        await rig.clock.advance(const Duration(seconds: 1));
        s = await rig.connect(limits: {'max_message_bytes': 300});
        expect(s.types, ['auth', 'subscribe']);
        await rig.subscribeAll(s);
        expect((got.last as RealtimeResync).reason, 'sdk.not_resumed');
      },
    );

    test('a channel never subscribed owes nothing', () async {
      final rig = Rig();
      final notes = rig.realtime.channel('db.default.notes');
      final got = <RealtimeMessage>[];
      notes.stream.listen(got.add);
      var s = await rig.connect();
      s.serverClose(1006);
      await rig.clock.advance(const Duration(seconds: 1));
      s = await rig.connect();
      expect(s.types, ['auth', 'subscribe']);
      await rig.subscribeAll(s);
      expect(got, isEmpty);
    });
  });

  group('the credential', () {
    test(
      'renews at expires_at minus 90 seconds and keeps the cursor of the first ready (AC-4, AC-6)',
      () async {
        FakeSocket.autoPong = true;
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        final expires = rig.clock.now.add(const Duration(minutes: 15));
        final s = await rig.connect(expiresAt: expires);
        s.take();
        rig.auth.renewWith = (_) async => 'tok_2';
        await rig.clock.advance(const Duration(minutes: 13, seconds: 29));
        expect(s.types.where((t) => t == 'auth'), hasLength(1));
        await rig.clock.advance(const Duration(seconds: 1));
        expect(rig.auth.renewCalls.single, ('tok_1', 'sdk.renew'));
        expect(s.frames.where((f) => f['type'] == 'auth').last, {
          'type': 'auth',
          'token': 'tok_2',
        });
        s.receive(
          ready(
            cursor: 'c_renew',
            expiresAt: expires.add(const Duration(minutes: 15)),
          ),
        );
        await pumpEventQueue();
        expect(rig.realtime.status, RealtimeStatus.connected);
      },
    );

    test(
      'a renewal that comes due during a resume still refreshes after it (AC-6)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        var s = await rig.connect();
        await rig.subscribeAll(s);
        s.serverClose(1006);
        await rig.clock.advance(const Duration(seconds: 1));
        s = await rig.connect(
          expiresAt: rig.clock.now.add(const Duration(seconds: 80)),
        );
        expect(s.types, ['auth', 'resume']);
        rig.auth.renewWith = (_) async => 'tok_2';
        await rig.clock.advance(const Duration(seconds: 6));
        expect(rig.auth.renewCalls, isEmpty);
        s.receive({'type': 'resumed', 'cursor': 'c2', 'complete': true});
        await pumpEventQueue();
        expect(rig.auth.renewCalls, [('tok_1', 'sdk.renew')]);
        expect(s.frames.last, {'type': 'auth', 'token': 'tok_2'});
      },
    );

    test(
      'a refresh of the same user sends one auth; a sign out reconnects as a guest and resyncs (AC-6)',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel('db.default.notes');
        final got = <RealtimeMessage>[];
        notes.stream.listen(got.add);
        var s = await rig.connect();
        await rig.subscribeAll(s);
        rig.auth.current = 'tok_2';
        rig.auth.emit(RealtimeAuthKind.refreshed, 'usr_1');
        await pumpEventQueue();
        expect(s.take(), [
          {'type': 'auth', 'token': 'tok_2'},
        ]);

        rig.auth.current = null;
        rig.auth.emit(RealtimeAuthKind.signedOut, null);
        await pumpEventQueue();
        expect(s.closedWith, (1000, 'sdk.identity_changed'));
        s = rig.socket;
        expect(s.frames.first, {'type': 'auth'});
        s.receive(ready(userId: null));
        await pumpEventQueue();
        expect(s.types, ['auth', 'subscribe']);
        await rig.subscribeAll(s);
        expect((got.single as RealtimeResync).reason, 'sdk.not_resumed');
      },
    );

    test(
      'a channel forbidden to a guest subscribes again after a sign in (AC-6)',
      () async {
        final rig = Rig(token: null);
        final account = rig.realtime.channel('account');
        final got = <Object>[];
        account.stream.listen(got.add, onError: got.add);
        var s = await rig.connect(userId: null);
        s.receive({
          'type': 'error',
          'id': 's1',
          'code': 'realtime.channel_forbidden',
          'message': 'No.',
        });
        await pumpEventQueue();
        expect(account.status, ChannelStatus.failed);

        rig.auth.current = 'tok_1';
        rig.auth.emit(RealtimeAuthKind.signedIn, 'usr_1');
        await pumpEventQueue();
        s = await rig.connect();
        await rig.subscribeAll(s);
        expect(account.status, ChannelStatus.subscribed);
        s.receive(event('evt_9', ['s1'], topic: 'account.updated'));
        await pumpEventQueue();
        expect(got.last, isA<RealtimeEvent>());
      },
    );
  });

  group('lifecycle', () {
    test(
      'disconnect() stays offline until connect(), which resumes (AC-16)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        var s = await rig.connect();
        await rig.subscribeAll(s);
        s.receive(event('evt_1', ['s1'], cursor: 'c1'));
        rig.realtime.disconnect();
        expect(s.closedWith, (1000, 'sdk.disconnect'));
        expect(rig.realtime.status, RealtimeStatus.disconnected);
        rig.realtime.channel('account');
        await rig.clock.advance(const Duration(minutes: 1));
        expect(rig.connector.all, hasLength(1));

        rig.realtime.connect();
        s = await rig.connect();
        expect(s.frames[1]['type'], 'resume');
        expect(s.frames[1]['cursor'], 'c1');
      },
    );

    test('a channel closes inside a loop over its own events', () async {
      final rig = Rig();
      final notes = rig.realtime.channel('db.default.notes');
      Future<void> loop() async {
        await for (final _ in notes.events) {
          await notes.close();
          break;
        }
      }

      final done = loop();
      final s = await rig.connect();
      await rig.subscribeAll(s);
      s.receive(event('evt_1', ['s1']));
      await done.timeout(const Duration(seconds: 2));
      expect(notes.status, ChannelStatus.closed);
    });

    test('the client closes inside a loop over the status', () async {
      final rig = Rig();
      Future<void> loop() async {
        await for (final _ in rig.realtime.statusChanges) {
          await rig.realtime.close();
          break;
        }
      }

      final done = loop();
      rig.realtime.channel('db.default.notes');
      await done.timeout(const Duration(seconds: 2));
      expect(rig.realtime.status, RealtimeStatus.idle);
    });

    test(
      'close() closes every channel and a channel afterwards throws sdk.realtime_closed',
      () async {
        final rig = Rig();
        final notes = rig.realtime.channel('db.default.notes');
        var done = false;
        notes.stream.listen((_) {}, onDone: () => done = true);
        final s = await rig.connect();
        await rig.realtime.close();
        await pumpEventQueue();
        expect(s.closedWith, (1000, 'sdk.closed'));
        expect(notes.status, ChannelStatus.closed);
        expect(done, isTrue);
        expect(
          () => rig.realtime.channel('db.default.notes'),
          throwsA(
            isA<OrvanoRealtimeException>().having(
              (e) => e.code,
              'code',
              'sdk.realtime_closed',
            ),
          ),
        );
      },
    );

    test(
      'status runs idle, connecting, connected, reconnecting, connecting, connected (AC-15)',
      () async {
        final rig = Rig();
        rig.realtime.channel('db.default.notes');
        final s = await rig.connect();
        s.serverClose(1001);
        await rig.clock.advance(const Duration(seconds: 1));
        await rig.connect();
        expect(rig.statuses, [
          RealtimeStatus.connecting,
          RealtimeStatus.connected,
          RealtimeStatus.reconnecting,
          RealtimeStatus.connecting,
          RealtimeStatus.connected,
        ]);
      },
    );

    test(
      'a busy room never delays a ping, so the connection stays (AC-5, AC-14)',
      () async {
        FakeSocket.autoPong = true;
        final rig = Rig();
        final room = rig.realtime.broadcast('chat');
        final s = await rig.connect();
        await rig.subscribeAll(s);
        for (var second = 0; second < 90; second++) {
          for (var i = 0; i < 20; i++) {
            room.send('move', i);
          }
          await rig.clock.advance(const Duration(seconds: 1));
        }
        expect(rig.connector.all, hasLength(1));
        expect(rig.realtime.status, RealtimeStatus.connected);
        expect(s.types.where((t) => t == 'ping'), hasLength(4));
      },
    );

    test(
      'send answers false once a window of messages waits, and a new channel goes first (AC-13, AC-14)',
      () async {
        final rig = Rig();
        final room = rig.realtime.broadcast('chat');
        final s = await rig.connect();
        await rig.subscribeAll(s);
        final answers = [for (var i = 0; i < 200; i++) room.send('move', i)];
        // 88 went at once (`auth` and `subscribe` took 2 of the 90), and 90 wait.
        expect(answers, [for (var i = 0; i < 200; i++) i < 178]);
        expect(s.take(), hasLength(88));

        rig.realtime.channel('db.default.notes');
        await rig.clock.advance(const Duration(seconds: 10));
        final next = s.take();
        expect(next, hasLength(90));
        expect(next.first['type'], 'subscribe');
        expect(next[1]['payload'], 88);
        expect(room.send('move', 200), isTrue);
      },
    );

    test('a room sends only its newest waiting state (AC-12, AC-14)', () async {
      final rig = Rig();
      final here = rig.realtime.presence('doc.1');
      final there = rig.realtime.presence('doc.2');
      // Four frames per window: `auth`, two `subscribe` and one more.
      final s = await rig.connect(
        limits: {'max_messages_per_window': 14, 'window_seconds': 10},
      );
      await rig.subscribeAll(s);
      here.track({'x': 0});
      for (var x = 1; x < 5; x++) {
        here.track({'x': x});
        there.track({'x': x * 10});
      }
      await rig.clock.advance(const Duration(seconds: 10));
      expect(
        [for (final f in s.take()) '${f['id']} ${f['state']}'],
        ['s1 {x: 0}', 's1 {x: 4}', 's2 {x: 40}'],
      );
    });

    test('a room that closes still sends what it accepted first', () async {
      final rig = Rig();
      final room = rig.realtime.broadcast('chat');
      // Three frames per window: `auth`, `subscribe` and one more.
      final s = await rig.connect(
        limits: {'max_messages_per_window': 13, 'window_seconds': 10},
      );
      await rig.subscribeAll(s);
      expect(room.send('a'), isTrue);
      expect(room.send('b'), isTrue);
      await room.close();
      rig.realtime.channel('db.default.notes');
      await rig.clock.advance(const Duration(seconds: 10));
      expect(
        [for (final f in s.take()) f['event'] ?? f['type']],
        ['a', 'b', 'unsubscribe', 'subscribe'],
      );
    });

    test('paces sends to max_messages_per_window minus 10 (AC-14)', () async {
      final rig = Rig();
      for (var i = 0; i < 15; i++) {
        rig.realtime.channel('db.default.t$i');
      }
      final s = await rig.connect(
        limits: {'max_messages_per_window': 20, 'window_seconds': 10},
      );
      expect(s.types.where((t) => t == 'subscribe'), hasLength(9));
      await rig.clock.advance(const Duration(seconds: 10));
      expect(s.types.where((t) => t == 'subscribe'), hasLength(15));
    });
  });

  group('rooms', () {
    test(
      'presence tracks after subscribed, applies sync, join and leave, and empties on a drop (AC-12)',
      () async {
        final rig = Rig();
        final a = rig.realtime.presence('doc.1');
        final b = rig.realtime.presence('doc.1');
        expect(a.id, b.id);
        a.track({'name': 'Ada'});
        final changes = <PresenceChange>[];
        b.stream.listen(changes.add);
        var s = await rig.connect();
        expect(s.take().skip(1).toList(), [
          {'type': 'subscribe', 'id': 's1', 'channel': 'presence.doc.1'},
        ]);
        s.receive({'type': 'subscribed', 'id': 's1'});
        await pumpEventQueue();
        expect(s.take(), [
          {
            'type': 'presence',
            'id': 's1',
            'state': {'name': 'Ada'},
          },
        ]);
        Map<String, Object?> member(
          String key,
          String user, {
          bool self = false,
        }) => {
          'key': key,
          'caller': {'type': 'user', 'user_id': user},
          'state': {'name': key},
          'self': self,
        };
        s.receive({
          'type': 'presence',
          'id': 's1',
          'event': 'sync',
          'members': [member('k1', 'usr_1', self: true)],
        });
        s.receive({
          'type': 'presence',
          'id': 's1',
          'event': 'join',
          'members': [member('k2', 'usr_2')],
        });
        s.receive({
          'type': 'presence',
          'id': 's1',
          'event': 'join',
          'members': [member('k3', 'usr_2')],
        });
        s.receive({
          'type': 'presence',
          'id': 's1',
          'event': 'leave',
          'members': [member('k2', 'usr_2')],
        });
        await pumpEventQueue();
        expect(changes.map((c) => c.event), [
          PresenceEvent.sync,
          PresenceEvent.join,
          PresenceEvent.join,
          PresenceEvent.leave,
        ]);
        expect(a.members.map((m) => m.key), ['k1', 'k3']);
        expect(a.members.first.self, isTrue);
        expect(a.byUser().keys, ['usr_1', 'usr_2']);

        s.serverClose(1006);
        await pumpEventQueue();
        expect(a.members, isEmpty);
        expect(changes.last.event, PresenceEvent.sync);
        expect(changes.last.members, isEmpty);

        await rig.clock.advance(const Duration(seconds: 1));
        s = await rig.connect();
        await rig.subscribeAll(s);
        expect(s.take().single['type'], 'presence');

        await a.close();
        expect(s.take(), isEmpty);
        await b.close();
        expect(s.take(), [
          {'type': 'unsubscribe', 'id': 's1'},
        ]);
      },
    );

    test(
      'a refused room message reaches errors and the room stays (AC-12)',
      () async {
        final rig = Rig();
        final room = rig.realtime.broadcast('chat');
        final errors = <OrvanoRealtimeException>[];
        room.errors.listen(errors.add);
        final s = await rig.connect();
        await rig.subscribeAll(s);
        s.receive({
          'type': 'error',
          'id': 's1',
          'code': 'realtime.room_rate_limited',
          'message': 'Slow down.',
        });
        await pumpEventQueue();
        expect(errors.single.code, 'realtime.room_rate_limited');
        expect(room.status, ChannelStatus.subscribed);
      },
    );

    test(
      'broadcast sends only when subscribed and delivers messages (AC-13)',
      () async {
        final rig = Rig();
        final room = rig.realtime.broadcast('chat');
        final got = <BroadcastMessage>[];
        room.stream.listen(got.add);
        expect(room.send('wave', {'at': 1}), isFalse);
        expect(() => room.send('bad event'), throwsArgumentError);
        final s = await rig.connect();
        await rig.subscribeAll(s);
        expect(room.send('wave', {'at': 1}), isTrue);
        expect(s.take(), [
          {
            'type': 'broadcast',
            'id': 's1',
            'event': 'wave',
            'payload': {'at': 1},
          },
        ]);
        s.receive({
          'type': 'broadcast',
          'id': 's1',
          'event': 'wave',
          'payload': 2,
          'from': {'type': 'user', 'user_id': 'usr_2'},
        });
        await pumpEventQueue();
        expect(got.single.event, 'wave');
        expect(got.single.payload, 2);
        expect(
          got.single.from,
          const RealtimeCaller(type: 'user', userId: 'usr_2'),
        );
      },
    );

    test(
      'states and payloads over the limits throw realtime.payload_too_large and send nothing (AC-14)',
      () async {
        final rig = Rig();
        final room = rig.realtime.presence('doc.1');
        final cast = rig.realtime.broadcast('doc.1');
        final s = await rig.connect();
        await rig.subscribeAll(s);
        final tooLarge = throwsA(
          isA<OrvanoRealtimeException>().having(
            (e) => e.code,
            'code',
            'realtime.payload_too_large',
          ),
        );
        expect(() => room.track({'x': 'y' * 1100}), tooLarge);
        expect(() => cast.send('big', 'z' * 9000), tooLarge);
        expect(s.take(), isEmpty);
      },
    );
  });

  group('the clients', () {
    test(
      'Orvano sends the session access token, and a refresh sends it again (AC-1, AC-6)',
      () async {
        final http = FakeHttp([json(tokens(1)), json(tokens(2))]);
        final clock = FakeClock();
        final connector = FakeConnector();
        final orvano = createOrvano(
          endpoint: clients.endpoint,
          project: clients.project,
          httpClient: http,
          seams: clock.seams(connector),
        );
        await orvano.auth.signInWithPassword(
          email: 'a@example.com',
          password: 'pw',
        );
        orvano.realtime.channel('account');
        await pumpEventQueue();
        final s = connector.last;
        expect(s.url.queryParameters['project'], clients.project);
        expect(s.frames.first, {'type': 'auth', 'token': 'access_1'});
        s.receive(ready());
        await pumpEventQueue();
        await orvano.auth.refreshSession();
        await pumpEventQueue();
        expect(s.frames.last, {'type': 'auth', 'token': 'access_2'});
        await orvano.close();
        expect(s.closedWith, (1000, 'sdk.closed'));
      },
    );

    test('OrvanoServer sends its key', () async {
      final connector = FakeConnector();
      final server = createOrvanoServer(
        endpoint: clients.endpoint,
        project: clients.project,
        apiKey: clients.serverKey,
        httpClient: FakeHttp(),
        seams: FakeClock().seams(connector),
      );
      server.realtime.channel('db.default.notes');
      await pumpEventQueue();
      expect(connector.last.frames.first, {
        'type': 'auth',
        'token': clients.serverKey,
      });
      await server.close();
    });

    test(
      'OrvanoRealtimeException is an OrvanoException with its code and close code',
      () {
        const error = OrvanoRealtimeException(
          code: 'realtime.token_invalid',
          message: 'The token was refused.',
          closeCode: 4001,
        );
        expect(error, isA<OrvanoException>());
        expect(
          error.toString(),
          'OrvanoRealtimeException(realtime.token_invalid: The token was refused., close 4001)',
        );
      },
    );
  });
}
