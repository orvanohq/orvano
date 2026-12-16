import type { DbRow, Schema } from "@orvano/management";

import { column, problem, table, type ApiMock } from "./fixtures";
import { projectPath } from "./helpers";

/** The Rows tab's address (spec 0037, AC-1): the landing route with `?table=` and any extra query. */
export const rowsPath = (tableName: string, query = "") =>
  `${projectPath("/project/database/")}&table=${tableName}${query}`;

export const listKey = (t: string) => `GET /v1/db/default/tables/${t}/rows`;
export const countKey = (t: string) =>
  `GET /v1/db/default/tables/${t}/rows/count`;
export const rowKey = (t: string, id: string) =>
  `GET /v1/db/default/tables/${t}/rows/${id}`;
export const createKey = (t: string) => `POST /v1/db/default/tables/${t}/rows`;
export const updateKey = (t: string, id: string) =>
  `PATCH /v1/db/default/tables/${t}/rows/${id}`;
export const deleteKey = (t: string, id: string) =>
  `DELETE /v1/db/default/tables/${t}/rows/${id}`;
export const statsKey = "GET /v1/db/default/schema/stats";

/** Row IDs that sort as their number. */
export const rid = (n: number) =>
  `0193f4c2-8a1e-7b3c-9d2f-${String(n).padStart(12, "0")}`;
export const authorId = (n: number) =>
  `0193f4c2-0000-7000-8000-${String(n).padStart(12, "0")}`;

/** `recipes` holds a column of every type, with a relation to `authors` (display column `name`, unique). */
export const rowsSchema: Schema = {
  version: 7,
  updated_at: "2026-12-08T09:00:00.000000Z",
  tables: [
    table("authors", [column("name", "text", { required: true })], {
      indexes: [
        { name: "authors_pkey", columns: ["id"], unique: true, system: true },
        {
          name: "authors_name_key",
          columns: ["name"],
          unique: true,
          system: false,
        },
      ],
    }),
    table("recipes", [
      column("title", "text", { required: true }),
      column("servings", "integer"),
      column("price", "decimal"),
      column("vegan", "boolean"),
      column("cooked_at", "datetime"),
      column("meta", "json"),
      column("cuisine", "enum", {
        values: ["French", "Thai", "Italian"],
        default: "French",
      }),
      column("author_id", "relation", {
        references: "authors",
        on_delete: "set_null",
      }),
      column("photo", "file"),
    ]),
  ],
};

/** The `select` the grid sends for `recipes` (AC-6). */
export const recipesSelect = "*,ref_author_id:author_id(id,name)";

/** A row as the API answers it: the system fields, then `fields`. */
export function row(n: number, fields: DbRow = {}): DbRow {
  return {
    id: rid(n),
    created_at: "2026-12-08T09:00:00.000000Z",
    updated_at: "2026-12-08T09:30:00.000000Z",
    owner_id: null,
    ...fields,
  };
}

/** A recipe with a value of every type. */
export function recipe(n: number, fields: DbRow = {}): DbRow {
  return row(n, {
    title: `Recipe ${n}`,
    servings: 4,
    price: "12.50",
    vegan: true,
    cooked_at: "2026-12-01T18:00:00.000000Z",
    meta: { spicy: false },
    cuisine: "Thai",
    author_id: authorId(1),
    ref_author_id: { id: authorId(1), name: "Ada" },
    photo: null,
    ...fields,
  });
}

/** A page of rows as `table_row.list` answers it. */
export function rowsPage(data: DbRow[], nextCursor: string | null = null) {
  return { status: 200, body: { data, next_cursor: nextCursor } };
}

/** Answers `recipes` with `rows` and a count, the schema with `rowsSchema` and the estimates. */
export function answerRecipes(
  api: ApiMock,
  rows: DbRow[] = [recipe(1), recipe(2)],
  count = rows.length,
) {
  api.set("GET /v1/db/default/schema", { status: 200, body: rowsSchema });
  api.set(listKey("recipes"), rowsPage(rows));
  api.set(countKey("recipes"), { status: 200, body: { count } });
  api.set(statsKey, {
    status: 200,
    body: {
      tables: [
        { name: "authors", row_estimate: 8931 },
        { name: "recipes", row_estimate: 12345 },
      ],
    },
  });
}

/** The query of the last request for `key`, parsed. */
export function lastQuery(api: ApiMock, key: string) {
  const sent = api.sent(key);
  return new URLSearchParams(sent[sent.length - 1]?.search ?? "");
}

export const notFound = (t: string) =>
  problem(404, "db.row_not_found", `The table ${t} has no row with that ID.`);
