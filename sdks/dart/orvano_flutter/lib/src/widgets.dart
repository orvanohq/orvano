import 'dart:async';

import 'package:flutter/widgets.dart';
import 'package:orvano/orvano.dart';

import 'orvano_flutter.dart';

/// Hands an [OrvanoFlutter] to the widgets below it (spec 0025, AC-18).
final class OrvanoProvider extends InheritedWidget {
  /// Provides [orvano] to [child] and its descendants.
  const OrvanoProvider({super.key, required this.orvano, required super.child});

  /// The Orvano the descendants use.
  final OrvanoFlutter orvano;

  /// The nearest provider's Orvano; throws a [FlutterError] when there is
  /// none.
  static OrvanoFlutter of(BuildContext context) {
    final orvano = maybeOf(context);
    if (orvano == null) {
      throw FlutterError(
        'OrvanoProvider.of() found no OrvanoProvider above this widget.\n'
        'Wrap your app in OrvanoProvider(orvano: ..., child: ...).',
      );
    }
    return orvano;
  }

  /// The nearest provider's Orvano, or null when there is none.
  static OrvanoFlutter? maybeOf(BuildContext context) =>
      context.dependOnInheritedWidgetOfExactType<OrvanoProvider>()?.orvano;

  @override
  bool updateShouldNotify(OrvanoProvider oldWidget) =>
      !identical(orvano, oldWidget.orvano);
}

/// Builds from the user's sign in state, and rebuilds when it changes (spec
/// 0025, AC-18).
///
/// The first frame already shows the restored session. By default it rebuilds
/// when the person signs in or out, or when the user changes; a token refresh
/// alone does not rebuild. Pass [buildWhen] to choose yourself.
final class AuthStateBuilder extends StatefulWidget {
  /// Builds [builder] from the state of [orvano], or of the nearest
  /// [OrvanoProvider] when [orvano] is left out.
  const AuthStateBuilder({
    super.key,
    this.orvano,
    required this.builder,
    this.buildWhen,
  });

  /// The Orvano to follow; the nearest [OrvanoProvider]'s when null.
  final OrvanoFlutter? orvano;

  /// Builds the widget for a state; `state.session` is null when signed out.
  final Widget Function(BuildContext context, AuthState state) builder;

  /// Whether a change from [previous] to [next] rebuilds.
  final bool Function(AuthState previous, AuthState next)? buildWhen;

  @override
  State<AuthStateBuilder> createState() => _AuthStateBuilderState();
}

final class _AuthStateBuilderState extends State<AuthStateBuilder> {
  OrvanoFlutter? _orvano;
  StreamSubscription<AuthState>? _subscription;
  late AuthState _state;
  bool _first = true;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    _follow(_resolve());
  }

  @override
  void didUpdateWidget(AuthStateBuilder oldWidget) {
    super.didUpdateWidget(oldWidget);
    _follow(_resolve());
  }

  @override
  void dispose() {
    _subscription?.cancel();
    super.dispose();
  }

  OrvanoFlutter _resolve() {
    final orvano = widget.orvano ?? OrvanoProvider.maybeOf(context);
    if (orvano == null) {
      throw FlutterError(
        'AuthStateBuilder found no Orvano.\n'
        'Pass orvano: to AuthStateBuilder, or put an OrvanoProvider above it.',
      );
    }
    return orvano;
  }

  void _follow(OrvanoFlutter orvano) {
    if (identical(orvano, _orvano)) {
      return;
    }
    _subscription?.cancel();
    _orvano = orvano;
    _state = AuthState(AuthEvent.initial, orvano.client.session.current);
    _first = true;
    _subscription = orvano.client.session.changes.listen(
      _changed,
      onError: (Object _) {
        // A storage error; the state stays as it is.
      },
    );
  }

  void _changed(AuthState next) {
    final first = _first;
    _first = false;
    if (first && next.event == AuthEvent.initial && _sameUser(_state, next)) {
      return;
    }
    final previous = _state;
    final rebuild = (widget.buildWhen ?? _defaultBuildWhen)(previous, next);
    _state = next;
    if (rebuild && mounted) {
      setState(() {});
    }
  }

  static bool _sameUser(AuthState previous, AuthState next) =>
      previous.session?.user == next.session?.user;

  static bool _defaultBuildWhen(AuthState previous, AuthState next) =>
      !_sameUser(previous, next);

  @override
  Widget build(BuildContext context) => widget.builder(context, _state);
}
