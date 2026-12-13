import { Fragment, type ReactNode } from "react";

/**
 * Text that came from a function or a build (spec 0068, AC-16): rendered as text only, with each C0 control character
 * but tab and line feed, `DEL` and each C1 control character shown as `\xNN`, so terminal colour codes stay visible and
 * can never reorder or hide what is around them.
 */
 
const controls = /[\u0000-\u0008\u000b-\u001f\u007f-\u009f]/g;

/** `\xNN` for one control character. */
function escaped(char: string): string {
  return `\\x${char.charCodeAt(0).toString(16).padStart(2, "0")}`;
}

/** The text with every control character written as `\xNN` (AC-16). */
export function escapeControls(text: string): string {
  return text.replace(controls, escaped);
}

/** The text as React nodes: plain runs, and each escaped control in a muted span, so it reads as an escape. */
export function SafeText({ text }: { text: string }): ReactNode {
  const parts: ReactNode[] = [];
  let last = 0;
  for (const match of text.matchAll(controls)) {
    const at = match.index ?? 0;
    if (at > last) {
      parts.push(text.slice(last, at));
    }
    parts.push(
      <span key={at} className="text-ink-muted">
        {escaped(match[0])}
      </span>,
    );
    last = at + match[0].length;
  }
  if (last === 0) {
    return text;
  }
  if (last < text.length) {
    parts.push(text.slice(last));
  }
  return parts.map((part, i) => <Fragment key={i}>{part}</Fragment>);
}

const reasons: Record<number, string> = {
  100: "Continue",
  101: "Switching Protocols",
  200: "OK",
  201: "Created",
  202: "Accepted",
  204: "No Content",
  206: "Partial Content",
  301: "Moved Permanently",
  302: "Found",
  303: "See Other",
  304: "Not Modified",
  307: "Temporary Redirect",
  308: "Permanent Redirect",
  400: "Bad Request",
  401: "Unauthorized",
  403: "Forbidden",
  404: "Not Found",
  405: "Method Not Allowed",
  406: "Not Acceptable",
  408: "Request Timeout",
  409: "Conflict",
  410: "Gone",
  412: "Precondition Failed",
  413: "Content Too Large",
  415: "Unsupported Media Type",
  422: "Unprocessable Content",
  429: "Too Many Requests",
  500: "Internal Server Error",
  501: "Not Implemented",
  502: "Bad Gateway",
  503: "Service Unavailable",
  504: "Gateway Timeout",
};

/** An HTTP status with its reason phrase (`200 OK`), or the number alone for one the table lacks (AC-12). */
export function statusText(status: number): string {
  const reason = reasons[status];
  return reason ? `${status} ${reason}` : String(status);
}

/** A duration in words for tables: `850 ms`, `12.4 s`, `3 min 5 s`. */
export function durationText(ms: number): string {
  if (ms < 1_000) {
    return `${ms} ms`;
  }
  if (ms < 60_000) {
    return `${(ms / 1_000).toFixed(1)} s`;
  }
  const minutes = Math.floor(ms / 60_000);
  const seconds = Math.round((ms % 60_000) / 1_000);
  return `${minutes} min ${seconds} s`;
}

/** A size in words: `512 B`, `1.2 KB`, `3.4 MB`. */
export function bytesText(bytes: number): string {
  if (bytes < 1_024) {
    return `${bytes} B`;
  }
  if (bytes < 1_024 * 1_024) {
    return `${(bytes / 1_024).toFixed(1)} KB`;
  }
  return `${(bytes / 1_024 / 1_024).toFixed(1)} MB`;
}

const logTime = new Intl.DateTimeFormat("en-GB", {
  month: "short",
  day: "numeric",
  hour: "2-digit",
  minute: "2-digit",
  second: "2-digit",
  fractionalSecondDigits: 3,
});

/** A log line's time to the millisecond, in the browser's zone. */
export function timeText(iso: string): string {
  return logTime.format(new Date(iso));
}
