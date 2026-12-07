import '../generated/client/models.dart';

/// What an emailed Orvano link asks for (spec 0020, AC-16).
enum AuthLinkAction {
  /// `verify_email`: [OrvanoSession.handleLink] already verified the email.
  verifyEmail,

  /// `reset_password`: ask the user for a new password, then call `auth.resetPassword(token: …, password: …)`.
  resetPassword,

  /// `magic_link`: [OrvanoSession.handleLink] already signed the user in (spec 0021).
  magicLink,

  /// An action this version of the SDK does not know; [AuthLinkResult.actionName] holds it.
  unknown,
}

/// What [OrvanoSession.handleLink] read from a link. `toString` never shows the token.
final class AuthLinkResult {
  /// A read link.
  const AuthLinkResult({
    required this.action,
    required this.actionName,
    required this.token,
    required this.cleanLink,
    this.user,
  });

  /// What the link asks for.
  final AuthLinkAction action;

  /// The raw `orvano_action`, such as `reset_password`.
  final String actionName;

  /// The raw `orvano_token`.
  final String token;

  /// For [AuthLinkAction.verifyEmail]: the user whose email is now verified; for [AuthLinkAction.magicLink]: the
  /// signed in user.
  final User? user;

  /// The link without `orvano_token` and `orvano_action`, to show instead of it.
  final Uri cleanLink;

  @override
  String toString() =>
      'AuthLinkResult(${action.name}, $actionName, $cleanLink)';
}

const String _tokenName = 'orvano_token';
const String _actionName = 'orvano_action';

/// Reads a link without calling anything, or null when it is not an Orvano link.
AuthLinkResult? readAuthLink(Uri link) {
  final query = link.queryParametersAll;
  final token = query[_tokenName]?.first;
  final actionName = query[_actionName]?.first;
  if (token == null || token.isEmpty || actionName == null) {
    return null;
  }
  return AuthLinkResult(
    action: switch (actionName) {
      'verify_email' => AuthLinkAction.verifyEmail,
      'reset_password' => AuthLinkAction.resetPassword,
      'magic_link' => AuthLinkAction.magicLink,
      _ => AuthLinkAction.unknown,
    },
    actionName: actionName,
    token: token,
    cleanLink: cleanAuthLink(link),
  );
}

/// The link with every `orvano_token` and `orvano_action` pair removed from the raw query (the rest kept as written,
/// in order), no `?` when nothing is left, and the fragment kept.
Uri cleanAuthLink(Uri link) {
  final text = link.toString();
  final hash = text.indexOf('#');
  final fragment = hash < 0 ? '' : text.substring(hash);
  final beforeFragment = hash < 0 ? text : text.substring(0, hash);
  final question = beforeFragment.indexOf('?');
  if (question < 0) {
    return link;
  }
  final base = beforeFragment.substring(0, question);
  final kept = beforeFragment.substring(question + 1).split('&').where((pair) {
    final name = Uri.decodeQueryComponent(pair.split('=').first);
    return name != _tokenName && name != _actionName;
  }).toList();
  final rest = kept.join('&');
  return Uri.parse('$base${rest.isEmpty ? '' : '?$rest'}$fragment');
}
