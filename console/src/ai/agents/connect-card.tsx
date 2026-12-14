import { useId } from "react";

import {
  CopyBlock,
  copyOutcomeText,
  type CopyOutcome,
} from "@/components/copy-block";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { StatusRegion, useAnnounce } from "@/components/status-region";
import { Link } from "@/router/navigation";
import { pages } from "@/router/pages";
import { projectHref } from "@/shell/project-id";

import { initCommand, localCommand, remoteCommand } from "../setup/snippets";
import { useMcpSetupQuery } from "./mcp-setup";

/**
 * The Connect your AI card (spec 0080, AC-11 and its follow up): first `orvano init --agent`, which links a folder to
 * this project, writes its editors' MCP settings and installs the skills; then, by hand, the one command that adds this
 * instance's MCP server to Claude Code, with browser sign in when the server offers it and through `orvano mcp` when it
 * does not. With MCP off it shows a note and no command.
 * It takes only the project, so another page (the Overview) can show it too; outside a page's `StatusRegion` it
 * brings its own.
 */
export function ConnectYourAiCard({ project }: { project: string }) {
  const announce = useAnnounce();
  return announce ? (
    <Card project={project} announce={announce} />
  ) : (
    <StatusRegion>
      <OwnRegionCard project={project} />
    </StatusRegion>
  );
}

function OwnRegionCard({ project }: { project: string }) {
  const announce = useAnnounce();
  return announce ? <Card project={project} announce={announce} /> : null;
}

function Card({
  project,
  announce,
}: {
  project: string;
  announce: (text: string) => void;
}) {
  const id = useId();
  const setup = useMcpSetupQuery();
  const onCopied = (outcome: CopyOutcome) => announce(copyOutcomeText[outcome]);
  const values = setup.data && {
    url: setup.data.url,
    serverUrl: setup.data.server_url,
    project,
  };
  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4 sm:p-6"
    >
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        Connect your AI
      </h2>
      {setup.isPending ? (
        <Loading thing="the MCP setup" />
      ) : setup.isError ? (
        <LoadError
          error={setup.error}
          retry={() => void setup.refetch()}
          compact
        />
      ) : !setup.data.enabled || !values ? (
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
          <p className="text-body text-ink-muted">
            Run this in your app&apos;s folder. It links the folder to this
            project, writes the MCP settings for each editor it finds there and
            installs the Orvano skills.
          </p>
          <CopyBlock
            label="Setup command"
            text={initCommand(values)}
            onCopied={onCopied}
          />
          <h3 className="text-h3 text-ink">Or add it to Claude Code by hand</h3>
          {setup.data.oauth_enabled ? (
            <p className="text-body text-ink-muted">
              Run this to add Orvano&apos;s MCP server to Claude Code. When your
              browser opens, sign in and choose this project; there is no token
              to copy.
            </p>
          ) : (
            <p className="text-body text-ink-muted">
              Run this in a folder you linked with{" "}
              <code className="font-mono text-mono-small">orvano link</code>. It
              signs in with your CLI login.
            </p>
          )}
          <CopyBlock
            label="Claude Code command"
            text={
              setup.data.oauth_enabled
                ? remoteCommand(values)
                : localCommand(values)
            }
            onCopied={onCopied}
          />
          <p className="text-small text-ink-muted">
            Using another editor?{" "}
            <Link
              href={projectHref(pages.aiSetup.path, project)}
              className="font-medium text-ink underline"
            >
              See the setup for your editor
            </Link>
          </p>
        </>
      )}
    </section>
  );
}
