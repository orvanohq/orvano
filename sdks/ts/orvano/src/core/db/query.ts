// The chained query builder of spec 0036 (AC-9, AC-11): every method answers a new builder, and the terminals send
// the Rows API's `filter`, `sort`, `select`, `limit` and `cursor` through the generated `row` service.

import type { RowService } from "../../generated/client/services/row.ts";
import { OrvanoApiError, OrvanoRowHiddenError } from "../errors.ts";
import { walkPages, type Page } from "../page.ts";
import type { CallOptions, WriteOptions } from "../transport.ts";
import type {
  AnyColumn,
  CompareColumn,
  EqColumn,
  QueryTable,
  SortColumn,
  TextColumn,
  ValueOf,
} from "./database.ts";
import { compactSelect, encodeList, encodeValue } from "./encode.ts";
import type { SelectCheck, SelectResult } from "./select.ts";

/** What `toParams()` answers: the query a list would send, unset parts left out. */
export type QueryParams = {
  filter?: string;
  sort?: string;
  select?: string;
  limit?: number;
  cursor?: string;
};

/** `order`'s options. */
export type OrderOptions = { readonly desc?: boolean };

type State = {
  readonly database: string;
  readonly table: string;
  readonly filters: readonly string[];
  readonly sorts: readonly string[];
  readonly select: string | undefined;
  readonly limit: number | undefined;
  readonly cursor: string | undefined;
};

/**
 * A query on one table, built step by step. Every method answers a new builder; awaiting it (or `page()`) lists one
 * page. Writes (`insert`, `update`, `delete`, ...) target one ID and refuse a builder holding filters, an order, a
 * limit or a cursor.
 */
export class DbQuery<T extends QueryTable, R> implements PromiseLike<Page<R>> {
  readonly #row: RowService;
  readonly #state: State;

  /** @internal Made by `orvano.db.from(table)` or `orvano.db.database(name).from(table)`. */
  constructor(row: RowService, state: State) {
    this.#row = row;
    this.#state = state;
  }

  #with(change: Partial<State>): DbQuery<T, R> {
    return new DbQuery<T, R>(this.#row, { ...this.#state, ...change });
  }

  #filter(condition: string): DbQuery<T, R> {
    return this.#with({ filters: [...this.#state.filters, condition] });
  }

  /**
   * The fields to answer: column names, `*`, and related rows as `column(fields)` or `key:column(fields)`. With a
   * generated `Database`, a literal string shapes the rows and a mistake fails to compile. Whitespace is dropped.
   */
  select<S extends string>(
    fields: S & SelectCheck<T, S>,
  ): DbQuery<T, SelectResult<T, S>> {
    return new DbQuery<T, SelectResult<T, S>>(this.#row, {
      ...this.#state,
      select: compactSelect(fields),
    });
  }

  /** Rows whose `column` equals `value`. */
  eq<C extends EqColumn<T>>(column: C, value: ValueOf<T, C>): DbQuery<T, R> {
    return this.#filter(`${column}.eq.${encodeValue(value)}`);
  }

  /** Rows whose `column` differs from `value`. */
  neq<C extends EqColumn<T>>(column: C, value: ValueOf<T, C>): DbQuery<T, R> {
    return this.#filter(`${column}.neq.${encodeValue(value)}`);
  }

  /** Rows whose `column` is greater than `value`. */
  gt<C extends CompareColumn<T>>(
    column: C,
    value: ValueOf<T, C>,
  ): DbQuery<T, R> {
    return this.#filter(`${column}.gt.${encodeValue(value)}`);
  }

  /** Rows whose `column` is greater than or equal to `value`. */
  gte<C extends CompareColumn<T>>(
    column: C,
    value: ValueOf<T, C>,
  ): DbQuery<T, R> {
    return this.#filter(`${column}.gte.${encodeValue(value)}`);
  }

  /** Rows whose `column` is less than `value`. */
  lt<C extends CompareColumn<T>>(
    column: C,
    value: ValueOf<T, C>,
  ): DbQuery<T, R> {
    return this.#filter(`${column}.lt.${encodeValue(value)}`);
  }

  /** Rows whose `column` is less than or equal to `value`. */
  lte<C extends CompareColumn<T>>(
    column: C,
    value: ValueOf<T, C>,
  ): DbQuery<T, R> {
    return this.#filter(`${column}.lte.${encodeValue(value)}`);
  }

  /** Rows whose `column` is one of `values` (1 to 100 of them). */
  in<C extends EqColumn<T>>(
    column: C,
    values: readonly ValueOf<T, C>[],
  ): DbQuery<T, R> {
    return this.#filter(`${column}.in.${encodeList(values)}`);
  }

  /** Rows whose text `column` contains `value` (case insensitive). */
  contains(column: TextColumn<T>, value: string): DbQuery<T, R> {
    return this.#filter(`${column}.contains.${encodeValue(value)}`);
  }

  /** Rows whose `column` is `null` (or, with `false`, is not). */
  isNull(column: AnyColumn<T>, isNull = true): DbQuery<T, R> {
    return this.#filter(`${column}.is_null.${isNull ? "true" : "false"}`);
  }

  /** Sorts by `column`, after any earlier `order` (at most 3; rows tie break on `id`). */
  order(column: SortColumn<T>, options: OrderOptions = {}): DbQuery<T, R> {
    return this.#with({
      sorts: [
        ...this.#state.sorts,
        `${options.desc === true ? "-" : ""}${column}`,
      ],
    });
  }

  /** Rows per page (1 to 200; the server's default is 50). */
  limit(count: number): DbQuery<T, R> {
    return this.#with({ limit: count });
  }

  /** Starts at a page's `next_cursor`; valid only with the same filters, order and select that made it. */
  cursor(cursor: string): DbQuery<T, R> {
    return this.#with({ cursor });
  }

  /** The query a list sends, unset parts left out. */
  toParams(): QueryParams {
    const { filters, sorts, select, limit, cursor } = this.#state;
    const params: QueryParams = {};
    if (filters.length > 0) {
      params.filter = filters.join(",");
    }

    if (sorts.length > 0) {
      params.sort = sorts.join(",");
    }

    if (select !== undefined) {
      params.select = select;
    }

    if (limit !== undefined) {
      params.limit = limit;
    }

    if (cursor !== undefined) {
      params.cursor = cursor;
    }

    return params;
  }

  /** One page of matching rows. */
  page(options?: CallOptions): Promise<Page<R>> {
    return this.#row.list(
      this.#state.database,
      this.#state.table,
      this.toParams(),
      options,
    ) as Promise<Page<R>>;
  }

  /** Lets `await query` list one page. */
  then<A = Page<R>, B = never>(
    onFulfilled?: ((page: Page<R>) => A | PromiseLike<A>) | null,
    onRejected?: ((reason: unknown) => B | PromiseLike<B>) | null,
  ): Promise<A | B> {
    return this.page().then(onFulfilled, onRejected);
  }

  /** Every matching row, page after page, from the builder's cursor (if any) with its limit as the page size. */
  all(options?: CallOptions): AsyncGenerator<R> {
    const params = this.toParams();
    return walkPages((cursor) => {
      const next = cursor ?? params.cursor;
      return this.#row.list(
        this.#state.database,
        this.#state.table,
        next === undefined ? params : { ...params, cursor: next },
        options,
      ) as Promise<Page<R>>;
    });
  }

  /** How many rows match the filters (order, select, limit and cursor are not sent). */
  async count(options?: CallOptions): Promise<number> {
    const filter = this.toParams().filter;
    const answer = await this.#row.count(
      this.#state.database,
      this.#state.table,
      filter === undefined ? {} : { filter },
      options,
    );
    return answer.count;
  }

  /** The row with this ID, shaped by `select`, or `null` when there is none or the caller may not read it. */
  async find(id: string, options?: CallOptions): Promise<R | null> {
    try {
      return (await this.#row.get(
        this.#state.database,
        this.#state.table,
        id,
        this.#selectParam(),
        options,
      )) as R;
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "db.row_not_found"
      ) {
        return null;
      }

      throw error;
    }
  }

  /**
   * Creates one row and answers it, shaped by `select`. Throws `OrvanoRowHiddenError` when the row was made but the
   * caller may not read it.
   */
  async insert(values: T["insert"], options?: WriteOptions): Promise<R> {
    this.#refuseQuery("insert");
    const row = await this.#row.create(
      this.#state.database,
      this.#state.table,
      values,
      this.#selectParam(),
      options,
    );
    if (this.#hidden(row)) {
      throw new OrvanoRowHiddenError([String(row["id"])], [row]);
    }

    return row as R;
  }

  /**
   * Creates 1 to 1,000 rows in one request and answers them in input order. Throws `OrvanoRowHiddenError` when any
   * new row is hidden from the caller.
   */
  async insertMany(
    values: readonly T["insert"][],
    options?: WriteOptions,
  ): Promise<R[]> {
    this.#refuseQuery("insertMany");
    const answer = await this.#row.createMany(
      this.#state.database,
      this.#state.table,
      { rows: [...values] },
      this.#selectParam(),
      options,
    );
    if (answer.data.some((row) => this.#hidden(row))) {
      throw new OrvanoRowHiddenError(
        answer.data.map((row) => String(row["id"])),
        answer.data,
      );
    }

    return answer.data as R[];
  }

  /** Creates one row and answers only its ID: for tables the caller may create in but not read. */
  async insertId(values: T["insert"], options?: WriteOptions): Promise<string> {
    this.#refuseQuery("insertId");
    const row = await this.#row.create(
      this.#state.database,
      this.#state.table,
      values,
      { select: "id" },
      options,
    );
    return String(row["id"]);
  }

  /** Changes the row with this ID and answers it, shaped by `select`. */
  async update(
    id: string,
    values: T["update"],
    options?: WriteOptions,
  ): Promise<R> {
    this.#refuseQuery("update");
    return (await this.#row.update(
      this.#state.database,
      this.#state.table,
      id,
      values,
      this.#selectParam(),
      options,
    )) as R;
  }

  /** Deletes the row with this ID. */
  async delete(id: string, options?: WriteOptions): Promise<void> {
    this.#refuseQuery("delete");
    await this.#row.delete(
      this.#state.database,
      this.#state.table,
      id,
      options,
    );
  }

  #selectParam(): { select?: string } {
    return this.#state.select === undefined
      ? {}
      : { select: this.#state.select };
  }

  /** A create is hidden when it answered exactly `{ id }` but the select asked for more. */
  #hidden(row: Record<string, unknown>): boolean {
    if (this.#state.select === "id") {
      return false;
    }

    const keys = Object.keys(row);
    return keys.length === 1 && keys[0] === "id";
  }

  #refuseQuery(write: string): void {
    const { filters, sorts, limit, cursor } = this.#state;
    if (
      filters.length > 0 ||
      sorts.length > 0 ||
      limit !== undefined ||
      cursor !== undefined
    ) {
      throw new TypeError(
        `${write} targets one row by ID, so it cannot run on a query holding filters, an order, a limit or a cursor. Start from orvano.db.from(table).`,
      );
    }
  }
}
