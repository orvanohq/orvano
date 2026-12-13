import type { FunctionCallRequest } from "@orvano/management";

/** The methods the Invoke tab offers (spec 0068, AC-12). */
export const invokeMethods = [
  "GET",
  "POST",
  "PUT",
  "PATCH",
  "DELETE",
  "HEAD",
  "OPTIONS",
] as const;

/** Spec 0062's caps, checked before sending (AC-12). */
export const invokeCaps = {
  pathBytes: 1_024,
  queryBytes: 8_192,
  headerCount: 64,
  headerBytes: 16_384,
  bodyBytes: 6 * 1_024 * 1_024,
} as const;

/** One header row of the form; `key` only keeps React rows apart. */
export type HeaderRow = { key: number; name: string; value: string };

/** The whole form, kept in `useState` only (AC-12): headers may hold credentials. */
export type InvokeForm = {
  method: string;
  path: string;
  query: string;
  headers: HeaderRow[];
  body: string;
  base64: boolean;
};

/** Where a form problem shows: a field, or one header row's name or value. */
export type InvokeErrors = {
  path?: string;
  query?: string;
  headers?: string;
  body?: string;
  rows?: Record<number, { name?: string; value?: string }>;
};

const token = /^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/;
 
const badValue = /[\r\n\u0000]/;
 
const badPath = /[\u0000- \u007f#\\]/;
const base64Text = /^[A-Za-z0-9+/]*={0,2}$/;

const encoder = new TextEncoder();

/** The UTF-8 size of a text. */
export function byteLength(text: string): number {
  return encoder.encode(text).length;
}

/** The decoded size of base64 text, or null when it is not base64. */
export function base64Size(text: string): number | null {
  const clean = text.replace(/\s+/g, "");
  if (clean.length % 4 !== 0 || !base64Text.test(clean)) {
    return null;
  }
  const padding = clean.endsWith("==") ? 2 : clean.endsWith("=") ? 1 : 0;
  return (clean.length / 4) * 3 - padding;
}

/** The form's problems against spec 0062's request rules and caps; empty when it may be sent. */
export function checkInvoke(form: InvokeForm): InvokeErrors {
  const errors: InvokeErrors = {};
  if (!form.path.startsWith("/")) {
    errors.path = "Start the path with /.";
  } else if (badPath.test(form.path)) {
    errors.path = "Remove spaces, control characters, # and \\ from the path.";
  } else if (byteLength(form.path) > invokeCaps.pathBytes) {
    errors.path = `Keep the path to ${invokeCaps.pathBytes.toLocaleString()} bytes.`;
  }
  if (form.query.startsWith("?")) {
    errors.query = "Leave out the ? at the start.";
  } else if (byteLength(form.query) > invokeCaps.queryBytes) {
    errors.query = `Keep the query to ${invokeCaps.queryBytes.toLocaleString()} bytes.`;
  }
  const rows: NonNullable<InvokeErrors["rows"]> = {};
  let headerBytes = 0;
  for (const row of form.headers) {
    const problem: { name?: string; value?: string } = {};
    if (!row.name) {
      problem.name = "Enter a header name, or remove the row.";
    } else if (!token.test(row.name)) {
      problem.name =
        "Use only letters, digits and ! # $ % & ' * + - . ^ _ ` | ~.";
    }
    if (badValue.test(row.value)) {
      problem.value = "Remove line breaks and NUL characters.";
    }
    if (problem.name || problem.value) {
      rows[row.key] = problem;
    }
    headerBytes += byteLength(row.name) + byteLength(row.value);
  }
  if (Object.keys(rows).length > 0) {
    errors.rows = rows;
  }
  const names = form.headers.map((row) => row.name.toLowerCase());
  if (form.headers.length > invokeCaps.headerCount) {
    errors.headers = `Send at most ${invokeCaps.headerCount} headers.`;
  } else if (new Set(names).size !== names.length) {
    errors.headers = "Each header name may appear once.";
  } else if (headerBytes > invokeCaps.headerBytes) {
    errors.headers = `Keep the header names and values to ${invokeCaps.headerBytes.toLocaleString()} bytes in all.`;
  }
  const size = form.base64 ? base64Size(form.body) : byteLength(form.body);
  if (size === null) {
    errors.body =
      "This is not base64 text. Turn off Body is base64 to send it as text.";
  } else if (size > invokeCaps.bodyBytes) {
    errors.body = "Keep the body to 6 MiB.";
  }
  return errors;
}

/** Whether a check found nothing. */
export function isClean(errors: InvokeErrors): boolean {
  return Object.keys(errors).length === 0;
}

/** The `function.test_invoke` body for a checked form. */
export function invokeBody(form: InvokeForm): FunctionCallRequest {
  const headers = Object.fromEntries(
    form.headers.map((row) => [row.name, row.value]),
  );
  return {
    method: form.method,
    path: form.path,
    query: form.query || null,
    headers: form.headers.length > 0 ? headers : null,
    body: form.body
      ? form.base64
        ? form.body.replace(/\s+/g, "")
        : form.body
      : null,
    body_encoding: form.base64 ? "base64" : "utf8",
  };
}
