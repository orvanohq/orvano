@TestOn('vm')
library;

import 'dart:async';
import 'dart:typed_data';

import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:orvano/src/client/orvano_server.dart';
import 'package:test/test.dart';

import 'support/clients.dart';

/// A client and a kept abort trigger hold nothing of a call that ended (spec 0020, AC-8, AC-17).
void main() {
  OrvanoServer downloads() => createOrvanoServer(
    endpoint: endpoint,
    project: project,
    apiKey: serverKey,
    httpClient: MockClient(
      (request) async => http.Response.bytes(Uint8List(64 * 1024), 200),
    ),
  );

  /// How many of 50 answers are still in memory after a collection.
  Future<int> alive(Future<Uint8List> Function() download) async {
    final answers = <WeakReference<Uint8List>>[];
    for (var i = 0; i < 50; i++) {
      answers.add(WeakReference(await download()));
    }
    int count() => answers.where((answer) => answer.target != null).length;
    // Dart has no call that collects, so memory is asked for until the answers are gone or it is clear they stay.
    final pressure = <Uint8List>[];
    for (var round = 0; round < 400 && count() > 0; round++) {
      pressure.add(Uint8List(4 * 1024 * 1024));
      if (pressure.length > 8) {
        pressure.clear();
      }
      await Future<void>.delayed(Duration.zero);
    }
    return count();
  }

  test('an open client lets go of every answer it gave', () async {
    final orvano = downloads();
    expect(await alive(() => orvano.file.download('photos', 'fil_1')), 0);
    await orvano.close();
  });

  test('a trigger used for many calls holds none of their answers', () async {
    final orvano = downloads();
    final trigger = Completer<void>();
    expect(
      await alive(
        () => orvano.file.download(
          'photos',
          'fil_1',
          abortTrigger: trigger.future,
        ),
      ),
      0,
    );
    trigger.complete();
    await orvano.close();
  });
}
