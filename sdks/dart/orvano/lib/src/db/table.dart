import 'encode.dart';

/// A table of a generated `orvano_types.dart` (spec 0036, AC-5): its name and how to read its row. Pass one to
/// `orvano.db.table(Tables.posts)`.
abstract class OrvanoTable<R, I extends RowInsert<R>, U extends RowUpdate<R>> {
  /// The table [name].
  const OrvanoTable(this.name);

  /// The table's name in the schema.
  final String name;

  /// Reads one row as the API answers it.
  R decode(Map<String, Object?> json);
}

/// One condition on rows of [R], made by a typed column: `Tables.posts.views.gt(10)`.
final class OrvanoFilter<R> {
  const OrvanoFilter._(this.condition);

  /// The condition as the `filter` grammar writes it, such as `views.gt.10`.
  final String condition;

  @override
  String toString() => condition;
}

/// A column of [R] holding [V]. Every column can be tested for `null`; a `json` column only that.
class OrvanoColumn<R, V> {
  /// The column [name]; [required] says whether it never holds `null`.
  const OrvanoColumn(this.name, {required this.required});

  /// The column's name in the schema.
  final String name;

  /// Whether the column never holds `null`.
  final bool required;

  /// Rows whose column is `null` (or, with `false`, is not).
  OrvanoFilter<R> isNull([bool isNull = true]) =>
      OrvanoFilter._('$name.is_null.${isNull ? 'true' : 'false'}');

  OrvanoFilter<R> _op(String op, Object? value) =>
      OrvanoFilter._('$name.$op.${encodeFilterValue(value)}');
}

/// A column that can be compared for equality and ordered: every kind but `json`.
class OrvanoEqColumn<R, V> extends OrvanoColumn<R, V> {
  /// The column [name].
  const OrvanoEqColumn(super.name, {required super.required});

  /// Rows whose column equals [value].
  OrvanoFilter<R> eq(V value) => _op('eq', value);

  /// Rows whose column differs from [value].
  OrvanoFilter<R> neq(V value) => _op('neq', value);

  /// Rows whose column is one of [values] (1 to 100 of them).
  OrvanoFilter<R> inList(List<V> values) =>
      OrvanoFilter._('$name.in.${encodeFilterList(values)}');
}

/// A column with an order: every kind but `boolean`, `json` and `owner_id`.
class OrvanoCompareColumn<R, V> extends OrvanoEqColumn<R, V> {
  /// The column [name].
  const OrvanoCompareColumn(super.name, {required super.required});

  /// Rows whose column is greater than [value].
  OrvanoFilter<R> gt(V value) => _op('gt', value);

  /// Rows whose column is greater than or equal to [value].
  OrvanoFilter<R> gte(V value) => _op('gte', value);

  /// Rows whose column is less than [value].
  OrvanoFilter<R> lt(V value) => _op('lt', value);

  /// Rows whose column is less than or equal to [value].
  OrvanoFilter<R> lte(V value) => _op('lte', value);
}

/// A `text` column, which can also be searched.
class OrvanoTextColumn<R> extends OrvanoCompareColumn<R, String> {
  /// The column [name].
  const OrvanoTextColumn(super.name, {required super.required});

  /// Rows whose column contains [value] (case insensitive).
  OrvanoFilter<R> contains(String value) => _op('contains', value);
}

/// A relation column of [R] whose row of [T] a query can expand into the field [key].
class OrvanoRelation<R, T> {
  /// The relation [column], the [key] its row is answered under, and its target [table].
  const OrvanoRelation(this.column, this.key, this.table);

  /// The relation column, such as `author_id`.
  final String column;

  /// The key the related row is answered under, such as `author`.
  final String key;

  /// The related table.
  final OrvanoTable<T, RowInsert<T>, RowUpdate<T>> table;
}

/// The values that create a row of [R]: only the fields given are sent, and each column in [clear] is sent as
/// `null`.
abstract class RowInsert<R> {
  /// The values, with the nullable columns to send as `null` in [clear].
  const RowInsert({this.clear = const <Never>{}});

  /// Nullable columns to send as `null`.
  final Set<OrvanoColumn<R, Object?>> clear;

  /// The body to send. Throws [ArgumentError] for a required column in [clear], or one both given and cleared.
  Map<String, Object?> toJson();
}

/// The values that change a row of [R]: only the fields given are sent, and each column in [clear] is set to
/// `null`.
abstract class RowUpdate<R> {
  /// The values, with the nullable columns to set to `null` in [clear].
  const RowUpdate({this.clear = const <Never>{}});

  /// Nullable columns to set to `null`.
  final Set<OrvanoColumn<R, Object?>> clear;

  /// The body to send. Throws [ArgumentError] for a required column in [clear], or one both given and cleared.
  Map<String, Object?> toJson();
}
