import 'dart:async';
import 'dart:math';

import 'package:web_socket/web_socket.dart';

import 'platform.dart';

/// Opens a WebSocket.
typedef SocketConnector =
    Future<WebSocket> Function(Uri url, Iterable<String> protocols);

/// Starts a timer.
typedef TimerFactory = Timer Function(Duration wait, void Function() callback);

/// What tests replace in the core (spec 0020, "Test seams"): the clock, the random sources, the wait between retries,
/// the web check, and for realtime (spec 0048) the socket and the timers. Not exported; the public constructors use
/// the real ones.
final class Seams {
  /// The real clock, randomness, waits and platform unless replaced.
  Seams({
    DateTime Function()? now,
    Random? random,
    Random? secureRandom,
    Future<void> Function(Duration wait)? delay,
    bool? isWeb,
    SocketConnector? connect,
    TimerFactory? timer,
  }) : now = now ?? DateTime.now,
       random = random ?? Random(),
       secureRandom = secureRandom ?? Random.secure(),
       delay = delay ?? _wait,
       isWeb = isWeb ?? isWebPlatform,
       connect = connect ?? _connect,
       timer = timer ?? Timer.new;

  /// The local clock.
  final DateTime Function() now;

  /// The jitter of retry waits.
  final Random random;

  /// The source of made idempotency keys.
  final Random secureRandom;

  /// Waits before a retry.
  final Future<void> Function(Duration wait) delay;

  /// Whether the program runs on the web.
  final bool isWeb;

  /// Opens a realtime socket.
  final SocketConnector connect;

  /// Starts the realtime client's timers.
  final TimerFactory timer;

  static Future<WebSocket> _connect(Uri url, Iterable<String> protocols) =>
      WebSocket.connect(url, protocols: protocols);

  static Future<void> _wait(Duration wait) => Future<void>.delayed(wait);
}
