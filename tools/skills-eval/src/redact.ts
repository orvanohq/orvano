// Redaction for everything the runner writes (spec 0081, AC-15): the exact values it registered, then the rules of
// CredentialPatterns (server/src/Orvano.Infrastructure/Redaction/CredentialPatterns.cs, spec 0065) ported one to one in
// the same order, then third party key shapes. tools/fixtures/redaction/cases.json holds the C# answers; both the C#
// and the TypeScript tests run every case, so the two stay equal.

export const redacted = "[redacted]";

// .NET's \b is Unicode aware (a letter such as "é" is a word character there), JavaScript's is ASCII only, so a leading
// \b is written as "no word character before" with .NET's word class, under the u flag.
const start = String.raw`(?<![\p{L}\p{Mn}\p{Nd}\p{Pc}])`;

function rule(source: string, flags: string): RegExp {
  return new RegExp(source.replaceAll("\\b", start), `${flags}u`);
}

// The names whose value is hidden, as the end of a longer name too, up to the = or :. The lookbehind tries
// each run of name characters once, since this engine backtracks and .NET's NonBacktracking does not.
const pairLead = String.raw`(\b(?<!\b[A-Za-z0-9_\-]+?)[A-Za-z0-9_\-]*(password|passwd|pwd|passphrase|secret|token|api[_\-]?key|private[_\-]?key|secret[_\-]?(access[_\-]?)?key)(\\*["'])?\s*[=:]\s*)`;

// A value inside a JSON string, its quotes (Q) escaped once, and deeper.
const escapedOnce = String.raw`\\Q([^Q\\]|\\+[^Q\\]|(\\{4})*\\{3}Q)+((\\{4})*\\Q)?`;
const escapedMore = String.raw`(?<open>\\{2,}Q)([^Q\\]|\\+[^Q\\]|\\{4,}Q)+(\\+Q)?`;

function escaped(value: string, quote: string): RegExp {
  return rule(pairLead + value.replaceAll("Q", quote), "gi");
}

/** CredentialPatterns.Rules, in order. Each pattern is global; the C# IgnoreCase rules carry the i flag. */
export const credentialRules: readonly (readonly [RegExp, string])[] = [
  // ork_, ora_, orl_, orr_, orc_, ore_: 48 Crockford base32 characters (any case, at least 16, to catch a cut one).
  [rule(String.raw`\bor[kalrce]_[0-9A-Za-z]{16,}`, "g"), redacted],
  // orf_: base64url payload, a dot and the base64url tag.
  [
    rule(String.raw`\borf_[A-Za-z0-9_\-]{16,}(\.[A-Za-z0-9_\-]*)?`, "g"),
    redacted,
  ],
  // whsec_: base64.
  [rule(String.raw`\bwhsec_[A-Za-z0-9+/=]{16,}`, "g"), redacted],
  // A JSON Web Token: three base64url segments, the first a JSON object.
  [
    rule(
      String.raw`\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*`,
      "g",
    ),
    redacted,
  ],
  // Authorization schemes.
  [rule(String.raw`(\b(bearer|basic)\s+)[^\s"',;]+`, "gi"), `$1${redacted}`],
  // Cookie headers written as text.
  [rule(String.raw`(\b(set-)?cookie\s*:\s*)[^\r\n]+`, "gi"), `$1${redacted}`],
  // "secret": "...", password='...': a quoted value to its closing quote, or to the end.
  [rule(pairLead + String.raw`"([^"\\]|\\[\s\S])+"?`, "gi"), `$1"${redacted}"`],
  [rule(pairLead + String.raw`'([^'\\]|\\[\s\S])+'?`, "gi"), `$1'${redacted}'`],
  // \"secret\": \"...\": the same pairs inside a JSON string.
  [escaped(escapedOnce, '"'), `$1\\"${redacted}\\"`],
  [escaped(escapedOnce, "'"), `$1\\'${redacted}\\'`],
  [escaped(escapedMore, '"'), `$1$<open>${redacted}$<open>`],
  [escaped(escapedMore, "'"), `$1$<open>${redacted}$<open>`],
  // password=..., api_key: ... with no quotes, escaped ones included.
  [
    rule(pairLead + String.raw`\\*[^\s"',;&#\\][^\s"',;&#]*`, "gi"),
    `$1${redacted}`,
  ],
  // The password in a URL's user info: the user may be empty, and the last @ before the path ends it.
  [rule(String.raw`(:\/\/[^\/?#\s:@]*:)[^\/?#\s]+@`, "g"), `$1${redacted}@`],
  // Secret query parameters (signed file links carry signature, spec 0043).
  [
    rule(
      String.raw`([?&](signature|sig|token|access_token|refresh_token|apikey|api_key|key)=)[^&\s#"']+`,
      "gi",
    ),
    `$1${redacted}`,
  ],
];

/** Third party secrets an eval handles or an agent might print: the model key and GitHub tokens. */
export const thirdPartyRules: readonly (readonly [RegExp, string])[] = [
  [/\bsk-ant-[A-Za-z0-9_-]{16,}/g, redacted],
  [/\bgh[pousr]_[A-Za-z0-9]{20,}/g, redacted],
  [/\bgithub_pat_[A-Za-z0-9_]{20,}/g, redacted],
];

/** CredentialPatterns.Redact: the C# rules only, for the parity cases. */
export function credentialPatternsRedact(text: string): string {
  let out = text;
  for (const [pattern, replacement] of credentialRules) {
    out = out.replace(pattern, replacement);
  }
  return out;
}

/** Shortest value worth registering; a shorter one would blank ordinary words. */
export const minSecretLength = 8;

export class Redactor {
  readonly #values = new Set<string>();

  /** Registers a value that must never be written. Values shorter than 8 characters are ignored. */
  register(value: string | undefined | null): void {
    if (typeof value === "string" && value.length >= minSecretLength) {
      this.#values.add(value);
    }
  }

  /** The registered values, longest first, for the leak scan. */
  values(): string[] {
    return [...this.#values].sort((a, b) => b.length - a.length);
  }

  redact(text: string): string {
    let out = text;
    for (const value of this.values()) {
      out = out.split(value).join(redacted);
    }
    out = credentialPatternsRedact(out);
    for (const [pattern, replacement] of thirdPartyRules) {
      out = out.replace(pattern, replacement);
    }
    return out;
  }
}
