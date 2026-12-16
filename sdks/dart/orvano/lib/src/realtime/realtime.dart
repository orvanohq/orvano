import '../client/errors.dart';
import 'channels.dart';
import 'connection.dart';

/// Live channels over one socket (spec 0048): `orvano.realtime` on [Orvano] and `OrvanoServer`.
///
/// The socket opens with the first channel and closes a second after the last. It signs in with the client's own
/// credential, renews it before it runs out, and after a drop reconnects and resumes, so each channel gets every
/// event once, or a [RealtimeResync] that says to fetch again.
///
/// ```dart
/// final notes = orvano.realtime.channel('db.default.notes');
/// notes.stream.listen((message) {
///   switch (message) {
///     case RealtimeEvent(): reload();
///     case RealtimeResync(): reload();
///   }
/// });
/// // In dispose:
/// await notes.close();
/// ```
final class OrvanoRealtime {
  /// Wraps the connection. Not for apps: use `orvano.realtime`.
  OrvanoRealtime.internal(this._connection);

  final RealtimeConnection _connection;

  /// Where the connection is.
  RealtimeStatus get status => _connection.status;

  /// Every status change.
  Stream<RealtimeStatus> get statusChanges => _connection.statusChanges;

  /// The last error that stopped or dropped the connection, or null.
  OrvanoRealtimeException? get error => _connection.error;

  /// Errors the server sent about the connection that did not close it.
  Stream<OrvanoRealtimeException> get errors => _connection.errors;

  /// Opens a data channel: `db.{database}.{table}` (with an optional [filter] of 1 to 8 columns that must all equal their value),
  /// `db.{database}.{table}.{row_id}`, `storage.{bucket}` or `account`. Throws [ArgumentError] for any other name, or a filter on
  /// any channel but `db.{database}.{table}`, and [OrvanoRealtimeException] `sdk.realtime_closed` after [close].
  RealtimeChannel channel(String name, {Map<String, Object?>? filter}) =>
      _connection.channel(name, filter: filter);

  /// Opens a handle on the presence room `presence.{room}`. Handles of one room share one subscription.
  PresenceChannel presence(String room) => _connection.presence(room);

  /// Opens a handle on the broadcast room `broadcast.{room}`. Handles of one room share one subscription.
  BroadcastChannel broadcast(String room) => _connection.broadcast(room);

  /// Connects again after [disconnect] or a stop, at once, skipping a backoff wait.
  void connect() => _connection.connect();

  /// Closes the socket and stays offline until [connect]; channels, the cursor and tracked states are kept.
  void disconnect() => _connection.disconnect();

  /// Closes every channel and the socket for good. The client's own `close()` calls it.
  Future<void> close() => _connection.close();
}
