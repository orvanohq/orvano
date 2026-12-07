import 'dart:math';

import 'package:app_links/app_links.dart';
import 'package:flutter_web_auth_2/flutter_web_auth_2.dart';
import 'package:google_sign_in_platform_interface/google_sign_in_platform_interface.dart';
import 'package:sign_in_with_apple/sign_in_with_apple.dart';

/// Asks Apple's sign in sheet for a credential.
typedef AppleSheet =
    Future<AuthorizationCredentialAppleID> Function({
      required List<AppleIDAuthorizationScopes> scopes,
      required String nonce,
    });

/// Opens an in app browser tab and answers the address it returned to.
typedef BrowserTab =
    Future<String> Function({
      required String url,
      required String callbackUrlScheme,
    });

/// The small seams between the package and its plugins (spec 0025, AC-19), so
/// unit tests run every path with fakes and no device. Internal: the library
/// does not export it.
final class PluginSeams {
  /// The seams; each one left out uses the real plugin.
  PluginSeams({
    GoogleSignInPlatform Function()? google,
    AppleSheet? apple,
    BrowserTab? browser,
    Stream<Uri> Function()? links,
    Random? random,
  }) : google = google ?? (() => GoogleSignInPlatform.instance),
       apple = apple ?? _apple,
       browser = browser ?? _browser,
       links = links ?? (() => AppLinks().uriLinkStream),
       random = random ?? Random.secure();

  /// The seams the package uses; tests replace them.
  static PluginSeams instance = PluginSeams();

  /// Google's platform implementation (never the app facing `GoogleSignIn`).
  final GoogleSignInPlatform Function() google;

  /// Apple's sign in sheet.
  final AppleSheet apple;

  /// The in app browser tab.
  final BrowserTab browser;

  /// Every link that opens the app, the first one included.
  final Stream<Uri> Function() links;

  /// Where nonces come from.
  final Random random;

  static Future<AuthorizationCredentialAppleID> _apple({
    required List<AppleIDAuthorizationScopes> scopes,
    required String nonce,
  }) => SignInWithApple.getAppleIDCredential(scopes: scopes, nonce: nonce);

  static Future<String> _browser({
    required String url,
    required String callbackUrlScheme,
  }) => FlutterWebAuth2.authenticate(
    url: url,
    callbackUrlScheme: callbackUrlScheme,
    options: const FlutterWebAuth2Options(preferEphemeral: false),
  );
}
