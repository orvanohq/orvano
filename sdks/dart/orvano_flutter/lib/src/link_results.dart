import 'dart:async';

import 'package:orvano/orvano.dart';

/// A broadcast stream of link results that keeps up to [capacity] results
/// (and errors), oldest dropped first, until its first listener, then behaves
/// as an ordinary broadcast stream (spec 0025, AC-16).
final class LinkResults {
  /// An empty buffer.
  LinkResults({this.capacity = 16}) {
    _controller = StreamController<AuthLinkResult>.broadcast(onListen: _flush);
  }

  /// How many results wait for the first listener.
  final int capacity;

  late final StreamController<AuthLinkResult> _controller;
  final List<void Function()> _waiting = <void Function()>[];
  bool _heard = false;

  /// The results.
  Stream<AuthLinkResult> get stream => _controller.stream;

  /// Adds a result.
  void add(AuthLinkResult result) => _put(() => _controller.add(result));

  /// Adds an error.
  void addError(Object error, StackTrace stackTrace) =>
      _put(() => _controller.addError(error, stackTrace));

  /// Closes the stream; buffered results are dropped. It does not wait for the
  /// listeners: a loop over the results may be the one that closes them.
  Future<void> close() async {
    _waiting.clear();
    unawaited(_controller.close());
  }

  void _put(void Function() deliver) {
    if (_controller.isClosed) {
      return;
    }
    if (_heard) {
      deliver();
      return;
    }
    _waiting.add(deliver);
    if (_waiting.length > capacity) {
      _waiting.removeAt(0);
    }
  }

  void _flush() {
    _heard = true;
    final waiting = List<void Function()>.of(_waiting);
    _waiting.clear();
    for (final deliver in waiting) {
      deliver();
    }
  }
}
