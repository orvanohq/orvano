import 'dart:async';

import 'errors.dart';

/// The calls in flight of one client, which [close] stops (spec 0020, AC-17). It holds a call only until the call
/// ended, so an open client keeps no answer in memory.
final class CallSignals {
  final Set<CallSignal> _live = {};
  bool _closed = false;

  /// Whether [close] was called.
  bool get isClosed => _closed;

  /// Stops every call in flight, and every later one at once.
  void close() {
    _closed = true;
    for (final signal in _live.toList()) {
      signal._fire();
    }
    _live.clear();
  }
}

/// Fires when a call's `abortTrigger` completes (with a value or an error) or the client closes (spec 0020, AC-8,
/// AC-17). Whoever makes one calls [end] when the call ended.
final class CallSignal {
  /// Watches [trigger] and the client the call belongs to.
  CallSignal(Future<void>? trigger, this._client) {
    if (_client.isClosed) {
      _fire();
      return;
    }
    _client._live.add(this);
    if (trigger != null) {
      _watch = _TriggerWatch(this)..start(trigger);
    }
  }

  final CallSignals _client;
  _TriggerWatch? _watch;
  final Completer<void> _fired = Completer<void>();

  void _fire() {
    if (!_fired.isCompleted) {
      _fired.complete();
    }
  }

  /// The call ended: the client and the trigger let go of it.
  void end() {
    _client._live.remove(this);
    _watch?.signal = null;
    _watch = null;
  }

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

/// What a trigger holds: a future cannot drop a listener, so its listener is this small object, and [CallSignal.end]
/// cuts the link from it to the call.
final class _TriggerWatch {
  _TriggerWatch(this.signal);

  CallSignal? signal;

  void start(Future<void> trigger) =>
      unawaited(trigger.then(_done, onError: _done));

  void _done(Object? _) => signal?._fire();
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
