import 'dart:convert';
import 'dart:io';

import 'package:orvano/orvano.dart';

import 'orvano_options.dart';

/// What the user asked for on the command line.
final class Command {
  /// A parsed command.
  const Command(this.action, this.email);

  /// `sign-up` or `sign-in`.
  final String action;

  /// The user's email.
  final String email;
}

/// The usage line.
const String usage =
    'Usage: dart run bin/main.dart sign-up|sign-in <email>\n'
    'The password comes from ORVANO_PASSWORD, or one line of standard input.';

/// Reads `sign-up <email>` or `sign-in <email>`; null when the arguments are anything else.
Command? parse(List<String> arguments) {
  if (arguments.length != 2) {
    return null;
  }
  final action = arguments[0];
  final email = arguments[1].trim();
  if ((action != 'sign-up' && action != 'sign-in') || !email.contains('@')) {
    return null;
  }
  return Command(action, email);
}

/// Runs [arguments] and answers the exit code.
Future<int> run(List<String> arguments) async {
  final command = parse(arguments);
  if (command == null) {
    stderr.writeln(usage);
    return 2;
  }

  final password = Platform.environment['ORVANO_PASSWORD'] ?? _readPassword();
  if (password == null || password.isEmpty) {
    stderr.writeln('No password: set ORVANO_PASSWORD or type it.');
    return 2;
  }

  final endpoint = Platform.environment['ORVANO_URL'] ?? defaultOrvanoUrl;
  final orvano = Orvano(
    endpoint: endpoint,
    project: Platform.environment['ORVANO_PROJECT'] ?? defaultOrvanoProject,
    // Plain http only for a local server, such as orvano dev.
    allowInsecureHttp: endpoint.startsWith('http://'),
  );
  try {
    // The answer holds the session's tokens: keep them out of logs and output.
    final signedIn = command.action == 'sign-up'
        ? await orvano.auth.signUpWithPassword(
            email: command.email,
            password: password,
          )
        : await orvano.auth.signInWithPassword(
            email: command.email,
            password: password,
          );
    stdout.writeln(
      'Signed in as ${signedIn.user.email} (${signedIn.user.id}).',
    );
    return 0;
  } on OrvanoApiException catch (error) {
    stderr.writeln(
      '${error.code}: ${error.detail ?? error.title ?? 'the server refused it'}',
    );
    if (error.hint != null) {
      stderr.writeln(error.hint);
    }
    return 1;
  } on OrvanoException catch (error) {
    stderr.writeln('Could not reach Orvano: $error');
    return 1;
  } finally {
    await orvano.close();
  }
}

String? _readPassword() {
  if (stdin.hasTerminal) {
    stdout.write('Password: ');
    stdin.echoMode = false;
  }
  try {
    return stdin.readLineSync(encoding: utf8);
  } finally {
    if (stdin.hasTerminal) {
      stdin.echoMode = true;
      stdout.writeln();
    }
  }
}
