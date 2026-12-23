// The sample rules (spec 0004, "check-samples.mjs rules"). Program code on a docs page always comes
// from a file under samples/ that CI compiles, shown through <Sample>.
//   node scripts/check-samples.mjs [root]   root defaults to website/; the tests point it at fixtures
// A skill (spec 0078, AC-7) shows a sample with a `<!-- sample: <path> -->` marker line in skills/<name>/SKILL.md;
// the skills folder is the repo's skills/ beside website/, or <root>/skills/ when a root is given.
// Inline blocks get light checks too (spec 0085, AC-10, AC-11): every json and yaml block must parse, and every
// `/v1/` request line in an http block must name an operation of contract/openapi.json (<root>/contract/ when a root
// is given, else the repo's contract/ beside website/).
// Prints every finding as `file:line message`, then exits 1 if there is any.
import { readdir, readFile, stat } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

import { parseAllDocuments } from "yaml";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(process.argv[2] ?? path.join(here, ".."));
const pagesRoot = path.join(root, "src", "content", "docs");
const samplesRoot = path.join(root, "samples");
const skillsRoot = process.argv[2]
  ? path.join(root, "skills")
  : path.join(root, "..", "skills");
const contractFile = process.argv[2]
  ? path.join(root, "contract", "openapi.json")
  : path.join(root, "..", "contract", "openapi.json");

/** Languages a page may show inline. Program code goes to samples/ instead. */
const inlineLanguages = [
  "bash",
  "sh",
  "json",
  "jsonc",
  "yaml",
  "toml",
  "dotenv",
  "http",
  "text",
  "diff",
  "xml",
];
const inline = new Set(inlineLanguages);
const moveHint =
  "Move program code to website/samples/<language>/ and show it with <Sample>.";

async function* walk(dir) {
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => []);
  for (const entry of entries) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      yield* walk(full);
    } else {
      yield full;
    }
  }
}

const exists = (file) =>
  stat(file).then(
    (s) => s.isFile(),
    () => false,
  );

const problems = [];
const report = (file, line, message) =>
  problems.push(`${path.relative(process.cwd(), file)}:${line} ${message}`);

const fenceOpen = /^( {0,3})(`{3,}|~{3,})(.*)$/;
const shown = new Set();

/** The contract's operations as [method, path segments], read once, when the first request line needs them. */
let operations;
async function contractOperations() {
  if (operations) return operations;
  const contract = JSON.parse(await readFile(contractFile, "utf8"));
  operations = Object.entries(contract.paths ?? {}).flatMap(([route, item]) =>
    Object.keys(item)
      .filter((key) => httpMethods.has(key.toUpperCase()))
      .map((method) => [method.toUpperCase(), route.split("/")]),
  );
  return operations;
}

const httpMethods = new Set(["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"]);
const requestLine = /^(GET|POST|PUT|PATCH|DELETE|HEAD) (\/v1\/\S*)/;

/** A `{name}` contract segment matches any one segment, and so does a request segment holding `…` or `...`. */
const segmentMatches = (contract, request) =>
  /^\{[^}]+\}$/.test(contract) ||
  request.includes("…") ||
  request.includes("...") ||
  contract === request;

async function checkRequest(page, line, method, target) {
  const segments = target.split("?")[0].split("/");
  const known = (await contractOperations()).some(
    ([m, route]) =>
      m === method &&
      route.length === segments.length &&
      route.every((part, i) => segmentMatches(part, segments[i])),
  );
  if (!known) {
    report(
      page,
      line,
      `request "${method} ${target.split("?")[0]}" matches no operation in contract/openapi.json`,
    );
  }
}

/** Checks one closed inline block: json and yaml parse, http request lines name real operations. */
async function checkBlock(page, block) {
  // A fence inside a list item is indented; its lines carry that indent too.
  const body = block.lines
    .map((line) =>
      line.startsWith(block.indent) ? line.slice(block.indent.length) : line,
    )
    .join("\n");
  if (block.lang === "json") {
    try {
      JSON.parse(body);
    } catch (error) {
      report(page, block.line, `json block does not parse: ${error.message}`);
    }
  } else if (block.lang === "yaml") {
    for (const doc of parseAllDocuments(body)) {
      const [error] = doc.errors;
      if (error) {
        report(
          page,
          block.line,
          `yaml block does not parse: ${error.message.split("\n")[0].replace(/:$/, "")}`,
        );
        break;
      }
    }
  } else if (block.lang === "http") {
    for (const [offset, line] of body.split("\n").entries()) {
      const request = line.match(requestLine);
      if (request) {
        await checkRequest(
          page,
          block.line + 1 + offset,
          request[1],
          request[2],
        );
      }
    }
  }
}

for await (const page of walk(pagesRoot)) {
  if (![".md", ".mdx"].includes(path.extname(page))) continue;
  const lines = (await readFile(page, "utf8")).split("\n");

  // Pass 1: fences. Lines inside a fence are blanked so the tag checks below never see them.
  const outside = [...lines];
  const blocks = [];
  let fence = null;
  lines.forEach((line, index) => {
    if (fence) {
      outside[index] = "";
      const close = line.match(/^ {0,3}(`{3,}|~{3,})\s*$/);
      if (
        close &&
        close[1][0] === fence.marker[0] &&
        close[1].length >= fence.marker.length
      ) {
        blocks.push(fence);
        fence = null;
      } else {
        fence.lines.push(line);
      }
      return;
    }
    const open = line.match(fenceOpen);
    if (!open) return;
    const lang = open[3].trim().split(/\s+/)[0] ?? "";
    fence = {
      marker: open[2],
      indent: open[1],
      lang,
      line: index + 1,
      lines: [],
    };
    outside[index] = "";
    if (lang === "") {
      report(
        page,
        index + 1,
        `code block has no language. Name one of ${inlineLanguages.join(", ")}. ${moveHint}`,
      );
    } else if (!inline.has(lang)) {
      report(
        page,
        index + 1,
        `code block language "${lang}" is not on the inline list (${inlineLanguages.join(", ")}). ${moveHint}`,
      );
    }
  });
  for (const block of blocks) await checkBlock(page, block);

  // Pass 2: tags, outside fences only.
  const text = outside.join("\n");
  const lineAt = (offset) => text.slice(0, offset).split("\n").length;

  for (const match of text.matchAll(/<Code\b/g)) {
    report(
      page,
      lineAt(match.index),
      "uses <Code> directly. Show a file from website/samples/ with <Sample> instead.",
    );
  }

  for (const match of text.matchAll(/<Sample\b([^>]*)>/g)) {
    const line = lineAt(match.index);
    const file = match[1].match(/\bfile\s*=\s*(?:"([^"]*)"|'([^']*)'|(\{))/);
    if (!file || file[3]) {
      report(
        page,
        line,
        '<Sample> needs file="..." as a plain string, so this check can read it.',
      );
      continue;
    }
    const name = file[1] ?? file[2] ?? "";
    shown.add(name);
    if (!(await exists(path.join(samplesRoot, name)))) {
      report(
        page,
        line,
        `<Sample file="${name}"> points at a file that is not in website/samples/.`,
      );
    }
  }
}

// Skills (spec 0078, AC-7): a marker counts its sample as shown; a marker naming no file is a finding.
const skillMarker = /^<!-- sample: (\S+) -->$/;
for await (const skill of walk(skillsRoot)) {
  if (path.basename(skill) !== "SKILL.md") continue;
  const lines = (await readFile(skill, "utf8")).split("\n");
  for (const [index, line] of lines.entries()) {
    const marker = line.trimEnd().match(skillMarker);
    if (!marker) continue;
    shown.add(marker[1]);
    if (!(await exists(path.join(samplesRoot, marker[1])))) {
      report(
        skill,
        index + 1,
        `sample marker "${marker[1]}" points at a file that is not in website/samples/.`,
      );
    }
  }
}

/** Files that set up a language's samples folder, not samples a page shows. */
const setupFiles = new Set([
  "tsconfig.json",
  "pubspec.yaml",
  "pubspec.lock",
  "analysis_options.yaml",
  ".gitignore",
]);

/** C# setup files (spec 0073): the project file, the entry that runs a sample by name, and the build output. */
const setupPaths = new Set(["csharp/Program.cs"]);
const buildFolders = new Set(["bin", "obj"]);

/**
 * The types files `orvano types` writes (spec 0036): samples import them, and they compile with the samples, but no
 * page shows them whole.
 */
const generatedTypes = new Set([
  "typescript/orvano-types.ts",
  "typescript/first-app/orvano-types.ts",
  "dart/orvano_types.dart",
  "csharp/OrvanoTypes.cs",
]);

for await (const sample of walk(samplesRoot)) {
  if (setupFiles.has(path.basename(sample))) continue;
  if (path.extname(sample) === ".csproj") continue;
  // Tool output (.dart_tool/ and the like) is never a sample.
  if (
    path
      .relative(samplesRoot, sample)
      .split(path.sep)
      .some((part) => part.startsWith(".") || buildFolders.has(part))
  )
    continue;
  const name = path.relative(samplesRoot, sample).split(path.sep).join("/");
  if (setupPaths.has(name)) continue;
  if (!shown.has(name) && !generatedTypes.has(name)) {
    report(
      sample,
      1,
      `sample "${name}" is shown by no page. Show it with <Sample file="${name}" /> or delete it.`,
    );
  }
}

if (problems.length > 0) {
  console.error("Sample rules failed (see website/README.md):");
  for (const problem of problems) console.error(`  ${problem}`);
  process.exit(1);
}
console.log("Docs code blocks and samples follow the sample rules.");
