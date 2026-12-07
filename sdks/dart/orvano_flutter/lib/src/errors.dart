/// A Google or Apple sign in that did not reach the server, or that the server's
/// redirect reported as failed (spec 0025, AC-17). Server problems stay
/// `OrvanoApiException`.
///
/// It never holds a token, so printing one is always safe.
final class OrvanoSignInException implements Exception {
  /// A sign in failure with a stable [code].
  const OrvanoSignInException(this.code, this.message);

  /// A sign in is already running: wait for it to finish.
  static const String inProgress = 'sdk.sign_in_in_progress';

  /// The native sign in sheet failed (not a cancel); [message] names the
  /// plugin's code.
  static const String failed = 'sdk.sign_in_failed';

  /// Native sign in runs only on iOS and Android.
  static const String unavailable = 'sdk.sign_in_unavailable';

  /// The browser sign in needs `appScheme` in `OrvanoFlutter.initialize`.
  static const String notConfigured = 'sdk.sign_in_not_configured';

  /// The stable code: one of the constants above, or an Orvano error code such
  /// as `auth.oauth_failed` from a browser sign in.
  final String code;

  /// What happened, for a developer; never shown to users as is.
  final String message;

  @override
  String toString() => 'OrvanoSignInException($code): $message';
}
