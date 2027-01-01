import 'package:orvano/orvano.dart' show Page, jsonEquals, jsonHash;
import 'package:test/test.dart';

import 'client_test.dart' show widgetJson;
import 'fixture/generated/client/client.dart';
import 'fixture/generated/server/models.dart' show Sprocket;

/// Value equality on generated models, `Page` and `DryRunResult` (spec 0020, AC-18).
void main() {
  void equalPair(Object a, Object b) {
    expect(a, equals(b));
    expect(a.hashCode, b.hashCode);
  }

  Widget widget([Map<String, Object?> change = const {}]) =>
      Widget.fromJson({...widgetJson('w'), ...change});

  test('two models read from the same JSON are equal', () {
    equalPair(widget(), widget());
  });

  group('a change to one field makes models unequal, for every type rule', () {
    final changes = <String, Map<String, Object?>>{
      'string': {'name': 'other'},
      'enum': {'status': 'archived'},
      'unknown enum value': {'shape': 'never_heard_of'},
      'number': {'weight': 2.5},
      'integer': {'count': 3},
      'boolean': {'archived': true},
      'date': {'created_at': '2026-01-02T03:04:06Z'},
      'nullable date': {'expires_at': '2026-01-02T03:04:05Z'},
      'nullable model': {
        'owner': {'id': 'own_1', 'name': null},
      },
      'list': {
        'part_ids': ['p1', 'p2'],
      },
      'named string': {'label': 'm'},
      'free JSON': {
        'metadata': {'any': 'other'},
      },
      'optional field': {'note': 'n'},
      'nested model': {
        'dimensions': {'width': 1, 'height': 3},
      },
    };
    for (final MapEntry(:key, :value) in changes.entries) {
      test(key, () => expect(widget(value), isNot(equals(widget()))));
    }
  });

  test('a field named other compares its own value', () {
    Part part(String? other) => Part.fromJson({
      'id': 'prt_1',
      'widget_id': 'wdg_1',
      'count': 1,
      'other': ?other,
    });
    equalPair(part('a'), part('a'));
    equalPair(part(null), part(null));
    expect(part('a'), isNot(equals(part('b'))));
    expect(part('a'), isNot(equals(part(null))));
  });

  test('a date compares the instant, so UTC and local are equal', () {
    final utc = DateTime.utc(2026, 1, 2, 3, 4, 5);
    final a = Sprocket(teeth: 1, madeAt: utc);
    final b = Sprocket(teeth: 1, madeAt: utc.toLocal());
    equalPair(a, b);
  });

  test('a list and free JSON compare deeply', () {
    equalPair(
      widget({
        'metadata': {
          'a': [
            1,
            {'b': true},
          ],
        },
      }),
      widget({
        'metadata': {
          'a': [
            1,
            {'b': true},
          ],
        },
      }),
    );
    expect(
      widget({
        'metadata': [1, 2],
      }),
      isNot(
        equals(
          widget({
            'metadata': [2, 1],
          }),
        ),
      ),
    );
  });

  test('a map compares without order', () {
    equalPair(
      widget({
        'metadata': {'a': 1, 'b': 2},
      }),
      widget({
        'metadata': {'b': 2, 'a': 1},
      }),
    );
  });

  test('another type is never equal', () {
    expect(Dimensions.fromJson({'width': 1, 'height': 2}), isNot(equals(1)));
  });

  test('a page compares its items and cursor', () {
    Page<Widget> page(String? next) => Page(data: [widget()], nextCursor: next);
    equalPair(page('c'), page('c'));
    expect(page('c'), isNot(equals(page(null))));
    expect(
      Page<Widget>(data: [widget(), widget()], nextCursor: null),
      isNot(equals(page(null))),
    );
  });

  test('a dry run result compares its result deeply', () {
    DryRunResult<Widget> result(String name) => DryRunResult.fromJson({
      'dry_run': true,
      'status': 201,
      'result': widgetJson(name),
      'effects': {
        'events': [
          {
            'type': 'widget.created',
            'payload': {'id': 'wdg_1'},
          },
        ],
        'sql': ['insert'],
        'files': <Object?>[],
      },
    }, (json) => Widget.fromJson(json as Map<String, Object?>));
    equalPair(result('a'), result('a'));
    expect(result('a'), isNot(equals(result('b'))));
  });

  test('jsonEquals and jsonHash agree on nested values', () {
    final a = {
      'x': [
        1,
        DateTime.utc(2026),
        {'y': null},
      ],
    };
    final b = {
      'x': [
        1,
        DateTime.utc(2026).toLocal(),
        {'y': null},
      ],
    };
    expect(jsonEquals(a, b), isTrue);
    expect(jsonHash(a), jsonHash(b));
    expect(jsonEquals(a, {'x': <Object?>[]}), isFalse);
    expect(jsonEquals({'a': null}, {'b': null}), isFalse);
  });
}
