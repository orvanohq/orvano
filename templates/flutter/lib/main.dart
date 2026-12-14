import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'endpoint.dart';
import 'home_screen.dart';
import 'orvano_options.dart';
import 'sign_in_screen.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  final endpoint = endpointFor(orvanoUrl, defaultTargetPlatform);
  final orvano = await OrvanoFlutter.initialize(
    endpoint: endpoint,
    project: orvanoProject,
    // Plain http only for a server on your own machine; see README.md.
    allowInsecureHttp: endpoint.startsWith('http://'),
  );
  runApp(OrvanoProvider(orvano: orvano, child: const App()));
}

/// The app: the sign in screen, or the home screen once signed in.
class App extends StatelessWidget {
  /// The app.
  const App({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'Orvano app',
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
