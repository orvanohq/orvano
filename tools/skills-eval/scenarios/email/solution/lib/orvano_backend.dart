// The backend's Orvano client: the server key, the server's address and the project come from the environment only,
// never from a file in the app.
import 'dart:io';

import 'package:orvano/server.dart';

/// A server client from `ORVANO_URL`, `ORVANO_PROJECT` and `ORVANO_SERVER_KEY`, or null after telling the person
/// which are missing.
OrvanoServer? backendClient() {
  final env = Platform.environment;
  final endpoint = env['ORVANO_URL'];
  final project = env['ORVANO_PROJECT'];
  final apiKey = env['ORVANO_SERVER_KEY'];
  if (endpoint == null || project == null || apiKey == null) {
    stderr.writeln(
      'Set ORVANO_URL, ORVANO_PROJECT and ORVANO_SERVER_KEY (a server key with email.read and email.write).',
    );
    return null;
  }
  return OrvanoServer(endpoint: endpoint, project: project, apiKey: apiKey);
}
