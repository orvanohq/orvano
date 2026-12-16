import 'dart:async';
import 'dart:convert';
import 'dart:math';

import 'package:orvano/orvano.dart';
import 'package:orvano/src/client/seams.dart';
import 'package:orvano/src/realtime/auth.dart';
import 'package:orvano/src/realtime/connection.dart';
import 'package:test/test.dart';
import 'package:web_socket/web_socket.dart';

/// A WebSocket the test plays the server of.
final class FakeSocket implements WebSocket {
  FakeSocket(this.url, this.protocols);

  final Uri url;
  final List<String> protocols;
  final List<String> sent = [];
  final StreamController<WebSocketEvent> _events = StreamController(sync: true);
  (int?, String?)? closedWith;

  /// Answers every ping with a pong at once.
  static bool autoPong = false;

  @override
  Stream<WebSocketEvent> get events => _events.stream;

  @override
  String get protocol => 'orvano.v1';

  @override
  void sendText(String s) {
    if (closedWith != null) {
      throw WebSocketConnectionClosed();
    }
    sent.add(s);
    if (autoPong && (jsonDecode(s) as Map<String, Object?>)['type'] == 'ping') {
      receive({'type': 'pong', 'cursor': 'c_pong'});
    }
  }

  @override
  void sendBytes(Uint8List b) => throw UnimplementedError();

  @override
  Future<void> close([int? code, String? reason]) async {
    closedWith = (code, reason);
  }

  /// The server sends [frame].
  void receive(Map<String, Object?> frame) {
    if (!_events.isClosed) {
      _events.add(TextDataReceived(jsonEncode(frame)));
    }
  }

  /// The server closes with [code].
  void serverClose(int code, [String reason = '']) {
    if (!_events.isClosed) {
      _events.add(CloseReceived(code, reason));
      unawaited(_events.close());
    }
  }

  /// Every sent frame, decoded.
  List<Map<String, Object?>> get frames => [
    for (final s in sent) jsonDecode(s) as Map<String, Object?>,
  ];

  /// The `type` of every sent frame.
  List<String> get types => [for (final f in frames) f['type']! as String];

  /// The sent frames since the last [take], decoded.
  List<Map<String, Object?>> take() {
    final out = frames.sublist(_taken);
    _taken = sent.length;
    return out;
  }

  int _taken = 0;
}

/// Opens [FakeSocket]s; [refuse] fails the handshake, [hold] keeps it pending.
final class FakeConnector {
  final List<FakeSocket> all = [];
  bool refuse = false;
  bool hold = false;
  final List<Completer<WebSocket>> held = [];

  FakeSocket get last => all.last;

  Future<WebSocket> connect(Uri url, Iterable<String> protocols) {
    final socket = FakeSocket(url, protocols.toList());
    all.add(socket);
    if (refuse) {
      return Future.error(const SocketRefused());
    }
    if (hold) {
      final completer = Completer<WebSocket>();
      held.add(completer);
      return completer.future;
    }
    return Future.value(socket);
  }
}

final class SocketRefused implements Exception {
  const SocketRefused();
}

/// A timer the [FakeClock] fires.
final class _FakeTimer implements Timer {
  _FakeTimer(this.due, this.callback, this.order);
  final DateTime due;
  final void Function() callback;
  final int order;
  bool _active = true;

  @override
  void cancel() => _active = false;

  @override
  bool get isActive => _active;

  @override
  int get tick => 0;
}

/// A clock and timers the test moves by hand.
final class FakeClock {
  DateTime now = DateTime.utc(2026, 12, 10, 12);
  final List<_FakeTimer> _timers = [];
  int _order = 0;

  /// The waits of every timer started, in order.
  final List<Duration> started = [];

  /// The fraction `Random.nextDouble` answers.
  double fraction = 0.5;

  Timer timer(Duration wait, void Function() callback) {
    started.add(wait);
    final t = _FakeTimer(now.add(wait), callback, _order++);
    _timers.add(t);
    return t;
  }

  /// Moves the clock by [by], firing every timer that comes due, in order.
  Future<void> advance(Duration by) async {
    final end = now.add(by);
    while (true) {
      final due =
          _timers.where((t) => t.isActive && !t.due.isAfter(end)).toList()
            ..sort((a, b) {
              final c = a.due.compareTo(b.due);
              return c != 0 ? c : a.order.compareTo(b.order);
            });
      if (due.isEmpty) {
        break;
      }
      final next = due.first;
      _timers.remove(next);
      next._active = false;
      if (next.due.isAfter(now)) {
        now = next.due;
      }
      next.callback();
      await pumpEventQueue();
    }
    now = end;
    await pumpEventQueue();
  }

  Seams seams(FakeConnector connector) => Seams(
    now: () => now,
    random: _FixedRandom(this),
    connect: connector.connect,
    timer: timer,
  );
}

final class _FixedRandom implements Random {
  _FixedRandom(this._clock);
  final FakeClock _clock;

  @override
  double nextDouble() => _clock.fraction;

  @override
  bool nextBool() => false;

  @override
  int nextInt(int max) => 0;
}

/// A credential source the test drives.
final class FakeAuth implements RealtimeAuth {
  FakeAuth([this.current]);

  String? current;
  final List<(String?, String)> renewCalls = [];

  /// What `renew` answers; by default the [current] token.
  Future<String?> Function(String? refused)? renewWith;
  final Set<void Function(RealtimeAuthChange)> _listeners = {};

  @override
  Future<String?> token() async => current;

  @override
  Future<String?> renew(String? refused, String code) async {
    renewCalls.add((refused, code));
    final answer = renewWith;
    if (answer == null) {
      return current;
    }
    // A real session holds what it renewed to.
    return current = await answer(refused);
  }

  @override
  void Function() onChange(void Function(RealtimeAuthChange change) listener) {
    _listeners.add(listener);
    return () => _listeners.remove(listener);
  }

  void emit(RealtimeAuthKind kind, String? userId) {
    for (final l in _listeners.toList()) {
      l((kind: kind, userId: userId));
    }
  }
}

/// One realtime client on fakes.
final class Rig {
  Rig({String? token = 'tok_1'})
    : auth = FakeAuth(token),
      clock = FakeClock(),
      connector = FakeConnector() {
    realtime = OrvanoRealtime.internal(
      RealtimeConnection(
        endpoint: 'https://orvano.example.com',
        project: 'prj_1',
        auth: auth,
        seams: clock.seams(connector),
      ),
    );
    statuses = [];
    realtime.statusChanges.listen(statuses.add);
  }

  final FakeAuth auth;
  final FakeClock clock;
  final FakeConnector connector;
  late final OrvanoRealtime realtime;
  late final List<RealtimeStatus> statuses;

  FakeSocket get socket => connector.last;

  /// Waits for the socket to open and `auth` to go, then answers `ready`.
  Future<FakeSocket> connect({
    String? userId = 'usr_1',
    String cursor = 'c0',
    DateTime? expiresAt,
    Map<String, Object?>? limits,
  }) async {
    await pumpEventQueue();
    final s = socket;
    s.receive(
      ready(
        userId: userId,
        cursor: cursor,
        expiresAt: expiresAt,
        limits: limits,
      ),
    );
    await pumpEventQueue();
    return s;
  }

  /// Answers `subscribed` for every `subscribe` sent since the last [take].
  Future<void> subscribeAll(FakeSocket s) async {
    for (final f in s.take()) {
      if (f['type'] == 'subscribe') {
        s.receive({'type': 'subscribed', 'id': f['id']});
      }
    }
    await pumpEventQueue();
  }
}

Map<String, Object?> ready({
  String? userId = 'usr_1',
  String cursor = 'c0',
  DateTime? expiresAt,
  Map<String, Object?>? limits,
}) => {
  'type': 'ready',
  'caller': {'type': userId == null ? 'guest' : 'user', 'user_id': userId},
  'expires_at': expiresAt?.toIso8601String(),
  'limits': limits ?? <String, Object?>{},
  'cursor': cursor,
};

Map<String, Object?> event(
  String id,
  List<String> subscriptions, {
  String cursor = 'c1',
  String topic = 'db.default.notes.created',
}) => {
  'type': 'event',
  'subscriptions': subscriptions,
  'cursor': cursor,
  'event': {
    'id': id,
    'type': 'db.row.created',
    'topic': topic,
    'occurred_at': '2026-12-10T12:00:00Z',
    'data': {
      'table': 'notes',
      'row': {'id': id},
    },
  },
};
