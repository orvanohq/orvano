import 'dart:convert';

// The realtime protocol as the SDK speaks it (spec 0048): `contract/realtime.yaml` written by hand, the grammar of
// channel names and the frames the server sends. A test compares the lists here with the contract (AC-19).

/// The WebSocket subprotocol.
const String realtimeProtocol = 'orvano.v1';

/// Every client message type the SDK sends.
const List<String> clientMessageTypes = [
  'auth',
  'subscribe',
  'unsubscribe',
  'ping',
  'presence',
  'broadcast',
  'resume',
];

/// Every server message type the SDK reads.
const List<String> serverMessageTypes = [
  'ready',
  'subscribed',
  'unsubscribed',
  'event',
  'error',
  'pong',
  'presence',
  'broadcast',
  'resumed',
];

/// Every close code of the contract, each handled by the SDK (spec 0048, *Close codes as the SDK applies them*).
const List<int> contractCloseCodes = [
  1001,
  1003,
  1009,
  4001,
  4003,
  4004,
  4008,
  4011,
  4029,
];

/// The limits the SDK checks before sending, and its pacing (AC-14). Not exported.
final class RealtimeLimits {
  /// The limits of one `ready`.
  const RealtimeLimits({
    this.maxSubscriptions = 100,
    this.maxMessageBytes = 16384,
    this.maxMessagesPerWindow = 100,
    this.windowSeconds = 10,
    this.maxPresenceStateBytes = 1024,
    this.maxBroadcastBytes = 8192,
  });

  /// The most subscriptions one connection holds.
  final int maxSubscriptions;

  /// The largest frame the server takes, in UTF-8 bytes.
  final int maxMessageBytes;

  /// The most messages per window.
  final int maxMessagesPerWindow;

  /// The window's length.
  final int windowSeconds;

  /// The largest presence state.
  final int maxPresenceStateBytes;

  /// The largest broadcast payload.
  final int maxBroadcastBytes;
}

// Spec 0094: a db channel names its database first (`default` for the project's own).
const String _table = '[a-z][a-z0-9_]{0,31}\\.[a-z][a-z0-9_]{0,62}';
final List<RegExp> _dataChannels = [
  RegExp('^db\\.$_table\$'),
  RegExp(
    '^db\\.$_table\\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\$',
  ),
  RegExp(r'^storage\.[a-z0-9][a-z0-9_-]{0,62}$'),
  RegExp(r'^account$'),
];
final RegExp _tableChannel = RegExp('^db\\.$_table\$');
final RegExp _roomName = RegExp(
  r'^[A-Za-z0-9_-]{1,64}(\.[A-Za-z0-9_-]{1,64}){0,7}$',
);
final RegExp _eventName = RegExp(r'^[A-Za-z0-9_.:-]{1,64}$');

/// Whether [name] is a data channel: `db.{database}.{table}`, `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`.
bool isDataChannel(String name) => _dataChannels.any((p) => p.hasMatch(name));

/// Whether [name] is `db.{database}.{table}`, the one channel that takes a filter.
bool takesFilter(String name) => _tableChannel.hasMatch(name);

/// Whether [room] is a room name: 1 to 8 segments joined by `.`, at most 128 characters.
bool isRoom(String room) => room.length <= 128 && _roomName.hasMatch(room);

/// Whether [event] is a broadcast event name.
bool isBroadcastEvent(String event) => _eventName.hasMatch(event);

/// The UTF-8 length of [text], as the server counts a frame.
int utf8Length(String text) => utf8.encode(text).length;

/// A caller as the server names it.
typedef RawCaller = ({String type, String? userId});

/// One presence member as the server sent it.
typedef RawMember = ({String key, RawCaller caller, Object? state, bool self});

/// One server frame, as parsed. Fields the SDK does not read are left out.
sealed class ServerFrame {
  const ServerFrame();
}

/// `ready`.
final class ReadyFrame extends ServerFrame {
  const ReadyFrame(this.caller, this.expiresAt, this.limits, this.cursor);
  final RawCaller caller;
  final DateTime? expiresAt;
  final RealtimeLimits limits;
  final String cursor;
}

/// `subscribed`.
final class SubscribedFrame extends ServerFrame {
  const SubscribedFrame(this.id);
  final String id;
}

/// `unsubscribed`.
final class UnsubscribedFrame extends ServerFrame {
  const UnsubscribedFrame(this.id, this.reason);
  final String id;
  final String reason;
}

/// `event`.
final class EventFrame extends ServerFrame {
  const EventFrame(
    this.subscriptions,
    this.cursor, {
    required this.id,
    required this.type,
    required this.topic,
    required this.occurredAt,
    required this.data,
    required this.truncated,
  });
  final List<String> subscriptions;
  final String cursor;
  final String id;
  final String type;
  final String topic;
  final DateTime occurredAt;
  final Object? data;
  final bool truncated;
}

/// `error`.
final class ErrorFrame extends ServerFrame {
  const ErrorFrame(this.code, this.message, this.hint, this.id, this.field);
  final String code;
  final String message;
  final String? hint;
  final String? id;
  final String? field;
}

/// `pong`.
final class PongFrame extends ServerFrame {
  const PongFrame(this.cursor);
  final String cursor;
}

/// `presence`.
final class PresenceFrame extends ServerFrame {
  const PresenceFrame(this.id, this.event, this.members);
  final String id;
  final String event;
  final List<RawMember> members;
}

/// `broadcast`.
final class BroadcastFrame extends ServerFrame {
  const BroadcastFrame(this.id, this.event, this.payload, this.from);
  final String id;
  final String event;
  final Object? payload;
  final RawCaller from;
}

/// `resumed`.
final class ResumedFrame extends ServerFrame {
  const ResumedFrame(this.complete, this.reason, this.cursor);
  final bool complete;
  final String? reason;
  final String cursor;
}

RawCaller? _caller(Object? value) {
  if (value is! Map<String, Object?>) {
    return null;
  }
  final type = value['type'];
  final user = value['user_id'];
  if (type is! String || (user != null && user is! String)) {
    return null;
  }
  return (type: type, userId: user as String?);
}

int _int(Object? value, int fallback) =>
    value is int && value > 0 ? value : fallback;

bool _optionalString(Object? value) => value == null || value is String;

/// Parses one text frame. Answers null for anything that is not a frame the SDK reads: not JSON, no string `type`,
/// a type it does not know (a newer server may add one), or a known type missing a field it needs.
ServerFrame? parseFrame(String text) {
  final Object? value;
  try {
    value = jsonDecode(text);
  } on FormatException {
    return null;
  }
  if (value is! Map<String, Object?>) {
    return null;
  }
  final v = value;
  switch (v['type']) {
    case 'ready':
      final who = _caller(v['caller']);
      final cursor = v['cursor'];
      final expires = v['expires_at'];
      if (who == null || cursor is! String || !_optionalString(expires)) {
        return null;
      }
      final raw = v['limits'];
      final limits = raw is Map<String, Object?> ? raw : const {};
      const d = RealtimeLimits();
      return ReadyFrame(
        who,
        expires == null ? null : DateTime.tryParse(expires as String)?.toUtc(),
        RealtimeLimits(
          maxSubscriptions: _int(
            limits['max_subscriptions'],
            d.maxSubscriptions,
          ),
          maxMessageBytes: _int(limits['max_message_bytes'], d.maxMessageBytes),
          maxMessagesPerWindow: _int(
            limits['max_messages_per_window'],
            d.maxMessagesPerWindow,
          ),
          windowSeconds: _int(limits['window_seconds'], d.windowSeconds),
          maxPresenceStateBytes: _int(
            limits['max_presence_state_bytes'],
            d.maxPresenceStateBytes,
          ),
          maxBroadcastBytes: _int(
            limits['max_broadcast_bytes'],
            d.maxBroadcastBytes,
          ),
        ),
        cursor,
      );
    case 'subscribed':
      final id = v['id'];
      return id is String ? SubscribedFrame(id) : null;
    case 'unsubscribed':
      final id = v['id'];
      final reason = v['reason'];
      return id is String && reason is String
          ? UnsubscribedFrame(id, reason)
          : null;
    case 'event':
      final subscriptions = v['subscriptions'];
      final cursor = v['cursor'];
      final event = v['event'];
      if (subscriptions is! List<Object?> ||
          !subscriptions.every((s) => s is String) ||
          cursor is! String ||
          event is! Map<String, Object?>) {
        return null;
      }
      final id = event['id'];
      final type = event['type'];
      final topic = event['topic'];
      final at = event['occurred_at'];
      final occurredAt = at is String ? DateTime.tryParse(at)?.toUtc() : null;
      if (id is! String ||
          type is! String ||
          topic is! String ||
          occurredAt == null) {
        return null;
      }
      return EventFrame(
        subscriptions.cast<String>(),
        cursor,
        id: id,
        type: type,
        topic: topic,
        occurredAt: occurredAt,
        data: event['data'],
        truncated: event['truncated'] == true,
      );
    case 'error':
      final code = v['code'];
      final message = v['message'];
      final hint = v['hint'];
      final id = v['id'];
      final field = v['field'];
      if (code is! String ||
          !_optionalString(hint) ||
          !_optionalString(id) ||
          !_optionalString(field)) {
        return null;
      }
      return ErrorFrame(
        code,
        message is String ? message : code,
        hint as String?,
        id as String?,
        field as String?,
      );
    case 'pong':
      final cursor = v['cursor'];
      return cursor is String ? PongFrame(cursor) : null;
    case 'presence':
      final id = v['id'];
      final event = v['event'];
      final raw = v['members'];
      if (id is! String || event is! String || raw is! List<Object?>) {
        return null;
      }
      final members = <RawMember>[];
      for (final m in raw) {
        if (m is! Map<String, Object?>) {
          return null;
        }
        final key = m['key'];
        final who = _caller(m['caller']);
        if (key is! String || who == null) {
          return null;
        }
        members.add((
          key: key,
          caller: who,
          state: m['state'],
          self: m['self'] == true,
        ));
      }
      return PresenceFrame(id, event, members);
    case 'broadcast':
      final id = v['id'];
      final event = v['event'];
      final from = _caller(v['from']);
      return id is String && event is String && from != null
          ? BroadcastFrame(id, event, v['payload'], from)
          : null;
    case 'resumed':
      final complete = v['complete'];
      final reason = v['reason'];
      final cursor = v['cursor'];
      return complete is bool && _optionalString(reason) && cursor is String
          ? ResumedFrame(complete, reason as String?, cursor)
          : null;
    default:
      return null;
  }
}
