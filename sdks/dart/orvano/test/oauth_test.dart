import 'dart:async';
import 'dart:convert';

import 'package:orvano/orvano.dart';
import 'package:orvano/src/client/pkce.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// Keeps the one stored value where the test can read it.
final class _Storage implements SessionStorage {
  _Storage([this.value]);

  String? value;

  @override
  Future<String?> read() async => value;

  @override
  Future<void> write(String value) async => this.value = value;

  @override
  Future<void> delete() async => value = null;

  Map<String, Object?>? get json =>
      value == null ? null : jsonDecode(value!) as Map<String, Object?>;
}

String _hex(List<int> bytes) =>
    bytes.map((b) => b.toRadixString(16).padLeft(2, '0')).join();

/// Google and Apple sign in in the Dart SDK (spec 0022, AC-17).
void main() {
  group('sha256', () {
    test('matches the FIPS 180-4 vectors', () {
      expect(
        _hex(sha256(<int>[])),
        'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855',
      );
      expect(
        _hex(sha256(ascii.encode('abc'))),
        'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad',
      );
      expect(
        _hex(
          sha256(
            ascii.encode(
              'abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq',
            ),
          ),
        ),
        '248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1',
      );
      expect(
        _hex(sha256(List<int>.filled(1000, 0x61))),
        '41edece42d63e8d9bf515a9ba6932e1c20cbc9f5a5d134645adb5db1b9737ea3',
      );
    });

    test('the S256 challenge is the RFC 7636 appendix B example', () {
      expect(
        challengeOf('dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk'),
        'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      );
    });
  });

  test(
    'startOAuth keeps a verifier beside the session and sends its challenge',
    () async {
      final storage = _Storage(jsonEncode(tokensStored()));
      final http = FakeHttp([
        json({
          'authorization_url': 'https://accounts.google.test/authorize?state=s',
          'expires_at': '2026-12-06T12:10:00Z',
        }),
      ]);
      final orvano = client(http, storage: storage);

      final started = await orvano.startOAuth(
        provider: 'google',
        redirectUrl: Uri.parse('https://app.example.com/auth'),
        createUser: false,
      );

      expect(
        started.authorizationUrl,
        'https://accounts.google.test/authorize?state=s',
      );
      final kept = storage.json!['oauth']! as Map<String, Object?>;
      expect(kept['provider'], 'google');
      final verifier = kept['verifier']! as String;
      expect(verifier, matches(RegExp(r'^[A-Za-z0-9_-]{43}$')));
      expect(storage.json!['access_token'], 'access_9');
      expect(http.sent.single.url.path, '/v1/auth/oauth/google');
      expect(http.sent.single.json, {
        'redirect_url': 'https://app.example.com/auth',
        'code_challenge': challengeOf(verifier),
        'code_challenge_method': 'S256',
        'create_user': false,
      });
    },
  );

  test(
    'an oauth link trades its code and the kept verifier for a session',
    () async {
      final storage = _Storage(
        jsonEncode({
          'version': 1,
          'oauth': {'provider': 'apple', 'verifier': 'v' * 43},
        }),
      );
      final http = FakeHttp([
        json(tokens(1, user: userJson(verified: true)), status: 201),
      ]);
      final orvano = client(http, storage: storage);

      final result = await orvano.session.handleLink(
        Uri.parse(
          'https://app.example.com/auth?orvano_token=ore_code&orvano_action=oauth',
        ),
      );

      expect(result!.action, AuthLinkAction.oauth);
      expect(result.user!.id, 'usr_1');
      expect(result.error, isNull);
      expect(http.sent.single.url.path, '/v1/auth/oauth/sign_in');
      expect(http.sent.single.json, {
        'code': 'ore_code',
        'code_verifier': 'v' * 43,
      });
      expect(orvano.session.current!.accessToken, 'access_1');
      expect(storage.json!.containsKey('oauth'), isFalse);
      expect(result.cleanLink.toString(), 'https://app.example.com/auth');
    },
  );

  group('an oauth link whose exchange fails', () {
    final link = Uri.parse(
      'https://app.example.com/auth?orvano_token=ore_code&orvano_action=oauth',
    );
    String kept() => jsonEncode({
      'version': 1,
      'oauth': {'provider': 'apple', 'verifier': 'v' * 43},
    });

    test('works again after no answer', () async {
      final storage = _Storage(kept());
      final orvano = client(
        FakeHttp([fails(), json(tokens(1), status: 201)]),
        storage: storage,
        maxAttempts: 1,
      );
      await expectLater(
        orvano.session.handleLink(link),
        throwsA(isA<OrvanoNetworkException>()),
      );
      final result = await orvano.session.handleLink(link);
      expect(result!.user?.id, 'usr_1');
      expect(storage.json!.containsKey('oauth'), isFalse);
    });

    test('works again after an abort, and runs once at a time', () async {
      final orvano = client(
        FakeHttp([hangs(), json(tokens(1), status: 201)]),
        storage: _Storage(kept()),
      );
      final trigger = Completer<void>();
      final aborted = expectLater(
        orvano.session.handleLink(link, abortTrigger: trigger.future),
        throwsA(isA<OrvanoAbortedException>()),
      );
      await Future<void>.delayed(Duration.zero);
      final second = await orvano.session.handleLink(link);
      expect(second!.error, oauthVerifierMissing);
      trigger.complete();
      await aborted;
      expect((await orvano.session.handleLink(link))!.user?.id, 'usr_1');
    });

    test('is over after an answer from Orvano', () async {
      final storage = _Storage(kept());
      final orvano = client(
        FakeHttp([problem(400, 'auth.oauth_code_invalid')]),
        storage: storage,
      );
      await expectLater(
        orvano.session.handleLink(link),
        throwsA(isA<OrvanoApiException>()),
      );
      expect(storage.value, isNull);
    });
  });

  test(
    'an oauth link with an error, or with no kept verifier, answers the error and sends nothing',
    () async {
      final storage = _Storage(
        jsonEncode({
          'version': 1,
          'oauth': {'provider': 'google', 'verifier': 'w' * 43},
        }),
      );
      final http = FakeHttp();
      final orvano = client(http, storage: storage);

      final failed = await orvano.session.handleLink(
        Uri.parse(
          'https://app.example.com/auth?tab=2&orvano_error=auth.oauth_cancelled&orvano_action=oauth',
        ),
      );
      expect(failed!.action, AuthLinkAction.oauth);
      expect(failed.error, 'auth.oauth_cancelled');
      expect(failed.cleanLink.toString(), 'https://app.example.com/auth?tab=2');
      expect(storage.value, isNull);

      final missing = await orvano.session.handleLink(
        Uri.parse(
          'https://app.example.com/auth?orvano_token=ore_x&orvano_action=oauth',
        ),
      );
      expect(missing!.error, oauthVerifierMissing);
      expect(missing.user, isNull);
      expect(http.sent, isEmpty);
    },
  );

  test('a session stored before identities existed still restores', () async {
    final value = tokensStored();
    (value['user']! as Map<String, Object?>).remove('identities');
    final orvano = client(FakeHttp(), storage: _Storage(jsonEncode(value)));

    final state = await orvano.session.restore();

    expect(state.session!.user.identities, isEmpty);
  });
}

/// A stored session (spec 0020's value) with access token 9.
Map<String, Object?> tokensStored() => <String, Object?>{
  'version': 1,
  'access_token': 'access_9',
  'access_token_expires_at': '2027-01-01T00:00:00Z',
  'refresh_token': 'orr_9',
  'session': sessionJson(),
  'user': userJson(),
};
