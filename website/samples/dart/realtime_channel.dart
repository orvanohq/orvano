// Live notes with the Dart SDK: a signed in user listens to their notes, writes one, and sees it arrive; the client
// reconnects and resumes on its own. Run it with Dart 3.8 or later:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... dart run realtime_channel.dart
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

  final orvano = Orvano(endpoint: endpoint, project: project);
  await orvano.auth.signUpWithPassword(
    email: 'sample-${DateTime.now().millisecondsSinceEpoch}@example.com',
    password: 'a long sample password',
  );
  orvano.realtime.statusChanges.listen(
    (status) => print('realtime: ${status.name}'),
  );

  // One socket for every channel. A filter keeps only rows whose columns all equal these values.
  final notes = orvano.realtime.channel(
    'db.default.notes',
    filter: {'done': false},
  );

  // A broadcast stream: listen before you fetch, so nothing written in between is missed.
  notes.stream.listen(
    (message) {
      switch (message) {
        case RealtimeEvent(:final type, :final data):
          print('$type $data');
        case RealtimeResync(:final reason):
          // After a drop the server could not replay what was missed: fetch the list again.
          print('fetch the notes again ($reason)');
      }
    },
    // The channel failed for good, such as realtime.channel_forbidden; the stream then closes.
    onError: (Object error) => print('$error'),
  );

  // Fetch once the channel is subscribed, then write a note that arrives as an event.
  await notes.statusChanges.firstWhere((s) => s == ChannelStatus.subscribed);
  final rows = await orvano.db.from('notes').get();
  print('${rows.length} notes on screen');
  await orvano.row.create('default', 'notes', values: {'title': 'Buy milk'});

  // Presence: who is here, each with a small state, sent again after every reconnect.
  final room = orvano.realtime.presence('doc.42');
  room.track({'name': 'Ada'});
  room.stream.listen(
    (change) => print('${change.event.name}: ${change.members.length} here'),
  );

  await Future<void>.delayed(const Duration(seconds: 5));
  // Closes every channel and the socket.
  await orvano.close();
}
