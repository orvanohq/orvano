import 'dart:async';

import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'home_screen.dart';
import 'reset_password_screen.dart';
import 'sign_in_screen.dart';

/// Set with `--dart-define`; see README.md.
const String orvanoUrl = String.fromEnvironment('ORVANO_URL');
const String orvanoProject = String.fromEnvironment('ORVANO_PROJECT');
const String googleIosClientId = String.fromEnvironment('GOOGLE_IOS_CLIENT_ID');
const String googleServerClientId = String.fromEnvironment(
  'GOOGLE_SERVER_CLIENT_ID',
);

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  if (orvanoUrl.isEmpty || orvanoProject.isEmpty) {
    runApp(const _MissingConfig());
    return;
  }
  final orvano = await OrvanoFlutter.initialize(
    endpoint: orvanoUrl,
    project: orvanoProject,
    // Without Google IDs, Google sign in runs in a browser tab instead.
    google: googleServerClientId.isEmpty
        ? null
        : OrvanoGoogleOptions(
            iosClientId: googleIosClientId.isEmpty ? null : googleIosClientId,
            serverClientId: googleServerClientId,
          ),
    appScheme: 'com.orvano.example',
    // Only for the SDK test server over plain http (10.0.2.2 on the emulator).
    allowInsecureHttp: orvanoUrl.startsWith('http://'),
  );
  runApp(OrvanoProvider(orvano: orvano, child: const ExampleApp()));
}

/// The sample: a sign in screen, or the home screen once signed in.
class ExampleApp extends StatefulWidget {
  /// The app.
  const ExampleApp({super.key});

  @override
  State<ExampleApp> createState() => _ExampleAppState();
}

class _ExampleAppState extends State<ExampleApp> {
  final _navigator = GlobalKey<NavigatorState>();
  final _messenger = GlobalKey<ScaffoldMessengerState>();
  StreamSubscription<AuthLinkResult>? _links;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    _links ??= OrvanoProvider.of(context).linkResults.listen(
      _onLink,
      onError: (Object error) => _show('That link did not work: $error'),
    );
  }

  @override
  void dispose() {
    _links?.cancel();
    super.dispose();
  }

  void _onLink(AuthLinkResult result) {
    switch (result.action) {
      case AuthLinkAction.resetPassword:
        _navigator.currentState?.push(
          MaterialPageRoute<void>(
            builder: (_) => ResetPasswordScreen(token: result.token),
          ),
        );
      case AuthLinkAction.verifyEmail:
        _show('Your email is verified.');
      case AuthLinkAction.magicLink:
      case AuthLinkAction.oauth:
      case AuthLinkAction.unknown:
        break;
    }
  }

  void _show(String message) =>
      _messenger.currentState?.showSnackBar(SnackBar(content: Text(message)));

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'Orvano example',
    navigatorKey: _navigator,
    scaffoldMessengerKey: _messenger,
    theme: ThemeData(colorSchemeSeed: const Color(0xFF3D5AFE)),
    home: AuthStateBuilder(
      builder: (context, state) {
        final session = state.session;
        return session == null
            ? const SignInScreen()
            : HomeScreen(user: session.user);
      },
    ),
  );
}

class _MissingConfig extends StatelessWidget {
  const _MissingConfig();

  @override
  Widget build(BuildContext context) => const MaterialApp(
    home: Scaffold(
      body: Center(
        child: Padding(
          padding: EdgeInsets.all(24),
          child: Text(
            'Run with --dart-define=ORVANO_URL=... '
            '--dart-define=ORVANO_PROJECT=prj_...',
          ),
        ),
      ),
    ),
  );
}
