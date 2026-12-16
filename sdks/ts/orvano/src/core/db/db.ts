// `orvano.db` (spec 0036, AC-9 and AC-15): the entry to the query builder on every client. Spec 0094 adds
// `database(name)`: `from` queries the project's `default` database, `database("analytics").from(...)` another one.

import type { RowService } from "../../generated/client/services/row.ts";
import type {
  AnyDatabase,
  GenericDatabase,
  RowTable,
  TableOf,
} from "./database.ts";
import { DbQuery } from "./query.ts";

/** Queries on the tables of one database, typed by a `Database` type argument. */
export type DatabaseClient<D extends GenericDatabase = AnyDatabase> = {
  /** The database's name, `default` for `orvano.db` (spec 0094, AC-25). */
  readonly name: string;
  /** A query on `table`. With a generated `Database`, only its table names compile. */
  from<K extends keyof D["tables"] & string>(
    table: K,
  ): DbQuery<TableOf<D, K>, D["tables"][K]["row"]>;
  /** A query on `table` read as `R`: column names checked against `R`, values not checked, no select narrowing. */
  from<R extends Record<string, unknown> = never>(
    table: [R] extends [never] ? never : string,
  ): DbQuery<RowTable<R>, R>;
};

/**
 * `orvano.db`: queries on the `default` database's tables, typed by the client's `Database` type argument, and
 * `database(name)` for another database of the project.
 */
export type DbClient<D extends GenericDatabase = AnyDatabase> =
  DatabaseClient<D> & {
    /**
     * The database called `name` (such as `analytics`), typed by `T`, the `Database` type `orvano types --database
     * <name>` writes. `database("default")` is the same as `orvano.db`.
     */
    database<T extends GenericDatabase = AnyDatabase>(
      name: string,
    ): DatabaseClient<T>;
  };

const databaseName = /^[a-z][a-z0-9_]{0,31}$/;

function databaseClient(row: RowService, database: string): DatabaseClient {
  return {
    name: database,
    from: (table: string) =>
      new DbQuery(row, {
        database,
        table,
        filters: [],
        sorts: [],
        select: undefined,
        limit: undefined,
        cursor: undefined,
      }),
  } as unknown as DatabaseClient;
}

/** @internal Builds `db` on the client's generated `row` service. */
export function createDb<D extends GenericDatabase>(
  row: RowService,
): DbClient<D> {
  return {
    ...databaseClient(row, "default"),
    database: (name: string) => {
      if (!databaseName.test(name)) {
        throw new TypeError(
          `${JSON.stringify(name)} is not a database name: use 1 to 32 lowercase letters, digits and underscores, starting with a letter.`,
        );
      }
      return databaseClient(row, name);
    },
  } as unknown as DbClient<D>;
}
