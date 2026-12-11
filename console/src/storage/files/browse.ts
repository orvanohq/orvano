"use client";

import { useInfiniteQuery } from "@tanstack/react-query";

import type { ProjectId, StorageEntry } from "@orvano/management";

import { management } from "@/lib/api/transport";

/** How many entries a page asks for, and the thumbnail box (spec 0052, AC-9). */
export const browseLimit = 100;
export const thumbnailBox = 320;

/** Every browse query of a bucket starts with this, so an upload or a delete refetches the bucket's folders. */
export function browseBucketKey(project: string, bucket: string) {
  return ["storage-browse", project, bucket] as const;
}

/** The cache key of one folder and filter: an older filter's answer never replaces a newer one's (AC-9). */
export function browseKey(
  project: string,
  bucket: string,
  prefix: string,
  filter: string,
) {
  return [...browseBucketKey(project, bucket), prefix, filter] as const;
}

/** `bucket_file.browse` for one folder level, with `prefix` = folder + filter, 100 at a time with thumbnails. */
export function useBrowse(
  project: string,
  bucket: string,
  prefix: string,
  filter: string,
) {
  return useInfiniteQuery({
    queryKey: browseKey(project, bucket, prefix, filter),
    queryFn: ({ pageParam, signal }) =>
      management.bucketFile.browse(
        bucket,
        {
          prefix: prefix + filter || undefined,
          limit: browseLimit,
          thumbnail: thumbnailBox,
          cursor: pageParam ?? undefined,
        },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** An entry's key: a file and a folder of the same text differ by kind (AC-9). */
export function entryKey(entry: Pick<StorageEntry, "kind" | "path">) {
  return `${entry.kind}:${entry.path}`;
}
