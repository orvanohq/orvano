@Tags(['integration'])
library;

import 'dart:async';
import 'dart:io';

import 'package:orvano/orvano.dart';
import 'package:orvano/server.dart' show OrvanoServer;
import 'package:orvano/src/client/orvano.dart' show createOrvano;
import 'package:orvano/src/client/seams.dart';
import 'package:test/test.dart';
import 'package:web_socket/web_socket.dart';

import 'test_server.dart';

/// A TCP proxy to the test server whose connections the test can cut, as a dropped network does.
final class CuttingProxy {
  CuttingProxy(this._target);

  final Uri _target;
  late final ServerSocket _server;
  final Set<Socket> _sockets = {};
  bool _down = false;

  Future<String> start() async {
    _server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    _server.listen((client) async {
      if (_down) {
        client.destroy();
        return;
      }
      final Socket upstream;
      try {
        upstream = await Socket.connect(_target.host, _target.port);
      } on SocketException {
        client.destroy();
        return;
      }
      _sockets
        ..add(client)
        ..add(upstream);
      void pipe(Socket from, Socket to) {
        from.listen(
          to.add,
          onDone: () {
            to.destroy();
            _sockets.remove(from);
          },
          onError: (Object _) => to.destroy(),
          cancelOnError: true,
        );
      }

      pipe(client, upstream);
      pipe(upstream, client);
    });
    return 'http://127.0.0.1:${_server.port}';
  }

  /// Cuts every open connection with no close frame, and refuses new ones until [heal].
  void cut() {
    _down = true;
    for (final socket in _sockets.toList()) {
      socket.destroy();
    }
    _sockets.clear();
  }

  void heal() => _down = false;

  Future<void> stop() async {
    cut();
    await _server.close();
  }
}

/// A WebSocket that records every frame the client sends.
final class RecordingSocket implements WebSocket {
  RecordingSocket(this._inner, this._sent);

  final WebSocket _inner;
  final List<String> _sent;

  @override
  void sendText(String s) {
    _sent.add(s);
    _inner.sendText(s);
  }

  @override
  void sendBytes(Uint8List b) => _inner.sendBytes(b);

  @override
  Future<void> close([int? code, String? reason]) => _inner.close(code, reason);

  @override
  Stream<WebSocketEvent> get events => _inner.events;

  @override
  String get protocol => _inner.protocol;
}

Future<void> until(
  String what,
  bool Function() check, {
  Duration within = const Duration(seconds: 15),
}) async {
  final end = DateTime.now().add(within);
  while (!check()) {
    if (DateTime.now().isAfter(end)) {
      throw StateError('Timed out waiting for $what.');
    }
    await Future<void>.delayed(const Duration(milliseconds: 20));
  }
}

/// The realtime client against a real Orvano (spec 0048, *Critical test scenarios*).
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

  Orvano newClient(String endpoint, {List<String>? sent}) {
    final orvano = createOrvano(
      endpoint: endpoint,
      project: server.project,
      allowInsecureHttp: true,
      seams: Seams(
        connect: (url, protocols) async {
          final ws = await WebSocket.connect(url, protocols: protocols);
          return sent == null ? ws : RecordingSocket(ws, sent);
        },
      ),
    );
    closers.add(orvano.close);
    return orvano;
  }

  OrvanoServer newServer() {
    final orvano = OrvanoServer(
      endpoint: server.url,
      project: server.project,
      apiKey: server.serverKey,
      allowInsecureHttp: true,
    );
    closers.add(orvano.close);
    return orvano;
  }

  /// A new user signed up on a client through [endpoint], and a second client for the same user straight to the
  /// server.
  Future<(Orvano, Orvano, String)> signedIn(
    String endpoint, {
    List<String>? sent,
  }) async {
    final email = server.email('rt-dart');
    final password = server.password();
    final client = newClient(endpoint, sent: sent);
    final tokens = await client.auth.signUpWithPassword(
      email: email,
      password: password,
    );
    final writer = newClient(server.url);
    await writer.auth.signInWithPassword(email: email, password: password);
    return (client, writer, tokens.user.id);
  }

  List<String> collect(RealtimeChannel channel) {
    final got = <String>[];
    channel.stream.listen((message) {
      switch (message) {
        case RealtimeEvent(:final type, :final data):
          final row = (data! as Map<String, Object?>)['row']!;
          got.add('$type:${(row as Map<String, Object?>)['id']}');
        case RealtimeResync(:final reason):
          got.add('resync:$reason');
      }
    });
    return got;
  }

  test(
    'a dropped connection resumes with every missed event once, in order, then live ones (AC-1 to AC-4, AC-7, AC-9, AC-11)',
    () async {
      final proxy = CuttingProxy(Uri.parse(server.url));
      final url = await proxy.start();
      closers.add(proxy.stop);
      final (client, writer, _) = await signedIn(url);
      final notes = client.realtime.channel('db.default.notes');
      final got = collect(notes);
      final account = client.realtime.channel('account');
      await until(
        'subscribed',
        () =>
            notes.status == ChannelStatus.subscribed &&
            account.status == ChannelStatus.subscribed,
      );
      expect(client.realtime.status, RealtimeStatus.connected);

      final first = await writer.row.create(
        'default',
        'notes',
        values: {'title': 'one'},
      );
      await until('the first event', () => got.length == 1);

      proxy.cut();
      await until(
        'the drop',
        () => client.realtime.status == RealtimeStatus.reconnecting,
      );
      final second = await writer.row.create(
        'default',
        'notes',
        values: {'title': 'two'},
      );
      await writer.row.update(
        'default',
        'notes',
        first['id']! as String,
        values: {'done': true},
      );
      await writer.row.delete('default', 'notes', second['id']! as String);
      proxy.heal();
      await until(
        'the resume',
        () => client.realtime.status == RealtimeStatus.connected,
        within: const Duration(seconds: 40),
      );
      await until('the missed events', () => got.length == 4);

      final third = await writer.row.create(
        'default',
        'notes',
        values: {'title': 'three'},
      );
      await until('a live event', () => got.length == 5);
      expect(got, [
        'db.row.created:${first['id']}',
        'db.row.created:${second['id']}',
        'db.row.updated:${first['id']}',
        'db.row.deleted:${second['id']}',
        'db.row.created:${third['id']}',
      ]);
    },
  );

  test(
    "a change of the user's labels while dropped sends one resync before new events (AC-10)",
    () async {
      final proxy = CuttingProxy(Uri.parse(server.url));
      final url = await proxy.start();
      closers.add(proxy.stop);
      final (client, writer, userId) = await signedIn(url);
      final admin = newServer();
      final notes = client.realtime.channel('db.default.notes');
      final got = collect(notes);
      await until('subscribed', () => notes.status == ChannelStatus.subscribed);
      proxy.cut();
      await until(
        'the drop',
        () => client.realtime.status == RealtimeStatus.reconnecting,
      );
      await admin.user.update(userId, labels: ['realtime-test']);
      proxy.heal();
      await until(
        'the resume',
        () => client.realtime.status == RealtimeStatus.connected,
        within: const Duration(seconds: 40),
      );
      await until('the resync', () => got.length == 1);
      final row = await writer.row.create(
        'default',
        'notes',
        values: {'title': 'after'},
      );
      await until('a live event', () => got.length == 2);
      expect(got, [
        'resync:realtime.resume_changed',
        'db.row.created:${row['id']}',
      ]);
    },
  );

  test(
    'a session refresh renews the credential on the open socket (AC-6)',
    () async {
      final sent = <String>[];
      final (client, writer, _) = await signedIn(server.url, sent: sent);
      final notes = client.realtime.channel('db.default.notes');
      final got = collect(notes);
      await until('subscribed', () => notes.status == ChannelStatus.subscribed);
      int auths() => sent.where((s) => s.startsWith('{"type":"auth"')).length;
      expect(auths(), 1);

      await client.auth.refreshSession();
      await until('the renew auth', () => auths() == 2);

      final row = await writer.row.create(
        'default',
        'notes',
        values: {'title': 'after renew'},
      );
      await until('an event on the same socket', () => got.length == 1);
      expect(got, ['db.row.created:${row['id']}']);
      expect(client.realtime.status, RealtimeStatus.connected);
    },
  );

  test(
    'an ended session closes 4001; the client signs out and comes back as a guest (AC-8, AC-15)',
    () async {
      final (client, _, userId) = await signedIn(server.url);
      final admin = newServer();
      final account = client.realtime.channel('account');
      final errors = <Object>[];
      account.stream.listen((_) {}, onError: errors.add);
      await until(
        'subscribed',
        () => account.status == ChannelStatus.subscribed,
      );
      final signedOut = client.session.changes.firstWhere(
        (state) => state.event == AuthEvent.signedOut,
      );
      await admin.user.endSessions(userId);
      await signedOut.timeout(const Duration(seconds: 15));
      await until(
        'account refused for the guest',
        () => account.status == ChannelStatus.failed,
      );
      expect(account.error?.code, 'realtime.channel_forbidden');
      expect(errors, hasLength(1));
      expect(client.realtime.status, RealtimeStatus.connected);
    },
  );

  test(
    'two users meet in a presence room and broadcast to each other (AC-12, AC-13)',
    () async {
      final (one, _, oneId) = await signedIn(server.url);
      final (two, _, twoId) = await signedIn(server.url);
      final room = 'doc.${DateTime.now().microsecondsSinceEpoch}';
      final a = one.realtime.presence(room);
      final b = two.realtime.presence(room);
      a.track({'name': 'a'});
      b.track({'name': 'b'});
      final changes = <PresenceChange>[];
      a.stream.listen(changes.add);
      await until(
        'both members',
        () => a.members.length == 2 && b.members.length == 2,
      );
      expect(a.members.where((m) => m.self), hasLength(1));
      expect(a.byUser().keys.toSet(), {oneId, twoId});

      final aCast = one.realtime.broadcast(room);
      final bCast = two.realtime.broadcast(room);
      final gotA = <BroadcastMessage>[];
      final gotB = <BroadcastMessage>[];
      aCast.stream.listen(gotA.add);
      bCast.stream.listen(gotB.add);
      await until(
        'both subscribed',
        () =>
            aCast.status == ChannelStatus.subscribed &&
            bCast.status == ChannelStatus.subscribed,
      );
      expect(aCast.send('wave', {'hi': 1}), isTrue);
      await until('the broadcast', () => gotB.length == 1);
      expect(gotB.single.event, 'wave');
      expect(gotB.single.payload, {'hi': 1});
      expect(gotB.single.from, RealtimeCaller(type: 'user', userId: oneId));
      expect(gotA, isEmpty);

      await b.close();
      await until('the leave', () => a.members.length == 1);
      expect(changes.map((c) => c.event), contains(PresenceEvent.leave));
    },
  );

  test('a server key subscribes with OrvanoServer', () async {
    final admin = newServer();
    final (_, writer, _) = await signedIn(server.url);
    final notes = admin.realtime.channel('db.default.notes');
    final got = <String>[];
    notes.events.listen((event) => got.add(event.id));
    await until('subscribed', () => notes.status == ChannelStatus.subscribed);
    await writer.row.create(
      'default',
      'notes',
      values: {'title': 'seen by the key'},
    );
    await until('the event', () => got.isNotEmpty);
  });
}
