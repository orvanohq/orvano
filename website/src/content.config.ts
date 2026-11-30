import { defineCollection } from "astro:content";
import { file } from "astro/loaders";
import { z } from "astro/zod";
import { docsLoader } from "@astrojs/starlight/loaders";
import { docsSchema } from "@astrojs/starlight/schema";
import { parse } from "yaml";

// The error codes, read from the generated contract (spec 0007). The file is the one source: the errors page lists
// exactly what the server can answer with.
const errors = defineCollection({
  loader: file("../contract/errors.yaml", {
    parser: (text) => {
      const document = parse(text) as { errors: Array<{ code: string }> };
      return document.errors.map((entry) => ({ id: entry.code, ...entry }));
    },
  }),
  schema: z.object({
    code: z.string(),
    status: z.number().int(),
    title: z.string(),
    description: z.string(),
    default_hint: z.string(),
    docs_path: z.string(),
    type: z.string(),
  }),
});

export const collections = {
  docs: defineCollection({ loader: docsLoader(), schema: docsSchema() }),
  errors,
};
