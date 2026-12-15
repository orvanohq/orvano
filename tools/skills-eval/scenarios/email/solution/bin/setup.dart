// Makes the email topic `news` and the template `welcome` the first time, and leaves them alone after that.
// Run it on the backend: dart run bin/setup.dart
import 'dart:io';

import 'package:eval_app/orvano_backend.dart';
import 'package:orvano/server.dart';

Future<void> main() async {
  final orvano = backendClient();
  if (orvano == null) {
    exit(1);
  }
  try {
    try {
      await orvano.topic.get('news');
      print('topic news exists');
    } on OrvanoApiException catch (e) {
      if (e.code != OrvanoErrorCodes.emailTopicNotFound) {
        rethrow;
      }
      await orvano.topic.create(key: 'news', name: 'News');
      print('made topic news');
    }

    // {{name}} is a variable of our own: every send of this template gives it a value.
    try {
      await orvano.template.get('welcome');
      print('template welcome exists');
    } on OrvanoApiException catch (e) {
      if (e.code != OrvanoErrorCodes.emailTemplateNotFound) {
        rethrow;
      }
      await orvano.template.create(
        key: 'welcome',
        name: 'Welcome',
        subject: 'Welcome, {{name}}',
        text:
            'Hi {{name}},\n\nThanks for joining {{app_name}}. We are glad you are here.',
      );
      print('made template welcome');
    }
  } on OrvanoApiException catch (e) {
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
