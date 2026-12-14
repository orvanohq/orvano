// Starts Orvano before the first frame, hands it to every screen, and shows the sign in screen or the signed in
// screen from the user's state. Run it with
// flutter run --dart-define=ORVANO_URL=https://orvano.example.com --dart-define=ORVANO_PROJECT=prj_...
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'sign_in_screen.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  final orvano = await OrvanoFlutter.initialize(
    endpoint: const String.fromEnvironment('ORVANO_URL'),
    project: const String.fromEnvironment('ORVANO_PROJECT'),
  );
  runApp(OrvanoProvider(orvano: orvano, child: const App()));
}

class App extends StatelessWidget {
  const App({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'Eval app',
    home: AuthStateBuilder(
      builder: (context, state) {
        final user = state.session?.user;
        if (user == null) {
          return const SignInScreen();
        }
        return Scaffold(
          appBar: AppBar(title: const Text('Account')),
          body: Center(child: Text(user.email ?? '')),
          floatingActionButton: FloatingActionButton.extended(
            onPressed: () => OrvanoProvider.of(context).client.session.signOut(),
            label: const Text('Sign out'),
          ),
        );
      },
    ),
  );
}
