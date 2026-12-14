import { createCn } from "cn/config";

/**
 * Class merging that knows the design system's type scale (`text-body`, `text-small`, …, from `tokens.css`): without
 * it the merger reads `text-small` as a colour and drops it beside `text-ink-muted`. Import `cn` from here, never from
 * `cn` itself.
 */
export const cn = createCn({
  extend: {
    classGroups: {
      "font-size": [
        {
          text: [
            "display",
            "h1",
            "h2",
            "h3",
            "body",
            "small",
            "caption",
            "mono",
          ],
        },
      ],
    },
  },
});
