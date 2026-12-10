import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';
import 'package:google_sign_in_platform_interface/google_sign_in_platform_interface.dart';
import 'package:http/http.dart' as http;
import 'package:orvano/orvano.dart';
import 'package:sign_in_with_apple/sign_in_with_apple.dart';

import 'errors.dart';
import 'link_results.dart';
import 'nonce.dart';
import 'secure_session_storage.dart';
import 'seams.dart';

/// The Google client IDs for the native sign in sheet (spec 0025, AC-13).
final class OrvanoGoogleOptions {
  /// Google's IDs; [serverClientId] is required.
  const OrvanoGoogleOptions({this.iosClientId, required this.serverClientId});

  /// The iOS OAuth client ID. Leave it out to use `GIDClientID` from
  /// `Info.plist`.
  final String? iosClientId;

  /// The web client ID saved as the Google provider's `client_id` in Orvano.
  /// Android needs it to get an ID token at all.
  final String serverClientId;
}

/// Orvano in a Flutter app: the [client] with its session kept in secure
/// storage, Google and Apple sign in, and emailed links (spec 0025).
///
/// Make one with [initialize] when the app starts, and pass it down with
/// `OrvanoProvider`.
final class OrvanoFlutter {
  OrvanoFlutter._(
    this.client,
    this._key,
    this._google,
    this._appScheme,
    this._seams,
  );

  static final Set<String> _live = <String>{};
  static final RegExp _schemeForm = RegExp(r'^[a-z][a-z0-9+.-]*$');

  /// Builds the client, restores the stored session and starts listening for
  /// links.
  ///
  /// [endpoint], [project], [httpClient], [timeout], [maxAttempts] and
  /// [allowInsecureHttp] are checked as `Orvano`'s. The session is kept in a
  /// [SecureSessionStorage] unless you pass [sessionStorage]. Without [google]
  /// options, Google sign in runs in a browser tab, which needs [appScheme]
  /// (a lowercase URI scheme your app registers, such as `com.example.app`);
  /// Apple sign in on Android needs it too. With [handleLinks] (the default),
  /// every Orvano link that opens the app is handled and its result added to
  /// [linkResults].
  ///
  /// The realtime connection (`client.realtime`, spec 0048) disconnects when
  /// the app is paused and connects again, resuming its channels, when it
  /// comes back, because a phone freezes or kills a paused app's socket. Pass
  /// [keepRealtimeInBackground] to keep it open while paused, for an app that
  /// needs live presence in the background.
  ///
  /// Throws [StateError] when an `OrvanoFlutter` for the same endpoint and
  /// project is still live (call [dispose] first) and [ArgumentError] for a bad
  /// [appScheme] or any value `Orvano` refuses. A storage that cannot be read
  /// yet (a keychain still locked) is not an error: the app starts signed out
  /// and the next call reads again.
  static Future<OrvanoFlutter> initialize({
    required String endpoint,
    required String project,
    OrvanoGoogleOptions? google,
    String? appScheme,
    bool handleLinks = true,
    SessionStorage? sessionStorage,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
    bool keepRealtimeInBackground = false,
  }) async {
    if (appScheme != null && !_schemeForm.hasMatch(appScheme)) {
      throw ArgumentError.value(
        appScheme,
        'appScheme',
        'Use a lowercase URI scheme, such as com.example.app.',
      );
    }
    final client = Orvano(
      endpoint: endpoint,
      project: project,
      sessionStorage: sessionStorage ?? SecureSessionStorage(project),
      httpClient: httpClient,
      timeout: timeout,
      maxAttempts: maxAttempts,
      allowInsecureHttp: allowInsecureHttp,
    );
    final key = '${client.endpoint} ${client.project}';
    if (!_live.add(key)) {
      await client.close();
      throw StateError(
        'Orvano is already initialized for $project at ${client.endpoint}. '
        'Dispose it before initializing again.',
      );
    }
    final orvano = OrvanoFlutter._(
      client,
      key,
      google,
      appScheme,
      PluginSeams.instance,
    );
    try {
      await client.session.restore();
    } on OrvanoSessionStorageException {
      // Signed out for now; the next call reads the storage again.
    } catch (_) {
      await orvano.dispose();
      rethrow;
    }
    if (handleLinks) {
      orvano._listen();
    }
    if (!keepRealtimeInBackground) {
      orvano._followLifecycle();
    }
    return orvano;
  }

  /// The Orvano client: its services, `session`, `startOAuth`.
  final Orvano client;

  final String _key;
  final OrvanoGoogleOptions? _google;
  final String? _appScheme;
  final PluginSeams _seams;
  final LinkResults _links = LinkResults();
  StreamSubscription<Uri>? _subscription;
  AppLifecycleListener? _lifecycle;
  bool _pausedRealtime = false;
  bool _signingIn = false;
  bool _disposed = false;

  /// What each handled link did: a verified email, a magic link sign in, or a
  /// reset password token for your reset screen. Errors from the server arrive
  /// as stream errors. Up to 16 results wait for the first listener, so the
  /// link that opened the app is not lost.
  Stream<AuthLinkResult> get linkResults => _links.stream;

  /// Signs in with Google and answers the user, or null when the person
  /// cancels.
  ///
  /// With `google` options on iOS or Android, it shows Google's native sheet
  /// and sends its ID token to Orvano; without them, it runs the browser sign
  /// in (which needs `appScheme`). Throws [OrvanoSignInException] when another
  /// sign in is running, the sheet fails, or native sign in is not available
  /// here, and `OrvanoApiException` when Orvano refuses.
  Future<User?> signInWithGoogle({bool createUser = true}) => _one(() {
    final google = _google;
    if (google == null) {
      return _browser('google', createUser);
    }
    if (!_isMobile) {
      throw const OrvanoSignInException(
        OrvanoSignInException.unavailable,
        'Native Google sign in runs on iOS and Android only.',
      );
    }
    return _nativeGoogle(google, createUser);
  });

  /// Signs in with Apple and answers the user, or null when the person
  /// cancels.
  ///
  /// On iOS it shows Apple's native sheet; on Android it runs the browser sign
  /// in (which needs `appScheme`). Throws [OrvanoSignInException] when another
  /// sign in is running, the sheet fails, or Apple sign in is not available
  /// here, and `OrvanoApiException` when Orvano refuses.
  Future<User?> signInWithApple({bool createUser = true}) => _one(() {
    if (!kIsWeb && defaultTargetPlatform == TargetPlatform.iOS) {
      return _nativeApple(createUser);
    }
    if (!kIsWeb && defaultTargetPlatform == TargetPlatform.android) {
      return _browser('apple', createUser);
    }
    throw const OrvanoSignInException(
      OrvanoSignInException.unavailable,
      'Apple sign in runs on iOS and Android only.',
    );
  });

  /// Stops handling links, closes [linkResults] and closes the client. Then a
  /// new `OrvanoFlutter` may be initialized for the same endpoint and project.
  Future<void> dispose() async {
    if (_disposed) {
      return;
    }
    _disposed = true;
    _live.remove(_key);
    _lifecycle?.dispose();
    _lifecycle = null;
    await _subscription?.cancel();
    _subscription = null;
    await _links.close();
    await client.close();
  }

  /// Disconnects realtime on `paused` (not `inactive` or `hidden`, which a
  /// call or the app switcher cause) and connects it again on `resumed`
  /// (spec 0048, AC-16).
  void _followLifecycle() {
    WidgetsFlutterBinding.ensureInitialized();
    _lifecycle = AppLifecycleListener(
      onPause: () {
        _pausedRealtime = true;
        client.realtime.disconnect();
      },
      onResume: () {
        if (_pausedRealtime) {
          _pausedRealtime = false;
          client.realtime.connect();
        }
      },
    );
  }

  static bool get _isMobile =>
      !kIsWeb &&
      (defaultTargetPlatform == TargetPlatform.iOS ||
          defaultTargetPlatform == TargetPlatform.android);

  Future<User?> _one(Future<User?> Function() signIn) async {
    if (_signingIn) {
      throw const OrvanoSignInException(
        OrvanoSignInException.inProgress,
        'A sign in is already running; wait for it to finish.',
      );
    }
    _signingIn = true;
    try {
      return await signIn();
    } finally {
      _signingIn = false;
    }
  }

  Future<User?> _nativeGoogle(
    OrvanoGoogleOptions options,
    bool createUser,
  ) async {
    final google = _seams.google();
    final nonce = makeNonce(_seams.random);
    try {
      await google.init(
        InitParameters(
          clientId: defaultTargetPlatform == TargetPlatform.iOS
              ? options.iosClientId
              : null,
          serverClientId: options.serverClientId,
          nonce: nonceHash(nonce),
        ),
      );
      final AuthenticationResults signedIn;
      try {
        signedIn = await google.authenticate(const AuthenticateParameters());
      } on GoogleSignInException catch (error) {
        if (error.code == GoogleSignInExceptionCode.canceled) {
          return null;
        }
        throw OrvanoSignInException(
          OrvanoSignInException.failed,
          'Google sign in failed: ${error.code.name}.',
        );
      }
      final idToken = signedIn.authenticationTokens.idToken;
      if (idToken == null) {
        throw const OrvanoSignInException(
          OrvanoSignInException.failed,
          'Google sign in answered no ID token; check serverClientId.',
        );
      }
      final tokens = await client.auth.signInWithIdToken(
        'google',
        idToken: idToken,
        nonce: nonce,
        createUser: createUser,
      );
      return tokens.user;
    } finally {
      try {
        await google.signOut(const SignOutParams());
      } on Object {
        // Nothing to clear; the next sign in starts fresh anyway.
      }
    }
  }

  Future<User?> _nativeApple(bool createUser) async {
    final nonce = makeNonce(_seams.random);
    final AuthorizationCredentialAppleID credential;
    try {
      credential = await _seams.apple(
        scopes: const <AppleIDAuthorizationScopes>[
          AppleIDAuthorizationScopes.email,
          AppleIDAuthorizationScopes.fullName,
        ],
        nonce: nonceHash(nonce),
      );
    } on SignInWithAppleAuthorizationException catch (error) {
      if (error.code == AuthorizationErrorCode.canceled) {
        return null;
      }
      throw OrvanoSignInException(
        OrvanoSignInException.failed,
        'Apple sign in failed: ${error.code.name}.',
      );
    } on SignInWithAppleException catch (error) {
      throw OrvanoSignInException(
        OrvanoSignInException.failed,
        'Apple sign in failed: ${error.runtimeType}.',
      );
    } on PlatformException catch (error) {
      throw OrvanoSignInException(
        OrvanoSignInException.failed,
        'Apple sign in failed: ${error.code}.',
      );
    }
    final idToken = credential.identityToken;
    if (idToken == null) {
      throw const OrvanoSignInException(
        OrvanoSignInException.failed,
        'Apple sign in answered no identity token.',
      );
    }
    final tokens = await client.auth.signInWithIdToken(
      'apple',
      idToken: idToken,
      nonce: nonce,
      name: appleName(credential.givenName, credential.familyName),
      createUser: createUser,
    );
    return tokens.user;
  }

  Future<User?> _browser(String provider, bool createUser) async {
    final scheme = _appScheme;
    if (scheme == null) {
      throw OrvanoSignInException(
        OrvanoSignInException.notConfigured,
        'Signing in with $provider in a browser tab needs appScheme in '
        'OrvanoFlutter.initialize.',
      );
    }
    final started = await client.startOAuth(
      provider: provider,
      redirectUrl: Uri.parse('$scheme://auth'),
      createUser: createUser,
    );
    final String returned;
    try {
      returned = await _seams.browser(
        url: started.authorizationUrl!,
        callbackUrlScheme: scheme,
      );
    } on PlatformException catch (error) {
      if (error.code == 'CANCELED') {
        return null;
      }
      throw OrvanoSignInException(
        OrvanoSignInException.failed,
        'The sign in tab failed: ${error.code}.',
      );
    }
    final result = await client.session.handleLink(Uri.parse(returned));
    if (result == null) {
      throw const OrvanoSignInException(
        OrvanoSignInException.failed,
        'The sign in tab returned without an Orvano link.',
      );
    }
    final error = result.error;
    if (error == 'auth.oauth_cancelled') {
      return null;
    }
    if (error != null) {
      throw OrvanoSignInException(error, 'The $provider sign in failed.');
    }
    return result.user;
  }

  void _listen() {
    _subscription = _seams.links().listen(
      _handle,
      onError: (Object _) {
        // A link the platform could not read; nothing to hand on.
      },
    );
  }

  Future<void> _handle(Uri link) async {
    final action = link.queryParameters['orvano_action'];
    if (action == null || action == 'oauth' || link.scheme == _appScheme) {
      return;
    }
    try {
      final result = await client.session.handleLink(link);
      if (result != null && !_disposed) {
        _links.add(result);
      }
    } on Object catch (error, stackTrace) {
      if (!_disposed) {
        _links.addError(error, stackTrace);
      }
    }
  }
}

/// Apple's name for the sign in body: the given and family names joined by a
/// space, at most 255 characters, or null when Apple sent neither.
@visibleForTesting
String? appleName(String? givenName, String? familyName) {
  final parts = <String>[
    for (final part in <String?>[givenName, familyName])
      if (part != null && part.trim().isNotEmpty) part.trim(),
  ];
  if (parts.isEmpty) {
    return null;
  }
  final joined = parts.join(' ');
  return joined.length > 255 ? joined.substring(0, 255) : joined;
}
