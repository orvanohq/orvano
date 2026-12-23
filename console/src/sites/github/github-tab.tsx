import { useQueryClient } from "@tanstack/react-query";
import { GitBranch, Rocket } from "lucide-react";
import { useId, useRef, useState } from "react";

import type { SiteGitHubLink } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { When } from "@/components/when";
import { ProblemAlert } from "@/functions/problem-alert";
import { safeGitHubUrl, useAllInstallations } from "@/github/github";
import { useGitHubAppQuery } from "@/instance-settings/github/github";
import { ConfirmDialog } from "@/members/confirm-dialog";
import { Link, useRouter } from "@/router/navigation";
import { instanceSettingsItem, sitesNav } from "@/shell/nav";

import { DeploymentStatus, StatusLine } from "../parts";
import { deploymentHref, siteHref } from "../routes";
import { SitePage, focusSiteHeading, type SiteTabProps } from "../site-page";
import {
  deploySiteLink,
  removeSiteLink,
  siteKey,
  siteLinkKey,
  useSiteLink,
} from "../sites";
import { previewWords, SiteLinkForm } from "./link-form";

/** The GitHub tab (spec 0090, AC-10): push to deploy, with previews for other branches and pull requests. */
export function SiteGitHubTab() {
  return (
    <SitePage readOnlyNote="You can see this site's GitHub link. Developers and admins link, deploy and remove it.">
      {(props) => <GitHub key={props.site.id} {...props} />}
    </SitePage>
  );
}

function GitHub({ project, site, canChange }: SiteTabProps) {
  const app = useGitHubAppQuery();
  const hasApp = Boolean(app.data?.app);
  const link = useSiteLink(project, site.name, hasApp);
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
            With a GitHub App, a push to the production branch deploys this
            site, and other branches and pull requests get previews.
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
      <SiteLinkForm
        project={project}
        name={site.name}
        installations={installations.data}
        current={changing ? link.data : null}
        onDone={(text) => {
          setChanging(false);
          setStatus(text);
          focusSiteHeading();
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
      <StatusLine text={status} />
      {link.data === null ? (
        canChange ? (
          form()
        ) : (
          <EmptyState icon={GitBranch} title="Not linked">
            This site is not linked to a GitHub repository.
          </EmptyState>
        )
      ) : changing ? (
        form()
      ) : (
        <LinkDetails
          project={project}
          name={site.name}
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
  link: SiteGitHubLink;
  canChange: boolean;
  onChange: () => void;
  onStatus: (text: string) => void;
}) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [error, setError] = useState<unknown>(null);
  const [deploying, setDeploying] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [branch, setBranch] = useState("");
  const removeButton = useRef<HTMLButtonElement>(null);
  const repoUrl = safeGitHubUrl(`https://github.com/${link.repository}`);
  const last = link.last_deployment;

  const deploy = async () => {
    setError(null);
    setDeploying(true);
    try {
      const started = await deploySiteLink(
        project,
        name,
        branch.trim() || null,
      );
      await client.invalidateQueries({ queryKey: siteKey(project, name) });
      // The answer names the commit, not the deployment (a job makes it): the Deployments tab says what started and
      // lists the deployment when it appears.
      router.push(
        siteHref(sitesNav.deployments.route, project, name, {
          started: started.commit.slice(0, 7),
        }),
      );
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
              rel="noopener noreferrer"
              className="text-brand-ink underline underline-offset-2"
            >
              {link.repository}
            </a>
          ) : (
            link.repository
          )}
        </dd>
        <dt className="text-ink-muted">Production branch</dt>
        <dd className="font-mono text-mono-small text-ink">
          {link.production_branch}
        </dd>
        <dt className="text-ink-muted">Folder</dt>
        <dd className="font-mono text-mono-small text-ink">
          {link.folder || "The repository root"}
        </dd>
        <dt className="text-ink-muted">Previews</dt>
        <dd className="text-ink">
          {previewWords[link.previews] ?? link.previews}
        </dd>
        <dt className="text-ink-muted">Linked</dt>
        <dd className="text-ink">
          <When value={link.created_at} />
        </dd>
        <dt className="text-ink-muted">Changed</dt>
        <dd className="text-ink">
          <When value={link.updated_at} />
        </dd>
        <dt className="text-ink-muted">Last deployment</dt>
        <dd className="text-ink">
          {last ? (
            <span className="inline-flex flex-wrap items-center gap-2">
              <DeploymentStatus status={last.status} />
              <span className="font-mono text-mono-small">
                {last.git.commit.slice(0, 7)}
              </span>
              <Link
                href={deploymentHref(project, name, last.id)}
                className="text-brand-ink underline underline-offset-2"
              >
                View deployment
              </Link>
            </span>
          ) : (
            "None yet: push to the branch, or Deploy now"
          )}
        </dd>
      </dl>
      <ProblemAlert error={error} />
      {canChange && (
        <div className="flex flex-col gap-3">
          <form
            className="flex flex-wrap items-end gap-2"
            onSubmit={(event) => {
              event.preventDefault();
              void deploy();
            }}
          >
            <div className="flex flex-col gap-1">
              <Label htmlFor={`${id}-branch`}>Branch (optional)</Label>
              <Input
                id={`${id}-branch`}
                value={branch}
                placeholder={link.production_branch}
                disabled={deploying}
                autoComplete="off"
                spellCheck={false}
                className="w-64 font-mono"
                aria-describedby={`${id}-branch-help`}
                onChange={(event) => setBranch(event.target.value)}
              />
            </div>
            <Button type="submit" disabled={deploying}>
              <Rocket aria-hidden="true" data-icon="inline-start" />
              {deploying ? "Starting…" : "Deploy now"}
            </Button>
          </form>
          <p id={`${id}-branch-help`} className="text-small text-ink-muted">
            Deploys the head of this branch: the production branch goes to
            production, any other branch becomes a preview.
          </p>
          <div className="flex flex-wrap gap-2">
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
        </div>
      )}
      <ConfirmDialog
        open={removing}
        onOpenChange={setRemoving}
        title="Remove the GitHub link?"
        description={`A push to ${link.repository} no longer deploys ${name}, and its branch and pull request addresses go. Its deployments stay.`}
        action="Remove link"
        destructive
        onConfirm={async () => {
          setError(null);
          try {
            await removeSiteLink(project, name);
            onStatus("The GitHub link was removed.");
          } catch (failure) {
            setError(failure);
          }
          await client.invalidateQueries({
            queryKey: siteLinkKey(project, name),
          });
          void client.invalidateQueries({ queryKey: siteKey(project, name) });
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (removeButton.current?.isConnected) {
            removeButton.current.focus();
          } else {
            focusSiteHeading();
          }
        }}
      />
    </section>
  );
}
