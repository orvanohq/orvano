// Creates a user with a server key, first as a dry run, then for real with an idempotency key, and starts a session
// for them. Run it on your own server, never in an app: the key holds the project's secrets.
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_KEY=ork_... dart run server_key.dart
import 'dart:io';

import 'package:orvano/server.dart';

Future<void> main() async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  final apiKey = Platform.environment['ORVANO_KEY'];
  if (endpoint == null || project == null || apiKey == null) {
    stderr.writeln('Set ORVANO_URL, ORVANO_PROJECT and ORVANO_KEY.');
    exit(1);
  }

  final orvano = OrvanoServer(
    endpoint: endpoint,
    project: project,
    apiKey: apiKey,
  );
  try {
    final email = 'sample-${DateTime.now().millisecondsSinceEpoch}@example.com';

    // A dry run checks the request and answers what would happen, but changes nothing.
    final dry = await orvano.user.dryRun.create(email: email);
    print('would create ${dry.result.email}');

    // The same idempotency key on a retry answers the first result, so a repeated create makes one user.
    final user = await orvano.user.create(
      email: email,
      idempotencyKey: 'create-$email',
    );

    // Starts a session for the user. The server client keeps its key: it never adopts these tokens.
    final tokens = await orvano.user.createSession(user.id);
    print('session ${tokens.session.id} for ${user.id}');
  } on OrvanoApiException catch (e) {
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
