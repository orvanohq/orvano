import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'notes_screen.dart';

/// The signed in screen: who you are, your notes, and a sign out button.
class HomeScreen extends StatelessWidget {
  /// The screen for [user].
  const HomeScreen({super.key, required this.user});

  /// The signed in user.
  final User user;

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('Signed in')),
    body: SafeArea(
      child: Padding(
        padding: const EdgeInsets.all(24),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text(
              user.email ?? user.id,
              key: const Key('user-email'),
              style: Theme.of(context).textTheme.titleLarge,
            ),
            const SizedBox(height: 8),
            Text(user.emailVerified ? 'Email verified' : 'Email not verified'),
            const SizedBox(height: 24),
            OutlinedButton(
              onPressed: () => Navigator.of(context).push(
                MaterialPageRoute<void>(builder: (_) => const NotesScreen()),
              ),
              child: const Text('Your notes'),
            ),
            const SizedBox(height: 12),
            FilledButton(
              onPressed: () =>
                  OrvanoProvider.of(context).client.session.signOut(),
              child: const Text('Sign out'),
            ),
          ],
        ),
      ),
    ),
  );
}
