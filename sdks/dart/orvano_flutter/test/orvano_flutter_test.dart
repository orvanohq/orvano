import 'dart:async';
import 'dart:convert';
import 'dart:math';

import 'package:crypto/crypto.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart' show AppLifecycleState;
import 'package:flutter_secure_storage_platform_interface/flutter_secure_storage_platform_interface.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:google_sign_in_platform_interface/google_sign_in_platform_interface.dart';
import 'package:orvano_flutter/orvano_flutter.dart';
// The seams and the buffer are internal; tests replace and check them.
// ignore: implementation_imports
import 'package:orvano_flutter/src/link_results.dart';
// ignore: implementation_imports
import 'package:orvano_flutter/src/orvano_flutter.dart' show appleName;
// ignore: implementation_imports
import 'package:orvano_flutter/src/seams.dart';
import 'package:sign_in_with_apple/sign_in_with_apple.dart';

import 'support/fakes.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  late FakeServer server;
  late FakeSecureStorage storage;
  late FakeGoogle google;
  late FakeApple apple;
  late FakeBrowser browser;
  late StreamController<Uri> links;
  final live = <OrvanoFlutter>[];

  setUp(() {
    server = FakeServer();
    storage = FakeSecureStorage();
    FlutterSecureStoragePlatform.instance = storage;
    google = FakeGoogle();
    apple = FakeApple();
    browser = FakeBrowser();
    links = StreamController<Uri>.broadcast();
    PluginSeams.instance = PluginSeams(
      google: () => google,
      apple: apple.call,
      browser: browser.call,
      links: () => links.stream,
      random: Random(7),
    );
  });

  tearDown(() async {
    for (final orvano in live) {
      await orvano.dispose();
    }
    live.clear();
    await links.close();
    debugDefaultTargetPlatformOverride = null;
  });

  Future<OrvanoFlutter> start({
    TargetPlatform platform = TargetPlatform.iOS,
    OrvanoGoogleOptions? googleOptions,
    String? appScheme = scheme,
    bool handleLinks = true,
    String project0 = project,
    bool keepRealtimeInBackground = false,
  }) async {
    debugDefaultTargetPlatformOverride = platform;
    final orvano = await OrvanoFlutter.initialize(
      endpoint: endpoint,
      project: project0,
      google: googleOptions,
      appScheme: appScheme,
      handleLinks: handleLinks,
      httpClient: server,
      keepRealtimeInBackground: keepRealtimeInBackground,
    );
    live.add(orvano);
    return orvano;
  }

  String hashOf(String nonce) => sha256.convert(utf8.encode(nonce)).toString();

  const googleOptions = OrvanoGoogleOptions(
    iosClientId: 'ios.apps.example.com',
    serverClientId: 'web.apps.example.com',
  );

  group('realtime and the app lifecycle (spec 0048, AC-16)', () {
    void move(List<AppLifecycleState> states) {
      for (final state in states) {
        TestWidgetsFlutterBinding.instance.handleAppLifecycleStateChanged(
          state,
        );
      }
    }

    const toPaused = [
      AppLifecycleState.inactive,
      AppLifecycleState.hidden,
      AppLifecycleState.paused,
    ];
    const toResumed = [
      AppLifecycleState.hidden,
      AppLifecycleState.inactive,
      AppLifecycleState.resumed,
    ];

    tearDown(() => move([AppLifecycleState.resumed]));

    test(
      'pausing the app disconnects realtime and resuming connects it',
      () async {
        final orvano = await start();
        move([AppLifecycleState.resumed]);
        move([AppLifecycleState.inactive]);
        expect(orvano.client.realtime.status, RealtimeStatus.idle);
        move(toPaused.sublist(1));
        expect(orvano.client.realtime.status, RealtimeStatus.disconnected);
        move(toResumed);
        expect(orvano.client.realtime.status, RealtimeStatus.idle);
      },
    );

    test(
      'an inactive app keeps realtime, and a resume it did not pause connects nothing',
      () async {
        final orvano = await start();
        move([AppLifecycleState.resumed, AppLifecycleState.inactive]);
        move([AppLifecycleState.resumed]);
        expect(orvano.client.realtime.status, RealtimeStatus.idle);
        orvano.client.realtime.disconnect();
        move([AppLifecycleState.inactive, AppLifecycleState.resumed]);
        expect(orvano.client.realtime.status, RealtimeStatus.disconnected);
      },
    );

    test('keepRealtimeInBackground keeps it open while paused', () async {
      final orvano = await start(keepRealtimeInBackground: true);
      move([AppLifecycleState.resumed, ...toPaused]);
      expect(orvano.client.realtime.status, RealtimeStatus.idle);
    });
  });

  group('initialize (AC-11, AC-12)', () {
    test(
      'restores the session from the keychain with the iOS options',
      () async {
        storage.data['orvano.session.$project'] = storedSession(5);
        final orvano = await start();

        expect(orvano.client.session.user?.id, 'usr_1');
        final (kind, key, options) = storage.calls.first;
        expect(kind, 'read');
        expect(key, 'orvano.session.$project');
        expect(options['accessibility'], 'first_unlock_this_device');
        expect(options['synchronizable'], 'false');
      },
    );

    test('the client exposes db (spec 0036, AC-15)', () async {
      final orvano = await start();

      expect(orvano.client.db.from('notes').eq('done', true).toParams(), {
        'filter': 'done.eq.true',
      });
    });

    test('uses its own namespace on Android, and resets on error', () async {
      await start(platform: TargetPlatform.android);

      final (_, key, options) = storage.calls.first;
      expect(key, 'orvano.session.$project');
      expect(options['storageNamespace'], 'orvano');
      expect(options['resetOnError'], 'true');
    });

    test(
      'refuses a second initialize for the same endpoint and project',
      () async {
        final first = await start();

        await expectLater(start(), throwsStateError);
        final other = await start(project0: 'prj_0123456789abcdefghjkmnpqrt');
        expect(other.client.project, 'prj_0123456789abcdefghjkmnpqrt');

        await first.dispose();
        final again = await start();
        expect(again.client.project, project);
      },
    );

    test('refuses an app scheme that is not a lowercase URI scheme', () async {
      for (final bad in ['Com.Example', '1app', 'com_example', 'a b', '']) {
        await expectLater(
          start(appScheme: bad),
          throwsArgumentError,
          reason: bad,
        );
      }
    });

    test(
      'a locked keychain starts signed out, deletes nothing, and reads again',
      () async {
        storage.data['orvano.session.$project'] = storedSession(5);
        storage.failReads = PlatformException(
          code: 'errSecInteractionNotAllowed',
        );
        final orvano = await start();

        expect(orvano.client.session.current, isNull);
        expect(storage.calls.where((call) => call.$1 == 'delete'), isEmpty);

        storage.failReads = null;
        final state = await orvano.client.session.restore();
        expect(state.session?.user.id, 'usr_1');
      },
    );

    test(
      'a listener already there hears the session once the keychain opens',
      () async {
        storage.data['orvano.session.$project'] = storedSession(5);
        storage.failReads = PlatformException(
          code: 'errSecInteractionNotAllowed',
        );
        final orvano = await start();
        final users = <String?>[];
        orvano.client.session.changes.listen(
          (state) => users.add(state.session?.user.id),
          onError: (Object _) {},
        );
        await pumpEventQueue();
        expect(users, isEmpty);

        storage.failReads = null;
        await orvano.client.session.restore();
        await pumpEventQueue();
        expect(users, ['usr_1']);
      },
    );

    test('one failed read on Android keeps the session', () async {
      storage.data['orvano.session.$project'] = storedSession(5);
      storage.failReads = PlatformException(code: 'keystore');
      storage.failedReads = 1;
      final orvano = await start(platform: TargetPlatform.android);

      expect(orvano.client.session.user?.id, 'usr_1');
      expect(storage.calls.map((call) => call.$1), ['read', 'read']);
    });

    test(
      'an Android value that cannot be decrypted reads as signed out',
      () async {
        storage.data['orvano.session.$project'] = 'garbled';
        storage.failReads = PlatformException(code: 'decrypt');
        storage.failDeletes = PlatformException(code: 'gone');
        final orvano = await start(platform: TargetPlatform.android);

        expect(orvano.client.session.current, isNull);
        expect(storage.calls.map((call) => call.$1), [
          'read',
          'read',
          'delete',
        ]);
        storage.failReads = null;
        expect((await orvano.client.session.restore()).session, isNull);
      },
    );

    test('a sign in writes the session to secure storage only', () async {
      final orvano = await start(googleOptions: googleOptions);
      await orvano.signInWithGoogle();

      final written = storage.data['orvano.session.$project']!;
      expect(
        jsonDecode(written),
        containsPair('refresh_token', 'orr_refresh_1'),
      );
    });
  });

  group('signInWithGoogle (AC-13)', () {
    test(
      'configures the plugin with a fresh nonce hash and signs in',
      () async {
        final orvano = await start(googleOptions: googleOptions);

        final user = await orvano.signInWithGoogle(createUser: false);

        expect(user?.id, 'usr_1');
        expect(orvano.client.session.user?.id, 'usr_1');
        final sent = server.to('/v1/auth/oauth/google/id_token').single.json!;
        expect(sent['id_token'], 'google.id.token');
        expect(sent['create_user'], false);
        final nonce = sent['nonce']! as String;
        expect(nonce, hasLength(43));
        expect(nonce, matches(RegExp(r'^[A-Za-z0-9_-]+$')));
        final init = google.inits.single;
        expect(init.clientId, 'ios.apps.example.com');
        expect(init.serverClientId, 'web.apps.example.com');
        expect(init.nonce, hashOf(nonce));
        expect(google.signOuts, 1);
      },
    );

    test(
      'leaves the client ID to Android and makes a new nonce each time',
      () async {
        final orvano = await start(
          platform: TargetPlatform.android,
          googleOptions: googleOptions,
        );

        await orvano.signInWithGoogle();
        await orvano.signInWithGoogle();

        expect(google.inits, hasLength(2));
        expect(google.inits.first.clientId, isNull);
        final nonces = server
            .to('/v1/auth/oauth/google/id_token')
            .map((request) => request.json!['nonce'])
            .toList();
        expect(nonces.toSet(), hasLength(2));
        expect(google.inits.map((init) => init.nonce), [
          for (final nonce in nonces) hashOf(nonce! as String),
        ]);
        expect(google.signOuts, 2);
      },
    );

    test('answers null on a cancel and still signs the plugin out', () async {
      final orvano = await start(googleOptions: googleOptions);
      google.fail = const GoogleSignInException(
        code: GoogleSignInExceptionCode.canceled,
      );

      expect(await orvano.signInWithGoogle(), isNull);
      expect(server.seen, isEmpty);
      expect(google.signOuts, 1);
    });

    test('names the plugin code on any other failure', () async {
      final orvano = await start(googleOptions: googleOptions);
      google.fail = const GoogleSignInException(
        code: GoogleSignInExceptionCode.clientConfigurationError,
        description: 'secret description',
      );

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.failed);
      expect(error.toString(), contains('clientConfigurationError'));
      expect(google.signOuts, 1);
    });

    test('fails when Google answers no ID token', () async {
      final orvano = await start(googleOptions: googleOptions);
      google.idToken = null;

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.failed);
      expect(server.seen, isEmpty);
    });

    test('lets a server refusal through and signs the plugin out', () async {
      final orvano = await start(googleOptions: googleOptions);
      server.route = (_) =>
          (400, problem('auth.id_token_invalid', detail: 'used'));

      await expectLater(
        orvano.signInWithGoogle(),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'auth.id_token_invalid',
          ),
        ),
      );
      expect(google.signOuts, 1);
      expect(orvano.client.session.current, isNull);
    });

    test('is unavailable natively off iOS and Android', () async {
      final orvano = await start(
        platform: TargetPlatform.macOS,
        googleOptions: googleOptions,
      );

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.unavailable);
      expect(google.inits, isEmpty);
    });

    test('runs the browser flow without Google options', () async {
      final orvano = await start();

      final user = await orvano.signInWithGoogle();

      expect(user?.id, 'usr_oauth');
      expect(google.inits, isEmpty);
      expect(server.to('/v1/auth/oauth/google'), hasLength(1));
    });
  });

  group('signInWithApple (AC-14)', () {
    test(
      'asks for the email and name with a nonce hash, and sends the name',
      () async {
        final orvano = await start();

        final user = await orvano.signInWithApple();

        expect(user?.id, 'usr_1');
        expect(apple.scopes.single, [
          AppleIDAuthorizationScopes.email,
          AppleIDAuthorizationScopes.fullName,
        ]);
        final sent = server.to('/v1/auth/oauth/apple/id_token').single.json!;
        expect(sent['id_token'], 'apple.id.token');
        expect(sent['name'], 'Grace Hopper');
        expect(sent['create_user'], true);
        expect(apple.nonces.single, hashOf(sent['nonce']! as String));
      },
    );

    test(
      'sends no name when Apple sends none, and a fresh nonce each time',
      () async {
        final orvano = await start();
        apple
          ..givenName = null
          ..familyName = ' ';

        await orvano.signInWithApple();
        await orvano.signInWithApple();

        final sent = server.to('/v1/auth/oauth/apple/id_token');
        expect(sent.first.json!.containsKey('name'), isFalse);
        expect(apple.nonces.toSet(), hasLength(2));
      },
    );

    test('joins the names and cuts them to 255 characters', () {
      expect(appleName('Ada', null), 'Ada');
      expect(appleName(null, 'Lovelace'), 'Lovelace');
      expect(appleName(' Ada ', 'Lovelace'), 'Ada Lovelace');
      expect(appleName(null, ''), isNull);
      expect(appleName('a' * 200, 'b' * 200), hasLength(255));
    });

    test('answers null on a cancel', () async {
      final orvano = await start();
      apple.fail = const SignInWithAppleAuthorizationException(
        code: AuthorizationErrorCode.canceled,
        message: 'cancelled',
      );

      expect(await orvano.signInWithApple(), isNull);
      expect(server.seen, isEmpty);
    });

    test('fails on another error or no identity token', () async {
      final orvano = await start();
      apple.fail = const SignInWithAppleAuthorizationException(
        code: AuthorizationErrorCode.failed,
        message: 'failed',
      );
      final failed = await _signInError(orvano.signInWithApple);
      expect(failed.code, OrvanoSignInException.failed);
      expect(failed.message, contains('failed'));

      apple
        ..fail = null
        ..identityToken = null;
      final missing = await _signInError(orvano.signInWithApple);
      expect(missing.code, OrvanoSignInException.failed);
      expect(server.seen, isEmpty);
    });

    test('runs the browser flow on Android', () async {
      final orvano = await start(platform: TargetPlatform.android);

      final user = await orvano.signInWithApple();

      expect(user?.id, 'usr_oauth');
      expect(apple.nonces, isEmpty);
      expect(server.to('/v1/auth/oauth/apple'), hasLength(1));
    });

    test('is unavailable elsewhere', () async {
      final orvano = await start(platform: TargetPlatform.windows);

      final error = await _signInError(orvano.signInWithApple);
      expect(error.code, OrvanoSignInException.unavailable);
    });
  });

  group('the browser flow (AC-15)', () {
    test('needs an app scheme', () async {
      final orvano = await start(appScheme: null);

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.notConfigured);
      expect(server.seen, isEmpty);
    });

    test(
      'starts with the app scheme address, opens the tab and signs in',
      () async {
        final orvano = await start();

        final user = await orvano.signInWithGoogle(createUser: false);

        final started = server.to('/v1/auth/oauth/google').single.json!;
        expect(started['redirect_url'], '$scheme://auth');
        expect(started['create_user'], false);
        expect(started['code_challenge_method'], 'S256');
        expect(browser.opened.single, (
          'https://accounts.example.test/authorize?s=1',
          scheme,
        ));
        final signIn = server.to('/v1/auth/oauth/sign_in').single.json!;
        expect(signIn['code'], 'orc_code');
        expect(user?.id, 'usr_oauth');
        expect(orvano.client.session.user?.id, 'usr_oauth');
      },
    );

    test('answers null when the tab is closed', () async {
      final orvano = await start();
      browser.fail = PlatformException(code: 'CANCELED');

      expect(await orvano.signInWithGoogle(), isNull);
      expect(server.to('/v1/auth/oauth/sign_in'), isEmpty);
    });

    test('fails when the tab fails another way', () async {
      final orvano = await start();
      browser.fail = PlatformException(code: 'EXCEPTION');

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.failed);
      expect(error.message, contains('EXCEPTION'));
    });

    test(
      'answers null for auth.oauth_cancelled and throws other errors',
      () async {
        final orvano = await start();
        browser.returned =
            '$scheme://auth/?orvano_action=oauth&orvano_error=auth.oauth_cancelled';
        expect(await orvano.signInWithGoogle(), isNull);

        browser.returned =
            '$scheme://auth/?orvano_action=oauth&orvano_error=auth.oauth_failed';
        final error = await _signInError(orvano.signInWithGoogle);
        expect(error.code, 'auth.oauth_failed');
        expect(server.to('/v1/auth/oauth/sign_in'), isEmpty);
      },
    );

    test('fails when the tab returns no Orvano link', () async {
      final orvano = await start();
      browser.returned = '$scheme://auth/?other=1';

      final error = await _signInError(orvano.signInWithGoogle);
      expect(error.code, OrvanoSignInException.failed);
    });
  });

  group('one sign in at a time (AC-17)', () {
    test('a second sign in while one runs is refused', () async {
      final orvano = await start(googleOptions: googleOptions);
      google.hold = Completer<void>();

      final first = orvano.signInWithGoogle();
      final second = await _signInError(orvano.signInWithApple);
      expect(second.code, OrvanoSignInException.inProgress);
      final third = await _signInError(orvano.signInWithGoogle);
      expect(third.code, OrvanoSignInException.inProgress);

      google.hold!.complete();
      expect((await first)?.id, 'usr_1');
      expect(await orvano.signInWithApple(), isNotNull);
    });

    test('the error holds its code and message only', () {
      const error = OrvanoSignInException('sdk.sign_in_failed', 'it failed');
      expect(
        error.toString(),
        'OrvanoSignInException(sdk.sign_in_failed): it failed',
      );
    });
  });

  group('links (AC-16)', () {
    final verify = Uri.parse(
      'https://app.example.com/done?orvano_token=orv_1&orvano_action=verify_email',
    );

    test('keeps the link that opened the app until someone listens', () async {
      final orvano = await start();
      links.add(verify);
      await pumpEventQueue();

      final result = await orvano.linkResults.first;
      expect(result.action, AuthLinkAction.verifyEmail);
      expect(result.user?.id, 'usr_verified');
      expect(server.to('/v1/auth/email/verify').single.json!['token'], 'orv_1');
    });

    test('dispose returns inside a loop over the results', () async {
      final orvano = await start();
      links.add(verify);
      Future<void> loop() async {
        await for (final _ in orvano.linkResults) {
          await orvano.dispose();
          break;
        }
      }

      await loop().timeout(const Duration(seconds: 2));
      expect(() => orvano.client.auth.getSession(), throwsStateError);
    });

    test('hands a reset token on and does nothing else', () async {
      final orvano = await start();
      final results = <AuthLinkResult>[];
      orvano.linkResults.listen(results.add);

      links.add(
        Uri.parse(
          'https://app.example.com/reset?orvano_token=orp_1&orvano_action=reset_password',
        ),
      );
      await pumpEventQueue();

      expect(results.single.action, AuthLinkAction.resetPassword);
      expect(results.single.token, 'orp_1');
      expect(server.seen, isEmpty);
    });

    test('ignores other links, oauth links and the app scheme', () async {
      final orvano = await start();
      final results = <AuthLinkResult>[];
      orvano.linkResults.listen(results.add);

      links
        ..add(Uri.parse('https://app.example.com/products/7'))
        ..add(
          Uri.parse(
            'https://app.example.com/x?orvano_token=c&orvano_action=oauth',
          ),
        )
        ..add(
          Uri.parse('$scheme://auth/?orvano_token=c&orvano_action=magic_link'),
        );
      await pumpEventQueue();

      expect(results, isEmpty);
      expect(server.seen, isEmpty);
    });

    test('signs in from a magic link', () async {
      final orvano = await start();
      final results = <AuthLinkResult>[];
      orvano.linkResults.listen(results.add);

      links.add(
        Uri.parse(
          'https://app.example.com/in?orvano_token=orm_1&orvano_action=magic_link',
        ),
      );
      await pumpEventQueue();

      expect(results.single.user?.id, 'usr_magic');
      expect(orvano.client.session.user?.id, 'usr_magic');
    });

    test('a refusal arrives as a stream error', () async {
      final orvano = await start();
      server.route = (_) => (400, problem('auth.token_invalid'));
      final errors = <Object>[];
      orvano.linkResults.listen((_) {}, onError: errors.add);

      links.add(verify);
      await pumpEventQueue();

      expect(errors.single, isA<OrvanoApiException>());
    });

    test('does not listen without handleLinks, and stops on dispose', () async {
      final quiet = await start(handleLinks: false);
      expect(links.hasListener, isFalse);
      await quiet.dispose();

      final orvano = await start();
      expect(links.hasListener, isTrue);
      await orvano.dispose();
      expect(links.hasListener, isFalse);
    });

    test(
      'keeps at most 16 results, oldest dropped, then is a plain broadcast',
      () async {
        final buffer = LinkResults();
        for (var i = 0; i < 20; i++) {
          buffer.add(_result('t$i'));
        }
        buffer.addError(StateError('late'), StackTrace.empty);

        final seen = <String>[];
        final errors = <Object>[];
        buffer.stream.listen((r) => seen.add(r.token), onError: errors.add);
        await pumpEventQueue();

        expect(seen, [for (var i = 5; i < 20; i++) 't$i']);
        expect(errors.single, isA<StateError>());

        buffer.add(_result('live'));
        final second = <String>[];
        buffer.stream.listen((r) => second.add(r.token));
        buffer.add(_result('both'));
        await pumpEventQueue();
        expect(seen.last, 'both');
        expect(second, ['both']);
        await buffer.close();
      },
    );
  });
}

Future<OrvanoSignInException> _signInError(
  Future<User?> Function() signIn,
) async {
  try {
    await signIn();
  } on OrvanoSignInException catch (error) {
    return error;
  }
  fail('Expected an OrvanoSignInException.');
}

AuthLinkResult _result(String token) => AuthLinkResult(
  action: AuthLinkAction.resetPassword,
  actionName: 'reset_password',
  token: token,
  cleanLink: Uri.parse('https://app.example.com/'),
);
