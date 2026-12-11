"use client";

import { useQuery } from "@tanstack/react-query";

import type {
  BucketFileSignUrlParams,
  ProjectId,
  UpdateFileRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of one file. */
export function fileKey(project: string, bucket: string, id: string) {
  return ["storage-file", project, bucket, id] as const;
}

/** `bucket_file.get` for the file sheet (spec 0052, AC-12). */
export function useFile(project: string, bucket: string, id: string | null) {
  return useQuery({
    queryKey: fileKey(project, bucket, id ?? ""),
    queryFn: ({ signal }) =>
      management.bucketFile.get(bucket, id!, {
        signal,
        project: project as ProjectId,
      }),
    enabled: id !== null,
    retry: false,
  });
}

/** `bucket_file.sign_url`. */
export function signLink(
  project: string,
  bucket: string,
  id: string,
  params: BucketFileSignUrlParams,
  signal?: AbortSignal,
) {
  return management.bucketFile.signUrl(bucket, id, params, {
    signal,
    project: project as ProjectId,
  });
}

/** A public bucket's plain link: the signed link's address without its query (AC-13). */
export function plainLinkOf(url: string) {
  const at = url.indexOf("?");
  return at < 0 ? url : url.slice(0, at);
}

/** `bucket_file.update` with only the changed fields (AC-13). */
export function updateFile(
  project: string,
  bucket: string,
  id: string,
  body: UpdateFileRequest,
) {
  return management.bucketFile.update(bucket, id, body, {
    project: project as ProjectId,
  });
}

/** `bucket_file.delete` (AC-19). */
export function deleteFile(project: string, bucket: string, id: string) {
  return management.bucketFile.delete(bucket, id, {
    project: project as ProjectId,
  });
}

/** `bucket_file.replace` with one part named file (AC-13). */
export function replaceFile(
  project: string,
  bucket: string,
  id: string,
  file: File,
) {
  return management.bucketFile.replace(
    bucket,
    id,
    { file },
    { project: project as ProjectId },
  );
}

/** How long each Copy link choice lasts, in seconds (AC-13). */
export const linkLifetimes = [
  { label: "1 hour", seconds: 3600 },
  { label: "1 day", seconds: 86_400 },
  { label: "7 days", seconds: 604_800 },
] as const;

/** Whether the page may write to the clipboard (a secure context: https or localhost). */
export function canUseClipboard() {
  return (
    typeof navigator !== "undefined" &&
    typeof navigator.clipboard?.writeText === "function" &&
    window.isSecureContext
  );
}
