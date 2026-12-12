// Finds and loads a function's handler (spec 0055, AC-3): the default export of package.json "main", else the first of
// index.js, index.mjs, index.cjs and index.ts at the folder root. A .ts entry runs through Node's type stripping.
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const candidates = ['index.js', 'index.mjs', 'index.cjs', 'index.ts'];

export function findEntry(root) {
  let main;
  try {
    main = JSON.parse(readFileSync(path.join(root, 'package.json'), 'utf8')).main;
  } catch {
    main = undefined;
  }

  if (typeof main === 'string' && main.length > 0) {
    const entry = path.resolve(root, main);
    if (entry !== root && !entry.startsWith(root + path.sep)) {
      throw new Error('package.json "main" must name a file inside the function folder');
    }

    if (!existsSync(entry)) {
      throw new Error(`package.json "main" names ${main}, which does not exist`);
    }

    return entry;
  }

  for (const name of candidates) {
    const entry = path.join(root, name);
    if (existsSync(entry)) {
      return entry;
    }
  }

  throw new Error('no entry module: set "main" in package.json, or add index.js, index.mjs, index.cjs or index.ts');
}

export async function loadHandler(root) {
  const entry = findEntry(root);
  const module = await import(pathToFileURL(entry).href);
  let handler = module.default;
  // A CommonJS module that sets exports.default arrives one level down.
  if (typeof handler !== 'function' && handler !== null && typeof handler === 'object' && typeof handler.default === 'function') {
    handler = handler.default;
  }

  if (typeof handler !== 'function') {
    throw new Error(`${path.relative(root, entry)} must export a default function: export default async (request) => new Response('...')`);
  }

  return handler;
}
