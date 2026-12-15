import { Globe2, Plus } from "lucide-react";
import { useRef, useState } from "react";

import type { Domain } from "@orvano/management";

import { hasRole, useRole } from "@/auth/roles";
import { EmptyState } from "@/components/states/empty-state";
import { LoadError } from "@/components/states/load-error";
import { TableSkeleton } from "@/components/states/loading";
import { Button } from "@/components/ui/button";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
  TableScroll,
} from "@/components/ui/table";
import { When } from "@/components/when";
import { usePaletteAction } from "@/palette/intent";
import { Link, useRouter, useSearchParams } from "@/router/navigation";
import { useGuardedProjectId } from "@/shell/project-guard";

import { ReadOnlyNote, StatusLine } from "../parts";
import { domainsHref } from "../routes";
import {
  checkResultText,
  isFailingDomain,
  loaded,
  targetText,
  useDomainsQuery,
} from "../sites";
import { AddDomainDialog } from "./add-domain-dialog";
import { DomainSheet } from "./domain-sheet";
import { DomainStatus } from "./domain-words";

/**
 * The Domains page (spec 0090, AC-12): the project's custom domains, Add domain, and a domain's detail at
 * `?domain=<name>`. `?filter=failing` shows only verified domains whose checks fail (the Overview's issue, AC-13).
 */
export function DomainsPage() {
  const project = useGuardedProjectId();
  const params = useSearchParams();
  const router = useRouter();
  const failing = params.get("filter") === "failing";
  const open = params.get("domain");
  const canChange = hasRole(useRole(), "developer");
  const domains = useDomainsQuery(project);
  const [adding, setAdding] = useState(false);
  const [status, setStatus] = useState("");
  const addButton = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const all = loaded(domains.data?.pages);
  const shown = failing ? all.filter(isFailingDomain) : all;
  // The command palette's Add custom domain opens the same dialog (spec 0090, AC-14).
  usePaletteAction(
    "sites.add_domain",
    () => {
      opener.current = addButton.current;
      setAdding(true);
    },
    { enabled: canChange },
  );

  const openDomain = (domain: string, from: HTMLElement | null) => {
    opener.current = from;
    router.push(
      domainsHref(project, { filter: failing ? "failing" : undefined, domain }),
      { scroll: false },
    );
  };

  const close = () =>
    router.replace(
      domainsHref(project, { filter: failing ? "failing" : undefined }),
      { scroll: false },
    );

  return (
    <div className="flex flex-col gap-4">
      <header className="flex flex-wrap items-end gap-3">
        <div className="flex min-w-0 flex-1 flex-col">
          <p className="text-caption font-medium text-ink-muted">Sites</p>
          <h1
            ref={heading}
            tabIndex={-1}
            className="text-h1 font-medium text-ink outline-none"
          >
            Custom domains
          </h1>
          <p className="text-body text-ink-muted">
            Your own domains, each serving a site or a function once its DNS
            record proves it is yours.
          </p>
        </div>
        {canChange && (
          <Button
            ref={addButton}
            data-palette-opener="sites.add_domain"
            onClick={() => {
              opener.current = addButton.current;
              setAdding(true);
            }}
          >
            <Plus aria-hidden="true" data-icon="inline-start" />
            Add domain
          </Button>
        )}
      </header>
      {!canChange && (
        <ReadOnlyNote text="You can read the domains and their records. Developers and admins add, verify, change and remove them." />
      )}
      {failing && (
        <p className="flex flex-wrap items-center gap-2 rounded-md border border-border bg-surface-subtle px-3 py-2 text-small text-ink">
          Showing only verified domains whose checks are failing.
          <Link
            href={domainsHref(project)}
            className="text-brand-ink underline underline-offset-2"
          >
            Show all domains
          </Link>
        </p>
      )}
      <StatusLine text={status} />
      {domains.isPending ? (
        <TableSkeleton label="Loading the domains" columns={5} />
      ) : domains.isError ? (
        <LoadError error={domains.error} retry={() => void domains.refetch()} />
      ) : shown.length === 0 && !domains.hasNextPage ? (
        <EmptyState
          icon={Globe2}
          title={failing ? "No failing domains" : "No domains yet"}
        >
          {failing
            ? "Every verified domain passes its checks."
            : "Add a domain you own, add the DNS record it shows, and it serves your site or function."}
        </EmptyState>
      ) : (
        <>
          <TableScroll label="Domains">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Domain</TableHead>
                  <TableHead>Status</TableHead>
                  <TableHead>Serving</TableHead>
                  <TableHead>Target</TableHead>
                  <TableHead>Last check</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {shown.map((domain) => (
                  <DomainRow
                    key={domain.id}
                    domain={domain}
                    onOpen={(from) => openDomain(domain.domain, from)}
                  />
                ))}
              </TableBody>
            </Table>
          </TableScroll>
          {domains.hasNextPage && (
            <Button
              variant="secondary"
              className="self-start"
              disabled={domains.isFetchingNextPage}
              onClick={() => void domains.fetchNextPage()}
            >
              {domains.isFetchingNextPage ? "Loading more…" : "Load more"}
            </Button>
          )}
        </>
      )}
      {canChange && (
        <AddDomainDialog
          project={project}
          open={adding}
          onOpenChange={setAdding}
          opener={opener}
          onAdded={(domain) => {
            setStatus(`${domain.domain} was added. Add its DNS record next.`);
            opener.current = addButton.current;
            openDomain(domain.domain, addButton.current);
          }}
        />
      )}
      <DomainSheet
        project={project}
        name={open}
        canChange={canChange}
        onClose={close}
        onRemoved={(domain) => {
          setStatus(`${domain} was removed.`);
          opener.current = null;
          close();
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (opener.current?.isConnected) {
            opener.current.focus();
          } else {
            heading.current?.focus();
          }
          opener.current = null;
        }}
      />
    </div>
  );
}

function DomainRow({
  domain,
  onOpen,
}: {
  domain: Domain;
  onOpen: (from: HTMLElement) => void;
}) {
  const v = domain.verification;
  return (
    <TableRow>
      <TableCell>
        <button
          type="button"
          className="rounded-sm font-mono text-mono text-brand-ink underline-offset-4 outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2"
          onClick={(event) => onOpen(event.currentTarget)}
        >
          {domain.domain}
        </button>
      </TableCell>
      <TableCell>
        <DomainStatus domain={domain} />
      </TableCell>
      <TableCell className="text-ink">
        {domain.active ? "Serving" : "Not serving"}
      </TableCell>
      <TableCell className="text-ink">{targetText(domain.target)}</TableCell>
      <TableCell className="text-ink">
        {v.checked_at ? (
          <span className="flex flex-col">
            <When value={v.checked_at} />
            {v.result && (
              <span className="text-small text-ink-muted">
                {checkResultText(v.result)}
              </span>
            )}
          </span>
        ) : (
          <span className="text-ink-muted">Not checked yet</span>
        )}
      </TableCell>
    </TableRow>
  );
}
