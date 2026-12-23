import { GitBranch, Rocket } from "lucide-react";
import { Link, useRouter } from "@/router/navigation";
import { useQueryClient } from "@tanstack/react-query";
import { useRef, useState } from "react";

import type { FunctionGitHubLink } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { Button } from "@/components/ui/button";
import { useGitHubAppQuery } from "@/instance-settings/github/github";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { instanceSettingsItem } from "@/shell/nav";

import { BuildStatus } from "../deployments/build-status";
import {
  focusFunctionHeading,
  FunctionPage,
  type FunctionTabProps,
} from "../function-page";
import { functionKey } from "../functions";
import { ProblemAlert } from "../problem-alert";
import { buildHref } from "../routes";
import { safeGitHubUrl, useAllInstallations } from "@/github/github";

import { deployLink, linkKey, removeLink, useLinkQuery } from "./github-link";
import { LinkForm } from "./link-form";
import { When } from "@/components/when";

/** The GitHub tab (spec 0068, AC-14): push to deploy from a linked branch. */
export function GitHubTab() {
  return (
    <FunctionPage readOnlyNote="You can see this function's GitHub link. Developers and admins link, deploy and remove it.">
      {(props) => <GitHub {...props} />}
    </FunctionPage>
  );
}

function GitHub({ project, fn, canChange }: FunctionTabProps) {
  const app = useGitHubAppQuery();
  const hasApp = Boolean(app.data?.app);
  const link = useLinkQuery(project, fn.name, hasApp);
  const installations = useAllInstallations(hasApp && canChange);
  const isAdmin = hasRole(useRole(), "admin");
  const [changing, setChanging] = useState(false);
  const [status, setStatus] = useState("");

  if (app.isPending) {
    return <TableSkeleton label="Loading the GitHub App" />;
  }
  if (app.isError) {
    return <LoadError error={app.error} retry={() => void app.refetch()} />;
  }
  if (!hasApp) {
    return (
      <EmptyState icon={GitBranch} title="No GitHub App yet">
        <span className="flex flex-col items-center gap-2">
          <span>
            With a GitHub App, a push to a branch builds and deploys this
            function.
          </span>
          {isAdmin ? (
            <Link
              href={instanceSettingsItem.route}
              className="text-brand-ink underline underline-offset-2"
            >
              Create the App in Instance settings
            </Link>
          ) : (
            <span>Ask an admin to create one in Instance settings.</span>
          )}
        </span>
      </EmptyState>
    );
  }
  if (link.isPending) {
    return <TableSkeleton label="Loading the link" />;
  }
  if (link.isError) {
    return <LoadError error={link.error} retry={() => void link.refetch()} />;
  }

  const picker = () =>
    installations.isPending ? (
      <TableSkeleton label="Loading the GitHub accounts" />
    ) : installations.isError ? (
      <LoadError
        error={installations.error}
        retry={() => void installations.refetch()}
      />
    ) : installations.data.length === 0 ? (
      <p className="text-body text-ink-muted">
        The App is not installed on any GitHub account yet. Install it from
        Instance settings, then link a repository here.
      </p>
    ) : (
      <LinkForm
        project={project}
        name={fn.name}
        installations={installations.data}
        current={changing ? link.data : null}
        onDone={(text) => {
          setChanging(false);
          setStatus(text);
          focusFunctionHeading();
        }}
        onCancel={changing ? () => setChanging(false) : undefined}
      />
    );
  // The form has its own Cancel; while its accounts load, fail or are missing, this one leads back to the link.
  const form = () => (
    <>
      {picker()}
      {changing && !installations.data?.length && (
        <Button
          variant="secondary"
          className="self-start"
          onClick={() => setChanging(false)}
        >
          Cancel
        </Button>
      )}
    </>
  );

  return (
    <div className="flex flex-col gap-4">
      <p role="status" className="text-small text-ink empty:hidden">
        {status}
      </p>
      {link.data === null ? (
        canChange ? (
          form()
        ) : (
          <EmptyState icon={GitBranch} title="Not linked">
            This function is not linked to a GitHub repository.
          </EmptyState>
        )
      ) : changing ? (
        form()
      ) : (
        <LinkDetails
          project={project}
          name={fn.name}
          link={link.data}
          canChange={canChange}
          onChange={() => {
            setStatus("");
            setChanging(true);
          }}
          onStatus={setStatus}
        />
      )}
    </div>
  );
}

function LinkDetails({
  project,
  name,
  link,
  canChange,
  onChange,
  onStatus,
}: {
  project: string;
  name: string;
  link: FunctionGitHubLink;
  canChange: boolean;
  onChange: () => void;
  onStatus: (text: string) => void;
}) {
  const router = useRouter();
  const client = useQueryClient();
  const [error, setError] = useState<unknown>(null);
  const [deploying, setDeploying] = useState(false);
  const [removing, setRemoving] = useState(false);
  const removeButton = useRef<HTMLButtonElement>(null);
  const repoUrl = safeGitHubUrl(`https://github.com/${link.repository}`);

  const deploy = async () => {
    setError(null);
    setDeploying(true);
    try {
      const build = await deployLink(project, name);
      await client.invalidateQueries({ queryKey: functionKey(project, name) });
      router.push(buildHref(project, name, build.id));
    } catch (failure) {
      setError(failure);
    } finally {
      setDeploying(false);
    }
  };

  return (
    <section
      aria-labelledby="github-link-title"
      className="flex max-w-2xl flex-col gap-4"
    >
      <h2 id="github-link-title" className="text-h2 text-ink">
        Linked repository
      </h2>
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-small">
        <dt className="text-ink-muted">Repository</dt>
        <dd className="font-mono text-mono-small">
          {repoUrl ? (
            <a
              href={repoUrl}
              target="_blank"
              rel="noreferrer noopener"
              className="text-brand-ink underline underline-offset-2"
            >
              {link.repository}
            </a>
          ) : (
            link.repository
          )}
        </dd>
        <dt className="text-ink-muted">Branch</dt>
        <dd className="font-mono text-mono-small text-ink">{link.branch}</dd>
        <dt className="text-ink-muted">Folder</dt>
        <dd className="font-mono text-mono-small text-ink">
          {link.folder || "The repository root"}
        </dd>
        <dt className="text-ink-muted">Linked</dt>
        <dd className="text-ink">
          <When value={link.created_at} />
        </dd>
        <dt className="text-ink-muted">Changed</dt>
        <dd className="text-ink">
          <When value={link.updated_at} />
        </dd>
        <dt className="text-ink-muted">Last build</dt>
        <dd className="text-ink">
          {link.last_build ? (
            <span className="inline-flex flex-wrap items-center gap-2">
              <BuildStatus status={link.last_build.status} />
              <span className="font-mono text-mono-small">
                {link.last_build.git_commit.slice(0, 7)}
              </span>
              <Link
                href={buildHref(project, name, link.last_build.id)}
                className="text-brand-ink underline underline-offset-2"
              >
                View log
              </Link>
            </span>
          ) : (
            "None yet: push to the branch, or Deploy now"
          )}
        </dd>
      </dl>
      <ProblemAlert error={error} />
      {canChange && (
        <div className="flex flex-wrap gap-2">
          <Button disabled={deploying} onClick={() => void deploy()}>
            <Rocket aria-hidden="true" data-icon="inline-start" />
            {deploying ? "Starting…" : "Deploy now"}
          </Button>
          <Button variant="secondary" onClick={onChange}>
            Change
          </Button>
          <Button
            ref={removeButton}
            variant="ghost"
            onClick={() => setRemoving(true)}
          >
            Remove link
          </Button>
        </div>
      )}
      <ConfirmDialog
        open={removing}
        onOpenChange={setRemoving}
        title="Remove the GitHub link?"
        description={`A push to ${link.repository} no longer deploys ${name}. Its builds and deployments stay.`}
        action="Remove link"
        destructive
        onConfirm={async () => {
          setError(null);
          try {
            await removeLink(project, name);
            onStatus("The GitHub link was removed.");
          } catch (failure) {
            setError(failure);
          }
          await client.invalidateQueries({ queryKey: linkKey(project, name) });
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (removeButton.current?.isConnected) {
            removeButton.current.focus();
          } else {
            focusFunctionHeading();
          }
        }}
      />
    </section>
  );
}
