// `orvano.db` (spec 0036, AC-9 and AC-15): the entry to the query builder on every client.

import type { RowService } from "../../generated/client/services/row.ts";
import type {
  AnyDatabase,
  GenericDatabase,
  RowTable,
  TableOf,
} from "./database.ts";
import { DbQuery } from "./query.ts";

/** `orvano.db`: queries on the project's tables, typed by the client's `Database` type argument. */
export type DbClient<D extends GenericDatabase = AnyDatabase> = {
  /** A query on `table`. With a generated `Database`, only its table names compile. */
  from<K extends keyof D["tables"] & string>(
    table: K,
  ): DbQuery<TableOf<D, K>, D["tables"][K]["row"]>;
  /** A query on `table` read as `R`: column names checked against `R`, values not checked, no select narrowing. */
  from<R extends Record<string, unknown> = never>(
    table: [R] extends [never] ? never : string,
  ): DbQuery<RowTable<R>, R>;
};

/** @internal Builds `db` on the client's generated `row` service. */
export function createDb<D extends GenericDatabase>(
  row: RowService,
): DbClient<D> {
  return {
    from: (table: string) =>
      new DbQuery(row, {
        table,
        filters: [],
        sorts: [],
        select: undefined,
        limit: undefined,
        cursor: undefined,
      }),
  } as unknown as DbClient<D>;
}
