// Spec 0036, AC-13: a wrong op or value type on a typed column fails to compile. The fixture marks each line that
// must fail with the analyzer code it must fail with.
@Timeout(Duration(minutes: 2))
library;

import 'dart:io';

import 'package:test/test.dart';

void main() {
  test('wrong typed filters, orders and writes fail to analyze', () async {
    final fixture = File('test/db/wrong_types.dart.fixture');
    final copy = File('test/db/wrong_types_check.dart');
    copy.writeAsStringSync(fixture.readAsStringSync());
    addTearDown(() => copy.existsSync() ? copy.deleteSync() : null);

    final expected = <String>{};
    final lines = fixture.readAsLinesSync();
    for (var i = 0; i < lines.length; i++) {
      final marker = RegExp(r'// error: (\w+)$').firstMatch(lines[i]);
      if (marker != null) {
        expected.add('${i + 1} ${marker.group(1)}');
      }
    }

    final result = await Process.run(Platform.resolvedExecutable, [
      'analyze',
      '--format=machine',
      copy.path,
    ]);
    final found = <String>{
      for (final line in '${result.stderr}${result.stdout}'.split('\n'))
        if (line.contains('wrong_types_check.dart')) _entry(line.split('|')),
    };

    expect(expected, hasLength(15));
    expect(found, expected);
  });
}

String _entry(List<String> fields) => '${fields[4]} ${fields[2].toLowerCase()}';
