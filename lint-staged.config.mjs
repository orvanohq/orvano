// Runs before each commit on the staged files only (AGENTS.md, Tooling).
// The full build, typecheck and tests run in CI.
import path from "node:path";

const quote = (files) => files.map((f) => JSON.stringify(f)).join(" ");

// dotnet format silently skips absolute paths in --include, so pass repo relative ones.
const relative = (files) => files.map((f) => path.relative(process.cwd(), f));

// --no-warn-ignored: a staged file the package's ESLint config ignores (test fixtures) is skipped, not a warning.
const eslintIn = (pkg) => (files) =>
  `pnpm --filter ${pkg} exec eslint --fix --max-warnings 0 --no-warn-ignored ${quote(files)}`;

export default {
  "{console,website,sdks/ts,examples,tools/alpha-gate}/**/*.{js,mjs,cjs,ts,tsx,jsx,astro,json,css,md,mdx,yml,yaml}":
    "prettier --write --ignore-unknown",
  "console/**/*.{js,mjs,ts,tsx,jsx}": eslintIn("@orvano/console"),
  "website/**/*.{js,mjs,ts,astro}": eslintIn("@orvano/website"),
  "examples/next/**/*.{js,mjs,ts,tsx}": eslintIn("@orvano/example-next"),
  "tools/alpha-gate/**/*.{js,mjs,ts}": eslintIn("@orvano/alpha-gate"),
  "**/*.cs": (files) => `dotnet format Orvano.slnx --include ${quote(relative(files))}`,
};
