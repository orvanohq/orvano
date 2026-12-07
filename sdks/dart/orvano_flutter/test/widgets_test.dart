import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/widgets.dart';
import 'package:flutter_secure_storage_platform_interface/flutter_secure_storage_platform_interface.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:orvano_flutter/orvano_flutter.dart';
// The seams are internal; tests replace them.
// ignore: implementation_imports
import 'package:orvano_flutter/src/seams.dart';

import 'support/fakes.dart';

void main() {
  late FakeSecureStorage storage;
  late FakeServer server;

  setUp(() {
    storage = FakeSecureStorage();
    FlutterSecureStoragePlatform.instance = storage;
    server = FakeServer();
    PluginSeams.instance = PluginSeams(links: () => const Stream<Uri>.empty());
  });

  /// Initializes outside the fake clock, so the real futures complete.
  Future<OrvanoFlutter> start(WidgetTester tester, {String? stored}) async {
    if (stored != null) {
      storage.data['orvano.session.$project'] = stored;
    }
    debugDefaultTargetPlatformOverride = TargetPlatform.iOS;
    final orvano = await tester.runAsync(
      () => OrvanoFlutter.initialize(
        endpoint: endpoint,
        project: project,
        httpClient: server,
      ),
    );
    debugDefaultTargetPlatformOverride = null;
    addTearDown(() => tester.runAsync(orvano!.dispose));
    return orvano!;
  }

  Future<void> settle(WidgetTester tester) async {
    await tester.runAsync(() => pumpEventQueue());
    await tester.pump();
  }

  Widget app(Widget child) =>
      Directionality(textDirection: TextDirection.ltr, child: child);

  group('AuthStateBuilder and OrvanoProvider (AC-18)', () {
    testWidgets('the first frame shows the restored user', (tester) async {
      final orvano = await start(tester, stored: storedSession(1));
      final states = <AuthState>[];

      await tester.pumpWidget(
        app(
          AuthStateBuilder(
            orvano: orvano,
            builder: (context, state) {
              states.add(state);
              return Text(state.session?.user.id ?? 'signed out');
            },
          ),
        ),
      );

      expect(find.text('usr_1'), findsOneWidget);
      expect(states.single.event, AuthEvent.initial);
      await settle(tester);
      expect(
        states,
        hasLength(1),
        reason: 'the stream\'s own initial is dropped',
      );
    });

    testWidgets('rebuilds on sign in and sign out, not for the same user', (
      tester,
    ) async {
      final orvano = await start(tester);
      var builds = 0;

      await tester.pumpWidget(
        app(
          OrvanoProvider(
            orvano: orvano,
            child: AuthStateBuilder(
              builder: (context, state) {
                builds++;
                return Text(state.session?.user.email ?? 'signed out');
              },
            ),
          ),
        ),
      );
      expect(find.text('signed out'), findsOneWidget);
      await settle(tester);

      await tester.runAsync(
        () => orvano.client.session.setSession(UserTokens.fromJson(tokens(1))),
      );
      await settle(tester);
      expect(find.text('a@example.com'), findsOneWidget);
      expect(builds, 2);

      await tester.runAsync(
        () => orvano.client.session.setSession(UserTokens.fromJson(tokens(2))),
      );
      await settle(tester);
      expect(builds, 2, reason: 'new tokens for the same user do not rebuild');

      await tester.runAsync(
        () => orvano.client.session.setSession(
          UserTokens.fromJson(
            tokens(3, user: userJson(email: 'b@example.com')),
          ),
        ),
      );
      await settle(tester);
      expect(find.text('b@example.com'), findsOneWidget);
      expect(builds, 3);

      await tester.runAsync(() => orvano.client.session.signOut());
      await settle(tester);
      expect(find.text('signed out'), findsOneWidget);
      expect(builds, 4);
    });

    testWidgets('buildWhen decides', (tester) async {
      final orvano = await start(tester);
      final events = <AuthEvent>[];

      await tester.pumpWidget(
        app(
          AuthStateBuilder(
            orvano: orvano,
            buildWhen: (previous, next) => true,
            builder: (context, state) {
              events.add(state.event);
              return const SizedBox();
            },
          ),
        ),
      );
      await settle(tester);
      await tester.runAsync(
        () => orvano.client.session.setSession(UserTokens.fromJson(tokens(1))),
      );
      await settle(tester);
      await tester.runAsync(
        () => orvano.client.session.setSession(UserTokens.fromJson(tokens(2))),
      );
      await settle(tester);

      expect(events, [
        AuthEvent.initial,
        AuthEvent.signedIn,
        AuthEvent.signedIn,
      ]);
    });

    testWidgets('follows a new orvano and stops following the old one', (
      tester,
    ) async {
      final first = await start(tester);
      Widget build(OrvanoFlutter orvano) => app(
        AuthStateBuilder(
          orvano: orvano,
          builder: (context, state) =>
              Text(state.session?.user.id ?? 'signed out'),
        ),
      );
      await tester.pumpWidget(build(first));
      await settle(tester);

      await tester.runAsync(first.dispose);
      final second = await start(tester, stored: storedSession(4));
      await tester.pumpWidget(build(second));
      expect(find.text('usr_1'), findsOneWidget);
      await settle(tester);
    });

    testWidgets('OrvanoProvider hands the orvano down', (tester) async {
      final orvano = await start(tester);
      OrvanoFlutter? found;
      OrvanoFlutter? maybe;

      await tester.pumpWidget(
        app(
          OrvanoProvider(
            orvano: orvano,
            child: Builder(
              builder: (context) {
                found = OrvanoProvider.of(context);
                maybe = OrvanoProvider.maybeOf(context);
                return const SizedBox();
              },
            ),
          ),
        ),
      );

      expect(found, same(orvano));
      expect(maybe, same(orvano));
    });

    testWidgets('without an orvano or a provider it says what to do', (
      tester,
    ) async {
      await tester.pumpWidget(
        app(AuthStateBuilder(builder: (context, state) => const SizedBox())),
      );

      final error = tester.takeException();
      expect(error, isA<FlutterError>());
      expect('$error', contains('OrvanoProvider'));
      expect('$error', contains('orvano:'));

      await tester.pumpWidget(
        app(
          Builder(
            builder: (context) {
              expect(OrvanoProvider.maybeOf(context), isNull);
              expect(() => OrvanoProvider.of(context), throwsFlutterError);
              return const SizedBox();
            },
          ),
        ),
      );
    });
  });
}
