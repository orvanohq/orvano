// Sends the `welcome` template to one user, with their name as the template's variable.
// Run it on the backend: dart run bin/send_welcome.dart <user_id> <name>
import 'dart:io';

import 'package:eval_app/orvano_backend.dart';
import 'package:orvano/server.dart';

Future<void> main(List<String> args) async {
  if (args.length != 2 || !args[0].startsWith('usr_') || args[1].isEmpty) {
    stderr.writeln('Usage: dart run bin/send_welcome.dart <user_id> <name>');
    exit(64);
  }
  final orvano = backendClient();
  if (orvano == null) {
    exit(1);
  }
  try {
    // A user_ids send is for mail the user expects. The name is a value, never template text, so it is safe to
    // pass as the person typed it.
    final send = await orvano.email.send(
      userIds: [args[0]],
      template: 'welcome',
      variables: {'name': args[1]},
    );
    print('send ${send.id} is ${send.status}');
  } on OrvanoApiException catch (e) {
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
