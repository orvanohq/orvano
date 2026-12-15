import { ShieldCheck, type LucideIcon } from "lucide-react";

import type { MemberRole } from "@/auth/roles";
import { pages, type PageArea, type PageKey } from "@/router/pages";
import {
  aiTabs,
  authNavItems,
  databaseNav,
  emailTabs,
  functionSecretsPage,
  functionTabs,
  instanceNav,
  isListed,
  serviceNav,
  settingsNavItems,
  siteDomainsPage,
  siteTabs,
  storageTabs,
  type NavItem,
  type SettingsNavItem,
  type SubNavItem,
} from "@/shell/nav";

/** One Go to item (spec 0088, AC-4). */
export type PalettePage = {
  key: PageKey;
  title: string;
  path: string;
  /** The project area, or none for an instance page. */
  area: PageArea | null;
  icon: LucideIcon;
  /** The area's label, shown after the title and read with it. */
  detail: string | null;
  keywords: string[];
  minRole: MemberRole;
};

/**
 * Pages that are no destination of their own: the kit, a redirect, and pages that need a selected thing. Database
 * backups is an action of the catalog instead, with its own words (spec 0092, AC-22), so it is listed once.
 */
const excluded = new Set<PageKey>([
  "kit",
  "databaseBackups",
  "settingsAgentTokens",
  "authUser",
  "emailTemplate",
  "databaseSchema",
  "databasePermissions",
  "databaseIndexes",
  "storageRules",
  "storageSettings",
  "functionRuns",
  "functionLogs",
  "functionTriggers",
  "functionInvoke",
  "functionGitHub",
  "functionSettings",
  "sitePreviews",
  "siteEnvironment",
  "siteGitHub",
  "siteSettings",
]);

/**
 * Pages no navigation list names, with the role, icon and words the palette gives them: the setup check (spec 0091,
 * AC-20) is for admins and has no sidebar entry.
 */
const unlisted: Partial<
  Record<PageKey, { minRole: MemberRole; icon: LucideIcon; keywords: string[] }>
> = {
  setupCheck: {
    minRole: "admin",
    icon: ShieldCheck,
    keywords: ["setup", "health", "dns", "https", "smtp"],
  },
};

/** Every nav entry that names a page, by route: its label, and for instance and settings pages its role and stub. */
function navEntries(): Map<
  string,
  { label: string; minRole?: MemberRole; stub?: boolean; icon?: LucideIcon }
> {
  const entries = new Map<
    string,
    { label: string; minRole?: MemberRole; stub?: boolean; icon?: LucideIcon }
  >();
  const add = (item: NavItem | SubNavItem | SettingsNavItem) => {
    if (entries.has(item.route)) {
      return;
    }
    entries.set(item.route, {
      label: item.label,
      minRole: "minRole" in item ? item.minRole : undefined,
      stub: "stub" in item ? item.stub : undefined,
      icon: "icon" in item ? item.icon : undefined,
    });
  };
  instanceNav.forEach(add);
  Object.values(serviceNav).forEach(add);
  [
    ...authNavItems,
    ...Object.values(databaseNav),
    ...storageTabs,
    ...emailTabs,
    ...functionTabs,
    functionSecretsPage,
    ...siteTabs,
    siteDomainsPage,
    ...aiTabs,
    ...settingsNavItems,
  ].forEach(add);
  return entries;
}

let cached: PalettePage[] | null = null;

/** Every Go to item, in `pages.ts` order, before role and project filtering. */
export function palettePages(): PalettePage[] {
  if (cached) {
    return cached;
  }
  const nav = navEntries();
  const list: PalettePage[] = [];
  for (const [key, page] of Object.entries(pages) as [
    PageKey,
    (typeof pages)[PageKey],
  ][]) {
    if (page.frame !== "console" || excluded.has(key)) {
      continue;
    }
    const entry = nav.get(page.path);
    const stub = ("stub" in page && page.stub === true) || entry?.stub === true;
    if (!isListed({ stub })) {
      continue;
    }
    const area = ("area" in page ? page.area : null) ?? null;
    const areaItem = area ? serviceNav[area] : null;
    const keywords = [page.title];
    if (areaItem) {
      keywords.push(areaItem.label);
    }
    if (entry && entry.label !== page.title) {
      keywords.push(entry.label);
    }
    const extra = unlisted[key];
    if (extra) {
      keywords.push(...extra.keywords);
    }
    list.push({
      key,
      title: page.title,
      path: page.path,
      area,
      icon:
        extra?.icon ??
        entry?.icon ??
        areaItem?.icon ??
        serviceNav.settings.icon,
      detail: areaItem && areaItem.label !== page.title ? areaItem.label : null,
      keywords,
      minRole: extra?.minRole ?? entry?.minRole ?? "viewer",
    });
  }
  cached = list;
  return list;
}
