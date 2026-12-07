import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// Reading emailed links (spec 0020, AC-16).
void main() {
  Future<AuthLinkResult?> handle(String link, {FakeHttp? http}) =>
      client(http ?? FakeHttp()).session.handleLink(Uri.parse(link));

  test(
    'a link without both parameters, or with an empty token, is not an Orvano link',
    () async {
      final http = FakeHttp();
      for (final link in [
        'https://app.example.com/auth',
        'https://app.example.com/auth?orvano_token=t',
        'https://app.example.com/auth?orvano_action=verify_email',
        'https://app.example.com/auth?orvano_token=&orvano_action=verify_email',
      ]) {
        expect(await handle(link, http: http), isNull, reason: link);
      }
      expect(http.sent, isEmpty);
    },
  );

  test('verify_email verifies at once and answers the user', () async {
    final http = FakeHttp([json(userJson(verified: true))]);
    final result = await handle(
      'https://app.example.com/auth?orvano_token=tok&orvano_action=verify_email',
      http: http,
    );
    expect(result!.action, AuthLinkAction.verifyEmail);
    expect(result.user!.emailVerified, isTrue);
    expect(http.sent.single.url.path, '/v1/auth/email/verify');
    expect(http.sent.single.json, {'token': 'tok'});
    expect(result.cleanLink.toString(), 'https://app.example.com/auth');
  });

  test('a bad verification token is thrown', () async {
    final http = FakeHttp([problem(400, 'auth.email_token_invalid')]);
    await expectLater(
      handle(
        'https://app.example.com/?orvano_token=bad&orvano_action=verify_email',
        http: http,
      ),
      throwsA(
        isA<OrvanoApiException>().having(
          (e) => e.code,
          'code',
          'auth.email_token_invalid',
        ),
      ),
    );
  });

  test('reset_password calls nothing and hands back the token', () async {
    final http = FakeHttp();
    final result = await handle(
      'https://app.example.com/reset?orvano_action=reset_password&orvano_token=tok',
      http: http,
    );
    expect(result!.action, AuthLinkAction.resetPassword);
    expect(result.token, 'tok');
    expect(result.user, isNull);
    expect(http.sent, isEmpty);
    expect(result.toString(), isNot(contains('tok&')));
  });

  test('magic_link signs in at once and answers the user (spec 0021)', () async {
    final http = FakeHttp([
      json(tokens(1, user: userJson(verified: true)), status: 201),
    ]);
    final orvano = client(http);
    final result = await orvano.session.handleLink(
      Uri.parse(
        'https://app.example.com/auth?orvano_token=ore_tok&orvano_action=magic_link',
      ),
    );
    expect(result!.action, AuthLinkAction.magicLink);
    expect(result.user!.id, 'usr_1');
    expect(http.sent.single.url.path, '/v1/auth/magic_link/sign_in');
    expect(http.sent.single.json, {'token': 'ore_tok'});
    expect(orvano.session.current!.accessToken, 'access_1');
    expect(result.cleanLink.toString(), 'https://app.example.com/auth');
  });

  test('an unknown action passes through with its name', () async {
    final http = FakeHttp();
    final result = await handle(
      'https://app.example.com/?orvano_token=tok&orvano_action=future_action',
      http: http,
    );
    expect(result!.action, AuthLinkAction.unknown);
    expect(result.actionName, 'future_action');
    expect(result.token, 'tok');
    expect(http.sent, isEmpty);
  });

  test('a repeated parameter takes its first value', () async {
    final result = await handle(
      'https://app.example.com/?orvano_token=one&orvano_token=two&orvano_action=reset_password&orvano_action=x',
    );
    expect(result!.token, 'one');
    expect(result.action, AuthLinkAction.resetPassword);
  });

  test('cleanLink keeps other parameters as written and the fragment', () async {
    final result = await handle(
      'https://app.example.com/auth?a=1&orvano_token=tok&b=x%20y&orvano_action=reset_password&c#done',
    );
    expect(
      result!.cleanLink.toString(),
      'https://app.example.com/auth?a=1&b=x%20y&c#done',
    );

    final bare = await handle(
      'https://app.example.com/auth?orvano_token=tok&orvano_action=reset_password#top',
    );
    expect(bare!.cleanLink.toString(), 'https://app.example.com/auth#top');
  });
}
