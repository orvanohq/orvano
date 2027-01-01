import 'dart:async';
import 'dart:collection';
import 'dart:convert';

import '../client/errors.dart';
import 'protocol.dart';

// Realtime channels (spec 0048, AC-2, AC-3, AC-11 to AC-13): data channels, presence rooms and broadcast rooms. The
// connection drives one core per server subscription; the app holds handles on a core, each with its own broadcast
// streams.

/// Where a channel is: waiting, subscribed, failed for good, or closed by the app.
enum ChannelStatus {
  /// Waiting to be subscribed (again).
  pending,

  /// The server holds it and delivers to it.
  subscribed,

  /// It failed for good: [RealtimeChannel.error] says why.
  failed,

  /// The app closed it.
  closed,
}

/// What a data channel's [RealtimeChannel.stream] delivers: an event, or a sign to fetch again.
sealed class RealtimeMessage {
  const RealtimeMessage();
}

/// One event of a data channel, as the server sent it.
final class RealtimeEvent extends RealtimeMessage {
  /// An event.
  const RealtimeEvent({
    required this.id,
    required this.type,
    required this.topic,
    required this.occurredAt,
    required this.data,
    required this.truncated,
  });

  /// The event's `evt_` ID; the SDK delivers each ID once per channel.
  final String id;

  /// Such as `db.row.created`.
  final String type;

  /// Such as `db.default.messages.created`.
  final String topic;

  /// When it happened, in UTC.
  final DateTime occurredAt;

  /// The payload as sent: for a row event `{table, row}` (and `changed` on an update).
  final Object? data;

  /// True when the server sent only the row's `id` because the event was too large.
  final bool truncated;

  @override
  String toString() => 'RealtimeEvent($type $id)';
}

/// The channel may have missed events: fetch what it shows again. [reason] says why, such as
/// `realtime.resume_expired` or `sdk.not_resumed`.
final class RealtimeResync extends RealtimeMessage {
  /// A sign to fetch again.
  const RealtimeResync(this.reason);

  /// Why.
  final String reason;

  @override
  String toString() => 'RealtimeResync($reason)';
}

/// Who did something in a room.
final class RealtimeCaller {
  /// A caller.
  const RealtimeCaller({required this.type, required this.userId});

  /// `user`, `guest`, `api_key` or `agent`.
  final String type;

  /// The user's ID, or null.
  final String? userId;

  @override
  bool operator ==(Object other) =>
      other is RealtimeCaller && type == other.type && userId == other.userId;

  @override
  int get hashCode => Object.hash(type, userId);

  @override
  String toString() =>
      'RealtimeCaller($type${userId == null ? '' : ' $userId'})';
}

/// One member of a presence room.
final class PresenceMember {
  /// A member.
  const PresenceMember({
    required this.key,
    required this.caller,
    required this.state,
    required this.self,
  });

  /// Opaque, new on each join, stable through updates.
  final String key;

  /// Who it is.
  final RealtimeCaller caller;

  /// The state it tracks.
  final Object? state;

  /// True for this connection's own entry.
  final bool self;

  @override
  String toString() => 'PresenceMember($key, $caller)';
}

/// What changed in a presence room.
enum PresenceEvent {
  /// The full list, after a subscribe or a drop.
  sync,

  /// A member joined.
  join,

  /// A member changed its state.
  update,

  /// A member left.
  leave,
}

/// A change of a presence room.
final class PresenceChange {
  /// A change.
  const PresenceChange(this.event, this.member, this.members);

  /// What changed.
  final PresenceEvent event;

  /// The member that joined, updated or left; null for [PresenceEvent.sync].
  final PresenceMember? member;

  /// Every member after the change.
  final List<PresenceMember> members;

  @override
  String toString() => 'PresenceChange(${event.name}, ${members.length})';
}

/// One broadcast another connection sent to the room.
final class BroadcastMessage {
  /// A message.
  const BroadcastMessage(this.event, this.payload, this.from);

  /// The event name.
  final String event;

  /// The payload as sent.
  final Object? payload;

  /// Who sent it.
  final RealtimeCaller from;

  @override
  String toString() => 'BroadcastMessage($event)';
}

/// What a channel core needs from the connection. Not exported.
abstract interface class ChannelHost {
  /// The channel's last handle closed: unsubscribe it when the server knows it.
  void closed(ChannelCore core);

  /// Takes a room frame to send, when the room is subscribed on a live connection and not too much waits already;
  /// answers whether it did.
  bool sendRoomFrame(ChannelCore core, Map<String, Object?> frame);

  /// The limits of the current connection, or the defaults.
  RealtimeLimits get limits;
}

/// The most event IDs a data channel remembers (AC-11).
const int seenCapacity = 1000;

/// Codes a new caller may no longer get: the channel tries again after an identity change (AC-6), so its stream
/// stays open after such a failure.
const Set<String> callerCodes = {
  'realtime.channel_forbidden',
  'realtime.channel_not_found',
};

OrvanoRealtimeException _tooLarge(String what, int limit) =>
    OrvanoRealtimeException(
      code: 'realtime.payload_too_large',
      message:
          'The $what is larger than $limit bytes, the most the server takes.',
      hint: 'Send less data, or keep large data in a table and send its ID.',
    );

/// Throws `realtime.payload_too_large` when [text] is over `max_message_bytes` (AC-14).
void checkFrame(String text, RealtimeLimits limits) {
  if (utf8Length(text) > limits.maxMessageBytes) {
    throw _tooLarge('message', limits.maxMessageBytes);
  }
}

String _json(Object? value, String what) {
  try {
    return jsonEncode(value);
  } on JsonUnsupportedObjectError {
    throw ArgumentError.value(value, what, 'must be JSON');
  }
}

RealtimeCaller _toCaller(RawCaller raw) =>
    RealtimeCaller(type: raw.type, userId: raw.userId);

/// The kind of a channel.
enum ChannelKind { data, presence, broadcast }

/// One server subscription: the state the connection drives. The app holds handles on it (one for a data channel,
/// any number for a room, AC-2); the last handle's `close()` closes it. Not exported.
abstract base class ChannelCore {
  ChannelCore(this.host, this.id, this.name);

  final ChannelHost host;

  /// The subscription ID, such as `s3`.
  final String id;

  /// The channel name, such as `db.default.messages` or `presence.doc.42`.
  final String name;

  /// Data, presence or broadcast.
  ChannelKind get kind;

  /// The socket generation its `subscribe` (or `resume` entry) went out on, or -1.
  int sentOn = -1;

  /// Set when a drop finds it subscribed: it owes a resync until a complete resume or a resync pays it (AC-10).
  bool owesResync = false;

  final Set<_Handle<Object?>> _handles = {};
  ChannelStatus _status = ChannelStatus.pending;
  OrvanoRealtimeException? _error;

  ChannelStatus get status => _status;
  OrvanoRealtimeException? get error => _error;

  /// Whether the channel is done (failed or closed).
  bool get ended =>
      _status == ChannelStatus.failed || _status == ChannelStatus.closed;

  void _release(_Handle<Object?> handle) {
    _handles.remove(handle);
    if (_handles.isEmpty) {
      close();
    }
  }

  /// Closes the channel for every handle and tells the host.
  void close() {
    if (_status == ChannelStatus.closed) {
      return;
    }
    _status = ChannelStatus.closed;
    for (final handle in _handles.toList()) {
      handle._ended();
    }
    host.closed(this);
  }

  /// The `subscribe` message (and `resume` entry) of this channel.
  Map<String, Object?> subscription() => {'id': id, 'channel': name};

  void _setStatus(ChannelStatus status) {
    if (_status == status || ended) {
      return;
    }
    _status = status;
    for (final handle in _handles.toList()) {
      handle._statusChanged(status);
    }
  }

  void _emit(Object? message) {
    for (final handle in _handles.toList()) {
      handle._message(message);
    }
  }

  /// The server answered `subscribed`.
  void subscribed() => _setStatus(ChannelStatus.subscribed);

  /// The connection dropped: back to pending until it subscribes again.
  void dropped() {
    if (ended) {
      return;
    }
    owesResync = owesResync || _status == ChannelStatus.subscribed;
    sentOn = -1;
    _setStatus(ChannelStatus.pending);
  }

  /// The channel failed for good.
  void fail(OrvanoRealtimeException error) {
    if (ended) {
      return;
    }
    _error = error;
    sentOn = -1;
    _setStatus(ChannelStatus.failed);
    for (final handle in _handles.toList()) {
      handle._failed(error);
    }
  }

  /// A refused room message: the channel stays (AC-12).
  void report(OrvanoRealtimeException error) {
    if (ended) {
      return;
    }
    for (final handle in _handles.toList()) {
      handle._reported(error);
    }
  }

  /// After an identity change, a channel the old caller could not have goes back to pending (AC-6).
  bool revive() {
    final error = _error;
    if (_status != ChannelStatus.failed ||
        error == null ||
        !callerCodes.contains(error.code)) {
      return false;
    }
    _error = null;
    _status = ChannelStatus.pending;
    for (final handle in _handles.toList()) {
      handle._statusChanged(ChannelStatus.pending);
    }
    return true;
  }
}

/// A data channel's subscription. Not exported.
final class DataCore extends ChannelCore {
  DataCore(super.host, super.id, super.name, this.filter);

  @override
  ChannelKind get kind => ChannelKind.data;

  /// The filter of a `db.{database}.{table}` channel, or null.
  final Map<String, Object?>? filter;

  final Set<String> _seen = {};
  final Queue<String> _order = Queue();

  @override
  Map<String, Object?> subscription() => {
    'id': id,
    'channel': name,
    'filter': ?filter,
  };

  /// Delivers [event] unless this channel already did (AC-11).
  void deliver(RealtimeEvent event) {
    if (ended || !_seen.add(event.id)) {
      return;
    }
    _order.add(event.id);
    if (_order.length > seenCapacity) {
      _seen.remove(_order.removeFirst());
    }
    _emit(event);
  }

  /// Tells the app to fetch again, and pays the debt (AC-10).
  void resync(String reason) {
    owesResync = false;
    if (!ended) {
      _emit(RealtimeResync(reason));
    }
  }
}

/// A presence room's subscription, shared by its handles. Not exported.
final class PresenceCore extends ChannelCore {
  PresenceCore(super.host, super.id, super.name);

  @override
  ChannelKind get kind => ChannelKind.presence;

  Map<String, PresenceMember> _members = {};

  /// The state to track, kept across reconnects, or null.
  Map<String, Object?>? tracked;

  List<PresenceMember> get members => List.unmodifiable(_members.values);

  void track(Map<String, Object?> state) {
    final text = _json(state, 'state');
    final limits = host.limits;
    if (utf8Length(text) > limits.maxPresenceStateBytes) {
      throw _tooLarge('presence state', limits.maxPresenceStateBytes);
    }
    if (ended) {
      return;
    }
    tracked = Map.unmodifiable(state);
    host.sendRoomFrame(this, {'type': 'presence', 'id': id, 'state': tracked});
  }

  void untrack() {
    if (tracked == null || ended) {
      return;
    }
    tracked = null;
    host.sendRoomFrame(this, {'type': 'presence', 'id': id, 'state': null});
  }

  Map<String, List<PresenceMember>> byUser() {
    final groups = <String, List<PresenceMember>>{};
    for (final member in _members.values) {
      final user = member.caller.userId;
      if (user != null) {
        (groups[user] ??= []).add(member);
      }
    }
    return groups;
  }

  /// A `presence` frame of this room.
  void apply(String event, List<RawMember> raw) {
    if (ended) {
      return;
    }
    final members = [
      for (final m in raw)
        PresenceMember(
          key: m.key,
          caller: _toCaller(m.caller),
          state: m.state,
          self: m.self,
        ),
    ];
    final PresenceEvent kind;
    PresenceMember? member;
    switch (event) {
      case 'sync':
        kind = PresenceEvent.sync;
        _members = {for (final m in members) m.key: m};
      case 'join' || 'update':
        kind = event == 'join' ? PresenceEvent.join : PresenceEvent.update;
        member = members.firstOrNull;
        if (member != null) {
          _members[member.key] = member;
        }
      case 'leave':
        kind = PresenceEvent.leave;
        member = members.firstOrNull;
        if (member != null) {
          _members.remove(member.key);
        }
      default:
        return;
    }
    _emit(PresenceChange(kind, member, this.members));
  }

  @override
  void dropped() {
    super.dropped();
    // Nobody is known to be here while the connection is down; a fresh sync follows the reconnect (AC-12).
    if (_members.isNotEmpty && !ended) {
      _members = {};
      _emit(const PresenceChange(PresenceEvent.sync, null, []));
    }
  }
}

void _checkEvent(String event) {
  if (!isBroadcastEvent(event)) {
    throw ArgumentError.value(
      event,
      'event',
      "is 1 to 64 letters, digits, '_', '.', ':' or '-'",
    );
  }
}

/// A broadcast room's subscription, shared by its handles. Not exported.
final class BroadcastCore extends ChannelCore {
  BroadcastCore(super.host, super.id, super.name);

  @override
  ChannelKind get kind => ChannelKind.broadcast;

  bool send(String event, Object? payload) {
    _checkEvent(event);
    final limits = host.limits;
    if (utf8Length(_json(payload, 'payload')) > limits.maxBroadcastBytes) {
      throw _tooLarge('broadcast payload', limits.maxBroadcastBytes);
    }
    return host.sendRoomFrame(this, {
      'type': 'broadcast',
      'id': id,
      'event': event,
      'payload': payload,
    });
  }

  void deliver(String event, Object? payload, RawCaller from) {
    if (!ended) {
      _emit(BroadcastMessage(event, payload, _toCaller(from)));
    }
  }
}

/// One app handle: its own broadcast streams, closed when it closes.
abstract base class _Handle<M> {
  _Handle(this._core) {
    _core._handles.add(this as _Handle<Object?>);
  }

  final ChannelCore _core;
  final StreamController<ChannelStatus> _statuses =
      StreamController.broadcast();
  final StreamController<OrvanoRealtimeException> _errors =
      StreamController.broadcast();
  final StreamController<M> _messages = StreamController.broadcast();
  bool _closed = false;

  /// The subscription ID the SDK gave it, such as `s3`.
  String get id => _core.id;

  /// The channel name, such as `db.default.messages` or `presence.doc.42`.
  String get name => _core.name;

  /// Where the channel is.
  ChannelStatus get status => _closed ? ChannelStatus.closed : _core.status;

  /// Why the channel failed, or null.
  OrvanoRealtimeException? get error => _core.error;

  /// Every status change.
  Stream<ChannelStatus> get statusChanges => _statuses.stream;

  /// The fatal failure and, on rooms, messages the server refused while the room stays (AC-12).
  Stream<OrvanoRealtimeException> get errors => _errors.stream;

  /// Unsubscribes and ends the handle's streams. Safe to call twice.
  Future<void> close() async {
    if (_closed) {
      return;
    }
    _closed = true;
    _core._release(this as _Handle<Object?>);
    if (!_statuses.isClosed) {
      _statuses.add(ChannelStatus.closed);
    }
    _finish();
  }

  /// Ends the streams without waiting for their listeners: a loop over one of them that closes the channel is paused
  /// until this returns.
  void _finish() {
    unawaited(_statuses.close());
    unawaited(_errors.close());
    unawaited(_messages.close());
  }

  void _statusChanged(ChannelStatus status) {
    if (!_statuses.isClosed) {
      _statuses.add(status);
    }
  }

  void _message(Object? message) {
    if (!_messages.isClosed) {
      _messages.add(message as M);
    }
  }

  void _reported(OrvanoRealtimeException error) {
    if (!_errors.isClosed) {
      _errors.add(error);
    }
  }

  void _failed(OrvanoRealtimeException error) {
    _reported(error);
    if (!_messages.isClosed) {
      _messages.addError(error);
    }
    // A failure a sign in may lift keeps the streams open: the channel subscribes again after it (AC-6).
    if (!callerCodes.contains(error.code)) {
      _finish();
    }
  }

  void _ended() {
    if (!_statuses.isClosed) {
      _statuses.add(ChannelStatus.closed);
    }
    _closed = true;
    _finish();
  }
}

/// A data channel: `db.{database}.{table}`, `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account` (spec 0048).
///
/// Listen to [stream] before fetching what the screen shows, then fetch again on every [RealtimeResync]. Close it in
/// `dispose`.
final class RealtimeChannel extends _Handle<RealtimeMessage> {
  RealtimeChannel._(DataCore super.core);

  /// The filter of a `db.{database}.{table}` channel, or null.
  Map<String, Object?>? get filter => (_core as DataCore).filter;

  /// Events and resyncs, in order (AC-3). A broadcast stream: it drops what arrives before the first listener. The
  /// channel's fatal failure arrives as an [OrvanoRealtimeException] error, and then the stream closes, unless a
  /// sign in may lift it (`realtime.channel_forbidden`, `realtime.channel_not_found`).
  Stream<RealtimeMessage> get stream => _messages.stream;

  /// The events of [stream] only.
  Stream<RealtimeEvent> get events =>
      _messages.stream.where((m) => m is RealtimeEvent).cast<RealtimeEvent>();

  @override
  String toString() => 'RealtimeChannel($name, ${status.name})';
}

/// A handle on a presence room, `presence.{room}`. Handles of one room share one subscription and one tracked state.
final class PresenceChannel extends _Handle<PresenceChange> {
  PresenceChannel._(PresenceCore super.core);

  PresenceCore get _room => _core as PresenceCore;

  /// The room's members as this connection last heard.
  List<PresenceMember> get members => _closed ? const [] : _room.members;

  /// Every change of the room (AC-12).
  Stream<PresenceChange> get stream => _messages.stream;

  /// Joins the room with [state] (a JSON object), or updates it; sent again after every reconnect. Throws
  /// [OrvanoRealtimeException] `realtime.payload_too_large` when it is too large.
  void track(Map<String, Object?> state) {
    if (!_closed) {
      _room.track(state);
    }
  }

  /// Leaves the room; the channel stays subscribed.
  void untrack() {
    if (!_closed) {
      _room.untrack();
    }
  }

  /// The members with a user, grouped by user ID (one user may have several devices).
  Map<String, List<PresenceMember>> byUser() =>
      _closed ? const {} : _room.byUser();

  @override
  String toString() => 'PresenceChannel($name, ${status.name})';
}

/// A handle on a broadcast room, `broadcast.{room}`.
final class BroadcastChannel extends _Handle<BroadcastMessage> {
  BroadcastChannel._(BroadcastCore super.core);

  /// What others send to the room (AC-13).
  Stream<BroadcastMessage> get stream => _messages.stream;

  /// Sends [event] with [payload] to everyone else in the room. Answers false, sending nothing, when the channel is
  /// not subscribed right now, or when a whole window of messages (90 by default) already waits because the app sends
  /// faster than the server takes them. Throws [ArgumentError] for a bad event name.
  bool send(String event, [Object? payload]) {
    if (_closed) {
      _checkEvent(event);
      return false;
    }
    return (_core as BroadcastCore).send(event, payload);
  }

  @override
  String toString() => 'BroadcastChannel($name, ${status.name})';
}

/// A new handle on a data channel. Not exported.
RealtimeChannel dataHandle(DataCore core) => RealtimeChannel._(core);

/// A new handle on a presence room. Not exported.
PresenceChannel presenceHandle(PresenceCore core) => PresenceChannel._(core);

/// A new handle on a broadcast room. Not exported.
BroadcastChannel broadcastHandle(BroadcastCore core) =>
    BroadcastChannel._(core);
