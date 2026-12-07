// Signs a user up with an email and a password, reads the session, then signs out. Run it with Dart 3.8 or later;
// it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... dart run client_sign_in.dart
import 'dart:io';

import 'package:orvano/orvano.dart';

Future<void> main() async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  if (endpoint == null || project == null) {
    stderr.writeln(
      "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
    );
    exit(1);
  }

  // Memory storage is the default. A Flutter app passes its own SessionStorage, so the session survives a restart.
  final orvano = Orvano(endpoint: endpoint, project: project);
  final watching = orvano.session.changes.listen((state) {
    print('session: ${state.event.name}');
  });

  final email = 'sample-${DateTime.now().millisecondsSinceEpoch}@example.com';
  try {
    // The answer carries a session, so the client adopts it: later calls send its access token and refresh it.
    await orvano.auth.signUpWithPassword(
      email: email,
      password: 'a long sample password',
    );
    final current = await orvano.auth.getSession();
    print('signed in as ${current.user.email}');

    await orvano.session.signOut();
  } on OrvanoApiException catch (e) {
    // Every API error has a stable code and a hint; field errors name the field to fix.
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    for (final field in e.fieldErrors) {
      stderr.writeln('  ${field.field}: ${field.code}');
    }
    exitCode = 1;
  } on OrvanoNetworkException catch (e) {
    stderr.writeln(
      e.isTimeout ? 'The server took too long.' : 'Cannot reach the server.',
    );
    exitCode = 1;
  } finally {
    await watching.cancel();
    await orvano.close();
  }
}
