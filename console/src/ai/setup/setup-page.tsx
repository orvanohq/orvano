import { hasRole, useRole } from "@/auth/roles";
import { ReadOnlyNote } from "@/components/read-only-note";
import type { McpSetup } from "@orvano/management";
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

import {
  editors,
  initCommand,
  type Editor,
  type Snippet,
  type SnippetValues,
} from "./snippets";

/** The docs pages each kind of block comes from (spec 0080, AC-15). */
const remoteDocs = "/docs/start/mcp-oauth/";
const localDocs = "/docs/start/local-mcp/";
const initDocs = "/docs/cli/init/#set-up-your-coding-agent";
const skillsDocs = "/docs/start/skills/";

/** `orvano init --agent` for one editor `init` sets up (spec 0080, follow up), as a block like the others. */
function initSnippet(
  editor: Editor,
  init: NonNullable<Editor["init"]>,
): Snippet {
  return {
    file: null,
    label: `${editor.name} init command`,
    intro: `Run this in your app's folder. It links the folder to this project, writes ${init.file} and installs the Orvano skills.`,
    text: (values) => initCommand(values, init.flag),
  };
}

/**
 * `/console/project/ai/setup/` (spec 0080, AC-15): one tab per editor with the exact setup the docs give, filled in
 * with this instance's address and this project. An editor `orvano init --agent` sets up shows that command first; any
 * other shows the setup by hand and how it gets the skills. No setup holds a token.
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
  const canConnect = hasRole(useRole(), "developer");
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
          {canConnect
            ? "Pick your editor and add Orvano's MCP server to it. Nothing here holds a token."
            : "A connected editor's agent can read this project and, within the scopes it was given, change it. What would delete data or open access waits for a person's approval."}
        </p>
      </div>
      {!canConnect ? (
        <ReadOnlyNote text="Setting up an agent needs the developer role. Ask an admin if you need it." />
      ) : setup.isPending ? (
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
        <SetupTabs setup={setup.data} project={project} onCopied={onCopied} />
      )}
    </section>
  );
}

function SetupTabs({
  setup,
  project,
  onCopied,
}: {
  setup: McpSetup;
  project: string;
  onCopied: (outcome: CopyOutcome) => void;
}) {
  const values: SnippetValues = {
    url: setup.url,
    serverUrl: setup.server_url,
    project,
  };
  return (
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
            {editor.init && (
              <>
                <SnippetSection
                  title={
                    <>
                      Set up with <code className="font-mono">orvano init</code>
                    </>
                  }
                  snippet={initSnippet(editor, editor.init)}
                  values={values}
                  docs={initDocs}
                  onCopied={onCopied}
                />
                <p className="text-body text-ink">Or set it up by hand:</p>
              </>
            )}
            {setup.oauth_enabled && editor.remote && (
              <SnippetSection
                title="Sign in with your browser"
                snippet={editor.remote}
                values={values}
                docs={remoteDocs}
                onCopied={onCopied}
              />
            )}
            {setup.oauth_enabled && !editor.remote && (
              <p className="text-body text-ink-muted">
                This editor connects with{" "}
                <code className="font-mono text-mono-small">orvano mcp</code>{" "}
                here; any client that supports MCP sign in can also use{" "}
                <code className="font-mono text-mono-small">{setup.url}</code>.
              </p>
            )}
            <SnippetSection
              title={
                <>
                  Local, with <code className="font-mono">orvano mcp</code>
                </>
              }
              snippet={editor.local}
              values={values}
              docs={localDocs}
              onCopied={onCopied}
            />
            {editor.skills && (
              <SnippetSection
                title="Add the skills"
                snippet={editor.skills}
                values={values}
                docs={skillsDocs}
                onCopied={onCopied}
              />
            )}
            {editor.skillsNote && (
              <p className="text-body text-ink-muted">{editor.skillsNote}</p>
            )}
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
            <code className="font-mono text-mono-small">orvano link</code>, when
            you set it up by hand (
            <code className="font-mono text-mono-small">orvano init</code> links
            it for you).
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
