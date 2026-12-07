// The sign in screen: Google, Apple, and a code sent by email. Each sign in
// answers the user, or null when the person cancels; AuthStateBuilder then
// shows the signed in screen on its own.
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

class SignInScreen extends StatefulWidget {
  const SignInScreen({super.key});

  @override
  State<SignInScreen> createState() => _SignInScreenState();
}

class _SignInScreenState extends State<SignInScreen> {
  final _email = TextEditingController();
  final _code = TextEditingController();
  String? _error;

  @override
  void dispose() {
    _email.dispose();
    _code.dispose();
    super.dispose();
  }

  Future<void> _run(Future<void> Function(OrvanoFlutter orvano) action) async {
    final orvano = OrvanoProvider.of(context);
    try {
      await action(orvano);
    } on OrvanoSignInException catch (error) {
      // sdk.sign_in_in_progress, sdk.sign_in_failed, sdk.sign_in_unavailable,
      // sdk.sign_in_not_configured, or the server's code from a browser sign in.
      setState(() => _error = error.code);
    } on OrvanoApiException catch (error) {
      // Orvano refused, for example auth.oauth_no_account or auth.passcode_invalid.
      setState(() => _error = error.hint ?? error.code);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    body: ListView(
      padding: const EdgeInsets.all(24),
      children: [
        FilledButton(
          // The native sheet on iOS and Android.
          onPressed: () => _run((orvano) => orvano.signInWithGoogle()),
          child: const Text('Continue with Google'),
        ),
        OutlinedButton(
          // Apple's sheet on iOS, a browser tab on Android.
          onPressed: () => _run((orvano) => orvano.signInWithApple()),
          child: const Text('Continue with Apple'),
        ),
        TextField(
          controller: _email,
          decoration: const InputDecoration(labelText: 'Email'),
        ),
        TextButton(
          onPressed: () => _run(
            (orvano) => orvano.client.auth.sendPasscode(email: _email.text),
          ),
          child: const Text('Email me a code'),
        ),
        TextField(
          controller: _code,
          decoration: const InputDecoration(labelText: 'Code'),
        ),
        TextButton(
          onPressed: () => _run(
            (orvano) => orvano.client.auth.signInWithPasscode(
              email: _email.text,
              code: _code.text,
            ),
          ),
          child: const Text('Sign in with the code'),
        ),
        if (_error case final error?) Text(error),
      ],
    ),
  );
}
