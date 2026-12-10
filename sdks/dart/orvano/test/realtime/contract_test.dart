import 'dart:io';

import 'package:orvano/src/realtime/protocol.dart';
import 'package:test/test.dart';

/// The hand written protocol against `contract/realtime.yaml` (spec 0048, AC-19): a server change to the message
/// types, the close codes or the subprotocol fails here until the SDK handles it.
void main() {
  final contract = File('../../../contract/realtime.yaml').readAsLinesSync();

  /// The keys two spaces in under the top level key [section], up to the next top level key.
  List<String> keys(String section) {
    final start = contract.indexOf('$section:');
    expect(
      start,
      isNonNegative,
      reason: 'contract/realtime.yaml has no $section',
    );
    final found = <String>[];
    for (final line in contract.skip(start + 1)) {
      if (RegExp(r'^\S').hasMatch(line)) {
        break;
      }
      final match = RegExp(r'^ {2}"?([a-z_0-9]+)"?:$').firstMatch(line);
      if (match != null) {
        found.add(match.group(1)!);
      }
    }
    return found..sort();
  }

  test("the subprotocol is the contract's (AC-19)", () {
    expect(contract, contains('protocol: "$realtimeProtocol"'));
  });

  test("the client and server message types are the contract's (AC-19)", () {
    expect(keys('client_messages'), [...clientMessageTypes]..sort());
    expect(keys('server_messages'), [...serverMessageTypes]..sort());
  });

  test("the close codes are the contract's (AC-19)", () {
    expect(
      keys('close_codes'),
      [for (final code in contractCloseCodes) '$code']..sort(),
    );
  });
}
