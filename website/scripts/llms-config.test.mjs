// The starlight-llms-txt options built from the sidebar (spec 0085, AC-2, AC-4, AC-5).
// Run: pnpm --filter @orvano/website test
import assert from "node:assert/strict";
import { describe, it } from "node:test";

import {
  llmsOptions,
  pageMatter,
  site,
  smallExclusions,
} from "../llms.config.mjs";
import { generatedReference, sidebar } from "../sidebar.mjs";

describe("llms.config.mjs", () => {
  const options = llmsOptions(sidebar);

  it("takes the description from the overview page", () => {
    assert.equal(options.projectName, "Orvano");
    assert.equal(options.description, pageMatter("docs").description);
  });

  // covers: AC-2
  it("lists every sidebar page under its group, linked to its Markdown", () => {
    for (const group of sidebar) {
      assert.ok(options.details.includes(`\n## ${group.label}\n`), group.label);
      for (const { slug } of group.items) {
        assert.ok(
          options.details.includes(
            `- [${pageMatter(slug).title}](${site}/${slug}.md)`,
          ),
          slug,
        );
      }
    }
  });

  // covers: AC-4
  it("makes one set per sidebar group holding exactly its slugs", () => {
    assert.deepEqual(
      options.customSets.map((set) => [set.label, set.paths, set.description]),
      sidebar.map((group) => [
        group.label,
        group.items.map((item) => item.slug),
        `The ${group.label} pages of the Orvano docs.`,
      ]),
    );
  });

  // covers: AC-5; spec 0099 adds the generated API reference, which the preamble names by its first page
  it("leaves the small exclusions out of llms-small.txt and names each in the preamble", () => {
    assert.deepEqual(options.exclude, [
      ...smallExclusions,
      ...generatedReference,
    ]);
    const slugs = new Set(
      sidebar.flatMap((group) => group.items.map((item) => item.slug)),
    );
    for (const slug of [...smallExclusions, generatedReference[0]]) {
      assert.ok(slugs.has(slug), `${slug} is in no sidebar group`);
      const preamble = options.details.slice(
        0,
        options.details.indexOf("\n## "),
      );
      assert.ok(preamble.includes(`(${site}/${slug}.md)`), slug);
    }
  });

  it("fails at config load on a sidebar slug with no page", () => {
    assert.throws(
      () =>
        llmsOptions([
          { label: "Start here", items: [{ slug: "docs/start/no-such-page" }] },
        ]),
      /no page file exists for it/,
    );
  });

  it("fails at config load on a sidebar item that is not { slug }", () => {
    assert.throws(
      // @ts-expect-error: a link item, which the sidebar module never holds
      () =>
        llmsOptions([
          { label: "Links", items: [{ label: "Home", link: "/" }] },
        ]),
      /holds an item that is not \{ slug \}/,
    );
  });
});
