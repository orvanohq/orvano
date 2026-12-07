import 'dart:convert';
import 'dart:math';

import 'package:crypto/crypto.dart';

/// A fresh raw nonce for one sign in: 32 random bytes, base64url without
/// padding (43 characters).
String makeNonce(Random random) => base64Url
    .encode(List<int>.generate(32, (_) => random.nextInt(256)))
    .replaceAll('=', '');

/// What the sign in sheet is given: the lowercase hex SHA-256 of [nonce]. The
/// raw nonce goes to Orvano, which checks the token carries this hash.
String nonceHash(String nonce) => sha256.convert(utf8.encode(nonce)).toString();
