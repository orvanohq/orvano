"use client";

import { useInfiniteQuery, useQuery } from "@tanstack/react-query";

import type {
  Bucket,
  CreateBucketRequest,
  ProjectId,
  UpdateBucketRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's bucket list (spec 0052, AC-7). */
export function bucketsKey(project: string) {
  return ["buckets", project] as const;
}

/** The cache key of one bucket. */
export function bucketKey(project: string, bucket: string) {
  return ["bucket", project, bucket] as const;
}

/** `bucket.list`, 50 at a time, ordered by name (AC-7). */
export function useBucketsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: bucketsKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.bucket.list(
        pageParam ? { cursor: pageParam, limit: 50 } : { limit: 50 },
        { signal, project: project as ProjectId },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `bucket.get` for the bucket tabs (AC-9). */
export function useBucket(project: string, bucket: string) {
  return useQuery({
    queryKey: bucketKey(project, bucket),
    queryFn: ({ signal }) =>
      management.bucket.get(bucket, { signal, project: project as ProjectId }),
    retry: false,
  });
}

/** `bucket.create` (AC-8). */
export function createBucket(project: string, body: CreateBucketRequest) {
  return management.bucket.create(body, { project: project as ProjectId });
}

/** `bucket.update` with only what changed (AC-18, AC-20). */
export function updateBucket(
  project: string,
  bucket: string,
  body: UpdateBucketRequest,
) {
  return management.bucket.update(bucket, body, {
    project: project as ProjectId,
  });
}

/** `bucket.delete` (AC-19). */
export function deleteBucket(project: string, bucket: string) {
  return management.bucket.delete(bucket, { project: project as ProjectId });
}

/** Every loaded bucket, in order. */
export function loadedBuckets(
  pages: { data: readonly Bucket[] }[] | undefined,
): Bucket[] {
  return pages?.flatMap((page) => page.data) ?? [];
}

/** The server's bucket name rule (spec 0041): lowercase letters, digits, `_` and `-`, 1 to 63, not `buckets`. */
export const bucketNamePattern = /^[a-z0-9][a-z0-9_-]{0,62}$/;
