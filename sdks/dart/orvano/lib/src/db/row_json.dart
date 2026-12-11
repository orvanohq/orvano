import '../core/equality.dart' as equality;
import 'file_link.dart';
import 'table.dart';

/// The helpers the files `orvano types --lang dart` writes call (spec 0036, AC-5): reading a row's JSON with a
/// [FormatException] that names the table and column, writing date times in the API's form, and comparing `json`
/// columns. They are static members, so no column name in a generated row can shadow them.
abstract final class RowJson {
  /// A required text-like value.
  static String string(Map<String, Object?> json, String table, String column) {
    final value = json[column];
    return value is String ? value : _bad(table, column, 'a string', value);
  }

  /// A nullable text-like value; a missing key reads as `null`.
  static String? stringOrNull(
    Map<String, Object?> json,
    String table,
    String column,
  ) {
    final value = json[column];
    return value == null || value is String
        ? value as String?
        : _bad(table, column, 'a string or null', value);
  }

  /// A required integer.
  static int integer(Map<String, Object?> json, String table, String column) {
    final value = json[column];
    return value is int ? value : _bad(table, column, 'an integer', value);
  }

  /// A nullable integer; a missing key reads as `null`.
  static int? integerOrNull(
    Map<String, Object?> json,
    String table,
    String column,
  ) {
    final value = json[column];
    return value == null || value is int
        ? value as int?
        : _bad(table, column, 'an integer or null', value);
  }

  /// A required boolean.
  static bool boolean(Map<String, Object?> json, String table, String column) {
    final value = json[column];
    return value is bool ? value : _bad(table, column, 'a boolean', value);
  }

  /// A nullable boolean; a missing key reads as `null`.
  static bool? booleanOrNull(
    Map<String, Object?> json,
    String table,
    String column,
  ) {
    final value = json[column];
    return value == null || value is bool
        ? value as bool?
        : _bad(table, column, 'a boolean or null', value);
  }

  /// A required date and time, in UTC.
  static DateTime dateTime(
    Map<String, Object?> json,
    String table,
    String column,
  ) {
    final value = json[column];
    final parsed = value is String ? DateTime.tryParse(value) : null;
    return parsed?.toUtc() ?? _bad(table, column, 'a date and time', value);
  }

  /// A nullable date and time, in UTC; a missing key reads as `null`.
  static DateTime? dateTimeOrNull(
    Map<String, Object?> json,
    String table,
    String column,
  ) => json[column] == null ? null : dateTime(json, table, column);

  /// A required `json` value: any JSON but `null`.
  static Object value(Map<String, Object?> json, String table, String column) =>
      json[column] ?? _bad(table, column, 'a JSON value', null);

  /// A required file column's link (spec 0051).
  static OrvanoFileLink fileLink(
    Map<String, Object?> json,
    String table,
    String column,
  ) {
    final value = json[column];
    if (value is Map) {
      try {
        return OrvanoFileLink.fromJson(value.cast<String, Object?>());
      } on FormatException catch (error) {
        throw FormatException('$table.$column: ${error.message}');
      }
    }
    return _bad(table, column, 'a file link', value);
  }

  /// A nullable file column's link; a missing key reads as `null`.
  static OrvanoFileLink? fileLinkOrNull(
    Map<String, Object?> json,
    String table,
    String column,
  ) => json[column] == null ? null : fileLink(json, table, column);

  /// An expanded row under [key], read with [decode], or `null` when the query did not expand it or the related
  /// row is missing.
  static T? rowOrNull<T>(
    Map<String, Object?> json,
    String key,
    T Function(Map<String, Object?> json) decode,
  ) {
    final value = json[key];
    if (value == null) {
      return null;
    }
    if (value is Map<String, Object?>) {
      return decode(value);
    }
    if (value is Map) {
      return decode(value.cast<String, Object?>());
    }
    throw FormatException(
      '$key: expected a related row or null, got ${value.runtimeType}.',
    );
  }

  /// [value] in UTC as `yyyy-MM-ddTHH:mm:ss.ffffffZ`, the form the API answers. Throws [ArgumentError] for a year
  /// outside 0001 to 9999.
  static String encodeDateTime(DateTime value) {
    final utc = value.toUtc();
    if (utc.year < 1 || utc.year > 9999) {
      throw ArgumentError.value(
        value,
        'value',
        'A date must fall in the years 0001 to 9999',
      );
    }
    String pad(int n, [int width = 2]) => n.toString().padLeft(width, '0');
    return '${pad(utc.year, 4)}-${pad(utc.month)}-${pad(utc.day)}'
        'T${pad(utc.hour)}:${pad(utc.minute)}:${pad(utc.second)}'
        '.${pad(utc.millisecond * 1000 + utc.microsecond, 6)}Z';
  }

  /// [encodeDateTime], or `null` for `null`.
  static String? encodeDateTimeOrNull(DateTime? value) =>
      value == null ? null : encodeDateTime(value);

  /// Deep equality of two JSON values (the SDK's `jsonEquals`).
  static bool jsonEquals(Object? a, Object? b) => equality.jsonEquals(a, b);

  /// A hash that agrees with [jsonEquals] (the SDK's `jsonHash`).
  static int jsonHash(Object? value) => equality.jsonHash(value);

  /// [values] plus `null` for each column in [clear]. Throws [ArgumentError] for a required column in [clear], or
  /// one both given and cleared.
  static Map<String, Object?> write(
    Set<OrvanoColumn<Object?, Object?>> clear,
    Map<String, Object?> values,
  ) {
    if (clear.isEmpty) {
      return values;
    }
    final written = Map<String, Object?>.of(values);
    for (final column in clear) {
      if (column.required) {
        throw ArgumentError.value(
          column.name,
          'clear',
          '${column.name} is required, so it cannot be cleared to null',
        );
      }
      if (values.containsKey(column.name)) {
        throw ArgumentError.value(
          column.name,
          'clear',
          '${column.name} is both given and cleared',
        );
      }
      written[column.name] = null;
    }
    return written;
  }

  static Never _bad(
    String table,
    String column,
    String expected,
    Object? got,
  ) => throw FormatException(
    '$table.$column: expected $expected, got '
    '${got == null ? 'null' : got.runtimeType}.',
  );
}
