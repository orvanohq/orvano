import { useQueryClient } from "@tanstack/react-query";
import { Loader2, Plus } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useId, useRef, useState, type ReactNode } from "react";

import { EmptyLine } from "@/components/states/empty-line";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
import { TypeToConfirm } from "@/components/type-to-confirm";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Field, FieldLabel } from "@/components/ui/field";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { ProblemAlert } from "@/functions/problem-alert";
import { isStale } from "@/functions/problems";
import { Link, useRouter } from "@/router/navigation";

import { AddDomainDialog } from "../domains/add-domain-dialog";
import { DomainStatus } from "../domains/domain-words";
import { StatusLine, TenantLink } from "../parts";
import { domainsHref, sitesHref } from "../routes";
import { SitePage, focusSiteHeading, type SiteTabProps } from "../site-page";
import {
  deleteSite,
  domainsKey,
  domainsOfSite,
  frameworkText,
  siteKey,
  sitesKey,
  updateSite,
  useAllDomains,
  useSiteSaved,
} from "../sites";

/** The Settings tab (spec 0090, AC-11): framework, the site's domains and delete. */
export function SiteSettingsTab() {
  return (
    <SitePage readOnlyNote="You can read this site's settings. Developers and admins change and delete it.">
      {(props) => (
        <div key={props.site.id} className="flex max-w-3xl flex-col gap-6">
          <FrameworkForm {...props} />
          <SiteDomains {...props} />
          {props.canChange && <DeleteSite {...props} />}
        </div>
      )}
    </SitePage>
  );
}

function Section({
  id,
  title,
  description,
  children,
}: {
  id: string;
  title: string;
  description: string;
  children: ReactNode;
}) {
  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-4 rounded-lg border border-border bg-surface p-5"
    >
      <div className="flex flex-col gap-1">
        <h2 id={`${id}-title`} className="text-h2 text-ink">
          {title}
        </h2>
        <p className="text-small text-ink-muted">{description}</p>
      </div>
      {children}
    </section>
  );
}

function FrameworkForm({ project, site, canChange }: SiteTabProps) {
  const id = useId();
  const client = useQueryClient();
  const saved = useSiteSaved(project, site.name);
  const [framework, setFramework] = useState(site.framework);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [status, setStatus] = useState("");

  const save = async () => {
    setBusy(true);
    setError(null);
    setStatus("");
    try {
      const next = await updateSite(project, site.name, { framework });
      saved(next);
      setFramework(next.framework);
      setStatus(
        `Framework saved: ${frameworkText(next.framework)}. The next deployment uses it.`,
      );
    } catch (failure) {
      setError(failure);
      if (isStale(failure)) {
        void client.invalidateQueries({
          queryKey: siteKey(project, site.name),
        });
      }
    } finally {
      setBusy(false);
    }
  };

  return (
    <Section
      id={id}
      title="Framework"
      description="How the site's deployments are served. A change applies to the next deployment; the ones already made keep theirs."
    >
      {canChange ? (
        <form
          className="flex flex-wrap items-end gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            void save();
          }}
        >
          <Field className="w-72">
            <FieldLabel htmlFor={`${id}-framework`}>Framework</FieldLabel>
            <Select
              value={framework}
              onValueChange={setFramework}
              disabled={busy}
            >
              <SelectTrigger id={`${id}-framework`}>
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="static">Static</SelectItem>
                <SelectItem value="nextjs">Next.js</SelectItem>
              </SelectContent>
            </Select>
          </Field>
          <Button type="submit" disabled={busy || framework === site.framework}>
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            Save framework
          </Button>
        </form>
      ) : (
        <p className="text-body text-ink">{frameworkText(site.framework)}</p>
      )}
      <StatusLine text={status} />
      <ProblemAlert error={error} />
    </Section>
  );
}

function SiteDomains({ project, site, canChange }: SiteTabProps) {
  const id = useId();
  const domains = useAllDomains(project);
  const [adding, setAdding] = useState(false);
  const [status, setStatus] = useState("");
  const addButton = useRef<HTMLButtonElement>(null);
  const mine = domains.data ? domainsOfSite(domains.data, site.name) : [];

  return (
    <Section
      id={id}
      title="Domains on this site"
      description="Custom domains that serve this site. Manage every domain of the project on the Domains page."
    >
      {domains.isPending ? (
        <Loading thing="the domains" />
      ) : domains.isError ? (
        <LoadError error={domains.error} retry={() => void domains.refetch()} />
      ) : mine.length === 0 ? (
        <EmptyLine>No custom domain serves this site.</EmptyLine>
      ) : (
        <ul className="flex flex-col divide-y divide-border">
          {mine.map((domain) => (
            <li
              key={domain.id}
              className="flex flex-wrap items-center gap-x-4 gap-y-1 py-2"
            >
              <Link
                href={domainsHref(project, { domain: domain.domain })}
                className="font-mono text-mono text-brand-ink underline underline-offset-2"
              >
                {domain.domain}
              </Link>
              <DomainStatus domain={domain} />
              {domain.active && <TenantLink url={domain.url}>Open</TenantLink>}
            </li>
          ))}
        </ul>
      )}
      <StatusLine text={status} />
      {canChange && (
        <>
          <Button
            ref={addButton}
            variant="secondary"
            className="self-start"
            onClick={() => setAdding(true)}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add a domain
          </Button>
          <AddDomainDialog
            project={project}
            site={site.name}
            open={adding}
            onOpenChange={setAdding}
            opener={addButton}
            onAdded={(domain) => {
              setStatus(
                `${domain.domain} was added. Open it to see the DNS record to add.`,
              );
              addButton.current?.focus();
            }}
          />
        </>
      )}
    </Section>
  );
}

function DeleteSite({ project, site }: SiteTabProps) {
  const id = useId();
  const router = useRouter();
  const client = useQueryClient();
  const [open, setOpen] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [left, setLeft] = useState(false);
  const opener = useRef<HTMLButtonElement>(null);

  const confirm = async () => {
    setError(null);
    setDeleting(true);
    try {
      await deleteSite(project, site.name);
    } catch (failure) {
      // Deleted by someone else meanwhile counts as deleted.
      if (!(
        failure instanceof OrvanoApiError && failure.code === "site.not_found"
      )) {
        setDeleting(false);
        setError(failure);
        return;
      }
    }
    setLeft(true);
    setOpen(false);
    client.removeQueries({ queryKey: siteKey(project, site.name) });
    void client.invalidateQueries({ queryKey: domainsKey(project) });
    await client.invalidateQueries({ queryKey: sitesKey(project) });
    router.push(sitesHref(project, site.name));
  };

  return (
    <section
      aria-labelledby={`${id}-title`}
      className="flex flex-col gap-3 rounded-lg border border-danger p-5"
    >
      <h2 id={`${id}-title`} className="text-h2 text-ink">
        Delete site
      </h2>
      <p className="text-small text-ink-muted">
        Deletes the site with every deployment, its files and its GitHub link,
        for good. Its custom domains are detached, and its address stops
        answering at once.
      </p>
      <Button
        ref={opener}
        variant="destructive"
        className="self-start"
        onClick={() => setOpen(true)}
      >
        Delete site
      </Button>
      <Dialog open={open} onOpenChange={(next) => !deleting && setOpen(next)}>
        <DialogContent
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (!left) {
              if (opener.current) {
                opener.current.focus();
              } else {
                focusSiteHeading();
              }
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Delete {site.name}?</DialogTitle>
            <DialogDescription>
              Its deployments, files and GitHub link go for good, and its custom
              domains are detached. This cannot be undone.
            </DialogDescription>
          </DialogHeader>
          <TypeToConfirm
            resourceName={site.name}
            actionLabel={deleting ? "Deleting…" : "Delete"}
            onConfirm={() => void confirm()}
          >
            <ProblemAlert error={error} />
          </TypeToConfirm>
        </DialogContent>
      </Dialog>
    </section>
  );
}
