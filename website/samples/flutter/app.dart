// Starts Orvano when the app starts, hands it to every screen, and shows the
// sign in screen or the home screen from the user's state. Run it with
// flutter run --dart-define=ORVANO_URL=https://orvano.example.com --dart-define=ORVANO_PROJECT=prj_...
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'native_sign_in.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();

  // Restores the session kept in the keychain (iOS) or encrypted storage
  // (Android) before the first frame, and starts handling emailed links.
  final orvano = await OrvanoFlutter.initialize(
    endpoint: const String.fromEnvironment('ORVANO_URL'),
    project: const String.fromEnvironment('ORVANO_PROJECT'),
    google: const OrvanoGoogleOptions(
      iosClientId: '1234-ios.apps.googleusercontent.com',
      serverClientId: '1234-web.apps.googleusercontent.com',
    ),
    // Your bundle ID; the browser sign in returns to com.example.app://auth.
    appScheme: 'com.example.app',
  );

  runApp(OrvanoProvider(orvano: orvano, child: const App()));
}

class App extends StatelessWidget {
  const App({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    // The first frame already shows the restored user. It rebuilds when the
    // person signs in or out, not when a token is refreshed.
    home: AuthStateBuilder(
      builder: (context, state) {
        final user = state.session?.user;
        if (user == null) {
          return const SignInScreen();
        }
        return Scaffold(
          body: Center(child: Text('Signed in as ${user.email}')),
          floatingActionButton: FloatingActionButton.extended(
            onPressed: () =>
                OrvanoProvider.of(context).client.session.signOut(),
            label: const Text('Sign out'),
          ),
        );
      },
    ),
  );
}
