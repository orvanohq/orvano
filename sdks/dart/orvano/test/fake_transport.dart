import 'package:orvano/orvano.dart';

/// A transport that records every call and answers from a queue, so a test can check the exact [ApiCall] a generated
/// method makes (spec 0015, AC-18). An [Exception] in the queue is thrown instead of answered.
final class FakeTransport implements Transport {
  /// Answers each call with the next of [answers].
  FakeTransport([List<Object?> answers = const []]) : _answers = [...answers];

  final List<Object?> _answers;

  /// Every call seen, in order.
  final List<ApiCall> calls = [];

  /// The only call seen; fails when there was not exactly one.
  ApiCall get only {
    if (calls.length != 1) {
      throw StateError('Expected one call, saw ${calls.length}.');
    }
    return calls.single;
  }

  @override
  Future<Object?> request(ApiCall call) async {
    calls.add(call);
    final answer = _answers.isEmpty ? null : _answers.removeAt(0);
    if (answer is Exception) {
      throw answer;
    }
    return answer;
  }
}
