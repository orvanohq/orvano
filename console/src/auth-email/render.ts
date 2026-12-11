/**
 * The browser renderer of the auth email preview (spec 0017, "Templates and rendering"). It keeps the server's rules:
 * `{{`, optional spaces, a name of `[a-z_]+`, optional spaces, `}}`; HTML encoded in the HTML, as is in the text, and
 * control characters and line separators turned into spaces in the subject (spec 0056, AC-8). A sequence that does not match, or a name with no value, stays.
 */

const placeholder = /\{\{ *([a-z_]+) *\}\}/g;

/** The sample link and code of every preview and test send (`SampleValues` on the server). */
export const sampleLink = "https://example.com/auth/sample?token=sample";
export const sampleCode = "123456";
export const sampleExpiresInMinutes = 15;

/** `{{expires_in}}`: rounded down; up to 90 minutes in minutes, below 48 hours in hours, else in days. */
export function expiresIn(minutes: number): string {
  if (!Number.isInteger(minutes) || minutes < 1) {
    throw new RangeError("minutes must be a whole number of at least 1");
  }
  if (minutes <= 90) {
    return plural(minutes, "minute");
  }
  return minutes < 48 * 60
    ? plural(Math.floor(minutes / 60), "hour")
    : plural(Math.floor(minutes / (24 * 60)), "day");
}

function plural(count: number, unit: string) {
  return `${count} ${unit}${count === 1 ? "" : "s"}`;
}

function encodeHtml(value: string): string {
  return value
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function replace(
  template: string,
  values: Record<string, string>,
  encode: (value: string) => string,
): string {
  return template.replace(placeholder, (match, name: string) =>
    Object.hasOwn(values, name) ? encode(values[name]) : match,
  );
}

/**
 * A value as it may stand in a subject (spec 0056, AC-8, the server's `TemplateRenderer.OneLine`): a CR LF pair, then
 * every other control character and the Unicode line and paragraph separators (U+0085, U+2028, U+2029), become one
 * space each.
 */
export function oneLine(value: string): string {
  let out = "";
  for (const c of value.replaceAll("\r\n", " ")) {
    const code = c.charCodeAt(0);
    const control =
      code <= 0x1f ||
      (code >= 0x7f && code <= 0x9f) ||
      code === 0x2028 ||
      code === 0x2029;
    out += control ? " " : c;
  }
  return out;
}

export type Rendered = { subject: string; html: string; text: string };

export function render(
  template: Rendered,
  values: Record<string, string>,
): Rendered {
  return {
    subject: replace(template.subject, values, oneLine),
    html: replace(template.html, values, encodeHtml),
    text: replace(template.text, values, (v) => v),
  };
}

/** The preview's values: the project's name, the signed in account's email, and the sample link or code. */
export function sampleValues(
  kind: string,
  appName: string,
  email: string,
): Record<string, string> {
  return {
    app_name: appName,
    email,
    [kind === "passcode" ? "code" : "link"]:
      kind === "passcode" ? sampleCode : sampleLink,
    expires_in_minutes: String(sampleExpiresInMinutes),
    expires_in: expiresIn(sampleExpiresInMinutes),
  };
}

/**
 * The preview frame's document: a Content Security Policy first, so a template cannot load remote images or CSS in the
 * viewer's browser (the frame is also `sandbox=""`, so no script runs).
 */
export const previewPolicy =
  "default-src 'none'; style-src 'unsafe-inline'; img-src data:";

export function previewDocument(html: string): string {
  return `<meta http-equiv="Content-Security-Policy" content="${previewPolicy}">${html}`;
}
