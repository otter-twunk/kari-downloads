# CLAUDE.md

**Pointer file for Claude Code.**

Full autonomous agent contract lives in **[`AGENTS.md`](./AGENTS.md)**. Read it before doing anything.

## What to read first (in order)

1. **[`AGENTS.md`](./AGENTS.md)** — operational contract for autonomous plugin, downloader, and scraper creation
2. **[`.agents/plugins/cove-extension-builder/skills/cove-plugin-authoring/SKILL.md`](./.agents/plugins/cove-extension-builder/skills/cove-plugin-authoring/SKILL.md)** — when creating or modifying a specialist plugin, UI extension, or API tool
3. **[`.agents/plugins/cove-extension-builder/skills/cove-downloader-authoring/SKILL.md`](./.agents/plugins/cove-extension-builder/skills/cove-downloader-authoring/SKILL.md)** — when creating or modifying a Cove downloader (`IDownloaderProvider`)
4. **[`.agents/plugins/cove-extension-builder/skills/cove-scraper-authoring/SKILL.md`](./.agents/plugins/cove-extension-builder/skills/cove-scraper-authoring/SKILL.md)** — when creating or modifying a Cove scraper (`IScraperProvider` or native YAML `scraper-pack`)

## Task routing

| Task type | Target `SKILL.md` | Scaffold command |
| :--- | :--- | :--- |
| Specialist Plugin / UI | [`cove-plugin-authoring`](./.agents/plugins/cove-extension-builder/skills/cove-plugin-authoring/SKILL.md) | `node scripts/new-extension.mjs --kind plugin --name <PluginName> --title "<Plugin Title>"` |
| Downloader | [`cove-downloader-authoring`](./.agents/plugins/cove-extension-builder/skills/cove-downloader-authoring/SKILL.md) | `node scripts/new-extension.mjs --kind downloader --name <SiteName>Downloader --domain <example.com> --entity Video` |
| C# Scraper | [`cove-scraper-authoring`](./.agents/plugins/cove-extension-builder/skills/cove-scraper-authoring/SKILL.md) | `node scripts/new-extension.mjs --kind scraper --name <SiteName>Scraper --domain <example.com> --entity Video` |
| YAML Scraper Pack | [`cove-scraper-authoring`](./.agents/plugins/cove-extension-builder/skills/cove-scraper-authoring/SKILL.md) | `node scripts/new-extension.mjs --kind scraper-pack --name <SiteName>ScraperPack --domain <example.com>` |

## Quick-reference commands

```bash
# Scaffold a new compiled C# specialist plugin / UI extension:
node scripts/new-extension.mjs --kind plugin --name <PluginName> --title "<Plugin Title>"

# Scaffold a new compiled C# downloader (+ xUnit test):
node scripts/new-extension.mjs --kind downloader --name <SiteName>Downloader --domain <example.com> --entity Video

# Scaffold a new compiled C# scraper (+ xUnit test):
node scripts/new-extension.mjs --kind scraper --name <SiteName>Scraper --domain <example.com> --entity Video

# Scaffold a new native YAML scraper-pack:
node scripts/new-extension.mjs --kind scraper-pack --name <SiteName>ScraperPack --domain <example.com>

# Validate catalog & manifests:
npm run validate

# Build & run offline xUnit fixture tests:
npm run test

# Full verification gate (validate + build UI + test + package & verify .zip):
npm run verify
```

## Key guardrails

- Keep all extension metadata (`id`, `name`, `version`, `description`, `author`, `url`, `categories`, `minCoveVersion`, `entryDll`, `permissions`, `settings`, `externalDependencies`) in `extension.json` — never redeclare metadata properties in C# subclasses of `CoveExtensionBase`.
- Return video downloads via `MediaFinalizer.CompleteVideoAsync(..., requestUrl: request.Url)` (non-video results carry `// media-spec: not video (...)`).
- Keep `MatchAsync` zero-HTTP (URL/cache only) and register new video downloaders in `tests/KariDownloads.Tests/FastMatchConformanceTests.cs`.
- Bump `version` in `extension.json` by `0.0.1` (patch) on every release.
- Always run `npm run verify` and confirm 0 errors before finishing a task.
- Never tag a release or push without explicit approval from Kari.
