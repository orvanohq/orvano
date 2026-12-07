import 'dart:math';

import 'platform.dart';

/// What tests replace in the core (spec 0020, "Test seams"): the clock, the random sources, the wait between retries
/// and the web check. Not exported; the public constructors use the real ones.
final class Seams {
  /// The real clock, randomness, waits and platform unless replaced.
  Seams({
    DateTime Function()? now,
    Random? random,
    Random? secureRandom,
    Future<void> Function(Duration wait)? delay,
    bool? isWeb,
  }) : now = now ?? DateTime.now,
       random = random ?? Random(),
       secureRandom = secureRandom ?? Random.secure(),
       delay = delay ?? _wait,
       isWeb = isWeb ?? isWebPlatform;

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

  static Future<void> _wait(Duration wait) => Future<void>.delayed(wait);
}
