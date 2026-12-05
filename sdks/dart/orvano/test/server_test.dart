import 'package:orvano/orvano.dart' show ProjectScope;
import 'package:test/test.dart';

import 'fake_transport.dart';
import 'fixture/generated/server/server.dart';

void main() {
  test('a server service has the client methods and its own', () async {
    final transport = FakeTransport([
      {
        'id': 'wdg_1',
        'name': 'w',
        'status': 'active',
        'shape': 'round',
        'weight': 1,
        'count': 2,
        'archived': false,
        'created_at': '2026-01-02T03:04:05Z',
        'expires_at': null,
        'owner': null,
        'part_ids': <String>[],
        'label': 'l',
        'metadata': null,
        'dimensions': {'width': 1, 'height': 2},
      },
      null,
    ]);
    final services = ServerServices(transport);

    await services.widget.get('wdg_1');
    await services.widget.delete('wdg_1', idempotencyKey: 'key-1');

    expect(transport.calls.map((c) => c.operation), [
      'widget.get',
      'widget.delete',
    ]);
    expect(transport.calls[1].method, 'DELETE');
    expect(transport.calls[1].idempotencyKey, 'key-1');
  });

  test(
    'the server dry run view holds the client dry runs and its own',
    () async {
      final effects = {'events': <Object?>[], 'sql': <Object?>[]};
      final transport = FakeTransport([
        {'dry_run': true, 'status': 204, 'result': {}, 'effects': effects},
      ]);
      final widget = ServerServices(transport).widget;

      expect(widget.dryRun, isA<WidgetServerDryRun>());
      final result = await widget.dryRun.delete('wdg_1');

      expect(result.status, 204);
      expect(transport.only.operation, 'widget.delete');
      expect(transport.only.dryRun, isTrue);
      expect(transport.only.idempotent, isFalse);
    },
  );

  test('a secret answer and an optional project are flagged', () async {
    final transport = FakeTransport([
      {'secret': 's'},
      {'teeth': 3, 'made_at': '2026-01-02T03:04:05Z'},
    ]);
    final gadget = ServerServices(transport).gadget;

    await gadget.reveal('gdg_1');
    await gadget.get('gdg_1');

    expect(transport.calls[0].secretResponse, isTrue);
    expect(transport.calls[0].path, '/v1/gadgets/gdg_1/reveal');
    expect(transport.calls[1].projectScope, ProjectScope.optional);
  });
}
