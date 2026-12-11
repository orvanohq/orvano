"use client";

import { useEffect, useId, useMemo, useState, type ReactNode } from "react";

import { previewDocument, render, type Rendered } from "@/auth-email/render";

/** The footer the server adds to a topic part without `{{unsubscribe_url}}` (spec 0054, "Rendering and the message"). */
export function withFooter(template: Rendered): Rendered {
  const has = (part: string) => /\{\{ *unsubscribe_url *\}\}/.test(part);
  const text = has(template.text)
    ? template.text
    : `${template.text}\n\n--\nYou get this email because you subscribed to {{topic_name}}.\nUnsubscribe: {{unsubscribe_url}}\n`;
  let html = template.html;
  if (html !== "" && !has(html)) {
    const footer =
      '<p>You get this email because you subscribed to {{topic_name}}. <a href="{{unsubscribe_url}}">Unsubscribe</a></p>';
    const at = html.toLowerCase().lastIndexOf("</body>");
    html =
      at >= 0
        ? `${html.slice(0, at)}${footer}${html.slice(at)}`
        : html + footer;
  }
  return { subject: template.subject, html, text };
}

/**
 * The live preview of an app email (spec 0054, AC-27; spec 0056, AC-20): the content rendered once with the values,
 * 300 ms after the last change, the subject, the HTML in spec 0017's sandboxed frame, then the text.
 */
export function EmailPreview({
  source,
  values,
  description,
}: {
  source: Rendered;
  values: Record<string, string>;
  description: ReactNode;
}) {
  const id = useId();
  const key = JSON.stringify([source, values]);
  const [shown, setShown] = useState(key);

  useEffect(() => {
    const timer = setTimeout(() => setShown(key), 300);
    return () => clearTimeout(timer);
  }, [key]);

  const preview = useMemo(() => {
    const [s, v] = JSON.parse(shown) as [Rendered, Record<string, string>];
    return render(s, v);
  }, [shown]);

  return (
    <section
      aria-labelledby={`${id}-preview`}
      className="flex min-w-0 flex-col gap-3"
    >
      <h3 id={`${id}-preview`} className="text-small font-semibold text-ink">
        Preview
      </h3>
      <p className="text-small text-ink-muted">{description}</p>
      <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-3 text-small">
        <dt className="text-ink-muted">Subject</dt>
        <dd className="break-words text-ink">{preview.subject}</dd>
      </dl>
      {preview.html !== "" ? (
        <iframe
          title="Preview of the HTML part"
          sandbox=""
          srcDoc={previewDocument(preview.html)}
          className="h-80 w-full rounded-md border border-border bg-surface"
        />
      ) : (
        <p className="text-small text-ink-muted">
          No HTML part: the email is sent as text only.
        </p>
      )}
      <pre
        role="region"
        aria-label="Preview of the text part"
        tabIndex={0}
        className="max-h-64 min-h-16 overflow-auto rounded-md border border-border bg-surface-subtle p-3 font-mono text-mono-small break-words whitespace-pre-wrap text-ink"
      >
        {preview.text}
      </pre>
    </section>
  );
}
