import { expect, test } from "@playwright/test";

import {
  expiresIn,
  previewDocument,
  render,
  sampleValues,
} from "../src/auth-email/render";

// The same cases as the server's ExpiresInTests and TemplateRendererTests (spec 0017): the preview and the sent email
// must agree.
test.describe("render.ts", () => {
  for (const [minutes, words] of [
    [1, "1 minute"],
    [15, "15 minutes"],
    [90, "90 minutes"],
    [91, "1 hour"],
    [119, "1 hour"],
    [120, "2 hours"],
    [2879, "47 hours"],
    [2880, "2 days"],
    [10080, "7 days"],
  ] as const) {
    test(`expires_in for ${minutes} minutes is "${words}"`, () => {
      expect(expiresIn(minutes)).toBe(words);
    });
  }

  const values = {
    app_name: "Tom & Jerry's <App>",
    link: "https://example.com/a?x=1&y=2",
  };

  test("spaces inside the braces are optional", () => {
    expect(
      render(
        {
          subject: "{{app_name}}|{{ app_name }}|{{  app_name}}",
          html: "h",
          text: "t",
        },
        values,
      ).subject,
    ).toBe("Tom & Jerry's <App>|Tom & Jerry's <App>|Tom & Jerry's <App>");
  });

  test("html is encoded only in the html part", () => {
    const out = render(
      {
        subject: "s",
        html: '<a href="{{link}}">{{app_name}}</a>',
        text: "{{app_name}} {{link}}",
      },
      values,
    );
    expect(out.html).toBe(
      '<a href="https://example.com/a?x=1&amp;y=2">Tom &amp; Jerry&#39;s &lt;App&gt;</a>',
    );
    expect(out.text).toBe("Tom & Jerry's <App> https://example.com/a?x=1&y=2");
  });

  test("line breaks in a subject value become spaces", () => {
    expect(
      render(
        { subject: "Hi {{app_name}}", html: "h", text: "t" },
        { app_name: "A\r\nB\nC" },
      ).subject,
    ).toBe("Hi A B C");
  });

  for (const text of [
    "{{ Link }}",
    "{{link",
    "{ {link} }",
    "{{li-nk}}",
    "{{unknown}}",
  ]) {
    test(`"${text}" stays as written`, () => {
      expect(render({ subject: "s", html: "h", text }, values).text).toBe(text);
    });
  }

  test("sample values put the code under passcode and the link elsewhere", () => {
    expect(sampleValues("passcode", "Acme", "a@b.c")).toEqual({
      app_name: "Acme",
      email: "a@b.c",
      code: "123456",
      expires_in_minutes: "15",
      expires_in: "15 minutes",
    });
    expect(sampleValues("magic_link", "Acme", "a@b.c").link).toBe(
      "https://example.com/auth/sample?token=sample",
    );
  });

  test("the preview document starts with its content security policy", () => {
    expect(previewDocument("<p>x</p>")).toBe(
      `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:"><p>x</p>`,
    );
  });
});
