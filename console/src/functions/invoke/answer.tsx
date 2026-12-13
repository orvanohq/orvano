"use client";

import { Download } from "lucide-react";
import Link from "next/link";

import type { FunctionCallResult } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";

import { runHref } from "../routes";
import { bytesText, durationText, SafeText, statusText } from "../text";
import { base64Size } from "./request";

/** How much of a text body the panel shows (AC-12). */
export const shownBodyChars = 256 * 1_024;

/** The answer's `Content-Type`, whatever its case. */
function contentType(headers: Record<string, unknown> | null): string {
  for (const [name, value] of Object.entries(headers ?? {})) {
    if (name.toLowerCase() === "content-type") {
      return String(value);
    }
  }
  return "";
}

/** A text body as shown: pretty JSON when the answer says JSON and it parses, else as it came. */
export function shownText(body: string, type: string): string {
  if (/\bjson\b/i.test(type) || /\+json\b/i.test(type)) {
    try {
      return JSON.stringify(JSON.parse(body), null, 2);
    } catch {
      return body;
    }
  }
  return body;
}

/** The body's bytes, for the download. */
function bodyBytes(result: FunctionCallResult): Uint8Array<ArrayBuffer> {
  const body = result.body ?? "";
  if (result.body_encoding === "base64") {
    const raw = atob(body);
    const bytes = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) {
      bytes[i] = raw.charCodeAt(i);
    }
    return bytes;
  }
  return new TextEncoder().encode(body);
}

/** Saves the body as `body.bin` through a `Blob`; it is never rendered as HTML (AC-12). */
function download(result: FunctionCallResult) {
  const url = URL.createObjectURL(
    new Blob([bodyBytes(result)], { type: "application/octet-stream" }),
  );
  const link = document.createElement("a");
  link.href = url;
  link.download = "body.bin";
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1_000);
}

/**
 * A test call's answer (spec 0068, AC-12): status with its reason, duration, cold start, the run link, the headers and
 * the body as escaped text (AC-16) or its size for base64.
 */
export function InvokeAnswer({
  project,
  name,
  result,
}: {
  project: string;
  name: string;
  result: FunctionCallResult;
}) {
  const headers = Object.entries(result.headers ?? {});
  const type = contentType(result.headers);

  return (
    <section
      aria-labelledby="invoke-answer"
      className="flex flex-col gap-4 rounded-lg border border-border p-4"
    >
      <h2 id="invoke-answer" className="text-h2 text-ink">
        Answer
      </h2>
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-small">
        <dt className="text-ink-muted">Status</dt>
        <dd className="text-ink">
          {result.status === null ? "No status" : statusText(result.status)}
        </dd>
        <dt className="text-ink-muted">Duration</dt>
        <dd className="text-ink">
          {durationText(result.duration_ms)}
          {result.cold_start && " (cold start)"}
        </dd>
        {result.run_id && (
          <>
            <dt className="text-ink-muted">Run</dt>
            <dd>
              <Link
                href={runHref(project, name, result.run_id)}
                className="font-mono text-mono-small text-brand-ink underline underline-offset-2"
              >
                {result.run_id}
              </Link>
            </dd>
          </>
        )}
      </dl>
      <div className="flex flex-col gap-2">
        <h3 className="text-body-strong text-ink">Headers</h3>
        {headers.length === 0 ? (
          <p className="text-small text-ink-muted">No headers.</p>
        ) : (
          <TableScroll label="Answer headers">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Name</TableHead>
                  <TableHead>Value</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {headers.map(([header, value]) => (
                  <TableRow key={header}>
                    <TableCell className="font-mono text-mono-small text-ink">
                      {header}
                    </TableCell>
                    <TableCell className="font-mono text-mono-small break-all whitespace-normal text-ink">
                      <SafeText text={String(value)} />
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableScroll>
        )}
      </div>
      <div className="flex flex-col gap-2">
        <div className="flex items-center gap-3">
          <h3 className="flex-1 text-body-strong text-ink">Body</h3>
          {result.body !== null && (
            <Button
              type="button"
              variant="secondary"
              size="sm"
              onClick={() => download(result)}
            >
              <Download aria-hidden="true" data-icon="inline-start" />
              Download body
            </Button>
          )}
        </div>
        <Body result={result} type={type} />
      </div>
    </section>
  );
}

function Body({ result, type }: { result: FunctionCallResult; type: string }) {
  if (result.body === null) {
    return <p className="text-small text-ink-muted">No body.</p>;
  }
  if (result.body_encoding === "base64") {
    const size = base64Size(result.body) ?? 0;
    return (
      <p className="text-small text-ink">
        A binary body of {bytesText(size)}. Download it to look inside.
      </p>
    );
  }
  if (result.body === "") {
    return <p className="text-small text-ink-muted">An empty body.</p>;
  }
  const text = shownText(result.body, type);
  const cut = text.length > shownBodyChars;
  return (
    <>
      {cut && (
        <p className="text-small text-ink-muted">
          The body is long: only its first 256 KiB are shown. Download it for
          the rest.
        </p>
      )}
      <pre
        tabIndex={0}
        aria-label="Answer body"
        className="max-h-[32rem] overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small whitespace-pre-wrap break-all text-ink outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        <SafeText text={cut ? text.slice(0, shownBodyChars) : text} />
      </pre>
    </>
  );
}
