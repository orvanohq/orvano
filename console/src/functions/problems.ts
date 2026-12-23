import { OrvanoApiError, OrvanoNetworkError } from "orvano";

import { waitInWords } from "@/lib/api/client";

/** A failed call in words (spec 0068, AC-19): the problem's own `detail` and `hint`, or what to do when unreachable. */
export function problemText(error: unknown): { title: string; body: string } {
  if (error instanceof OrvanoNetworkError) {
    return {
      title: "Could not reach Orvano",
      body: "Check that the server is running and your connection works, then try again.",
    };
  }
  if (error instanceof OrvanoApiError) {
    if (error.status === 429 && error.retryAfter) {
      return {
        title: error.detail,
        body: `Wait ${waitInWords(error.retryAfter)}, then try again.`,
      };
    }
    return { title: error.detail, body: error.hint };
  }
  return {
    title: "Something went wrong",
    body: "Try again. If it keeps failing, check the Orvano logs.",
  };
}

/** A failed call on one line, for a place with no room for a title and a body: its `detail`, then its `hint`. */
export function problemLine(error: unknown): string {
  const { title, body } = problemText(error);
  return body ? `${/[.!?]$/.test(title) ? title : `${title}.`} ${body}` : title;
}

/** Whether a failure should refetch what it touched (AC-19): a conflict or a refused change. */
export function isStale(error: unknown): boolean {
  return (
    error instanceof OrvanoApiError &&
    (error.status === 409 || error.status === 422)
  );
}
