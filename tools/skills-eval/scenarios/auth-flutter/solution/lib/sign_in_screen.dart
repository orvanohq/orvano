import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

/// Email and password sign in and sign up. AuthStateBuilder switches screens once a session starts.
class SignInScreen extends StatefulWidget {
  const SignInScreen({super.key});

  @override
  State<SignInScreen> createState() => _SignInScreenState();
}

class _SignInScreenState extends State<SignInScreen> {
  final _email = TextEditingController();
  final _password = TextEditingController();
  String? _error;
  bool _busy = false;

  @override
  void dispose() {
    _email.dispose();
    _password.dispose();
    super.dispose();
  }

  Future<void> _run(bool signUp) async {
    setState(() {
      _busy = true;
      _error = null;
    });
    final auth = OrvanoProvider.of(context).client.auth;
    try {
      if (signUp) {
        await auth.signUpWithPassword(email: _email.text.trim(), password: _password.text);
      } else {
        await auth.signInWithPassword(email: _email.text.trim(), password: _password.text);
      }
    } on OrvanoApiException catch (e) {
      setState(() => _error = e.detail);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('Sign in')),
    body: Padding(
      padding: const EdgeInsets.all(16),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          TextField(
            controller: _email,
            decoration: const InputDecoration(labelText: 'Email'),
            keyboardType: TextInputType.emailAddress,
            autofillHints: const [AutofillHints.email],
          ),
          TextField(
            controller: _password,
            decoration: const InputDecoration(labelText: 'Password'),
            obscureText: true,
          ),
          if (_error != null) Text(_error!, style: TextStyle(color: Theme.of(context).colorScheme.error)),
          const SizedBox(height: 16),
          FilledButton(onPressed: _busy ? null : () => _run(false), child: const Text('Sign in')),
          TextButton(onPressed: _busy ? null : () => _run(true), child: const Text('Sign up')),
        ],
      ),
    ),
  );
}
