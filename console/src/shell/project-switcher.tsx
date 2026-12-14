import { Check, ChevronsUpDown, LayoutGrid, Plus } from "lucide-react";
import { useRef, useState } from "react";

import { hasRole, useRole } from "@/auth/roles";
import { Button } from "@/components/ui/button";
import {
  Command,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
  CommandLoading,
} from "@/components/ui/command";
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover";
import { NewProjectDialog } from "@/projects/new-project-dialog";
import { useAllProjects, useProject } from "@/projects/projects";
import { usePage, useRouter } from "@/router/navigation";

import { serviceNav } from "./nav";
import { projectHref } from "./project-id";

/**
 * The top bar's project switcher on project pages (spec 0074, AC-20): the project's name (its ID while the name loads,
 * and as the title text) opens a searchable list of every project, then All projects and, for developers and up, New
 * project. Choosing a project opens the landing page of the area you are in, in that project, with no other parameter.
 */
export function ProjectSwitcher({ id }: { id: string }) {
  const project = useProject(id);
  const page = usePage();
  const router = useRouter();
  const canCreate = hasRole(useRole(), "developer");
  const [open, setOpen] = useState(false);
  const [creating, setCreating] = useState(false);
  const [query, setQuery] = useState("");
  const button = useRef<HTMLButtonElement>(null);
  const moving = useRef(false);
  const projects = useAllProjects(open);
  const name = project.data?.name;

  const typed = query.trim().toLowerCase();
  const matches = (projects.data ?? []).filter(
    (p) =>
      typed === "" ||
      p.name.toLowerCase().includes(typed) ||
      p.id.includes(typed),
  );

  // The highlighted item follows the list: whenever the matches change (the list loads, the search changes) the first
  // match is highlighted, so Enter after typing picks a project, never All projects (cmdk would keep the item it
  // highlighted while the list was still loading). Arrow keys and the pointer move it as usual.
  const [selected, setSelected] = useState("");
  const listKey = matches.map((p) => p.id).join(" ");
  const [seenList, setSeenList] = useState(listKey);
  if (seenList !== listKey) {
    setSeenList(listKey);
    setSelected("");
  }
  const values = [
    ...matches.map((p) => p.id),
    "__all__",
    ...(canCreate ? ["__new__"] : []),
  ];
  const active = values.includes(selected)
    ? selected
    : (matches[0]?.id ?? "__all__");

  const choose = (href: string) => {
    moving.current = true;
    setOpen(false);
    setQuery("");
    router.push(href);
  };
  const area = page.area ? serviceNav[page.area] : serviceNav.database;

  return (
    <>
      <Popover
        open={open}
        onOpenChange={(next) => {
          setOpen(next);
          if (!next) {
            setQuery("");
          }
        }}
      >
        <PopoverTrigger asChild>
          <Button
            ref={button}
            variant="ghost"
            size="sm"
            title={id}
            aria-label={`${name ?? id}, switch project`}
            className="min-w-0 gap-1.5 px-2"
          >
            {name ? (
              <span className="truncate text-body font-medium text-ink">
                {name}
              </span>
            ) : (
              <span className="truncate font-mono text-mono-small text-ink">
                {id}
              </span>
            )}
            <ChevronsUpDown aria-hidden="true" className="text-ink-muted" />
          </Button>
        </PopoverTrigger>
        <PopoverContent
          aria-label="Switch project"
          align="start"
          className="w-72 p-0"
          onCloseAutoFocus={(event) => {
            // A chosen project is a page change: its heading takes focus (spec 0074, AC-20 and AC-6).
            if (moving.current) {
              event.preventDefault();
              moving.current = false;
            }
          }}
        >
          <Command
            shouldFilter={false}
            value={active}
            onValueChange={setSelected}
          >
            <CommandInput
              value={query}
              onValueChange={setQuery}
              placeholder="Search projects"
              aria-label="Search projects"
            />
            <CommandList label="Projects">
              {projects.isPending ? (
                <CommandLoading>Loading projects…</CommandLoading>
              ) : projects.isError ? (
                <div
                  role="alert"
                  className="flex flex-col items-center gap-2 px-3 py-4 text-center text-small text-ink"
                >
                  The projects could not be loaded.
                  <Button
                    variant="secondary"
                    size="sm"
                    onClick={() => void projects.refetch()}
                  >
                    Try again
                  </Button>
                </div>
              ) : matches.length === 0 ? (
                <p className="px-3 py-4 text-center text-small text-ink-muted">
                  No projects match
                </p>
              ) : (
                <CommandGroup heading="Projects">
                  {matches.map((p) => (
                    <CommandItem
                      key={p.id}
                      value={p.id}
                      onSelect={() => choose(projectHref(area.route, p.id))}
                    >
                      <span className="min-w-0 flex-1 truncate">{p.name}</span>
                      {p.id === id && (
                        <>
                          <Check
                            aria-hidden="true"
                            className="text-brand-ink"
                          />
                          <span className="sr-only">(current)</span>
                        </>
                      )}
                    </CommandItem>
                  ))}
                </CommandGroup>
              )}
              <CommandGroup className="border-t border-border">
                <CommandItem value="__all__" onSelect={() => choose("/")}>
                  <LayoutGrid aria-hidden="true" />
                  All projects
                </CommandItem>
                {canCreate && (
                  <CommandItem
                    value="__new__"
                    onSelect={() => {
                      setOpen(false);
                      setQuery("");
                      setCreating(true);
                    }}
                  >
                    <Plus aria-hidden="true" />
                    New project
                  </CommandItem>
                )}
              </CommandGroup>
            </CommandList>
          </Command>
        </PopoverContent>
      </Popover>
      {canCreate && (
        <NewProjectDialog
          open={creating}
          onOpenChange={setCreating}
          opener={button}
        />
      )}
    </>
  );
}
