// @ts-check
import { defineConfig } from "astro/config";
import starlight from "@astrojs/starlight";

// The Orvano docs site (spec 0004). Every docs page lives under /docs/, and / redirects there
// until the landing page (feature 92) takes it. Expressive Code options live in ec.config.mjs,
// never here: <Code> refuses a config that holds function options, which would break <Sample>.
export default defineConfig({
  site: "https://orvano.dev",
  redirects: { "/": "/docs/" },
  integrations: [
    starlight({
      title: "Orvano",
      favicon: "/favicon.svg",
      social: [
        {
          icon: "github",
          label: "GitHub",
          href: "https://github.com/orvanohq/orvano",
        },
      ],
      components: { SiteTitle: "./src/components/SiteTitle.astro" },
      customCss: [
        "@fontsource/ibm-plex-sans/latin-400.css",
        "@fontsource/ibm-plex-sans/latin-500.css",
        "@fontsource/ibm-plex-sans/latin-600.css",
        "@fontsource/ibm-plex-mono/latin-400.css",
        "@fontsource/ibm-plex-mono/latin-500.css",
        "@fontsource/ibm-plex-mono/latin-600.css",
        "./src/styles/tokens.css",
        "./src/styles/theme.css",
      ],
      sidebar: [
        {
          label: "Start here",
          items: [
            { slug: "docs" },
            { slug: "docs/start/install-a-release" },
            { slug: "docs/start/known-gaps" },
            { slug: "docs/start/check-your-server" },
            { slug: "docs/start/function-sandbox" },
            { slug: "docs/start/first-run" },
            { slug: "docs/start/members-and-roles" },
            { slug: "docs/start/projects-and-platforms" },
            { slug: "docs/start/api-keys" },
            { slug: "docs/start/agent-tokens" },
            { slug: "docs/start/mcp" },
            { slug: "docs/start/mcp-oauth" },
            { slug: "docs/start/mcp-resources-prompts" },
            { slug: "docs/start/local-mcp" },
            { slug: "docs/start/skills" },
            { slug: "docs/start/approvals" },
            { slug: "docs/start/ai-console" },
            { slug: "docs/start/sessions" },
            { slug: "docs/start/password-sign-in" },
            { slug: "docs/start/passwordless-sign-in" },
            { slug: "docs/start/google-and-apple-sign-in" },
            { slug: "docs/start/users-and-labels" },
            { slug: "docs/start/abuse-protection" },
            { slug: "docs/start/audit-log" },
            { slug: "docs/start/logs" },
            { slug: "docs/start/email" },
            { slug: "docs/start/account-emails" },
            { slug: "docs/email/sending" },
            { slug: "docs/email/topics" },
            { slug: "docs/email/templates" },
            { slug: "docs/email/scheduling" },
          ],
        },
        {
          label: "Database",
          items: [
            { slug: "docs/database/tables-and-migrations" },
            { slug: "docs/database/permissions" },
            { slug: "docs/database/sql-console" },
            { slug: "docs/database/rows" },
            { slug: "docs/database/transactions" },
            { slug: "docs/database/typed-queries" },
          ],
        },
        {
          label: "Storage",
          items: [
            { slug: "docs/storage/buckets-files" },
            { slug: "docs/storage/permissions" },
            { slug: "docs/storage/resumable-uploads" },
            { slug: "docs/storage/transforms" },
            { slug: "docs/storage/file-columns" },
            { slug: "docs/storage/s3" },
            { slug: "docs/storage/console" },
          ],
        },
        {
          label: "Realtime",
          items: [
            { slug: "docs/realtime" },
            { slug: "docs/realtime/typescript" },
            { slug: "docs/realtime/dart" },
            { slug: "docs/realtime/presence-broadcast" },
            { slug: "docs/realtime/room-rules" },
            { slug: "docs/realtime/resume" },
            { slug: "docs/realtime/console" },
          ],
        },
        {
          label: "Functions",
          items: [
            { slug: "docs/functions/runtimes-and-builds" },
            { slug: "docs/functions/deployments-and-secrets" },
            { slug: "docs/functions/github-deploys" },
            { slug: "docs/functions/calling-functions" },
            { slug: "docs/functions/triggers" },
            { slug: "docs/functions/console" },
          ],
        },
        {
          label: "Sites",
          items: [
            { slug: "docs/sites/static-sites" },
            { slug: "docs/sites/custom-domains" },
          ],
        },
        {
          label: "Webhooks",
          items: [{ slug: "docs/webhooks" }],
        },
        {
          label: "CLI",
          items: [
            { slug: "docs/cli/quickstart" },
            { slug: "docs/cli/init" },
            { slug: "docs/cli/config-as-code" },
            { slug: "docs/cli/local-dev" },
            { slug: "docs/cli/projects-and-keys" },
            { slug: "docs/cli/storage" },
            { slug: "docs/cli/logs" },
            { slug: "docs/cli/reference" },
            { slug: "docs/cli/commands" },
          ],
        },
        {
          label: "Concepts",
          items: [
            { slug: "docs/concepts/ids" },
            { slug: "docs/concepts/project-isolation" },
            { slug: "docs/concepts/events" },
            { slug: "docs/concepts/secrets-encryption" },
          ],
        },
        {
          label: "API",
          items: [
            { slug: "docs/api/overview" },
            { slug: "docs/api/errors" },
            { slug: "docs/api/pagination" },
            { slug: "docs/api/idempotency" },
            { slug: "docs/api/dry-runs" },
            { slug: "docs/api/rate-limits" },
            { slug: "docs/api/contract" },
          ],
        },
        {
          label: "SDKs",
          items: [
            { slug: "docs/sdks/typescript" },
            { slug: "docs/sdks/nextjs" },
            { slug: "docs/sdks/dart" },
            { slug: "docs/sdks/flutter" },
            { slug: "docs/sdks/csharp" },
          ],
        },
      ],
    }),
  ],
});
