// The schema design scenario (spec 0081): the tables, columns, relation and indexes match the task, and the app
// uses the generated row types.

import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";

import { obj } from "../../src/api.ts";
import type { CheckContext } from "../../src/checks.ts";

interface Column {
  readonly name: string;
  readonly type: unknown;
  readonly required: unknown;
  readonly default: unknown;
  readonly references: unknown;
  readonly on_delete: unknown;
}

interface Index {
  readonly columns: readonly string[];
  readonly unique: boolean;
}

async function table(
  t: CheckContext,
  name: string,
): Promise<{ columns: Column[]; indexes: Index[] } | null> {
  const answer = await t.manage.send("GET", `/v1/db/default/tables/${name}`);
  if (answer.status !== 200) {
    return null;
  }
  const body = obj(answer.body);
  const columns = (Array.isArray(body.columns) ? body.columns : []).map(
    (c) => obj(c) as unknown as Column,
  );
  const indexes = (Array.isArray(body.indexes) ? body.indexes : []).map((i) => {
    const index = obj(i);
    return {
      columns: Array.isArray(index.columns) ? index.columns.map(String) : [],
      unique: index.unique === true,
    };
  });
  return { columns, indexes };
}

function describe(column: Column | undefined): string {
  return column === undefined ? "missing" : JSON.stringify(column);
}

export default async function check(t: CheckContext): Promise<void> {
  const projects = await table(t, "projects");
  t.expect(
    "projects_table",
    projects !== null,
    projects === null
      ? "table projects does not exist"
      : "table projects exists",
  );
  const tasks = await table(t, "tasks");
  t.expect(
    "tasks_table",
    tasks !== null,
    tasks === null ? "table tasks does not exist" : "table tasks exists",
  );
  if (projects === null || tasks === null) {
    return;
  }

  const name = projects.columns.find((c) => c.name === "name");
  t.expect(
    "projects_name",
    name?.type === "text" && name.required === true,
    `projects.name: ${describe(name)}`,
  );
  t.expect(
    "projects_name_unique",
    projects.indexes.some(
      (i) => i.unique && i.columns.length === 1 && i.columns[0] === "name",
    ),
    `projects indexes: ${JSON.stringify(projects.indexes)}`,
  );

  const title = tasks.columns.find((c) => c.name === "title");
  t.expect(
    "tasks_title",
    title?.type === "text" && title.required === true,
    `tasks.title: ${describe(title)}`,
  );
  const done = tasks.columns.find((c) => c.name === "done");
  t.expect(
    "tasks_done",
    done?.type === "boolean" && done.default === false,
    `tasks.done: ${describe(done)}`,
  );
  const project = tasks.columns.find((c) => c.name === "project_id");
  t.expect(
    "tasks_project_id",
    project?.type === "relation" &&
      project.references === "projects" &&
      project.on_delete === "cascade",
    `tasks.project_id: ${describe(project)}`,
  );
  t.expect(
    "tasks_done_index",
    tasks.indexes.some(
      (i) => i.columns.length === 1 && i.columns[0] === "done",
    ),
    `tasks indexes: ${JSON.stringify(tasks.indexes)}`,
  );

  const typesFile = join(t.dir, "lib", "orvano-types.ts");
  const types = existsSync(typesFile) ? readFileSync(typesFile, "utf8") : "";
  const exported = (type: string): boolean =>
    new RegExp(`export (type|interface) ${type}\\b`).test(types);
  t.expect(
    "row_types",
    exported("Task") &&
      exported("Project") &&
      /\btitle\b/.test(types) &&
      /\bproject_id\b/.test(types),
    types === ""
      ? "lib/orvano-types.ts does not exist"
      : "lib/orvano-types.ts exports Task and Project with their columns",
  );
  const pageFile = join(t.dir, "app", "page.tsx");
  const page = existsSync(pageFile) ? readFileSync(pageFile, "utf8") : "";
  t.expect(
    "page_uses_types",
    /orvano-types/.test(page) && /\bTask\b/.test(page),
    "app/page.tsx imports the Task type from lib/orvano-types.ts",
  );
}
