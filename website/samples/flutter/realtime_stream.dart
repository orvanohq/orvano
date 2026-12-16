// A screen that keeps the user's notes live: a StreamBuilder shows the
// channel's latest change, and every change (or a sign that one may have been
// missed) reads the list again. OrvanoFlutter disconnects while the app is
// paused and resumes when it comes back.
import 'dart:async';

import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

class LiveNotes extends StatefulWidget {
  const LiveNotes({super.key});

  @override
  State<LiveNotes> createState() => _LiveNotesState();
}

class _LiveNotesState extends State<LiveNotes> {
  RealtimeChannel? _notes;
  Future<List<Map<String, Object?>>>? _rows;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (_notes == null) {
      // Open the channel and listen before the first read, so nothing
      // written in between is missed.
      final notes = OrvanoProvider.of(
        context,
      ).client.realtime.channel('db.default.notes');
      notes.stream.listen((_) => _reload(), onError: (Object _) {});
      _notes = notes;
      _reload();
    }
  }

  void _reload() {
    final orvano = OrvanoProvider.of(context).client;
    setState(() => _rows = orvano.db.from('notes').get());
  }

  @override
  void dispose() {
    // Unsubscribes; the socket closes a second after the last channel.
    unawaited(_notes?.close());
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Column(
    children: [
      StreamBuilder<RealtimeMessage>(
        stream: _notes!.stream,
        builder: (context, snapshot) => Text(switch (snapshot) {
          // The channel failed for good, such as realtime.channel_forbidden.
          AsyncSnapshot(:final error?) => '$error',
          AsyncSnapshot(data: RealtimeEvent(:final type)) => 'Last: $type',
          AsyncSnapshot(data: RealtimeResync()) => 'Caught up again',
          _ => 'Live',
        }),
      ),
      Expanded(
        child: FutureBuilder<List<Map<String, Object?>>>(
          future: _rows,
          builder: (context, rows) => ListView(
            children: [
              for (final row in rows.data ?? const <Map<String, Object?>>[])
                ListTile(title: Text('${row['title']}')),
            ],
          ),
        ),
      ),
    ],
  );
}
