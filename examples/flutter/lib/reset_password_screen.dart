import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

/// Reached from an emailed `reset_password` link: pick a new password.
class ResetPasswordScreen extends StatefulWidget {
  /// The screen for the link's [token].
  const ResetPasswordScreen({super.key, required this.token});

  /// The reset token from the link.
  final String token;

  @override
  State<ResetPasswordScreen> createState() => _ResetPasswordScreenState();
}

class _ResetPasswordScreenState extends State<ResetPasswordScreen> {
  final _password = TextEditingController();
  bool _busy = false;
  String? _message;

  @override
  void dispose() {
    _password.dispose();
    super.dispose();
  }

  Future<void> _reset() async {
    final orvano = OrvanoProvider.of(context);
    final navigator = Navigator.of(context);
    setState(() => _busy = true);
    try {
      // The answer signs the person in, so the home screen shows under this one.
      await orvano.client.auth.resetPassword(
        token: widget.token,
        password: _password.text,
      );
      navigator.pop();
    } on OrvanoApiException catch (error) {
      setState(() => _message = error.hint ?? error.title ?? error.code);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('New password')),
    body: SafeArea(
      child: ListView(
        padding: const EdgeInsets.all(24),
        children: [
          TextField(
            controller: _password,
            decoration: const InputDecoration(labelText: 'New password'),
            obscureText: true,
            autofillHints: const [AutofillHints.newPassword],
          ),
          const SizedBox(height: 16),
          FilledButton(
            onPressed: _busy ? null : _reset,
            child: const Text('Save and sign in'),
          ),
          if (_message case final message?) ...[
            const SizedBox(height: 16),
            Text(message),
          ],
        ],
      ),
    ),
  );
}
