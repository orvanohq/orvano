import { Download, Loader2 } from "lucide-react";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";

import type { ProjectId } from "@orvano/management";

import { LoadError } from "@/components/states/load-error";
import { Button } from "@/components/ui/button";
import { downloadFile } from "@/lib/download";
import { usePaletteAction } from "@/palette/intent";

import { SettingsSection } from "../settings-section";
import { buildConfig, type ConfigExport } from "./config-export";
import { writeJson } from "./config-json";
import { readConfig } from "./read-config";

const docs =
  "https://orvano.dev/docs/cli/config-as-code/#turn-a-project-into-files";

type State =
  | { kind: "idle" }
  | { kind: "exporting" }
  | { kind: "failed"; error: unknown }
  | { kind: "done"; result: ConfigExport };

/**
 * Export (spec 0098, AC-2 to AC-7): reads the whole project and downloads `orvano.json`, the bytes `orvano pull`
 * writes. A failed read downloads nothing. Every role may export: each read is a viewer's. The page mounts it with
 * `key={project}`, so another project starts over.
 */
export function ExportSection({ project }: { project: ProjectId }) {
  const id = useId();
  const [state, setState] = useState<State>({ kind: "idle" });
  const run = useRef<AbortController | null>(null);
  const button = useRef<HTMLButtonElement>(null);
  useEffect(() => () => run.current?.abort(), []);

  const exporting = state.kind === "exporting";
  const start = async () => {
    if (run.current) {
      return;
    }
    const controller = new AbortController();
    run.current = controller;
    // Try again goes away with the error it belongs to; the button that shows the progress takes its focus.
    button.current?.focus();
    setState({ kind: "exporting" });
    try {
      const result = buildConfig(await readConfig(project, controller.signal));
      if (!controller.signal.aborted) {
        downloadFile(
          "orvano.json",
          writeJson(result.document),
          "application/json",
        );
        setState({ kind: "done", result });
      }
    } catch (error) {
      if (!controller.signal.aborted) {
        setState({ kind: "failed", error });
      }
    } finally {
      run.current = null;
    }
  };
  // The command palette's Export orvano.json opens this page and runs the export (spec 0088).
  usePaletteAction("settings.export_config", () => void start(), {
    enabled: true,
  });

  return (
    <SettingsSection
      id={`${id}-title`}
      title="Export"
      description="The project's setup as one file, to keep in git or apply to another project."
      actions={
        <Button
          ref={button}
          data-palette-opener="settings.export_config"
          aria-disabled={exporting || undefined}
          onClick={() => void start()}
        >
          {exporting ? (
            <Loader2 aria-hidden="true" className="animate-spin" />
          ) : (
            <Download aria-hidden="true" />
          )}
          {exporting ? "Exporting…" : "Export orvano.json"}
        </Button>
      }
    >
      <p className="max-w-prose text-body text-ink">
        <Code>orvano.json</Code> holds sign in, platforms, buckets, databases,
        room rules, email topics and templates, functions, secret names and
        webhooks. It never holds a secret&apos;s value, your tables or your
        users.
      </p>
      <p className="max-w-prose text-body text-ink-muted">
        It is the file <Code>orvano pull</Code> writes. Change it, then run{" "}
        <Code>orvano plan</Code> and <Code>orvano apply</Code>.{" "}
        <a
          href={docs}
          target="_blank"
          rel="noreferrer"
          className="text-brand-ink underline underline-offset-2"
        >
          Read about config as code
        </a>
      </p>
      <div role="status">
        {state.kind === "done" && <Done result={state.result} />}
      </div>
      {state.kind === "failed" && (
        <LoadError error={state.error} retry={() => void start()} />
      )}
    </SettingsSection>
  );
}

/** What the file does not say by itself (AC-6): variables to set, and what to bring from elsewhere. */
function Done({ result }: { result: ConfigExport }) {
  const { document, env } = result;
  const functions = document.get("functions");
  const secrets = document.get("secrets");
  const webhooks = document.get("webhooks");
  const plainUrl =
    Array.isArray(webhooks) &&
    webhooks.some((hook) => hook instanceof Map && isText(hook.get("url")));
  return (
    <div className="flex flex-col gap-3 rounded-md border border-border bg-surface-subtle p-4 text-body text-ink">
      <p className="font-semibold">Downloaded orvano.json.</p>
      <ul className="flex list-disc flex-col gap-2 pl-5">
        {env.length > 0 && (
          <li>
            Set {env.length === 1 ? "this variable" : "these variables"} before
            you apply the file to another project:{" "}
            {env.map((name, i) => (
              <span key={name}>
                {i > 0 && ", "}
                <Code>{name}</Code>
              </span>
            ))}
            .
          </li>
        )}
        {Array.isArray(secrets) && secrets.length > 0 && (
          <li>
            Secrets are listed by name. Set each value with{" "}
            <Code>orvano secrets set</Code>.
          </li>
        )}
        {functions instanceof Map && functions.size > 0 && (
          <li>
            Function code is not in the file. Add <Code>source</Code> to each
            function to deploy it with <Code>orvano apply</Code>.
          </li>
        )}
        <li>
          Tables come from your migrations. Run <Code>orvano db pull</Code> to
          write them into <Code>orvano/migrations</Code>.
        </li>
        {plainUrl && (
          <li>
            Webhook addresses are written in full. If one holds a token in its
            path, take it out before you commit the file.
          </li>
        )}
      </ul>
    </div>
  );
}

const isText = (value: unknown) => typeof value === "string";

function Code({ children }: { children: ReactNode }) {
  return <code className="font-mono text-mono">{children}</code>;
}
