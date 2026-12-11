// Lists the topics a signed in user can see, subscribes them to one and leaves it again, as your app would.
// Run it with Dart 3.8 or later:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_EMAIL=... ORVANO_PASSWORD=... dart run email_topics.dart
import 'dart:io';

import 'package:orvano/orvano.dart';

Future<void> main() async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  final email = Platform.environment['ORVANO_EMAIL'];
  final password = Platform.environment['ORVANO_PASSWORD'];
  if (endpoint == null ||
      project == null ||
      email == null ||
      password == null) {
    stderr.writeln(
      'Set ORVANO_URL, ORVANO_PROJECT, ORVANO_EMAIL and ORVANO_PASSWORD.',
    );
    exit(1);
  }

  final orvano = Orvano(endpoint: endpoint, project: project);
  try {
    await orvano.auth.signInWithPassword(email: email, password: password);

    // Every topic the project marked self service, plus any other topic the user is on.
    final topics = await orvano.emailSubscription.list();
    for (final topic in topics.data) {
      print(
        '${topic.topic}: ${topic.name} (${topic.subscribed ? 'subscribed' : 'not subscribed'})',
      );
    }

    if (topics.data.isNotEmpty) {
      final first = topics.data.first.topic;
      await orvano.emailSubscription.subscribe(topic: first);

      // Leaving works on every topic the user can see, and the server cannot undo it.
      await orvano.emailSubscription.unsubscribe(first);
      print('left $first');
    }
  } on OrvanoApiException catch (e) {
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
