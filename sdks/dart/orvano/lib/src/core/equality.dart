/// Deep equality for the values a generated model holds (spec 0020, AC-18): lists and maps compare item by item, a
/// [DateTime] compares the instant (so a UTC and a local value of the same moment are equal), anything else with `==`.
bool jsonEquals(Object? a, Object? b) {
  if (identical(a, b)) {
    return true;
  }
  if (a is DateTime && b is DateTime) {
    return a.microsecondsSinceEpoch == b.microsecondsSinceEpoch;
  }
  if (a is List<Object?> && b is List<Object?>) {
    if (a.length != b.length) {
      return false;
    }
    for (var i = 0; i < a.length; i++) {
      if (!jsonEquals(a[i], b[i])) {
        return false;
      }
    }
    return true;
  }
  if (a is Map<Object?, Object?> && b is Map<Object?, Object?>) {
    if (a.length != b.length) {
      return false;
    }
    for (final entry in a.entries) {
      if (!b.containsKey(entry.key) || !jsonEquals(entry.value, b[entry.key])) {
        return false;
      }
    }
    return true;
  }
  return a == b;
}

/// A hash code that agrees with [jsonEquals]: equal values give equal codes.
int jsonHash(Object? value) {
  if (value is DateTime) {
    return value.microsecondsSinceEpoch.hashCode;
  }
  if (value is List<Object?>) {
    return Object.hashAll(value.map(jsonHash));
  }
  if (value is Map<Object?, Object?>) {
    // Map order does not count in jsonEquals, so the hash of a map must not depend on it either.
    return Object.hashAllUnordered(
      value.entries.map((e) => Object.hash(e.key, jsonHash(e.value))),
    );
  }
  return value.hashCode;
}
