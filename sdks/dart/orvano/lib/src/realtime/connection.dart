import 'dart:async';
import 'dart:convert';
import 'dart:math';

import 'package:web_socket/web_socket.dart';

import '../client/errors.dart';
import '../client/seams.dart';
import 'auth.dart';
import 'channels.dart';
import 'protocol.dart';

// The realtime connection (spec 0048): one socket per client, opened with the first channel and closed a second after
// the last. It signs in with `auth`, subscribes or resumes, keeps the cursor, pings, renews the credential, and after a
// drop reconnects with backoff and resumes, so each channel gets every event once or a resync. The same state machine
// as the TypeScript SDK's `core/realtime/realtime.ts`. Not exported.

/// Where the realtime client is (AC-15).
enum RealtimeStatus {
  /// No open channel, no socket.
  idle,

  /// Opening the socket and signing in.
  connecting,

  /// Ready, and resumed when it resumed.
  connected,

  /// Waiting to connect again after a drop.
  reconnecting,

  /// After `disconnect()`, until `connect()`.
  disconnected,

  /// Stopped for good: the error says why. `connect()` tries again.
  failed,
}

/// The timings of the realtime client: constants, not options (spec 0048, *Configuration required*).
abstract final class RealtimeTimings {
  static const Duration ping = Duration(seconds: 20);
  static const int pingJitterMs = 5000;
  static const Duration pongTimeout = Duration(seconds: 25);
  static const Duration openTimeout = Duration(seconds: 10);
  static const Duration readyTimeout = Duration(seconds: 25);
  static const int backoffBaseMs = 1000;
  static const int backoffMaxMs = 30000;
  static const int rateLimitedMinMs = 5000;
  static const Duration stable = Duration(seconds: 10);
  static const Duration renewMargin = Duration(seconds: 90);
  static const Duration renewMin = Duration(seconds: 5);
  static const Duration linger = Duration(seconds: 1);
  static const int pacingReserve = 10;
}

/// The socket URL for an endpoint (AC-1): `ws` for `http`, `wss` for `https`.
Uri realtimeUri(String endpoint, String project) {
  final base = Uri.parse(endpoint);
  return base.replace(
    scheme: base.scheme == 'https' ? 'wss' : 'ws',
    path: '${base.path}/v1/realtime',
    queryParameters: {'project': project},
  );
}

enum _Phase { none, opening, authing, resuming, live }

enum _TimerName {
  retry,
  open,
  ready,
  ping,
  pong,
  renew,
  stable,
  linger,
  pace,
  notice,
}

final RegExp _looksLikeCode = RegExp(r'^[a-z][a-z_]*\.[a-z_.]+$');

/// Codes the SDK gives a close the server named no code for (AC-7).
String _closeCode(int code) => switch (code) {
  1003 => 'sdk.binary_frame',
  1009 => 'sdk.frame_too_large',
  4001 => 'realtime.token_invalid',
  4003 => 'realtime.caller_changed',
  4004 => 'realtime.project_gone',
  4008 => 'realtime.too_slow',
  4011 => 'realtime.restarted',
  4029 => 'realtime.rate_limited',
  _ => 'sdk.connection_lost',
};

OrvanoRealtimeException _sdkError(String code, String message, [int? close]) =>
    OrvanoRealtimeException(code: code, message: message, closeCode: close);

Map<String, Object?>? _checkFilter(String name, Map<String, Object?>? filter) {
  if (filter == null) {
    return null;
  }
  if (!takesFilter(name)) {
    throw ArgumentError.value(
      filter,
      'filter',
      'only a db.{database}.{table} channel takes a filter; "$name" does not',
    );
  }
  if (filter.isEmpty || filter.length > 8) {
    throw ArgumentError.value(filter, 'filter', 'has 1 to 8 columns');
  }
  for (final MapEntry(:key, :value) in filter.entries) {
    if (value != null &&
        value is! String &&
        value is! bool &&
        !(value is num && value.isFinite)) {
      throw ArgumentError.value(
        value,
        'filter',
        'the value of "$key" must be a string, a finite number, a boolean or null',
      );
    }
  }
  return Map.unmodifiable(filter);
}

/// A room message that waits for the send window to move (AC-14).
final class _RoomFrame {
  _RoomFrame(this.core, this.text);
  final ChannelCore core;
  final String text;
}

/// One socket the connection opened. The WebSocket arrives when the handshake ends.
final class _Socket {
  _Socket(this.generation);
  final int generation;
  WebSocket? ws;
  StreamSubscription<WebSocketEvent>? events;
}

/// The realtime state machine. Not exported; apps use `OrvanoRealtime`.
final class RealtimeConnection implements ChannelHost {
  /// Talks to [endpoint] for [project] with the credential [_auth] gives.
  RealtimeConnection({
    required String endpoint,
    required String project,
    required RealtimeAuth auth,
    required Seams seams,
  }) : _uri = realtimeUri(endpoint, project),
       _auth = auth,
       _seams = seams {
    _offAuth = _auth.onChange(_authChanged);
  }

  final Uri _uri;
  final RealtimeAuth _auth;
  final Seams _seams;
  late final void Function() _offAuth;
  final StreamController<RealtimeStatus> _statuses =
      StreamController.broadcast();
  final StreamController<OrvanoRealtimeException> _errors =
      StreamController.broadcast();
  final Map<_TimerName, Timer> _timers = {};
  final Map<String, ChannelCore> _cores = {};
  final Map<String, ChannelCore> _rooms = {};

  RealtimeStatus _status = RealtimeStatus.idle;
  OrvanoRealtimeException? _error;
  int _nextId = 1;
  bool _closedForGood = false;
  bool _disconnected = false;
  bool _stopped = false;

  /// Raised by `disconnect()`, `close()` and identity changes, so an async step started before drops its result.
  int _flight = 0;

  /// An async step (a 4001 renew) owns the next open.
  bool _pendingOpen = false;

  _Socket? _socket;
  int _generation = 0;
  _Phase _phase = _Phase.none;
  String? _cursor;
  RealtimeLimits _limits = const RealtimeLimits();
  String? _socketToken;

  /// `ready.caller.user_id` of the current socket, or of the last one when none is open; [_socketKnown] is false
  /// before the first `ready`.
  String? _socketUser;
  bool _socketKnown = false;

  /// The user the source last reported; [_authKnown] is false before its first change.
  String? _authUser;
  bool _authKnown = false;
  DateTime? _expiresAt;
  bool _renewing = false;
  bool _renewQueued = false;

  /// A renew that came up during a resume, and whether it was forced; null for none.
  bool? _renewAfterResume;
  int _attempt = 0;
  int _refusals = 0;
  OrvanoRealtimeException? _closeError;
  final Set<String> _resumeIds = {};
  List<String> _held = [];

  /// What waits for the send window to move: a ping, the client's own frames, then the rooms' messages (AC-14).
  bool _pingWaits = false;
  final List<String> _ownFrames = [];
  final List<_RoomFrame> _roomFrames = [];
  final List<int> _sentAt = [];

  // ---- The public surface

  RealtimeStatus get status => _status;
  Stream<RealtimeStatus> get statusChanges => _statuses.stream;
  OrvanoRealtimeException? get error => _error;
  Stream<OrvanoRealtimeException> get errors => _errors.stream;

  RealtimeChannel channel(String name, {Map<String, Object?>? filter}) {
    _checkUsable();
    if (!isDataChannel(name)) {
      throw ArgumentError.value(
        name,
        'name',
        'is not a data channel: use db.{database}.{table}, db.{database}.{table}.{row_id}, storage.{bucket} or account',
      );
    }
    final core = DataCore(this, _newId(), name, _checkFilter(name, filter));
    _cores[core.id] = core;
    final handle = dataHandle(core);
    _opened(core);
    return handle;
  }

  PresenceChannel presence(String room) =>
      presenceHandle(_room(room, ChannelKind.presence) as PresenceCore);

  BroadcastChannel broadcast(String room) =>
      broadcastHandle(_room(room, ChannelKind.broadcast) as BroadcastCore);

  void connect() {
    if (_closedForGood) {
      return;
    }
    _disconnected = false;
    if (_stopped) {
      _stopped = false;
      _refusals = 0;
      _attempt = 0;
    }
    if (_timers.containsKey(_TimerName.retry)) {
      _open();
      return;
    }
    if (_socket != null || _pendingOpen) {
      return;
    }
    if (_activeCount() == 0) {
      _setStatus(RealtimeStatus.idle);
      return;
    }
    _open();
  }

  void disconnect() {
    if (_closedForGood) {
      return;
    }
    _disconnected = true;
    _flight++;
    _pendingOpen = false;
    _clearTimer(_TimerName.retry);
    _clearTimer(_TimerName.linger);
    _abandon(1000, 'sdk.disconnect');
    _setStatus(RealtimeStatus.disconnected);
  }

  Future<void> close() async {
    if (_closedForGood) {
      return;
    }
    _closedForGood = true;
    _flight++;
    _pendingOpen = false;
    _abandon(1000, 'sdk.closed');
    for (final core in _cores.values.toList()) {
      core.close();
    }
    _cores.clear();
    _rooms.clear();
    for (final name in _timers.keys.toList()) {
      _clearTimer(name);
    }
    _offAuth();
    _cursor = null;
    _setStatus(RealtimeStatus.idle);
    // Not waited for: a loop over one of them that called this would never end.
    unawaited(_statuses.close());
    unawaited(_errors.close());
  }

  // ---- ChannelHost

  @override
  void closed(ChannelCore core) {
    if (identical(_cores[core.id], core)) {
      _cores.remove(core.id);
    }
    if (identical(_rooms[core.name], core)) {
      _rooms.remove(core.name);
    }
    if (_closedForGood) {
      return;
    }
    // Sent on this socket (or in its resume): the server holds it, so unsubscribe it, after `resumed` when resuming.
    if (_socket != null && core.sentOn == _generation) {
      final text = jsonEncode({'type': 'unsubscribe', 'id': core.id});
      if (_phase == _Phase.resuming) {
        _held.add(text);
      } else {
        // What the room accepted goes before its end; a presence state would be gone with it.
        if (core.kind == ChannelKind.broadcast) {
          _ownFrames.addAll([
            for (final frame in _roomFrames)
              if (identical(frame.core, core)) frame.text,
          ]);
        }
        _roomFrames.removeWhere((frame) => identical(frame.core, core));
        _sendText(text);
      }
    }
    core.sentOn = -1;
    _maybeIdle();
  }

  @override
  bool sendRoomFrame(ChannelCore core, Map<String, Object?> frame) {
    if (_socket == null ||
        _phase != _Phase.live ||
        core.status != ChannelStatus.subscribed ||
        core.sentOn != _generation) {
      return false;
    }
    final text = jsonEncode(frame);
    checkFrame(text, _limits);
    return _sendRoom(core, text);
  }

  @override
  RealtimeLimits get limits => _limits;

  // ---- Channels

  void _checkUsable() {
    if (_closedForGood) {
      throw const OrvanoRealtimeException(
        code: 'sdk.realtime_closed',
        message: 'This realtime client was closed.',
        hint: 'Make a new client to open channels again.',
      );
    }
  }

  String _newId() => 's${_nextId++}';

  ChannelCore _room(String room, ChannelKind kind) {
    _checkUsable();
    if (!isRoom(room)) {
      throw ArgumentError.value(
        room,
        'room',
        "is not a room: 1 to 8 segments of letters, digits, '_' or '-' joined by '.', at most 128 characters",
      );
    }
    final name = '${kind.name}.$room';
    final existing = _rooms[name];
    if (existing != null && !existing.ended) {
      return existing;
    }
    final ChannelCore core = kind == ChannelKind.presence
        ? PresenceCore(this, _newId(), name)
        : BroadcastCore(this, _newId(), name);
    _cores[core.id] = core;
    _rooms[name] = core;
    _opened(core);
    return core;
  }

  int _activeCount() => _cores.values.where((c) => !c.ended).length;

  /// A new channel: subscribe it now when the connection is live, else connect.
  void _opened(ChannelCore core) {
    _clearTimer(_TimerName.linger);
    if (_socket != null && _phase == _Phase.live) {
      _subscribe(core);
    } else {
      _ensureConnected();
    }
  }

  void _subscribe(ChannelCore core) {
    if (core.ended || core.sentOn == _generation) {
      return;
    }
    final text = jsonEncode({'type': 'subscribe', ...core.subscription()});
    if (utf8Length(text) > _limits.maxMessageBytes) {
      core.fail(
        OrvanoRealtimeException(
          code: 'realtime.payload_too_large',
          message:
              'The subscribe message is larger than ${_limits.maxMessageBytes} bytes.',
          hint: 'Use a shorter filter.',
        ),
      );
      return;
    }
    core.sentOn = _generation;
    _sendText(text);
  }

  /// Subscribes every channel the socket does not hold yet: data channels first, then rooms (AC-9).
  void _subscribeAll() {
    final cores = _cores.values.toList();
    for (final core in cores) {
      if (core.kind == ChannelKind.data) {
        _subscribe(core);
      }
    }
    for (final core in cores) {
      if (core.kind != ChannelKind.data) {
        _subscribe(core);
      }
    }
  }

  void _maybeIdle() {
    if (_activeCount() > 0 || _closedForGood) {
      return;
    }
    if (_socket != null) {
      _setTimer(_TimerName.linger, RealtimeTimings.linger, _goIdle);
    } else if (_timers.containsKey(_TimerName.retry) || _pendingOpen) {
      _goIdle();
    }
  }

  void _goIdle() {
    _flight++;
    _pendingOpen = false;
    _clearTimer(_TimerName.retry);
    _abandon(1000, 'sdk.idle');
    _cursor = null;
    _attempt = 0;
    _refusals = 0;
    if (!_disconnected && !_stopped) {
      _setStatus(RealtimeStatus.idle);
    }
  }

  // ---- The connection

  void _ensureConnected() {
    if (_closedForGood ||
        _disconnected ||
        _stopped ||
        _socket != null ||
        _pendingOpen ||
        _timers.containsKey(_TimerName.retry) ||
        _activeCount() == 0) {
      return;
    }
    _open();
  }

  void _open() {
    _clearTimer(_TimerName.retry);
    if (_activeCount() == 0) {
      _goIdle();
      return;
    }
    _generation++;
    _phase = _Phase.opening;
    _clearOutbound();
    _setStatus(RealtimeStatus.connecting);

    final socket = _Socket(_generation);
    _socket = socket;
    _setTimer(_TimerName.open, RealtimeTimings.openTimeout, () {
      _lose(
        _sdkError(
          'sdk.open_timeout',
          'The realtime connection did not open within 10 seconds.',
        ),
      );
    });

    Future<WebSocket> opening;
    try {
      opening = _seams.connect(_uri, const [realtimeProtocol]);
    } on Object {
      opening = Future.error(StateError('No socket.'));
    }
    opening.then(
      (ws) {
        if (!identical(_socket, socket)) {
          // Given up on (a timeout, a disconnect) before it opened.
          unawaited(_closeQuietly(ws, 1000, 'sdk.abandoned'));
          return;
        }
        socket.ws = ws;
        socket.events = ws.events.listen(
          (event) {
            if (!identical(_socket, socket)) {
              return;
            }
            switch (event) {
              case TextDataReceived(:final text):
                _frame(text);
              case BinaryDataReceived():
                break;
              case CloseReceived(:final code, :final reason):
                _forget();
                _dropped(code ?? 1005, null, reason);
            }
          },
          onDone: () {
            if (identical(_socket, socket)) {
              _forget();
              _dropped(1006, null);
            }
          },
        );
        _clearTimer(_TimerName.open);
        _phase = _Phase.authing;
        // Pings start at `ready`, so until then only this notices a connection that died (AC-5).
        _setTimer(_TimerName.ready, RealtimeTimings.readyTimeout, () {
          _lose(
            _sdkError(
              'sdk.open_timeout',
              'The realtime server did not answer the sign in within 25 seconds.',
            ),
          );
        });
        unawaited(_signIn(socket));
      },
      onError: (Object _) {
        if (identical(_socket, socket)) {
          _forget();
          _dropped(
            1006,
            _sdkError(
              'sdk.connection_lost',
              'The realtime connection could not be opened.',
            ),
          );
        }
      },
    );
  }

  static Future<void> _closeQuietly(
    WebSocket ws,
    int code,
    String reason,
  ) async {
    try {
      await ws.close(code, reason);
    } on Object {
      // Already closed.
    }
  }

  Future<void> _signIn(_Socket socket) async {
    String? token;
    try {
      token = await _auth.token();
    } on Object {
      if (identical(_socket, socket)) {
        _lose(
          _sdkError(
            'sdk.connection_lost',
            'The credential for the realtime connection could not be read.',
          ),
        );
      }
      return;
    }
    if (!identical(_socket, socket)) {
      return;
    }
    _socketToken = token;
    _sendText(
      jsonEncode(
        token == null ? {'type': 'auth'} : {'type': 'auth', 'token': token},
      ),
    );
  }

  /// Detaches the current socket's handlers and drops it from the client, without closing it.
  _Socket? _forget() {
    final socket = _socket;
    unawaited(socket?.events?.cancel());
    _socket = null;
    return socket;
  }

  /// The SDK gives up on the socket (a timeout): close it, and treat it as a drop at once (AC-7).
  void _lose(OrvanoRealtimeException error) {
    final socket = _forget();
    final code = error.code == 'sdk.ping_timeout' ? 4000 : 1000;
    final ws = socket?.ws;
    if (ws != null) {
      unawaited(_closeQuietly(ws, code, error.code));
    }
    _dropped(code == 4000 ? 4000 : 1006, error);
  }

  /// Closes the socket on purpose: no reconnect follows.
  void _abandon(int code, String reason) {
    final socket = _forget();
    if (socket == null) {
      return;
    }
    final ws = socket.ws;
    if (ws != null) {
      unawaited(_closeQuietly(ws, code, reason));
    }
    _teardown();
  }

  /// Forgets everything about the socket that was: timers, queues, the renew and resume in flight (AC-16).
  void _teardown() {
    for (final name in const [
      _TimerName.open,
      _TimerName.ready,
      _TimerName.ping,
      _TimerName.pong,
      _TimerName.renew,
      _TimerName.stable,
      _TimerName.pace,
      _TimerName.notice,
    ]) {
      _clearTimer(name);
    }
    _phase = _Phase.none;
    _clearOutbound();
    _held = [];
    _renewing = false;
    _renewQueued = false;
    _renewAfterResume = null;
    _resumeIds.clear();
    _expiresAt = null;
    for (final core in _cores.values.toList()) {
      core.dropped();
    }
  }

  /// The socket is gone (AC-7, AC-8): decide from the close code what comes next.
  void _dropped(int code, OrvanoRealtimeException? sdk, [String reason = '']) {
    final frame = _closeError;
    _closeError = null;
    _teardown();
    if (_closedForGood || _disconnected) {
      return;
    }

    final error =
        sdk ??
        (frame == null
            ? OrvanoRealtimeException(
                code: _looksLikeCode.hasMatch(reason)
                    ? reason
                    : _closeCode(code),
                message: code == 1006 || code == 1005
                    ? 'The realtime connection was lost.'
                    : 'The realtime connection closed with code $code.',
                closeCode: code,
              )
            : OrvanoRealtimeException(
                code: frame.code,
                message: frame.message,
                hint: frame.hint,
                field: frame.field,
                closeCode: code,
              ));

    if (_activeCount() == 0) {
      _error = error;
      _goIdle();
      return;
    }

    switch (code) {
      case 4004:
        _stop(error, failChannels: true);
      case 4001:
        unawaited(_refused(error));
      case 4003:
        _refusals++;
        if (_refusals > 1) {
          _stop(error, failChannels: false);
        } else {
          _error = error;
          _open();
        }
      case 1003 || 1009:
        _notify(error);
        _retry(0, error);
      case 4029:
        _retry(RealtimeTimings.rateLimitedMinMs, error);
      default:
        _retry(0, error);
    }
  }

  /// `4001`: ask the source for another credential, once (AC-8).
  Future<void> _refused(OrvanoRealtimeException error) async {
    _refusals++;
    if (_refusals > 1) {
      _stop(error, failChannels: false);
      return;
    }
    final refused = _socketToken;
    final flight = _flight;
    _pendingOpen = true;
    _error = error;
    _setStatus(RealtimeStatus.reconnecting);
    String? next;
    try {
      next = await _auth.renew(refused, error.code);
    } on Object {
      if (flight == _flight) {
        _pendingOpen = false;
        // No answer is a drop, not a refusal: the next 4001 asks again.
        _refusals--;
        _retry(0, error);
      }
      return;
    }
    if (flight != _flight) {
      return;
    }
    _pendingOpen = false;
    if (next == refused) {
      _stop(error, failChannels: false);
      return;
    }
    _open();
  }

  void _retry(int minMs, OrvanoRealtimeException error) {
    _error = error;
    final ceiling = min(
      RealtimeTimings.backoffMaxMs,
      RealtimeTimings.backoffBaseMs * (1 << min(_attempt, 16)),
    );
    final wait = max(
      minMs,
      (ceiling * (0.5 + 0.5 * _seams.random.nextDouble())).round(),
    );
    _attempt++;
    _setStatus(RealtimeStatus.reconnecting);
    _setTimer(_TimerName.retry, Duration(milliseconds: wait), _open);
  }

  void _stop(OrvanoRealtimeException error, {required bool failChannels}) {
    _stopped = true;
    _error = error;
    _clearTimer(_TimerName.retry);
    if (failChannels) {
      for (final core in _cores.values.toList()) {
        core.fail(error);
      }
    }
    _setStatus(RealtimeStatus.failed);
  }

  // ---- Frames

  void _frame(String text) {
    _clearTimer(_TimerName.pong);
    final frame = parseFrame(text);
    if (frame == null) {
      return;
    }
    if (frame is! ErrorFrame) {
      _closeError = null;
    }
    switch (frame) {
      case ReadyFrame():
        _ready(frame);
      case SubscribedFrame(:final id):
        final core = _cores[id];
        if (core == null || core.ended || core.sentOn != _generation) {
          return;
        }
        if (core is DataCore &&
            core.owesResync &&
            !_resumeIds.contains(core.id)) {
          core.resync('sdk.not_resumed');
        }
        core.subscribed();
        if (core is PresenceCore && core.tracked != null) {
          _sendRoom(
            core,
            jsonEncode({
              'type': 'presence',
              'id': core.id,
              'state': core.tracked,
            }),
          );
        }
      case UnsubscribedFrame(:final id, :final reason):
        final core = _cores[id];
        if (core != null && reason != 'requested') {
          core.fail(
            OrvanoRealtimeException(
              code: reason,
              message: 'The server ended the channel ${core.name}.',
            ),
          );
        }
      case EventFrame():
        _cursor = frame.cursor;
        final event = RealtimeEvent(
          id: frame.id,
          type: frame.type,
          topic: frame.topic,
          occurredAt: frame.occurredAt,
          data: frame.data,
          truncated: frame.truncated,
        );
        for (final id in frame.subscriptions.toSet()) {
          final core = _cores[id];
          if (core is DataCore) {
            core.deliver(event);
          }
        }
      case ErrorFrame():
        final error = OrvanoRealtimeException(
          code: frame.code,
          message: frame.message,
          hint: frame.hint,
          field: frame.field,
        );
        final id = frame.id;
        if (id == null) {
          // A close may follow and carry it; when none does, the app hears it.
          _closeError = error;
          _setTimer(_TimerName.notice, Duration.zero, () {
            if (identical(_closeError, error)) {
              _notify(error);
            }
          });
          return;
        }
        final core = _cores[id];
        if (core == null || core.ended) {
          return;
        }
        if (core.kind != ChannelKind.data &&
            core.status == ChannelStatus.subscribed) {
          core.report(error);
        } else {
          core.fail(error);
        }
      case PongFrame(:final cursor):
        _cursor = cursor;
      case PresenceFrame(:final id, :final event, :final members):
        final core = _cores[id];
        if (core is PresenceCore) {
          core.apply(event, members);
        }
      case BroadcastFrame(:final id, :final event, :final payload, :final from):
        final core = _cores[id];
        if (core is BroadcastCore) {
          core.deliver(event, payload, from);
        }
      case ResumedFrame():
        _resumed(frame);
    }
  }

  void _ready(ReadyFrame frame) {
    _limits = frame.limits;
    if (_phase != _Phase.authing) {
      // A renew's answer: never its cursor; a later expiry rearms the timer (AC-4, AC-6).
      _renewing = false;
      final expires = frame.expiresAt;
      final held = _expiresAt;
      if (expires != null && (held == null || expires.isAfter(held))) {
        _armRenew(expires);
      }
      if (_renewQueued) {
        _renewQueued = false;
        unawaited(_renew(forced: false));
      }
      return;
    }

    _clearTimer(_TimerName.ready);
    _socketUser = frame.caller.userId;
    _socketKnown = true;
    if (_authKnown && _authUser != frame.caller.userId) {
      // The source changed while this socket signed in.
      _identityChanged();
      return;
    }
    _armRenew(frame.expiresAt);
    _armPing();
    _setTimer(_TimerName.stable, RealtimeTimings.stable, () {
      _attempt = 0;
      _refusals = 0;
    });

    final held = _cursor;
    if (held == null) {
      _cursor = frame.cursor;
    }

    final owing = [
      for (final core in _cores.values)
        if (core is DataCore && !core.ended && core.owesResync) core,
    ];
    if (held != null && owing.isNotEmpty) {
      final entries = owing.take(_limits.maxSubscriptions).toList();
      final text = jsonEncode({
        'type': 'resume',
        'cursor': held,
        'subscriptions': [for (final core in entries) core.subscription()],
      });
      if (utf8Length(text) <= _limits.maxMessageBytes) {
        _phase = _Phase.resuming;
        for (final core in entries) {
          core.sentOn = _generation;
          _resumeIds.add(core.id);
        }
        _sendText(text);
        return;
      }
    }
    _goLive();
  }

  void _resumed(ResumedFrame frame) {
    if (_phase != _Phase.resuming) {
      return;
    }
    _cursor = frame.cursor;
    for (final id in _resumeIds) {
      final core = _cores[id];
      if (core is! DataCore || core.ended) {
        continue;
      }
      if (frame.complete) {
        core.owesResync = false;
      } else {
        core.resync(frame.reason ?? 'realtime.resume_unavailable');
      }
    }
    _resumeIds.clear();
    final held = _held;
    _held = [];
    held.forEach(_sendText);
    _goLive();
    final renew = _renewAfterResume;
    if (renew != null) {
      _renewAfterResume = null;
      unawaited(_renew(forced: renew));
    }
  }

  void _goLive() {
    _phase = _Phase.live;
    _error = null;
    _setStatus(RealtimeStatus.connected);
    _subscribeAll();
  }

  // ---- Pings and renewal

  void _armPing() {
    final wait =
        RealtimeTimings.ping +
        Duration(
          milliseconds:
              (_seams.random.nextDouble() * RealtimeTimings.pingJitterMs)
                  .round(),
        );
    _setTimer(_TimerName.ping, wait, () {
      if (_socket == null) {
        return;
      }
      _pingWaits = true;
      _pump();
      _armPing();
    });
  }

  /// Gives the server 25 seconds to send anything after a ping (AC-5).
  void _armPong() {
    if (_timers.containsKey(_TimerName.pong)) {
      return;
    }
    _setTimer(_TimerName.pong, RealtimeTimings.pongTimeout, () {
      _lose(
        _sdkError(
          'sdk.ping_timeout',
          'The realtime server stopped answering.',
          4000,
        ),
      );
    });
  }

  void _armRenew(DateTime? expiresAt) {
    _clearTimer(_TimerName.renew);
    _expiresAt = expiresAt;
    if (expiresAt == null) {
      return;
    }
    var wait = expiresAt.difference(_seams.now()) - RealtimeTimings.renewMargin;
    if (wait < RealtimeTimings.renewMin) {
      wait = RealtimeTimings.renewMin;
    }
    _setTimer(_TimerName.renew, wait, () {
      unawaited(_renew(forced: true));
    });
  }

  /// Sends a new `auth` on the open socket (AC-6): [forced] refreshes unless the source holds a newer token.
  Future<void> _renew({required bool forced}) async {
    final socket = _socket;
    if (socket == null ||
        (_phase != _Phase.live && _phase != _Phase.resuming)) {
      return;
    }
    if (_phase == _Phase.resuming) {
      _renewAfterResume = forced || (_renewAfterResume ?? false);
      return;
    }
    if (_renewing) {
      _renewQueued = true;
      return;
    }
    _renewing = true;
    String? token;
    try {
      token = forced
          ? await _auth.renew(_socketToken, 'sdk.renew')
          : await _auth.token();
    } on Object {
      // The source could not refresh now; the server's 4001 at expiry asks again.
      if (identical(_socket, socket)) {
        _renewing = false;
      }
      return;
    }
    if (!identical(_socket, socket)) {
      return;
    }
    if (token == null || token == _socketToken) {
      _renewing = false;
      return;
    }
    _socketToken = token;
    _sendText(jsonEncode({'type': 'auth', 'token': token}));
  }

  void _authChanged(RealtimeAuthChange change) {
    if (_closedForGood) {
      return;
    }
    _authUser = change.userId;
    _authKnown = true;
    if (!_socketKnown) {
      // No socket was ever ready: the next `auth` asks the source, and its `ready` is compared then.
      if (change.kind != RealtimeAuthKind.updated) {
        _restart();
      }
      return;
    }
    final sameCaller =
        (change.kind == RealtimeAuthKind.refreshed ||
            change.kind == RealtimeAuthKind.updated) &&
        change.userId == _socketUser;
    if (!sameCaller) {
      _identityChanged();
      return;
    }
    if (change.kind == RealtimeAuthKind.refreshed) {
      _restart();
    }
    if (change.kind == RealtimeAuthKind.refreshed &&
        _socket != null &&
        (_phase == _Phase.live || _phase == _Phase.resuming)) {
      unawaited(_renew(forced: false));
    }
  }

  /// A stopped client tries again with a new credential (AC-8).
  void _restart() {
    if (_stopped && !_disconnected && _activeCount() > 0) {
      connect();
    }
  }

  /// Another caller (AC-6): reconnect at once with it, with no cursor; channels the old one could not have retry.
  void _identityChanged() {
    _flight++;
    _pendingOpen = false;
    _cursor = null;
    _socketUser = _authUser;
    for (final core in _cores.values) {
      core.revive();
    }
    _stopped = false;
    _refusals = 0;
    _attempt = 0;
    _abandon(1000, 'sdk.identity_changed');
    _clearTimer(_TimerName.retry);
    if (_disconnected) {
      return;
    }
    if (_activeCount() > 0) {
      _open();
    }
  }

  // ---- Sending, status and timers

  /// What may go per window: `max_messages_per_window` minus a reserve, which pings may use (AC-14).
  int get _budget =>
      max(1, _limits.maxMessagesPerWindow - RealtimeTimings.pacingReserve);

  /// Sends one of the client's own frames, in order and before every waiting room message.
  void _sendText(String text) {
    _ownFrames.add(text);
    _pump();
  }

  /// Sends a room message, or lets it wait. A presence room keeps only its newest waiting state; a broadcast answers
  /// false, sending nothing, once a whole window of room messages waits (AC-14).
  bool _sendRoom(ChannelCore core, String text) {
    final frame = _RoomFrame(core, text);
    if (core.kind == ChannelKind.presence) {
      final waiting = _roomFrames.indexWhere((f) => identical(f.core, core));
      if (waiting >= 0) {
        _roomFrames[waiting] = frame;
        return true;
      }
    } else if (_roomFrames.length >= _budget) {
      return false;
    }
    _roomFrames.add(frame);
    _pump();
    return true;
  }

  void _clearOutbound() {
    _pingWaits = false;
    _ownFrames.clear();
    _roomFrames.clear();
    _sentAt.clear();
  }

  void _pump() {
    final ws = _socket?.ws;
    if (ws == null) {
      return;
    }
    final windowMs = _limits.windowSeconds * 1000;
    final now = _seams.now().millisecondsSinceEpoch;
    while (_sentAt.isNotEmpty && _sentAt.first <= now - windowMs) {
      _sentAt.removeAt(0);
    }
    void send(String text) {
      _sentAt.add(now);
      try {
        ws.sendText(text);
      } on Object {
        // The socket is closing; its close event follows.
      }
    }

    if (_pingWaits &&
        _sentAt.length < max(_budget, _limits.maxMessagesPerWindow)) {
      _pingWaits = false;
      // Armed before the ping goes, so an answer that comes at once clears it.
      _armPong();
      send(jsonEncode({'type': 'ping'}));
    }
    while (_sentAt.length < _budget) {
      if (_ownFrames.isNotEmpty) {
        send(_ownFrames.removeAt(0));
      } else if (_roomFrames.isNotEmpty) {
        send(_roomFrames.removeAt(0).text);
      } else {
        break;
      }
    }
    if ((_pingWaits || _ownFrames.isNotEmpty || _roomFrames.isNotEmpty) &&
        _sentAt.isNotEmpty &&
        !_timers.containsKey(_TimerName.pace)) {
      _setTimer(
        _TimerName.pace,
        Duration(milliseconds: max(0, _sentAt.first + windowMs - now)),
        _pump,
      );
    }
  }

  void _setStatus(RealtimeStatus status) {
    if (_status == status) {
      return;
    }
    _status = status;
    if (!_statuses.isClosed) {
      _statuses.add(status);
    }
  }

  void _notify(OrvanoRealtimeException error) {
    if (!_errors.isClosed) {
      _errors.add(error);
    }
  }

  void _setTimer(_TimerName name, Duration wait, void Function() fn) {
    _clearTimer(name);
    late final Timer timer;
    timer = _seams.timer(wait, () {
      if (identical(_timers[name], timer)) {
        _timers.remove(name);
        fn();
      }
    });
    _timers[name] = timer;
  }

  void _clearTimer(_TimerName name) {
    _timers.remove(name)?.cancel();
  }
}
