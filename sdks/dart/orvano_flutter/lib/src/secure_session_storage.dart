import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:orvano/orvano.dart';

/// Keeps the user's session in the iOS keychain or Android's encrypted storage
/// (spec 0025, AC-12), under the key `orvano.session.<project>`.
///
/// On iOS the item is readable after the first unlock (so a refresh in the
/// background works), stays on this device and is never synced to iCloud. On
/// Android it lives in a namespace of its own, so a reset never touches the
/// app's own keys. A value Android can no longer decrypt (after a backup
/// restore, say) reads as signed out; a locked iOS keychain is not a lost
/// session, so that read fails and the next call reads again.
final class SecureSessionStorage implements SessionStorage {
  /// The storage for [project].
  SecureSessionStorage(String project) : key = 'orvano.session.$project';

  /// The key the session is stored under.
  final String key;

  static const FlutterSecureStorage _storage = FlutterSecureStorage(
    iOptions: IOSOptions(
      accessibility: KeychainAccessibility.first_unlock_this_device,
      synchronizable: false,
    ),
    aOptions: AndroidOptions(storageNamespace: 'orvano', resetOnError: true),
  );

  @override
  Future<String?> read() async {
    try {
      return await _storage.read(key: key);
    } on PlatformException {
      if (defaultTargetPlatform != TargetPlatform.android) {
        rethrow;
      }
      try {
        await _storage.delete(key: key);
      } on PlatformException {
        // The plugin already wiped what it could not decrypt.
      }
      return null;
    }
  }

  @override
  Future<void> write(String value) => _storage.write(key: key, value: value);

  @override
  Future<void> delete() => _storage.delete(key: key);
}
