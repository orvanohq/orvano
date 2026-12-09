import 'row_json.dart';

/// [value] double quoted with `\` and `"` escaped: the Rows API grammar always reads it as text.
String quoteFilterText(String value) =>
    '"${value.replaceAll(r'\', r'\\').replaceAll('"', r'\"')}"';

/// One filter value as the grammar takes it (spec 0036, AC-14): a string quoted, an int as digits, a bool bare, a
/// [DateTime] in UTC with six fraction digits, quoted. Throws [ArgumentError] for anything else, `null` included.
String encodeFilterValue(Object? value) {
  if (value is String) {
    return quoteFilterText(value);
  }
  if (value is bool) {
    return value ? 'true' : 'false';
  }
  if (value is int) {
    return value.toString();
  }
  if (value is DateTime) {
    return quoteFilterText(RowJson.encodeDateTime(value));
  }
  throw ArgumentError.value(
    value,
    'value',
    value == null
        ? 'null is never a filter value: use isNull'
        : 'A filter value is a String, an int, a bool or a DateTime; send a decimal as a String',
  );
}

/// The values of an `in` condition: one or more, each encoded.
String encodeFilterList(Iterable<Object?> values) {
  final list = values.toList();
  if (list.isEmpty) {
    throw ArgumentError.value(
      values,
      'values',
      'inList needs at least one value: an empty list matches nothing',
    );
  }
  return '(${list.map(encodeFilterValue).join(',')})';
}
