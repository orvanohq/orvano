import '../client/errors.dart';
import '../core/page.dart';
import '../generated/client/services/row.dart';
import 'encode.dart';
import 'table.dart';

/// What a query holds; every builder step copies it.
final class _State {
  const _State(
    this.database,
    this.table, {
    this.filters = const [],
    this.sorts = const [],
    this.select,
    this.expansions = const [],
    this.limit,
    this.cursor,
  });

  final String database;
  final String table;
  final List<String> filters;
  final List<String> sorts;
  final String? select;
  final List<String> expansions;
  final int? limit;
  final String? cursor;

  _State copy({
    List<String>? filters,
    List<String>? sorts,
    String? select,
    List<String>? expansions,
    int? limit,
    String? cursor,
  }) => _State(
    database,
    table,
    filters: filters ?? this.filters,
    sorts: sorts ?? this.sorts,
    select: select ?? this.select,
    expansions: expansions ?? this.expansions,
    limit: limit ?? this.limit,
    cursor: cursor ?? this.cursor,
  );

  String? get filter => filters.isEmpty ? null : filters.join(',');
  String? get sort => sorts.isEmpty ? null : sorts.join(',');

  /// The select a typed query sends: none, or `*` plus each expansion.
  String? get sentSelect =>
      expansions.isEmpty ? select : ['*', ...expansions].join(',');

  _State withFilter(String condition) => copy(filters: [...filters, condition]);

  _State withOrder(String column, bool desc) =>
      copy(sorts: [...sorts, '${desc ? '-' : ''}$column']);

  /// The query a list sends, unset parts left out.
  Map<String, Object> toParams() => {
    'filter': ?filter,
    'sort': ?sort,
    'select': ?sentSelect,
    'limit': ?limit,
    'cursor': ?cursor,
  };

  void refuseQuery(String write) {
    if (filters.isNotEmpty ||
        sorts.isNotEmpty ||
        limit != null ||
        cursor != null) {
      throw StateError(
        '$write targets one row by ID, so it cannot run on a query holding '
        'filters, an order, a limit or a cursor. Start from orvano.db.',
      );
    }
  }

  /// A create is hidden when it answered exactly `{ id }` but the select asked for more.
  bool hidden(Map<String, Object?> row) =>
      sentSelect != 'id' && row.length == 1 && row.containsKey('id');
}

/// The calls both builders end in, on the generated `row` service.
final class _Runner {
  const _Runner(this.row, this.state);

  final RowService row;
  final _State state;

  Future<Page<Map<String, Object?>>> page(Future<void>? abortTrigger) =>
      _list(state.cursor, abortTrigger);

  Future<Page<Map<String, Object?>>> _list(
    String? cursor,
    Future<void>? abortTrigger,
  ) => row.list(
    state.database,
    state.table,
    filter: state.filter,
    sort: state.sort,
    select: state.sentSelect,
    limit: state.limit,
    cursor: cursor,
    abortTrigger: abortTrigger,
  );

  Stream<Map<String, Object?>> all(Future<void>? abortTrigger) =>
      walkPages((cursor) => _list(cursor ?? state.cursor, abortTrigger));

  Future<int> count(Future<void>? abortTrigger) async => (await row.count(
    state.database,
    state.table,
    filter: state.filter,
    abortTrigger: abortTrigger,
  )).count;

  Future<Map<String, Object?>?> find(
    String id,
    Future<void>? abortTrigger,
  ) async {
    try {
      return await row.get(
        state.database,
        state.table,
        id,
        select: state.sentSelect,
        abortTrigger: abortTrigger,
      );
    } on OrvanoApiException catch (error) {
      if (error.code == 'db.row_not_found') {
        return null;
      }
      rethrow;
    }
  }

  Future<Map<String, Object?>> insert(
    Map<String, Object?> values,
    String? idempotencyKey,
    Future<void>? abortTrigger,
  ) async {
    state.refuseQuery('insert');
    final created = await row.create(
      state.database,
      state.table,
      values: values,
      select: state.sentSelect,
      idempotencyKey: idempotencyKey,
      abortTrigger: abortTrigger,
    );
    if (state.hidden(created)) {
      throw OrvanoRowHiddenException(['${created['id']}'], [created]);
    }
    return created;
  }

  Future<List<Map<String, Object?>>> insertMany(
    List<Map<String, Object?>> values,
    String? idempotencyKey,
    Future<void>? abortTrigger,
  ) async {
    state.refuseQuery('insertMany');
    final answer = await row.createMany(
      state.database,
      state.table,
      rows: values,
      select: state.sentSelect,
      idempotencyKey: idempotencyKey,
      abortTrigger: abortTrigger,
    );
    if (answer.data.any(state.hidden)) {
      throw OrvanoRowHiddenException([
        for (final created in answer.data) '${created['id']}',
      ], answer.data);
    }
    return answer.data;
  }

  Future<String> insertId(
    Map<String, Object?> values,
    String? idempotencyKey,
    Future<void>? abortTrigger,
  ) async {
    state.refuseQuery('insertId');
    final created = await row.create(
      state.database,
      state.table,
      values: values,
      select: 'id',
      idempotencyKey: idempotencyKey,
      abortTrigger: abortTrigger,
    );
    return '${created['id']}';
  }

  Future<Map<String, Object?>> update(
    String id,
    Map<String, Object?> values,
    String? idempotencyKey,
    Future<void>? abortTrigger,
  ) {
    state.refuseQuery('update');
    return row.update(
      state.database,
      state.table,
      id,
      values: values,
      select: state.sentSelect,
      idempotencyKey: idempotencyKey,
      abortTrigger: abortTrigger,
    );
  }

  Future<void> delete(
    String id,
    String? idempotencyKey,
    Future<void>? abortTrigger,
  ) {
    state.refuseQuery('delete');
    return row.delete(
      state.database,
      state.table,
      id,
      idempotencyKey: idempotencyKey,
      abortTrigger: abortTrigger,
    );
  }
}

/// A query on one table by name, on maps (spec 0036, AC-12): `orvano.db.from('posts').eq('published', true)`.
/// Every method answers a new query. Writes target one ID and throw [StateError] on a query holding filters, an
/// order, a limit or a cursor. A create the caller may not read throws [OrvanoRowHiddenException].
final class RowQuery {
  RowQuery._(this._row, this._state);

  final RowService _row;
  final _State _state;

  _Runner get _run => _Runner(_row, _state);

  RowQuery _with(_State state) => RowQuery._(_row, state);

  /// The fields to answer: column names, `*`, and related rows as `column(fields)` or `key:column(fields)`.
  /// Whitespace is dropped.
  RowQuery select(String fields) =>
      _with(_state.copy(select: fields.replaceAll(RegExp(r'\s+'), '')));

  /// Rows whose [column] equals [value] (a `String`, `int`, `bool` or `DateTime`).
  RowQuery eq(String column, Object value) =>
      _with(_state.withFilter('$column.eq.${encodeFilterValue(value)}'));

  /// Rows whose [column] differs from [value].
  RowQuery neq(String column, Object value) =>
      _with(_state.withFilter('$column.neq.${encodeFilterValue(value)}'));

  /// Rows whose [column] is greater than [value].
  RowQuery gt(String column, Object value) =>
      _with(_state.withFilter('$column.gt.${encodeFilterValue(value)}'));

  /// Rows whose [column] is greater than or equal to [value].
  RowQuery gte(String column, Object value) =>
      _with(_state.withFilter('$column.gte.${encodeFilterValue(value)}'));

  /// Rows whose [column] is less than [value].
  RowQuery lt(String column, Object value) =>
      _with(_state.withFilter('$column.lt.${encodeFilterValue(value)}'));

  /// Rows whose [column] is less than or equal to [value].
  RowQuery lte(String column, Object value) =>
      _with(_state.withFilter('$column.lte.${encodeFilterValue(value)}'));

  /// Rows whose [column] is one of [values] (1 to 100 of them).
  RowQuery inList(String column, List<Object> values) =>
      _with(_state.withFilter('$column.in.${encodeFilterList(values)}'));

  /// Rows whose text [column] contains [value] (case insensitive).
  RowQuery contains(String column, String value) =>
      _with(_state.withFilter('$column.contains.${encodeFilterValue(value)}'));

  /// Rows whose [column] is `null` (or, with `false`, is not).
  RowQuery isNull(String column, [bool isNull = true]) =>
      _with(_state.withFilter('$column.is_null.${isNull ? 'true' : 'false'}'));

  /// Sorts by [column], after any earlier `order` (at most 3; rows tie break on `id`).
  RowQuery order(String column, {bool desc = false}) =>
      _with(_state.withOrder(column, desc));

  /// Rows per page (1 to 200; the server's default is 50).
  RowQuery limit(int count) => _with(_state.copy(limit: count));

  /// Starts at a page's `nextCursor`; valid only with the filters, order and select that made it.
  RowQuery cursor(String cursor) => _with(_state.copy(cursor: cursor));

  /// The query a list sends, unset parts left out.
  Map<String, Object> toParams() => _state.toParams();

  /// The rows of the first page.
  Future<List<Map<String, Object?>>> get({Future<void>? abortTrigger}) async =>
      (await page(abortTrigger: abortTrigger)).data;

  /// One page of matching rows.
  Future<Page<Map<String, Object?>>> page({Future<void>? abortTrigger}) =>
      _run.page(abortTrigger);

  /// Every matching row, page after page.
  Stream<Map<String, Object?>> all({Future<void>? abortTrigger}) =>
      _run.all(abortTrigger);

  /// How many rows match the filters (order, select, limit and cursor are not sent).
  Future<int> count({Future<void>? abortTrigger}) => _run.count(abortTrigger);

  /// The row with this [id], or `null` when there is none or the caller may not read it.
  Future<Map<String, Object?>?> find(String id, {Future<void>? abortTrigger}) =>
      _run.find(id, abortTrigger);

  /// Creates one row and answers it, shaped by `select`.
  Future<Map<String, Object?>> insert(
    Map<String, Object?> values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.insert(values, idempotencyKey, abortTrigger);

  /// Creates 1 to 1,000 rows in one request and answers them in input order.
  Future<List<Map<String, Object?>>> insertMany(
    List<Map<String, Object?>> values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.insertMany(values, idempotencyKey, abortTrigger);

  /// Creates one row and answers only its ID: for tables the caller may create in but not read.
  Future<String> insertId(
    Map<String, Object?> values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.insertId(values, idempotencyKey, abortTrigger);

  /// Changes the row with this [id] and answers it, shaped by `select`.
  Future<Map<String, Object?>> update(
    String id,
    Map<String, Object?> values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.update(id, values, idempotencyKey, abortTrigger);

  /// Deletes the row with this [id].
  Future<void> delete(
    String id, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.delete(id, idempotencyKey, abortTrigger);
}

/// A typed query on a table of a generated `orvano_types.dart` (spec 0036, AC-13):
/// `orvano.db.table(Tables.posts).where(Tables.posts.published.eq(true))`. Every method answers a new query; rows
/// come back as [R], and writes take [I] and [U].
final class TableQuery<R, I extends RowInsert<R>, U extends RowUpdate<R>> {
  TableQuery._(this._row, this._table, this._state);

  final RowService _row;
  final OrvanoTable<R, I, U> _table;
  final _State _state;

  _Runner get _run => _Runner(_row, _state);

  TableQuery<R, I, U> _with(_State state) => TableQuery._(_row, _table, state);

  /// Rows matching [filter], after any earlier `where`.
  TableQuery<R, I, U> where(OrvanoFilter<R> filter) =>
      _with(_state.withFilter(filter.condition));

  /// Sorts by [column], after any earlier `order` (at most 3; rows tie break on `id`).
  TableQuery<R, I, U> order(
    OrvanoEqColumn<R, Object?> column, {
    bool desc = false,
  }) => _with(_state.withOrder(column.name, desc));

  /// Answers the row [relation] points at in its field, as `key:column(*)`; at most 10 per query.
  TableQuery<R, I, U> expand(OrvanoRelation<R, Object?> relation) {
    final expansion = '${relation.key}:${relation.column}(*)';
    return _state.expansions.contains(expansion)
        ? this
        : _with(_state.copy(expansions: [..._state.expansions, expansion]));
  }

  /// Rows per page (1 to 200; the server's default is 50).
  TableQuery<R, I, U> limit(int count) => _with(_state.copy(limit: count));

  /// Starts at a page's `nextCursor`; valid only with the filters, order and expansions that made it.
  TableQuery<R, I, U> cursor(String cursor) =>
      _with(_state.copy(cursor: cursor));

  /// The query a list sends, unset parts left out.
  Map<String, Object> toParams() => _state.toParams();

  /// The rows of the first page.
  Future<List<R>> get({Future<void>? abortTrigger}) async =>
      (await page(abortTrigger: abortTrigger)).data;

  /// One page of matching rows.
  Future<Page<R>> page({Future<void>? abortTrigger}) async {
    final page = await _run.page(abortTrigger);
    return Page(
      data: page.data.map(_table.decode).toList(),
      nextCursor: page.nextCursor,
    );
  }

  /// Every matching row, page after page.
  Stream<R> all({Future<void>? abortTrigger}) =>
      _run.all(abortTrigger).map(_table.decode);

  /// How many rows match the filters (order, expansions, limit and cursor are not sent).
  Future<int> count({Future<void>? abortTrigger}) => _run.count(abortTrigger);

  /// The row with this [id], or `null` when there is none or the caller may not read it.
  Future<R?> find(String id, {Future<void>? abortTrigger}) async {
    final found = await _run.find(id, abortTrigger);
    return found == null ? null : _table.decode(found);
  }

  /// Creates one row and answers it.
  Future<R> insert(
    I values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) async => _table.decode(
    await _run.insert(values.toJson(), idempotencyKey, abortTrigger),
  );

  /// Creates 1 to 1,000 rows in one request and answers them in input order.
  Future<List<R>> insertMany(
    List<I> values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) async => (await _run.insertMany(
    [for (final value in values) value.toJson()],
    idempotencyKey,
    abortTrigger,
  )).map(_table.decode).toList();

  /// Creates one row and answers only its ID: for tables the caller may create in but not read.
  Future<String> insertId(
    I values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.insertId(values.toJson(), idempotencyKey, abortTrigger);

  /// Changes the row with this [id] and answers it.
  Future<R> update(
    String id,
    U values, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) async => _table.decode(
    await _run.update(id, values.toJson(), idempotencyKey, abortTrigger),
  );

  /// Deletes the row with this [id].
  Future<void> delete(
    String id, {
    String? idempotencyKey,
    Future<void>? abortTrigger,
  }) => _run.delete(id, idempotencyKey, abortTrigger);
}

/// `orvano.db` (spec 0036): queries on the project's tables, by name on maps or typed through a generated
/// `orvano_types.dart`.
final class OrvanoDb {
  /// Queries on the `default` database through the generated `row` service.
  OrvanoDb(this._row) : _database = 'default';

  OrvanoDb._of(this._row, this._database);

  static final _databaseName = RegExp(r'^[a-z][a-z0-9_]{0,31}$');

  final RowService _row;
  final String _database;

  /// The database these queries act on: `default` for `orvano.db`.
  String get name => _database;

  /// The database called [name] (such as `analytics`) of the project (spec 0094).
  /// `database('default')` is the same as `orvano.db`.
  OrvanoDb database(String name) {
    if (!_databaseName.hasMatch(name)) {
      throw ArgumentError.value(
        name,
        'name',
        'Not a database name: use 1 to 32 lowercase letters, digits and '
            'underscores, starting with a letter.',
      );
    }
    return OrvanoDb._of(_row, name);
  }

  /// A query on [table] by name, answering maps.
  RowQuery from(String table) => RowQuery._(_row, _State(_database, table));

  /// A typed query on [table], such as `Tables.posts`.
  TableQuery<R, I, U> table<R, I extends RowInsert<R>, U extends RowUpdate<R>>(
    OrvanoTable<R, I, U> table,
  ) => TableQuery._(_row, table, _State(_database, table.name));
}
