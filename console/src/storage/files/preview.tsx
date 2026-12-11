"use client";

import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { OrvanoApiError } from "orvano";

import type { ProjectId, StoredFile } from "@orvano/management";

import { management } from "@/lib/api/transport";

import { signLink } from "./files";

/** How a file previews, by its stored type (spec 0052, AC-12). */
export type PreviewKind = "image" | "svg" | "video" | "audio" | "text" | "none";

const rasterTypes = new Set([
  "image/jpeg",
  "image/png",
  "image/webp",
  "image/gif",
]);
const textTypes = new Set([
  "application/json",
  "application/xml",
  "application/x-ndjson",
]);

/** The largest original shown when the transformed preview is refused, and the largest text read. */
export const plainPreviewMax = 20 * 1024 * 1024;
export const textPreviewMax = 1024 * 1024;
export const textPreviewChars = 200_000;
const previewLifetime = 3600;

/** The type alone, lowercased, without parameters such as `charset`. */
function baseType(mime: string) {
  return mime.split(";")[0].trim().toLowerCase();
}

export function previewKindOf(
  file: Pick<StoredFile, "mime_type" | "size">,
): PreviewKind {
  const type = baseType(file.mime_type);
  if (rasterTypes.has(type)) {
    return "image";
  }
  if (type === "image/svg+xml") {
    return "svg";
  }
  if (type.startsWith("video/")) {
    return "video";
  }
  if (type.startsWith("audio/")) {
    return "audio";
  }
  if (
    (type.startsWith("text/") || textTypes.has(type)) &&
    file.size <= textPreviewMax
  ) {
    return "text";
  }
  return "none";
}

/** Whether a refused transformed sign means "try the original" (AC-12): a smaller instance cap or transforms off. */
function transformRefused(error: unknown) {
  return (
    error instanceof OrvanoApiError &&
    (error.status === 400 || error.code === "storage.transform_unsupported")
  );
}

type Source = { url: string; transformed: boolean } | { failed: true };

/** The preview of one file, keyed by its blob through `sha256` and `updated_at`, so a replace loads a new one. */
export function FilePreview({
  project,
  bucket,
  file,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
}) {
  const kind = previewKindOf(file);
  return (
    <div className="flex min-h-40 items-center justify-center overflow-hidden rounded-md border border-border bg-surface-subtle">
      {kind === "image" ? (
        <ImagePreview
          key={`${file.id}:${file.sha256}:${file.updated_at}`}
          project={project}
          bucket={bucket}
          file={file}
        />
      ) : kind === "svg" || kind === "video" || kind === "audio" ? (
        <MediaPreview
          project={project}
          bucket={bucket}
          file={file}
          kind={kind}
        />
      ) : kind === "text" ? (
        <TextPreview project={project} bucket={bucket} file={file} />
      ) : (
        <Note>No preview for this file type. Use Download to open it.</Note>
      )}
    </div>
  );
}

function Note({ children }: { children: string }) {
  return (
    <p className="p-6 text-center text-small text-ink-muted">{children}</p>
  );
}

const previewKey = (
  project: string,
  bucket: string,
  file: StoredFile,
  kind: string,
) =>
  [
    "storage-preview",
    project,
    bucket,
    file.id,
    file.sha256,
    file.updated_at,
    kind,
  ] as const;

/** JPEG, PNG, WebP and GIF: the 1600 WebP copy, else the original up to 20 MiB, else a note (AC-12). */
function ImagePreview({
  project,
  bucket,
  file,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
}) {
  // Set when the transformed copy failed in the <img>: the original is tried once, if small enough.
  const [imageFailed, setImageFailed] = useState(false);
  const [plainFailed, setPlainFailed] = useState(false);
  const source = useQuery({
    queryKey: [...previewKey(project, bucket, file, "image"), imageFailed],
    queryFn: async ({ signal }): Promise<Source> => {
      if (!imageFailed) {
        try {
          const { url } = await signLink(
            project,
            bucket,
            file.id,
            {
              expires_in: previewLifetime,
              w: 1600,
              h: 1600,
              fit: "contain",
              format: "webp",
              q: 85,
            },
            signal,
          );
          return { url, transformed: true };
        } catch (error) {
          if (!transformRefused(error)) {
            throw error;
          }
        }
      }
      if (file.size > plainPreviewMax) {
        return { failed: true };
      }
      const { url } = await signLink(
        project,
        bucket,
        file.id,
        { expires_in: previewLifetime },
        signal,
      );
      return { url, transformed: false };
    },
    retry: false,
    staleTime: (previewLifetime - 60) * 1000,
  });

  if (source.isPending) {
    return <Note>Loading the preview…</Note>;
  }
  if (source.isError || "failed" in source.data || plainFailed) {
    return <Note>The preview could not load.</Note>;
  }
  const { url, transformed } = source.data;
  return (
    // eslint-disable-next-line @next/next/no-img-element
    <img
      src={url}
      alt={`Preview of ${file.name}`}
      className="max-h-96 max-w-full object-contain"
      onError={() =>
        transformed ? setImageFailed(true) : setPlainFailed(true)
      }
    />
  );
}

/** SVG, video and audio: a plain signed link of the original (AC-12). */
function MediaPreview({
  project,
  bucket,
  file,
  kind,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
  kind: "svg" | "video" | "audio";
}) {
  const [failed, setFailed] = useState(false);
  const link = useQuery({
    queryKey: previewKey(project, bucket, file, kind),
    queryFn: ({ signal }) =>
      signLink(
        project,
        bucket,
        file.id,
        { expires_in: previewLifetime },
        signal,
      ),
    retry: false,
    staleTime: (previewLifetime - 60) * 1000,
  });
  if (link.isPending) {
    return <Note>Loading the preview…</Note>;
  }
  if (link.isError || failed) {
    return <Note>The preview could not load.</Note>;
  }
  const url = link.data.url;
  if (kind === "svg") {
    return (
      // eslint-disable-next-line @next/next/no-img-element
      <img
        src={url}
        alt={`Preview of ${file.name}`}
        className="max-h-96 max-w-full object-contain"
        onError={() => setFailed(true)}
      />
    );
  }
  if (kind === "video") {
    return (
      <video
        src={url}
        controls
        preload="metadata"
        aria-label={`Preview of ${file.name}`}
        className="max-h-96 max-w-full"
        onError={() => setFailed(true)}
      />
    );
  }
  return (
    <audio
      src={url}
      controls
      preload="metadata"
      aria-label={`Preview of ${file.name}`}
      className="w-full p-4"
      onError={() => setFailed(true)}
    />
  );
}

/** Text up to 1 MiB through the session, decoded as UTF-8 and shown as text, first 200,000 characters (AC-12). */
function TextPreview({
  project,
  bucket,
  file,
}: {
  project: string;
  bucket: string;
  file: StoredFile;
}) {
  const text = useQuery({
    queryKey: previewKey(project, bucket, file, "text"),
    queryFn: async ({ signal }) => {
      const blob = await management.bucketFile.download(
        bucket,
        file.id,
        {},
        {
          signal,
          project: project as ProjectId,
        },
      );
      const decoded = new TextDecoder("utf-8").decode(await blob.arrayBuffer());
      return decoded.length > textPreviewChars
        ? { text: decoded.slice(0, textPreviewChars), cut: true }
        : { text: decoded, cut: false };
    },
    retry: false,
  });
  if (text.isPending) {
    return <Note>Loading the preview…</Note>;
  }
  if (text.isError) {
    return <Note>The preview could not load.</Note>;
  }
  return (
    <div className="flex w-full flex-col self-stretch">
      <pre
        tabIndex={0}
        aria-label={`Text of ${file.name}`}
        className="max-h-96 w-full overflow-auto p-3 font-mono text-mono-small whitespace-pre-wrap text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {text.data.text}
      </pre>
      {text.data.cut && (
        <p className="border-t border-border px-3 py-2 text-caption text-ink-muted">
          Showing the first 200,000 characters. Download the file to see all of
          it.
        </p>
      )}
    </div>
  );
}
