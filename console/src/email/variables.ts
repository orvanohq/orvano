/**
 * The variable rules of app email templates and sends (spec 0056, AC-2 and AC-7), as the server's `AppTemplateRules`
 * keeps them: spec 0017's pattern (a name of `a` to `z` and `_` only), four built in names, and custom names of 1 to
 * 40 characters, at most 50 distinct ones. Checking here saves a round trip; the server checks the same.
 */

const placeholder = /\{\{ *([a-z_]+) *\}\}/g;
const anyBraces = /\{\{([^{}\r\n]{0,80})\}\}/g;

/** The variables Orvano fills itself. */
export const builtInVariables = [
  "app_name",
  "email",
  "topic_name",
  "unsubscribe_url",
] as const;

/** The built ins that exist only in a topic send. */
export const topicOnlyVariables = ["topic_name", "unsubscribe_url"] as const;

export const maxVariableName = 40;
export const maxCustomVariables = 50;
export const maxVariableValue = 10_000;
export const maxVariableValues = 100_000;

/** What each built in variable becomes, for the lists under the fields. */
export const builtInHelp: Record<string, string> = {
  app_name: "The project's name",
  email: "The recipient's email address",
  topic_name: "The topic's name",
  unsubscribe_url: "The recipient's own unsubscribe link",
};

export function isBuiltIn(name: string): boolean {
  return (builtInVariables as readonly string[]).includes(name);
}

export function isTopicOnly(name: string): boolean {
  return (topicOnlyVariables as readonly string[]).includes(name);
}

/** Every variable name in the parts, in order of appearance. */
export function namesIn(...parts: string[]): string[] {
  return parts.flatMap((part) =>
    [...part.matchAll(placeholder)].map((m) => m[1]),
  );
}

/** The custom names the parts use, sorted, once each: the template's `variables`. */
export function customNames(...parts: string[]): string[] {
  return [...new Set(namesIn(...parts).filter((n) => !isBuiltIn(n)))].sort();
}

/** Whether the parts use `topic_name` or `unsubscribe_url`, so they fit only a topic send. */
export function usesTopicOnly(...parts: string[]): boolean {
  return namesIn(...parts).some(isTopicOnly);
}

/**
 * The `{{ … }}` in the parts that are not variables (`{{OrderId}}`, `{{order-id}}`), once each: the server leaves them
 * as written, so the console warns about them.
 */
export function notVariables(...parts: string[]): string[] {
  const found = new Set<string>();
  for (const part of parts) {
    for (const match of part.matchAll(anyBraces)) {
      if (!/^ *[a-z_]+ *$/.test(match[1])) {
        found.add(match[0]);
      }
    }
  }
  return [...found];
}

/**
 * The problem with one field's variables, or `null` (AC-2): a topic only name where only users get the email, or a
 * custom name longer than 40 characters.
 */
export function variableProblem(
  text: string,
  topicAllowed: boolean,
): string | null {
  for (const name of namesIn(text)) {
    if (!topicAllowed && isTopicOnly(name)) {
      return `{{${name}}} works only in a topic send.`;
    }
    if (!isBuiltIn(name) && name.length > maxVariableName) {
      return `A variable name has at most ${maxVariableName} characters.`;
    }
  }
  return null;
}

/** The problem with the whole content's custom names (AC-2: at most 50), or `null`. */
export function tooManyVariables(...parts: string[]): string | null {
  return customNames(...parts).length > maxCustomVariables
    ? `Use at most ${maxCustomVariables} different variables of your own.`
    : null;
}

/** The problem with one value (AC-7), or `null`. */
export function valueProblem(value: string): string | null {
  if (value.length > maxVariableValue) {
    return `A value has at most ${maxVariableValue.toLocaleString("en-US")} characters.`;
  }
  if (value.includes("\u0000")) {
    return "A value cannot hold a NUL character.";
  }
  return null;
}

/**
 * The preview's values of the custom names: the sample typed for each, or `[name]` when none was typed (the test
 * send's rule, AC-4).
 */
export function sampleOrPlaceholder(
  names: readonly string[],
  samples: Record<string, string>,
): Record<string, string> {
  return Object.fromEntries(
    names.map((name) => [
      name,
      samples[name] !== undefined && samples[name] !== ""
        ? samples[name]
        : `[${name}]`,
    ]),
  );
}
