import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

/// Sign up or sign in with an email and a password.
class SignInScreen extends StatefulWidget {
  /// The screen.
  const SignInScreen({super.key});

  @override
  State<SignInScreen> createState() => _SignInScreenState();
}

class _SignInScreenState extends State<SignInScreen> {
  final _email = TextEditingController();
  final _password = TextEditingController();
  bool _busy = false;
  String? _message;

  @override
  void dispose() {
    _email.dispose();
    _password.dispose();
    super.dispose();
  }

  /// Runs [action] and shows what went wrong. Once a session starts, the app
  /// swaps this screen for the home screen on its own (AuthStateBuilder).
  Future<void> _run(Future<void> Function(Orvano client) action) async {
    final client = OrvanoProvider.of(context).client;
    setState(() {
      _busy = true;
      _message = null;
    });
    try {
      await action(client);
    } on OrvanoApiException catch (error) {
      _say(error.detail ?? error.title ?? error.code);
    } on OrvanoException catch (error) {
      _say('$error');
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  void _say(String message) {
    if (mounted) {
      setState(() => _message = message);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('Sign in')),
    body: SafeArea(
      child: ListView(
        padding: const EdgeInsets.all(24),
        children: [
          TextField(
            key: const Key('email'),
            controller: _email,
            decoration: const InputDecoration(labelText: 'Email'),
            keyboardType: TextInputType.emailAddress,
            autofillHints: const [AutofillHints.email],
          ),
          TextField(
            key: const Key('password'),
            controller: _password,
            decoration: const InputDecoration(labelText: 'Password'),
            obscureText: true,
            autofillHints: const [AutofillHints.password],
          ),
          const SizedBox(height: 16),
          Row(
            children: [
              Expanded(
                child: FilledButton(
                  onPressed: _busy
                      ? null
                      : () => _run(
                          (client) => client.auth.signInWithPassword(
                            email: _email.text.trim(),
                            password: _password.text,
                          ),
                        ),
                  child: const Text('Sign in'),
                ),
              ),
              const SizedBox(width: 12),
              Expanded(
                child: OutlinedButton(
                  onPressed: _busy
                      ? null
                      : () => _run(
                          (client) => client.auth.signUpWithPassword(
                            email: _email.text.trim(),
                            password: _password.text,
                          ),
                        ),
                  child: const Text('Sign up'),
                ),
              ),
            ],
          ),
          if (_message case final message?) ...[
            const SizedBox(height: 24),
            Text(
              message,
              key: const Key('message'),
              style: TextStyle(color: Theme.of(context).colorScheme.error),
            ),
          ],
        ],
      ),
    ),
  );
}
