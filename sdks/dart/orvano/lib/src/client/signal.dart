import 'dart:async';

import 'errors.dart';

/// Fires when a call's `abortTrigger` completes (with a value or an error) or the client closes (spec 0020, AC-8,
/// AC-17).
final class CallSignal {
  /// Watches [trigger] and [closed].
  CallSignal(Future<void>? trigger, Future<void> closed) {
    void fire() {
      if (!_fired.isCompleted) {
        _fired.complete();
      }
    }

    trigger?.then((_) => fire(), onError: (Object _) => fire());
    closed.then((_) => fire());
  }

  final Completer<void> _fired = Completer<void>();

  /// Completes, never with an error, when the call must stop.
  Future<void> get fired => _fired.future;

  /// Whether the call must stop.
  bool get isFired => _fired.isCompleted;

  /// Throws [OrvanoAbortedException] when the call must stop.
  void check() {
    if (isFired) {
      throw const OrvanoAbortedException();
    }
  }

  /// [work]'s result, or [OrvanoAbortedException] as soon as the signal fires, even when [work] never ends.
  Future<T> race<T>(Future<T> work) =>
      raceAgainst(work, fired, () => const OrvanoAbortedException());
}

/// [work]'s result, or the error [onStop] makes as soon as [stop] completes. A late error of [work] is dropped.
Future<T> raceAgainst<T>(
  Future<T> work,
  Future<void> stop,
  Object Function() onStop,
) {
  final result = Completer<T>();
  work.then(
    (value) {
      if (!result.isCompleted) {
        result.complete(value);
      }
    },
    onError: (Object error, StackTrace stack) {
      if (!result.isCompleted) {
        result.completeError(error, stack);
      }
    },
  );
  stop.then((_) {
    if (!result.isCompleted) {
      result.completeError(onStop());
    }
  });
  return result.future;
}
