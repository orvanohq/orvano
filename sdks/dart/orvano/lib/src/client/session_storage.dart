/// Where a client keeps the user's session between runs (spec 0020, AC-10): one string, read, written whole and
/// deleted. Flutter apps use secure storage; a Dart server that keeps sessions uses a file only it can read.
abstract interface class SessionStorage {
  /// The stored value, or null when there is none.
  Future<String?> read();

  /// Replaces the stored value.
  Future<void> write(String value);

  /// Removes the stored value.
  Future<void> delete();
}

/// Keeps the session in memory only, so it is gone when the program ends. The default.
final class MemorySessionStorage implements SessionStorage {
  /// An empty storage.
  MemorySessionStorage();

  String? _value;

  @override
  Future<String?> read() async => _value;

  @override
  Future<void> write(String value) async => _value = value;

  @override
  Future<void> delete() async => _value = null;
}
