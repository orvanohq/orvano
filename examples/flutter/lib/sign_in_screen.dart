import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

/// Sign up or sign in: password, an emailed code, Google or Apple.
class SignInScreen extends StatefulWidget {
  /// The screen.
  const SignInScreen({super.key});

  @override
  State<SignInScreen> createState() => _SignInScreenState();
}

class _SignInScreenState extends State<SignInScreen> {
  final _email = TextEditingController();
  final _password = TextEditingController();
  final _code = TextEditingController();
  bool _codeSent = false;
  bool _busy = false;
  String? _message;

  @override
  void dispose() {
    _email.dispose();
    _password.dispose();
    _code.dispose();
    super.dispose();
  }

  /// Runs [action], showing what went wrong. A signed in session swaps this
  /// screen for the home screen on its own (AuthStateBuilder).
  Future<void> _run(Future<void> Function(OrvanoFlutter orvano) action) async {
    final orvano = OrvanoProvider.of(context);
    setState(() {
      _busy = true;
      _message = null;
    });
    try {
      await action(orvano);
    } on OrvanoApiException catch (error) {
      _say(error.hint ?? error.title ?? error.code);
    } on OrvanoSignInException catch (error) {
      _say(error.message);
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
  Widget build(BuildContext context) {
    final apple =
        !kIsWeb &&
        (defaultTargetPlatform == TargetPlatform.iOS ||
            defaultTargetPlatform == TargetPlatform.android);
    return Scaffold(
      appBar: AppBar(title: const Text('Orvano example')),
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
                            (o) => o.client.auth.signInWithPassword(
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
                            (o) => o.client.auth.signUpWithPassword(
                              email: _email.text.trim(),
                              password: _password.text,
                            ),
                          ),
                    child: const Text('Sign up'),
                  ),
                ),
              ],
            ),
            const Divider(height: 40),
            if (!_codeSent)
              OutlinedButton(
                onPressed: _busy
                    ? null
                    : () => _run((o) async {
                        await o.client.auth.sendPasscode(
                          email: _email.text.trim(),
                        );
                        setState(() => _codeSent = true);
                      }),
                child: const Text('Email me a sign in code'),
              )
            else ...[
              TextField(
                key: const Key('code'),
                controller: _code,
                decoration: const InputDecoration(labelText: 'Code'),
                keyboardType: TextInputType.number,
                autofillHints: const [AutofillHints.oneTimeCode],
              ),
              const SizedBox(height: 12),
              FilledButton(
                onPressed: _busy
                    ? null
                    : () => _run(
                        (o) => o.client.auth.signInWithPasscode(
                          email: _email.text.trim(),
                          code: _code.text.trim(),
                        ),
                      ),
                child: const Text('Sign in with the code'),
              ),
            ],
            const Divider(height: 40),
            OutlinedButton(
              onPressed: _busy ? null : () => _run((o) => o.signInWithGoogle()),
              child: const Text('Continue with Google'),
            ),
            if (apple) ...[
              const SizedBox(height: 12),
              OutlinedButton(
                onPressed: _busy
                    ? null
                    : () => _run((o) => o.signInWithApple()),
                child: const Text('Continue with Apple'),
              ),
            ],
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
}
