import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'orvano_types.dart';

/// The signed in user's notes, read and written through the typed `db.table` builder (spec 0036). The note types come
/// from `orvano_types.dart`, which `orvano types --lang dart` writes.
class NotesScreen extends StatefulWidget {
  /// The notes screen.
  const NotesScreen({super.key});

  @override
  State<NotesScreen> createState() => _NotesScreenState();
}

class _NotesScreenState extends State<NotesScreen> {
  final _title = TextEditingController();
  List<Note> _notes = const [];
  bool _loading = true;
  String? _error;

  TableQuery<Note, NoteInsert, NoteUpdate> get _table =>
      OrvanoProvider.of(context).client.db.table(Tables.notes);

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (_loading) {
      _reload();
    }
  }

  @override
  void dispose() {
    _title.dispose();
    super.dispose();
  }

  Future<void> _reload() => _run(() async {
    final notes = await _table.order(Tables.notes.createdAt).limit(100).get();
    if (mounted) {
      setState(() => _notes = notes);
    }
  });

  Future<void> _run(Future<void> Function() action) async {
    setState(() => _error = null);
    try {
      await action();
    } on OrvanoException catch (error) {
      if (mounted) {
        setState(() => _error = '$error');
      }
    } finally {
      if (mounted) {
        setState(() => _loading = false);
      }
    }
  }

  Future<void> _add() async {
    final title = _title.text.trim();
    if (title.isEmpty) {
      return;
    }
    await _run(() async {
      await _table.insert(NoteInsert(title: title));
      _title.clear();
    });
    await _reload();
  }

  Future<void> _toggle(Note note) async {
    await _run(
      () => _table.update(note.id, NoteUpdate(done: note.done != true)),
    );
    await _reload();
  }

  Future<void> _delete(Note note) async {
    await _run(() => _table.delete(note.id));
    await _reload();
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('Your notes')),
    body: SafeArea(
      child: Padding(
        padding: const EdgeInsets.all(24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            TextField(
              key: const Key('note-title'),
              controller: _title,
              decoration: const InputDecoration(labelText: 'New note'),
              onSubmitted: (_) => _add(),
            ),
            const SizedBox(height: 8),
            FilledButton(onPressed: _add, child: const Text('Add note')),
            if (_error != null) ...[
              const SizedBox(height: 8),
              Text(
                _error!,
                style: TextStyle(color: Theme.of(context).colorScheme.error),
              ),
            ],
            const SizedBox(height: 16),
            Expanded(
              child: _loading
                  ? const Center(child: CircularProgressIndicator())
                  : _notes.isEmpty
                  ? const Center(child: Text('No notes yet.'))
                  : ListView(
                      children: [
                        for (final note in _notes)
                          CheckboxListTile(
                            key: ValueKey(note.id),
                            value: note.done ?? false,
                            title: Text(note.title),
                            onChanged: (_) => _toggle(note),
                            secondary: IconButton(
                              tooltip: 'Delete ${note.title}',
                              icon: const Icon(Icons.delete_outline),
                              onPressed: () => _delete(note),
                            ),
                          ),
                      ],
                    ),
            ),
          ],
        ),
      ),
    ),
  );
}
