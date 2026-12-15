import { useQuery, type UseQueryResult } from "@tanstack/react-query";

import type { ProjectId } from "@orvano/management";

import { useSchema } from "@/database/schema";
import { useAllEmailTemplatesQuery } from "@/email/templates";
import { management } from "@/lib/api/transport";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

import type { ResourceKind } from "./actions";

/** At most this many names of one kind are read (spec 0088, AC-6): 4 pages of 50. */
export const resourceCap = 200;

/** One named resource of the project. */
export type Resource = {
  kind: ResourceKind;
  /** What the address and the intent name it by: the name, the template key, the webhook ID. */
  key: string;
  /** What the item reads. */
  label: string;
  /** A second, smaller text (a template's key). */
  detail?: string;
};

/** What the palette shows for one kind: its items, whether the list was cut, and its state. */
export type ResourceList = {
  kind: ResourceKind;
  items: Resource[];
  capped: boolean;
  status: "pending" | "error" | "success";
  retry: () => void;
};

/** Each kind's group heading, its noun and the address parameter that names one (AC-6). */
export const resourceKinds: Record<
  ResourceKind,
  {
    heading: string;
    noun: string;
    plural: string;
    param: string;
    landing: string;
  }
> = {
  table: {
    heading: "Tables",
    noun: "table",
    plural: "tables",
    param: "table",
    landing: pages.database.path,
  },
  bucket: {
    heading: "Buckets",
    noun: "bucket",
    plural: "buckets",
    param: "bucket",
    landing: pages.storage.path,
  },
  function: {
    heading: "Functions",
    noun: "function",
    plural: "functions",
    param: "function",
    landing: pages.functions.path,
  },
  site: {
    heading: "Sites",
    noun: "site",
    plural: "sites",
    param: "site",
    landing: pages.sites.path,
  },
  email_template: {
    heading: "Email templates",
    noun: "email template",
    plural: "email templates",
    param: "key",
    landing: pages.emailTemplate.path,
  },
  webhook: {
    heading: "Webhooks",
    noun: "webhook",
    plural: "webhooks",
    param: "webhook",
    landing: pages.webhooks.path,
  },
};

/** The address of `route` in `project` with the resource's parameter (a table tab, a bucket's settings). */
export function resourceHref(
  route: string,
  project: string,
  kind: ResourceKind,
  key: string,
): string {
  const params = new URLSearchParams({ project });
  params.set(resourceKinds[kind].param, key);
  return `${route}?${params.toString()}`;
}

/** The landing of a resource: a table's Rows, a bucket's Files, a function's Deployments, a template's editor. */
export function resourceLanding(project: string, resource: Resource): string {
  return resourceHref(
    resourceKinds[resource.kind].landing,
    project,
    resource.kind,
    resource.key,
  );
}

/** The palette's own key for a paged list, apart from the pages' infinite queries. */
function paletteKey(project: string, kind: ResourceKind) {
  return ["palette", project, kind] as const;
}

/** Reads up to {@link resourceCap} items of a paged list, and whether there were more. */
async function capped<T>(
  pages: AsyncIterable<T>,
): Promise<{ items: T[]; capped: boolean }> {
  const items: T[] = [];
  for await (const item of pages) {
    if (items.length === resourceCap) {
      return { items, capped: true };
    }
    items.push(item);
  }
  return { items, capped: false };
}

const listOptions = { staleTime: 30_000, retry: false } as const;

function toList<T>(
  kind: ResourceKind,
  query: UseQueryResult<{ items: T[]; capped: boolean }>,
  map: (item: T) => Resource,
): ResourceList {
  return {
    kind,
    items: query.data?.items.map(map) ?? [],
    capped: query.data?.capped ?? false,
    status: query.status,
    retry: () => void query.refetch(),
  };
}

/**
 * The project's named resources, read when the palette is open in a project (AC-6). Each list is keyed by the
 * project and never keeps another project's data on screen. `project` is empty outside a project: nothing is read.
 */
export function useProjectResources(
  project: string,
  open: boolean,
): ResourceList[] {
  const enabled = open && project !== "";
  const options = { project: project as ProjectId };

  const schema = useSchema(project, enabled);
  const buckets = useQuery({
    queryKey: paletteKey(project, "bucket"),
    enabled,
    queryFn: ({ signal }) =>
      capped(management.bucket.listAll({ limit: 50 }, { ...options, signal })),
    ...listOptions,
  });
  const functions = useQuery({
    queryKey: paletteKey(project, "function"),
    enabled,
    queryFn: ({ signal }) =>
      capped(
        management.function.listAll({ limit: 50 }, { ...options, signal }),
      ),
    ...listOptions,
  });
  // Sites: the first page only (spec 0090, AC-14); more than one page shows the cut line.
  const sites = useQuery({
    queryKey: paletteKey(project, "site"),
    enabled,
    queryFn: async ({ signal }) => {
      const page = await management.site.list(
        { limit: 50 },
        { ...options, signal },
      );
      return { items: page.data, capped: page.next_cursor !== null };
    },
    ...listOptions,
  });
  const webhooks = useQuery({
    queryKey: paletteKey(project, "webhook"),
    enabled,
    queryFn: ({ signal }) =>
      capped(management.webhook.listAll({ limit: 50 }, { ...options, signal })),
    ...listOptions,
  });
  const templates = useAllEmailTemplatesQuery(project, enabled);

  const tables: ResourceList = {
    kind: "table",
    items:
      schema.data?.tables.map((t) => ({
        kind: "table" as const,
        key: t.name,
        label: t.name,
      })) ?? [],
    capped: false,
    status: schema.status,
    retry: () => void schema.refetch(),
  };

  return [
    tables,
    toList("bucket", buckets, (b) => ({
      kind: "bucket",
      key: b.name,
      label: b.name,
    })),
    toList("function", functions, (f) => ({
      kind: "function",
      key: f.name,
      label: f.name,
    })),
    toList("site", sites, (site) => ({
      kind: "site",
      key: site.name,
      label: site.name,
    })),
    {
      kind: "email_template",
      items:
        templates.data?.map((t) => ({
          kind: "email_template" as const,
          key: t.key,
          label: t.name,
          detail: t.key,
        })) ?? [],
      capped: false,
      status: templates.status,
      retry: () => void templates.refetch(),
    },
    toList("webhook", webhooks, (w) => ({
      kind: "webhook",
      key: w.id,
      label: w.url.replace(/^https?:\/\//, ""),
    })),
  ];
}

/** The address of a project page by its path. */
export function pageHref(path: string, project: string | null): string {
  return project ? projectHref(path, project) : path;
}
