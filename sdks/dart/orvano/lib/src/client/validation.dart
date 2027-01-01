/// Checks of the constructor arguments both clients share (spec 0020, AC-1, AC-2). Each throws [ArgumentError]
/// naming the parameter, before any request.
library;

final RegExp _project = RegExp(r'^prj_[0-9a-hjkmnp-tv-z]{26}$');
final RegExp _apiKey = RegExp(r'^ork_[0-9a-hjkmnp-tv-z]{48}$');
final RegExp _agentToken = RegExp(r'^ora_[0-9a-hjkmnp-tv-z]{48}$');

/// The endpoint without a trailing `/`: an absolute `https` URL with no path, query, fragment or user info; `http`
/// only for a loopback host unless [allowInsecureHttp].
String checkEndpoint(String endpoint, {required bool allowInsecureHttp}) {
  final uri = Uri.tryParse(endpoint);
  if (uri == null || !uri.hasScheme || uri.host.isEmpty) {
    throw ArgumentError.value(
      endpoint,
      'endpoint',
      'must be an absolute URL such as https://orvano.example.com',
    );
  }
  if (uri.scheme != 'https' && uri.scheme != 'http') {
    throw ArgumentError.value(endpoint, 'endpoint', 'must use https');
  }
  if (uri.scheme == 'http' && !allowInsecureHttp && !isLoopbackHost(uri.host)) {
    throw ArgumentError.value(
      endpoint,
      'endpoint',
      'must use https; plain http is allowed only for a loopback host unless allowInsecureHttp is true',
    );
  }
  if (uri.userInfo.isNotEmpty) {
    throw ArgumentError.value(endpoint, 'endpoint', 'must not hold user info');
  }
  if (uri.hasQuery || uri.hasFragment) {
    throw ArgumentError.value(
      endpoint,
      'endpoint',
      'must not have a query or a fragment',
    );
  }
  if (uri.path.isNotEmpty && uri.path != '/') {
    throw ArgumentError.value(endpoint, 'endpoint', 'must not have a path');
  }
  return '${uri.scheme}://${uri.authority}';
}

/// Refuses a path one of whose parts is empty, `.` or `..`: a URL drops such a part, so the call would reach another
/// operation than the one its caller named. Generated code escapes every argument, so only these values get here.
void checkPath(String operation, String path) {
  for (final part in path.split('/').skip(1)) {
    if (part.isEmpty || part == '.' || part == '..') {
      throw ArgumentError.value(
        path,
        'path',
        '$operation: an ID or a name in its path is empty, "." or ".."',
      );
    }
  }
}

/// `127.0.0.1`, `::1`, `localhost` and any `*.localhost` (the server's own loopback rule, spec 0012).
bool isLoopbackHost(String host) {
  final lower = host.toLowerCase();
  return lower == '127.0.0.1' ||
      lower == '::1' ||
      lower == '[::1]' ||
      lower == 'localhost' ||
      lower.endsWith('.localhost');
}

/// A project ID, `prj_` and 26 Crockford base32 characters.
String checkProject(String project) {
  if (!_project.hasMatch(project)) {
    throw ArgumentError.value(
      project,
      'project',
      'must be a project ID such as prj_01j…',
    );
  }
  return project;
}

/// A server key, `ork_` and 48 Crockford base32 characters. The message never repeats the key.
String checkApiKey(String apiKey) {
  if (!_apiKey.hasMatch(apiKey)) {
    throw ArgumentError('must be a server key that starts with ork_', 'apiKey');
  }
  return apiKey;
}

/// An agent token, `ora_` and 48 Crockford base32 characters (spec 0033). The message never repeats the token.
String checkAgentToken(String agentToken) {
  if (!_agentToken.hasMatch(agentToken)) {
    throw ArgumentError(
      'must be an agent token that starts with ora_',
      'agentToken',
    );
  }
  return agentToken;
}

/// A positive time limit.
Duration checkTimeout(Duration timeout) {
  if (timeout <= Duration.zero) {
    throw ArgumentError.value(timeout, 'timeout', 'must be positive');
  }
  return timeout;
}

/// At least one attempt.
int checkMaxAttempts(int maxAttempts) {
  if (maxAttempts < 1) {
    throw ArgumentError.value(maxAttempts, 'maxAttempts', 'must be at least 1');
  }
  return maxAttempts;
}
