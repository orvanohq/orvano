import type { ComponentType } from "react";
import { Outlet, type RouteObject } from "react-router";

import { EntryFrame } from "@/auth/entry-frame";
import { SessionGate } from "@/auth/session-gate";
import { ConsoleShell } from "@/shell/console-shell";
import { NotFoundPage } from "@/shell/not-found-page";
import { ProjectGuard } from "@/shell/project-guard";
import { Providers } from "@/shell/providers";
import { SkipLink } from "@/shell/skip-link";
import { UploadTray } from "@/storage/uploads/upload-tray";

import { ErrorPage } from "./error-page";
import { FocusKeeper } from "@/components/focus-keeper";
import { PageEffects } from "./page-effects";
import {
  notFoundPage,
  pages,
  type PageEntry,
  type PageKey,
  type PagePanel,
} from "./pages";

/** Loads a page's component when its route is first reached (spec 0074, "Code splitting"). */
type LazyPage = () => Promise<ComponentType>;

/**
 * Every page's component. A `Record` over the page keys, so a page in `pages.ts` without a component here, or a
 * component for no page, fails the type check (spec 0074, "Key invariants").
 */
const components: Record<PageKey, LazyPage> = {
  projects: () =>
    import("@/projects/projects-page").then((m) => m.ProjectsPage),
  members: () => import("@/members/members-page").then((m) => m.MembersPage),
  auditLog: () =>
    import("@/audit-log/audit-log-page").then((m) => m.AuditLogPage),
  instanceSettings: () =>
    import("@/instance-settings/instance-settings-page").then(
      (m) => m.InstanceSettingsPage,
    ),
  setupCheck: () =>
    import("@/setup-check/setup-check-page").then((m) => m.SetupCheckPage),
  kit: () => import("@/kit/kit").then((m) => m.Kit),

  overview: () =>
    import("@/overview/overview-page").then((m) => m.OverviewPage),
  authUsers: () => import("@/users/users-page").then((m) => m.UsersPage),
  authSignInMethods: () =>
    import("@/sign-in-methods/sign-in-methods-page").then(
      (m) => m.SignInMethodsPage,
    ),
  authEmails: () => import("@/auth-email/auth-page").then((m) => m.AuthPage),
  authSecurity: () =>
    import("@/auth-security/security-page").then((m) => m.SecurityPage),
  authUser: () => import("@/users/user-page").then((m) => m.UserPage),
  databases: () =>
    import("@/database/databases/databases-page").then((m) => m.DatabasesPage),
  database: () =>
    import("@/database/database-route").then((m) => m.DatabaseRoute),
  databaseSchema: () =>
    import("@/database/table-pages").then((m) => m.SchemaPage),
  databasePermissions: () =>
    import("@/database/table-pages").then((m) => m.PermissionsPage),
  databaseIndexes: () =>
    import("@/database/table-pages").then((m) => m.IndexesPage),
  databaseMigrations: () =>
    import("@/database/migrations/migrations-page").then(
      (m) => m.MigrationsPage,
    ),
  databaseSql: () => import("@/database/sql/sql-page").then((m) => m.SqlPage),
  databaseBackups: () =>
    import("@/database/backups/backups-page").then((m) => m.BackupsPage),
  storage: () => import("@/storage/storage-route").then((m) => m.StorageRoute),
  storageRules: () => import("@/storage/rules-tab").then((m) => m.RulesTab),
  storageSettings: () =>
    import("@/storage/settings-tab").then((m) => m.SettingsTab),
  realtime: () =>
    import("@/realtime/realtime-page").then((m) => m.RealtimePage),
  functions: () =>
    import("@/functions/functions-route").then((m) => m.FunctionsRoute),
  functionRuns: () =>
    import("@/functions/runs/runs-tab").then((m) => m.RunsTab),
  functionLogs: () =>
    import("@/functions/logs/logs-tab").then((m) => m.LogsTab),
  functionTriggers: () =>
    import("@/functions/triggers/triggers-tab").then((m) => m.TriggersTab),
  functionInvoke: () =>
    import("@/functions/invoke/invoke-tab").then((m) => m.InvokeTab),
  functionGitHub: () =>
    import("@/functions/github/github-tab").then((m) => m.GitHubTab),
  functionSettings: () =>
    import("@/functions/settings/settings-tab").then((m) => m.SettingsTab),
  functionSecrets: () =>
    import("@/functions/secrets/secrets-page").then((m) => m.SecretsPage),
  sites: () => import("@/sites/sites-route").then((m) => m.SitesRoute),
  sitePreviews: () =>
    import("@/sites/previews/previews-tab").then((m) => m.PreviewsTab),
  siteEnvironment: () =>
    import("@/sites/environment/environment-tab").then((m) => m.EnvironmentTab),
  siteGitHub: () =>
    import("@/sites/github/github-tab").then((m) => m.SiteGitHubTab),
  siteSettings: () =>
    import("@/sites/settings/settings-tab").then((m) => m.SiteSettingsTab),
  siteDomains: () =>
    import("@/sites/domains/domains-page").then((m) => m.DomainsPage),
  webhooks: () =>
    import("@/webhooks/webhooks-page").then((m) => m.WebhooksPage),
  email: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailSendPage() {
          return <EmailPage tab="send" />;
        },
    ),
  emailTemplates: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailTemplatesPage() {
          return <EmailPage tab="templates" />;
        },
    ),
  emailTopics: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailTopicsPage() {
          return <EmailPage tab="topics" />;
        },
    ),
  emailLog: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailLogPage() {
          return <EmailPage tab="log" />;
        },
    ),
  emailSmtp: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailSmtpPage() {
          return <EmailPage tab="smtp" />;
        },
    ),
  emailTemplate: () =>
    import("@/email/email-page").then(
      ({ EmailPage }) =>
        function EmailTemplatePage() {
          return <EmailPage tab="template" />;
        },
    ),
  ai: () => import("@/ai/agents/agents-page").then((m) => m.AgentsPage),
  aiActivity: () =>
    import("@/ai/activity/activity-page").then((m) => m.ActivityPage),
  approvals: () =>
    import("@/ai/approvals/approvals-page").then((m) => m.ApprovalsPage),
  aiSetup: () => import("@/ai/setup/setup-page").then((m) => m.SetupPage),
  logs: () => import("@/logs/logs-page").then((m) => m.LogsPage),
  settings: () =>
    import("@/project-settings/settings-pages").then((m) => m.GeneralPage),
  settingsPlatforms: () =>
    import("@/project-settings/settings-pages").then((m) => m.PlatformsPage),
  settingsApiKeys: () =>
    import("@/project-settings/settings-pages").then((m) => m.ApiKeysPage),
  settingsAgentTokens: () =>
    import("@/project-settings/settings-pages").then((m) => m.AgentTokensPage),
  settingsSigningKeys: () =>
    import("@/project-settings/settings-pages").then((m) => m.SigningKeysPage),
  settingsMembers: () =>
    import("@/project-settings/settings-pages").then(
      (m) => m.ProjectMembersPage,
    ),
  settingsExport: () =>
    import("@/project-settings/settings-pages").then((m) => m.ExportPage),
  settingsDelete: () =>
    import("@/project-settings/settings-pages").then((m) => m.DeletePage),

  setup: () => import("@/auth/entry/setup-page").then((m) => m.SetupPage),
  signIn: () => import("@/auth/entry/sign-in-page").then((m) => m.SignInPage),
  invite: () => import("@/auth/entry/invite-form").then((m) => m.InviteForm),
  forgotPassword: () =>
    import("@/auth/entry/forgot-password-form").then(
      (m) => m.ForgotPasswordForm,
    ),
  resetPassword: () =>
    import("@/auth/entry/reset-password-form").then((m) => m.ResetPasswordForm),
  device: () =>
    import("@/auth/entry/device-approval").then((m) => m.DeviceApproval),
  authorize: () =>
    import("@/agent-authorize/agent-consent").then((m) => m.AgentConsent),
  unsubscribe: () =>
    import("@/auth/entry/unsubscribe-card").then((m) => m.UnsubscribeCard),
};

const keys = Object.keys(pages) as PageKey[];

/** One route per page: its path without the trailing slash, its entry as `handle`, its component loaded lazily. */
function pageRoute(key: PageKey): RouteObject {
  const page: PageEntry = pages[key];
  return {
    path: page.path === "/" ? "/" : page.path.slice(0, -1),
    handle: page,
    lazy: async () => ({ Component: await components[key]() }),
  };
}

function routesWhere(test: (page: PageEntry) => boolean): RouteObject[] {
  return keys.filter((key) => test(pages[key])).map(pageRoute);
}

function RootLayout() {
  return (
    <>
      <SkipLink />
      <Providers>
        <PageEffects />
        <FocusKeeper />
        <SessionGate>
          <Outlet />
        </SessionGate>
      </Providers>
    </>
  );
}

function ConsoleLayout() {
  return (
    <ConsoleShell>
      <Outlet />
    </ConsoleShell>
  );
}

function EntryLayout() {
  return (
    <EntryFrame>
      <Outlet />
    </EntryFrame>
  );
}

/** Project pages read the project from `?project=`; the upload tray stays while you move between them (spec 0052). */
function ProjectLayout() {
  return (
    <>
      <ProjectGuard>
        <Outlet />
      </ProjectGuard>
      <UploadTray />
    </>
  );
}

/** The area frames load with their area's first page, not with the shell. */
const databaseLayout = () =>
  import("@/database/database-frame").then(({ DatabaseFrame }) => ({
    Component: function DatabaseLayout() {
      return (
        <DatabaseFrame>
          <Outlet />
        </DatabaseFrame>
      );
    },
  }));

const storageLayout = () =>
  import("@/storage/storage-frame").then(({ StorageFrame }) => ({
    Component: function StorageLayout() {
      return (
        <StorageFrame>
          <Outlet />
        </StorageFrame>
      );
    },
  }));

const functionsLayout = () =>
  import("@/functions/functions-frame").then(({ FunctionsFrame }) => ({
    Component: function FunctionsLayout() {
      return (
        <FunctionsFrame>
          <Outlet />
        </FunctionsFrame>
      );
    },
  }));

const sitesLayout = () =>
  import("@/sites/sites-frame").then(({ SitesFrame }) => ({
    Component: function SitesLayout() {
      return (
        <SitesFrame>
          <Outlet />
        </SitesFrame>
      );
    },
  }));

const settingsLayout = () =>
  import("@/project-settings/settings-frame").then(({ SettingsFrame }) => ({
    Component: function SettingsLayout() {
      return (
        <SettingsFrame>
          <Outlet />
        </SettingsFrame>
      );
    },
  }));

const isProject = (page: PageEntry) =>
  page.frame === "console" && page.rail === "service";
/** The panel areas each have a frame route that draws their secondary panel (spec 0074, AC-21). */
const inPanel = (panel: PagePanel) => (page: PageEntry) =>
  isProject(page) && page.panel === panel;

/**
 * The route tree (spec 0074, "Files and folders"), generated from `pages.ts`: no path is written here. Layout routes
 * have no path, so every page route keeps its full address.
 */
export const routes: RouteObject[] = [
  {
    id: "root",
    Component: RootLayout,
    ErrorBoundary: ErrorPage,
    // Nothing is prerendered, so there is nothing to show while the first page's chunk loads but `index.html`'s line.
    HydrateFallback: () => null,
    children: [
      {
        Component: ConsoleLayout,
        children: [
          ...routesWhere(
            (page) => page.frame === "console" && !isProject(page),
          ),
          {
            Component: ProjectLayout,
            children: [
              ...routesWhere((page) => isProject(page) && !page.panel),
              {
                lazy: databaseLayout,
                children: routesWhere(inPanel("database")),
              },
              {
                lazy: storageLayout,
                children: routesWhere(inPanel("storage")),
              },
              {
                lazy: functionsLayout,
                children: routesWhere(inPanel("functions")),
              },
              {
                lazy: sitesLayout,
                children: routesWhere(inPanel("sites")),
              },
              {
                lazy: settingsLayout,
                children: routesWhere(inPanel("settings")),
              },
            ],
          },
          { path: "*", handle: notFoundPage, Component: NotFoundPage },
        ],
      },
      {
        Component: EntryLayout,
        children: routesWhere((page) => page.frame === "entry"),
      },
    ],
  },
];
