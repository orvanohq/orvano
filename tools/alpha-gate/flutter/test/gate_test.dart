import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

// Written by `orvano types --lang dart` from the gate's own server, before this test runs.
import 'package:orvano_gate_flutter/orvano_types.dart';

/// What a new Flutter app does first (spec 0102, AC-15): sign up, write a row, read it back, sign out. It runs on the
/// computer, so the session stays in memory and no link plugin starts.
void main() {
  // The test binding answers every request with 400 unless its HTTP override is taken away.
  TestWidgetsFlutterBinding.ensureInitialized();
  HttpOverrides.global = null;

  final env = Platform.environment;

  test('a Flutter app signs up, writes a note, reads it and signs out', () async {
    final orvano = await OrvanoFlutter.initialize(
      endpoint: env['ORVANO_GATE_URL']!,
      project: env['ORVANO_GATE_PROJECT']!,
      sessionStorage: MemorySessionStorage(),
      handleLinks: false,
    );
    addTearDown(orvano.dispose);
    final client = orvano.client;

    await client.auth.signUpWithPassword(
      email: env['ORVANO_GATE_EMAIL']!,
      password: env['ORVANO_GATE_PASSWORD']!,
    );
    expect(client.session.user, isNotNull);

    final notes = client.db.table(Tables.notes);
    final written = await notes.insert(const NoteInsert(title: 'From Flutter'));
    final read = await notes.get();
    expect(read.map((n) => n.id), [written.id]);
    expect(read.single.title, 'From Flutter');

    await client.session.signOut();
    expect(client.session.user, isNull);
    // Signed out, the owner rule hides the row again.
    await expectLater(
      () async => (await notes.get()).length,
      anyOf(throwsA(isA<OrvanoException>()), completion(0)),
    );
  });
}
