import 'dart:typed_data';

import 'package:orvano/orvano.dart'
    show ApiCall, OrvanoForm, OrvanoUpload, ProjectScope;
import 'package:test/test.dart';

import 'fake_transport.dart';
import 'fixture/generated/client/client.dart';

Map<String, Object?> widgetJson(String name, {String status = 'active'}) => {
  'id': 'wdg_1',
  'name': name,
  'status': status,
  'shape': 'round',
  'weight': 1,
  'count': 2,
  'archived': false,
  'created_at': '2026-01-02T03:04:05Z',
  'expires_at': null,
  'owner': null,
  'part_ids': ['p1'],
  'label': 'l',
  'metadata': {'any': 'thing'},
  'dimensions': {'width': 1, 'height': 2},
};

Map<String, Object?> page(List<Map<String, Object?>> items, String? next) => {
  'data': items,
  'next_cursor': next,
};

void main() {
  test(
    'a list sends named parameters by wire name and leaves out null',
    () async {
      final transport = FakeTransport([page([], null)]);
      final services = ClientServices(transport);

      await services.widget.list(
        color: WidgetListColor.lightBlue,
        createdAfter: DateTime.utc(2026, 1, 2, 3, 4, 5),
        includeArchived: false,
        limit: 20,
      );

      final call = transport.only;
      expect(call.operation, 'widget.list');
      expect(call.method, 'GET');
      expect(call.path, '/v1/widgets');
      expect(call.query, {
        'color': 'light_blue',
        'created_after': '2026-01-02T03:04:05.000Z',
        'include_archived': 'false',
        'limit': '20',
      });
      expect(call.headers, isEmpty);
      expect(call.body, isNull);
      expect(call.authenticated, isTrue);
      expect(call.projectScope, ProjectScope.none);
      expect(call.idempotent, isFalse);
      expect(call.dryRun, isFalse);
      expect(call.secretResponse, isFalse);
    },
  );

  test('a create builds the body from named parameters', () async {
    final transport = FakeTransport([widgetJson('w')]);
    final services = ClientServices(transport);

    final widget = await services.widget.create(
      name: 'w',
      tags: [CreateWidgetTags.fresh, CreateWidgetTags.gift],
      dimensions: const Dimensions(width: 1, height: 2),
      idempotencyKey: 'key-1',
    );

    expect(widget.name, 'w');
    expect(transport.only.body, {
      'name': 'w',
      'tags': ['fresh', 'gift'],
      'dimensions': {'width': 1.0, 'height': 2.0},
    });
    expect(transport.only.idempotent, isTrue);
    expect(transport.only.idempotencyKey, 'key-1');
  });

  test('a nested path encodes every ID in order', () async {
    final transport = FakeTransport([
      {'id': 'part/1 ?', 'widget_id': 'wdg_1', 'count': 1},
    ]);
    final services = ClientServices(transport);

    await services.widget.getPart('wdg_1', 'part/1 ?');

    expect(transport.only.path, '/v1/widgets/wdg_1/parts/part%2F1%20%3F');
  });

  group('clear flags on a patch', () {
    test('a field left out is not sent', () async {
      final transport = FakeTransport([widgetJson('w')]);

      await ClientServices(transport).widget.update('wdg_1', name: 'n');

      expect(transport.only.body, {'name': 'n'});
    });

    test('a clear flag sends null', () async {
      final transport = FakeTransport([widgetJson('w')]);

      await ClientServices(
        transport,
      ).widget.update('wdg_1', clearExpiresAt: true, weight: 3);

      expect(transport.only.body, {'weight': 3.0, 'expires_at': null});
    });

    test('a value with its clear flag throws before any request', () async {
      final transport = FakeTransport([widgetJson('w')]);

      await expectLater(
        ClientServices(transport).widget.update(
          'wdg_1',
          expiresAt: DateTime.utc(2026),
          clearExpiresAt: true,
        ),
        throwsArgumentError,
      );
      expect(transport.calls, isEmpty);
    });
  });

  test(
    'an operation header goes under its exact name, null is left out',
    () async {
      final transport = FakeTransport([{}, {}]);
      final services = ClientServices(transport);

      await services.gauge.read(gaugeToken: 'tok');
      await services.gauge.read(gaugeToken: 'tok', xTrace: 7);

      expect(transport.calls[0].headers, {'Orvano-Gauge-Token': 'tok'});
      expect(transport.calls[1].headers, {
        'Orvano-Gauge-Token': 'tok',
        'X-Trace': '7',
      });
      expect(transport.calls[0].authenticated, isFalse);
    },
  );

  group('models', () {
    test('fromJson reads every type and ignores a field it does not know', () {
      final widget = Widget.fromJson({...widgetJson('w'), 'brand_new': 1});

      expect(widget.createdAt, DateTime.utc(2026, 1, 2, 3, 4, 5));
      expect(widget.weight, 1.0);
      expect(widget.partIds, ['p1']);
      expect(widget.owner, isNull);
      expect(widget.note, isNull);
      expect(widget.metadata, {'any': 'thing'});
      expect(widget.dimensions.inValue, isNull);
    });

    test('a nested model leaves out an optional field it does not hold', () {
      expect(const Dimensions(width: 1, height: 2).toJson(), {
        'width': 1.0,
        'height': 2.0,
      });
      expect(const Dimensions(width: 1, height: 2, inValue: 'cm').toJson(), {
        'width': 1.0,
        'height': 2.0,
        'in': 'cm',
      });
    });

    test('an unknown enum value reads as unknown and cannot be sent', () {
      final widget = Widget.fromJson(widgetJson('w', status: 'melting'));

      expect(widget.status, WidgetStatus.unknown);
      expect(() => widget.status.value, throwsStateError);
      expect(WidgetStatus.fromJson('on.hold').value, 'on.hold');
    });
  });

  test(
    'the walker yields every item in order and stops at a null cursor',
    () async {
      final transport = FakeTransport([
        page([widgetJson('a'), widgetJson('b')], 'c1'),
        page([widgetJson('c')], 'c2'),
        page([], null),
        page([widgetJson('never')], null),
      ]);

      final names = await ClientServices(
        transport,
      ).widget.listAll(limit: 2).map((w) => w.name).toList();

      expect(names, ['a', 'b', 'c']);
      expect(transport.calls.map((c) => c.query['cursor']), [null, 'c1', 'c2']);
      expect(transport.calls.every((c) => c.query['limit'] == '2'), isTrue);
    },
  );

  test('the walker passes an error from a page to the listener', () async {
    final failure = Exception('page two failed');
    final transport = FakeTransport([
      page([widgetJson('a')], 'c1'),
      failure,
    ]);
    final names = <String>[];

    await expectLater(
      ClientServices(
        transport,
      ).widget.listAll().forEach((w) => names.add(w.name)),
      throwsA(same(failure)),
    );
    expect(names, ['a']);
  });

  test('a dry run sets dryRun and sends no idempotency key', () async {
    final transport = FakeTransport([
      {
        'dry_run': true,
        'status': 201,
        'result': widgetJson('w'),
        'effects': {'events': [], 'sql': []},
      },
    ]);

    final result = await ClientServices(transport).widget.dryRun.create(
      name: 'w',
      dimensions: const Dimensions(width: 1, height: 2),
    );

    final ApiCall call = transport.only;
    expect(call.dryRun, isTrue);
    expect(call.idempotent, isFalse);
    expect(call.idempotencyKey, isNull);
    expect(result.result.name, 'w');
  });

  test(
    'a form operation sends its parts as a form, and a download asks for bytes (spec 0041)',
    () async {
      final bytes = Uint8List.fromList([1, 2]);
      final transport = FakeTransport([widgetJson('w'), bytes]);
      final services = ClientServices(transport);
      final picture = OrvanoUpload.bytes([9], fileName: 'p.png');

      await services.widget.attachPicture(
        'wdg_1',
        picture: picture,
        caption: 'front',
        dimensions: Dimensions(width: 1, height: 2),
        idempotencyKey: 'key-1',
      );
      final answer = await services.widget.getPicture('wdg_1');

      final attach = transport.calls[0];
      expect(attach.operation, 'widget.attach_picture');
      expect(attach.body, isNull);
      expect(attach.form, isA<OrvanoForm>());
      expect(attach.form!.parts, {
        'picture': picture,
        'caption': 'front',
        'dimensions': {'width': 1, 'height': 2},
      });
      expect(attach.idempotencyKey, 'key-1');
      expect(attach.binaryAnswer, isFalse);
      final download = transport.calls[1];
      expect(download.operation, 'widget.get_picture');
      expect(download.binaryAnswer, isTrue);
      expect(answer, same(bytes));
    },
  );
}
