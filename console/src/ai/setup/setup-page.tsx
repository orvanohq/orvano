import { useId, type ReactNode } from "react";

import { AiHeader } from "@/ai/ai-header";
import { useMcpSetupQuery } from "@/ai/agents/mcp-setup";
import {
  CopyBlock,
  copyOutcomeText,
  type CopyOutcome,
} from "@/components/copy-block";
import { Page } from "@/components/page";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Link } from "@/router/navigation";
import { pages } from "@/router/pages";
import { useGuardedProjectId } from "@/shell/project-guard";
import { projectHref } from "@/shell/project-id";

import { editors, type Snippet, type SnippetValues } from "./snippets";

/** The docs pages each kind of block comes from (spec 0080, AC-15). */
const remoteDocs = "/docs/start/mcp-oauth/";
const localDocs = "/docs/start/local-mcp/";

/**
 * `/console/project/ai/setup/` (spec 0080, AC-15): one tab per editor with the exact setup the docs give, filled in
 * with this instance's address and this project. No setup holds a token.
 */
export function SetupPage() {
  const project = useGuardedProjectId();
  return (
    <Page width="full">
      <AiHeader project={project} />
      <StatusRegion>
        <Setup project={project} />
      </StatusRegion>
    </Page>
  );
}

function Setup({ project }: { project: string }) {
  const headingId = useId();
  const setup = useMcpSetupQuery();
  const announce = useAnnounce();
  const onCopied = (outcome: CopyOutcome) =>
    announce?.(copyOutcomeText[outcome]);
  return (
    <section
      aria-labelledby={headingId}
      className="flex max-w-3xl flex-col gap-4"
    >
      <div className="flex flex-col gap-1">
        <h2 id={headingId} className="text-h2 text-ink">
          Connect an editor
        </h2>
        <p className="text-body text-ink-muted">
          Pick your editor and add Orvano&apos;s MCP server to it. Nothing here
          holds a token.
        </p>
      </div>
      {setup.isPending ? (
        <Loading thing="the MCP setup" />
      ) : setup.isError ? (
        <LoadError error={setup.error} retry={() => void setup.refetch()} />
      ) : !setup.data.enabled ? (
        <p className="text-body text-ink">
          The MCP server is turned off on this instance. An admin turns it on
          with{" "}
          <code className="font-mono text-mono-small">
            ORVANO_MCP_ENABLED=true
          </code>
          .
        </p>
      ) : (
        <>
          <Tabs defaultValue={editors[0]!.id} className="flex flex-col gap-4">
            <TabsList aria-label="Editors" className="flex-wrap">
              {editors.map((editor) => (
                <TabsTrigger key={editor.id} value={editor.id}>
                  {editor.name}
                </TabsTrigger>
              ))}
            </TabsList>
            {editors.map((editor) => (
              <TabsContent
                key={editor.id}
                value={editor.id}
                className="flex flex-col gap-6"
              >
                {setup.data.oauth_enabled && editor.remote && (
                  <SnippetSection
                    title="Sign in with your browser"
                    snippet={editor.remote}
                    values={{
                      url: setup.data.url,
                      serverUrl: setup.data.server_url,
                      project,
                    }}
                    docs={remoteDocs}
                    onCopied={onCopied}
                  />
                )}
                {setup.data.oauth_enabled && !editor.remote && (
                  <p className="text-body text-ink-muted">
                    This editor connects with{" "}
                    <code className="font-mono text-mono-small">
                      orvano mcp
                    </code>{" "}
                    here; any client that supports MCP sign in can also use{" "}
                    <code className="font-mono text-mono-small">
                      {setup.data.url}
                    </code>
                    .
                  </p>
                )}
                <SnippetSection
                  title={
                    <>
                      Local, with <code className="font-mono">orvano mcp</code>
                    </>
                  }
                  snippet={editor.local}
                  values={{
                    url: setup.data.url,
                    serverUrl: setup.data.server_url,
                    project,
                  }}
                  docs={localDocs}
                  onCopied={onCopied}
                />
              </TabsContent>
            ))}
          </Tabs>
          <section className="flex flex-col gap-2">
            <h3 className="text-h3 text-ink">Before you start</h3>
            <ol className="list-decimal pl-5 text-body text-ink">
              <li>
                Install the CLI and sign in with{" "}
                <code className="font-mono text-mono-small">orvano login</code>.
              </li>
              <li>
                Link your project folder with{" "}
                <code className="font-mono text-mono-small">orvano link</code>.
              </li>
              <li>
                Check the setup with{" "}
                <code className="font-mono text-mono-small">
                  orvano mcp --dry-run
                </code>
                .
              </li>
            </ol>
          </section>
          <section className="flex flex-col gap-2">
            <h3 className="text-h3 text-ink">Prefer a token?</h3>
            <p className="text-body text-ink">
              Issue one on the{" "}
              <Link
                href={projectHref(pages.ai.path, project)}
                className="font-medium underline"
              >
                Agents tab
              </Link>{" "}
              and paste it into your client, as the{" "}
              <a href="/docs/start/mcp/" className="font-medium underline">
                MCP server docs
              </a>{" "}
              show.
            </p>
          </section>
        </>
      )}
    </section>
  );
}

function SnippetSection({
  title,
  snippet,
  values,
  docs,
  onCopied,
}: {
  title: ReactNode;
  snippet: Snippet;
  values: SnippetValues;
  docs: string;
  onCopied: (outcome: CopyOutcome) => void;
}) {
  const id = useId();
  return (
    <section aria-labelledby={id} className="flex flex-col gap-2">
      <h3 id={id} className="text-h3 text-ink">
        {title}
      </h3>
      <p className="text-body text-ink-muted">{snippet.intro}</p>
      <CopyBlock
        text={snippet.text(values)}
        label={snippet.label}
        {...(snippet.file ? { file: snippet.file } : {})}
        onCopied={onCopied}
      />
      <a href={docs} className="text-small font-medium text-ink underline">
        Read the full setup in the docs
      </a>
    </section>
  );
}
