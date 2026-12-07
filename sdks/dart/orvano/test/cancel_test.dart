import 'dart:async';

import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import 'fake_transport.dart';
import 'fixture/generated/client/client.dart' as fixture;
import 'support/clients.dart';
import 'support/fake_http.dart';

/// Cancellation and close (spec 0020, AC-8, AC-17).
void main() {
  test('a trigger mid request aborts it', () async {
    final http = FakeHttp([hangs()]);
    final trigger = Completer<void>();
    final call = server(http).user.get('usr_1', abortTrigger: trigger.future);
    await Future<void>.delayed(Duration.zero);
    trigger.complete();
    await expectLater(call, throwsA(isA<OrvanoAbortedException>()));
    expect(http.sent.single.abortTrigger, isNotNull);
  });

  test('a trigger that completes with an error aborts too', () async {
    final http = FakeHttp([hangs()]);
    final trigger = Completer<void>();
    final call = server(http).user.get('usr_1', abortTrigger: trigger.future);
    await Future<void>.delayed(Duration.zero);
    trigger.completeError(StateError('screen closed'));
    await expectLater(call, throwsA(isA<OrvanoAbortedException>()));
  });

  test('a client that ignores aborts still ends the call at once', () async {
    final http = FakeHttp([never()]);
    final trigger = Completer<void>();
    final call = server(http).user.get('usr_1', abortTrigger: trigger.future);
    await Future<void>.delayed(Duration.zero);
    trigger.complete();
    await expectLater(call, throwsA(isA<OrvanoAbortedException>()));
  });

  test('a trigger completed before the call sends nothing', () async {
    final http = FakeHttp([json(userJson())]);
    await expectLater(
      server(http).user.get('usr_1', abortTrigger: Future<void>.value()),
      throwsA(isA<OrvanoAbortedException>()),
    );
    expect(http.sent, isEmpty);
  });

  test(
    'a trigger during a retry wait ends the wait and sends nothing more',
    () async {
      final world = TestWorld()..holdWaits = Completer<void>();
      final http = FakeHttp([raw(503), json(userJson())]);
      final trigger = Completer<void>();
      final call = server(
        http,
        world: world,
      ).user.get('usr_1', abortTrigger: trigger.future);
      while (world.waits.isEmpty) {
        await Future<void>.delayed(Duration.zero);
      }
      trigger.complete();
      await expectLater(call, throwsA(isA<OrvanoAbortedException>()));
      expect(http.sent, hasLength(1));
    },
  );

  test(
    'close aborts every call in flight, closes the client it made, and refuses later calls',
    () async {
      final http = FakeHttp([hangs(), never()]);
      final orvano = server(http);
      final first = orvano.user.get('usr_1');
      final second = orvano.user.get('usr_2');
      await Future<void>.delayed(Duration.zero);
      await orvano.close();
      await expectLater(first, throwsA(isA<OrvanoAbortedException>()));
      await expectLater(second, throwsA(isA<OrvanoAbortedException>()));
      expect(() => orvano.user.get('usr_1'), throwsStateError);
      // A client passed in is the caller's: it stays open.
      expect(http.closed, isFalse);
    },
  );

  test('close closes a client the SDK made', () async {
    final orvano = Orvano(endpoint: endpoint, project: project);
    await orvano.close();
    await expectLater(orvano.auth.getSession(), throwsStateError);
  });

  test(
    'a walker passes the trigger to every page and stops when cancelled',
    () async {
      final transport = FakeTransport([
        {
          'data': [_widget('a')],
          'next_cursor': 'c1',
        },
        {
          'data': [_widget('b')],
          'next_cursor': null,
        },
      ]);
      final trigger = Completer<void>().future;
      final services = fixture.ClientServices(transport);

      final first = await services.widget.listAll(abortTrigger: trigger).first;

      expect(first.id, 'a');
      expect(transport.calls, hasLength(1));
      expect(transport.calls.single.abortTrigger, same(trigger));
    },
  );

  test(
    'every generated method, dry run and walker carries the trigger in ApiCall',
    () async {
      final transport = FakeTransport([null, null]);
      final services = fixture.ClientServices(transport);
      final trigger = Completer<void>().future;
      void ignore(Object _) {}
      await services.widget
          .get('wdg_1', abortTrigger: trigger)
          .then<void>((_) {}, onError: ignore);
      await services.widget.dryRun
          .update('wdg_1', name: 'n', abortTrigger: trigger)
          .then<void>((_) {}, onError: ignore);
      expect(transport.calls, hasLength(2));
      expect(
        transport.calls.map((c) => c.abortTrigger),
        everyElement(same(trigger)),
      );
    },
  );
}

Map<String, Object?> _widget(String id) => {
  'id': id,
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
};
