import { useQuery } from "@tanstack/react-query";

import type { ProjectId } from "@orvano/management";

import { management } from "@/lib/api/transport";
import { useProjectId } from "@/shell/project-id";

import { dbProjectKey } from "./schema";

/**
 * The cache key of the project's bucket names, under the project's Database key so a restore refreshes it too;
 * `orvano_buckets` is a name no database can have (spec 0094, AC-2).
 */
export function bucketNamesKey(project: string) {
  return [...dbProjectKey(project), "orvano_buckets"] as const;
}

/**
 * Every bucket name of the project (`bucket.list`, page after page), for a file column's bucket select (spec 0051,
 * AC-17). The server checks the name again when it plans the change, so a list that is out of date only costs a
 * `bucket_not_found` on the field.
 */
export function useBucketNames() {
  const project = useProjectId();
  const id = project.status === "valid" ? project.id : "";
  return useQuery({
    queryKey: bucketNamesKey(id),
    enabled: id !== "",
    queryFn: async ({ signal }): Promise<string[]> => {
      const names: string[] = [];
      for await (const bucket of management.bucket.listAll(
        { limit: 100 },
        { project: id as ProjectId, signal },
      )) {
        names.push(bucket.name);
      }
      return names;
    },
    retry: false,
  });
}
