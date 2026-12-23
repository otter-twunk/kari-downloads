import React, { useEffect, useMemo, useState } from "@cove/runtime/react";
import { extensionFetch } from "@cove/runtime/api";
import { useDocumentTitle } from "@cove/runtime/components";
import {
  RefreshCw,
  Download,
  Plus,
  Trash2,
  CheckCircle2,
  AlertCircle,
  ArrowUpCircle,
  Loader2,
  Globe,
  GitBranch,
  FileJson,
  RotateCcw,
  Search,
  Calendar,
} from "@cove/runtime/lucide-react";

type SourceKind = "local-cache" | "manifest-feed" | "static-zip" | "gitea-release" | "github-release";
type StatusFilter = "all" | "updates" | "installed" | "available";
type CategoryFilter = "all" | "downloaders" | "scrapers" | "tools";

interface ExtensionSource {
  id: string;
  kind: SourceKind;
  label: string;
  url: string;
  tagPrefix?: string | null;
  assetPattern?: string | null;
  extensionId?: string | null;
  enabled: boolean;
}

interface DiscoveredItem {
  sourceId: string;
  sourceLabel: string;
  sourceKind: SourceKind;
  extensionId?: string | null;
  name: string;
  remoteVersion?: string | null;
  minCoveVersion?: string | null;
  categories?: string[] | null;
  description?: string | null;
  downloadUrl: string;
  fileName?: string | null;
  updatedAt?: string | null;
  error?: string | null;
}

interface InstalledExtension {
  id: string;
  name: string;
  version: string;
}

/**
 * Compares two SemVer strings including pre-release suffixes (e.g. 1.0.0 > 1.0.0-alpha.1).
 */
export function compareSemver(a?: string | null, b?: string | null): number {
  if (!a || !b) return 0;
  const cleanA = a.trim().replace(/^v/i, "").split("+")[0];
  const cleanB = b.trim().replace(/^v/i, "").split("+")[0];

  const [coreA, preA] = cleanA.split("-", 2);
  const [coreB, preB] = cleanB.split("-", 2);

  const pa = coreA.split(".").map((n) => parseInt(n, 10) || 0);
  const pb = coreB.split(".").map((n) => parseInt(n, 10) || 0);
  const len = Math.max(pa.length, pb.length, 3);
  for (let i = 0; i < len; i++) {
    const va = pa[i] ?? 0;
    const vb = pb[i] ?? 0;
    if (va !== vb) return va > vb ? 1 : -1;
  }

  // Stable release is higher precedence than pre-release of the same core version
  if (!preA && preB) return 1;
  if (preA && !preB) return -1;
  if (!preA && !preB) return 0;

  return preA!.localeCompare(preB!, undefined, { numeric: true, sensitivity: "base" });
}

function getItemKey(item: DiscoveredItem, idx?: number): string {
  return `${item.sourceId}:${item.extensionId || item.downloadUrl || idx || ""}`;
}

export function formatReleaseDate(value?: string | null): { label: string; full: string } | null {
  if (!value) return null;
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return null;
  const label = new Intl.DateTimeFormat(undefined, {
    year: "numeric",
    month: "short",
    day: "numeric",
  }).format(date);
  const full = new Intl.DateTimeFormat(undefined, {
    dateStyle: "medium",
    timeStyle: "short",
  }).format(date);
  return { label, full };
}

function inferItemCategory(item: DiscoveredItem): "downloaders" | "scrapers" | "tools" {
  const id = (item.extensionId ?? "").toLowerCase();
  const name = item.name.toLowerCase();
  const cats = (item.categories ?? []).map((c) => c.toLowerCase());
  if (id.includes(".downloaders.") || cats.includes("downloader") || (name.includes("downloader") && !id.includes(".tools."))) {
    return "downloaders";
  }
  if (id.includes(".scrapers.") || cats.includes("scraper") || (name.includes("scraper") && !id.includes(".tools."))) {
    return "scrapers";
  }
  return "tools";
}

export function ExtensionUpdaterPage() {
  useDocumentTitle("Extension Updater");

  const [sources, setSources] = useState<ExtensionSource[]>([]);
  const [discovered, setDiscovered] = useState<DiscoveredItem[]>([]);
  const [installedMap, setInstalledMap] = useState<Record<string, InstalledExtension>>({});
  const [checkErrors, setCheckErrors] = useState<string[]>([]);

  const [loading, setLoading] = useState(true);
  const [checking, setChecking] = useState(false);
  const [updatingKey, setUpdatingKey] = useState<string | null>(null);
  const [batchRunning, setBatchRunning] = useState(false);
  const [statusLog, setStatusLog] = useState<Record<string, { ok: boolean; message: string }>>({});

  // Search & Filter state
  const [searchQuery, setSearchQuery] = useState("");
  const [statusFilter, setStatusFilter] = useState<StatusFilter>("all");
  const [categoryFilter, setCategoryFilter] = useState<CategoryFilter>("all");

  // Add source form state
  const [showAddForm, setShowAddForm] = useState(false);
  const [newKind, setNewKind] = useState<SourceKind>("static-zip");
  const [newLabel, setNewLabel] = useState("");
  const [newUrl, setNewUrl] = useState("");
  const [newTagPrefix, setNewTagPrefix] = useState("");
  const [newAssetPattern, setNewAssetPattern] = useState("");
  const [savingSource, setSavingSource] = useState(false);

  // Gitea token state (stored server-side, never returned in plaintext)
  const [hasGiteaToken, setHasGiteaToken] = useState(false);
  const [giteaTokenInput, setGiteaTokenInput] = useState("");
  const [savingToken, setSavingToken] = useState(false);

  async function loadAuthStatus() {
    const res = await extensionFetch("/api/ext/extension-updater/auth");
    if (res.ok) {
      const data = await res.json();
      setHasGiteaToken(!!data.hasGiteaToken);
    }
  }

  async function handleSaveGiteaToken(tokenValue: string) {
    setSavingToken(true);
    try {
      const res = await extensionFetch("/api/ext/extension-updater/auth", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ giteaToken: tokenValue }),
      });
      if (res.ok) {
        const data = await res.json();
        setHasGiteaToken(!!data.hasGiteaToken);
        setGiteaTokenInput("");
        await checkUpdates();
      }
    } finally {
      setSavingToken(false);
    }
  }

  async function loadInstalled() {
    const res = await extensionFetch("/api/extensions");
    if (!res.ok) return;
    const data = await res.json();
    const list: InstalledExtension[] = Array.isArray(data) ? data : data.extensions ?? [];
    const map: Record<string, InstalledExtension> = {};
    for (const ext of list) {
      if (ext.id) map[ext.id.toLowerCase()] = ext;
    }
    setInstalledMap(map);
  }

  async function loadSources() {
    const res = await extensionFetch("/api/ext/extension-updater/sources");
    if (res.ok) {
      setSources(await res.json());
    }
  }

  async function checkUpdates() {
    setChecking(true);
    setCheckErrors([]);
    try {
      await loadInstalled();
      const res = await extensionFetch("/api/ext/extension-updater/check?inspectStaticZips=true", {
        method: "POST",
      });
      if (!res.ok) {
        setCheckErrors([`Check failed with HTTP ${res.status}`]);
        return;
      }
      const data = await res.json();
      setDiscovered(data.items ?? []);
      setCheckErrors(data.errors ?? []);
    } finally {
      setChecking(false);
    }
  }

  useEffect(() => {
    (async () => {
      setLoading(true);
      await Promise.all([loadSources(), loadInstalled(), loadAuthStatus()]);
      setLoading(false);
      await checkUpdates();
    })();
  }, []);

  const enrichedItems = useMemo(() => {
    return discovered.map((item, idx) => {
      const key = getItemKey(item, idx);
      const installed = item.extensionId ? installedMap[item.extensionId.toLowerCase()] : undefined;
      const hasUpdate =
        !!installed && !!item.remoteVersion && compareSemver(item.remoteVersion, installed.version) > 0;
      const isUpToDate =
        !!installed && !!item.remoteVersion && compareSemver(item.remoteVersion, installed.version) <= 0;
      const category = inferItemCategory(item);
      return { key, item, installed, hasUpdate, isUpToDate, category };
    });
  }, [discovered, installedMap]);

  const outdatedItems = useMemo(
    () => enrichedItems.filter((x) => x.hasUpdate && !x.item.error && x.item.downloadUrl),
    [enrichedItems]
  );

  const filteredItems = useMemo(() => {
    const q = searchQuery.trim().toLowerCase();
    return enrichedItems.filter(({ item, installed, hasUpdate, category }) => {
      if (statusFilter === "updates" && !hasUpdate) return false;
      if (statusFilter === "installed" && !installed) return false;
      if (statusFilter === "available" && installed) return false;
      if (categoryFilter !== "all" && category !== categoryFilter) return false;
      if (q) {
        const hay = `${item.name} ${item.extensionId ?? ""} ${item.description ?? ""} ${item.sourceLabel}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });
  }, [enrichedItems, statusFilter, categoryFilter, searchQuery]);

  async function installFromUrl(item: DiscoveredItem, itemKey: string, options?: { skipRefresh?: boolean }) {
    setUpdatingKey(itemKey);
    try {
      let res: Response;
      const isLocalCache = item.sourceKind === "local-cache" || item.downloadUrl.startsWith("local-cache://");
      const isGiteaUrl = item.downloadUrl.toLowerCase().includes("gitea.tail971353.ts.net");
      if (isLocalCache) {
        const localFileName =
          item.fileName ||
          item.downloadUrl.split("/").pop() ||
          `${item.extensionId || "extension"}-latest.zip`;
        const localRes = await extensionFetch(
          `/api/ext/extension-updater/local-package?sourceId=${encodeURIComponent(item.sourceId)}&fileName=${encodeURIComponent(localFileName)}`
        );
        if (!localRes.ok) {
          const localErr = await localRes.json().catch(() => ({}));
          setStatusLog((prev) => ({
            ...prev,
            [itemKey]: { ok: false, message: localErr.message || `Local package load failed (HTTP ${localRes.status})` },
          }));
          return false;
        }
        const blob = await localRes.blob();
        const form = new FormData();
        form.append("file", blob, localFileName);
        form.append("trustUnverified", "true");
        res = await extensionFetch("/api/extensions/install-from-zip", {
          method: "POST",
          body: form,
        });
      } else if (hasGiteaToken && isGiteaUrl) {
        const proxyRes = await extensionFetch("/api/ext/extension-updater/download-proxy", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ url: item.downloadUrl }),
        });
        if (!proxyRes.ok) {
          const proxyErr = await proxyRes.json().catch(() => ({}));
          setStatusLog((prev) => ({
            ...prev,
            [itemKey]: { ok: false, message: proxyErr.message || `Download failed (HTTP ${proxyRes.status})` },
          }));
          return false;
        }
        const blob = await proxyRes.blob();
        const form = new FormData();
        const fileName = `${item.extensionId || "extension"}-${item.remoteVersion || "latest"}.zip`;
        form.append("file", blob, fileName);
        form.append("trustUnverified", "true");
        res = await extensionFetch("/api/extensions/install-from-zip", {
          method: "POST",
          body: form,
        });
      } else {
        res = await extensionFetch("/api/extensions/install-from-url", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ url: item.downloadUrl, trustUnverified: true }),
        });
      }
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        setStatusLog((prev) => ({
          ...prev,
          [itemKey]: { ok: false, message: body.message || `HTTP ${res.status}` },
        }));
        return false;
      }
      setStatusLog((prev) => ({
        ...prev,
        [itemKey]: { ok: true, message: body.message || "Installed" },
      }));
      if (!options?.skipRefresh) {
        await loadInstalled();
      }
      return true;
    } catch (err: any) {
      setStatusLog((prev) => ({
        ...prev,
        [itemKey]: { ok: false, message: err?.message || "Install failed" },
      }));
      return false;
    } finally {
      setUpdatingKey(null);
    }
  }

  async function updateAllOutdated() {
    if (outdatedItems.length === 0) return;
    setBatchRunning(true);
    try {
      // Update self last so all other extensions finish before ExtensionUpdater reloads
      const ordered = [...outdatedItems].sort((a, b) => {
        const aSelf = a.item.extensionId === "karinauts.tools.extension-updater" ? 1 : 0;
        const bSelf = b.item.extensionId === "karinauts.tools.extension-updater" ? 1 : 0;
        return aSelf - bSelf;
      });
      for (const entry of ordered) {
        await installFromUrl(entry.item, entry.key, { skipRefresh: true });
      }
      await loadInstalled();
    } finally {
      setBatchRunning(false);
    }
  }

  async function handleAddSource(e: React.FormEvent) {
    e.preventDefault();
    if (!newUrl.trim()) return;
    setSavingSource(true);
    try {
      const res = await extensionFetch("/api/ext/extension-updater/sources", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          kind: newKind,
          label: newLabel.trim() || newUrl.trim(),
          url: newUrl.trim(),
          tagPrefix: (newKind === "github-release" || newKind === "gitea-release") ? newTagPrefix.trim() || null : null,
          assetPattern: (newKind === "github-release" || newKind === "gitea-release") ? newAssetPattern.trim() || null : null,
          enabled: true,
        }),
      });
      if (res.ok) {
        setNewLabel("");
        setNewUrl("");
        setNewTagPrefix("");
        setNewAssetPattern("");
        setShowAddForm(false);
        await loadSources();
        await checkUpdates();
      } else {
        const err = await res.json().catch(() => ({}));
        setCheckErrors([err.message || `Failed to save source (HTTP ${res.status})`]);
      }
    } finally {
      setSavingSource(false);
    }
  }

  async function handleToggleSourceEnabled(src: ExtensionSource) {
    const res = await extensionFetch("/api/ext/extension-updater/sources", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        ...src,
        enabled: !src.enabled,
      }),
    });
    if (res.ok) {
      await loadSources();
      await checkUpdates();
    }
  }

  async function handleDeleteSource(id: string) {
    const res = await extensionFetch(`/api/ext/extension-updater/sources/${encodeURIComponent(id)}`, {
      method: "DELETE",
    });
    if (res.ok) {
      await loadSources();
      await checkUpdates();
    }
  }

  async function handleResetDefaults() {
    const res = await extensionFetch("/api/ext/extension-updater/sources/reset-defaults", { method: "POST" });
    if (res.ok) {
      await loadSources();
      await checkUpdates();
    }
  }

  return (
    <div className="p-6 max-w-6xl mx-auto space-y-6" style={{ color: "var(--text-primary)" }}>
      {/* Header */}
      <div className="flex flex-wrap items-center justify-between gap-4">
        <div>
          <h1 className="text-2xl font-bold flex items-center gap-2">
            <RefreshCw className="w-6 h-6" style={{ color: "var(--color-primary)" }} />
            Extension Updater
          </h1>
          <p className="text-sm mt-1" style={{ color: "var(--text-secondary)" }}>
            Check and update extensions from Gitea &amp; GitHub manifest feeds, repo releases, and static ZIP URLs.
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <button
            onClick={() => setShowAddForm((v) => !v)}
            className="px-3 py-2 rounded-lg text-sm font-medium flex items-center gap-1.5 border cursor-pointer"
            style={{
              background: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <Plus className="w-4 h-4" />
            Add External Source
          </button>

          <button
            onClick={checkUpdates}
            disabled={checking || batchRunning}
            className="px-3 py-2 rounded-lg text-sm font-medium flex items-center gap-1.5 border cursor-pointer disabled:opacity-50"
            style={{
              background: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            {checking ? <Loader2 className="w-4 h-4 animate-spin" /> : <RefreshCw className="w-4 h-4" />}
            Check All
          </button>

          <button
            onClick={updateAllOutdated}
            disabled={batchRunning || checking || outdatedItems.length === 0}
            className="px-4 py-2 rounded-lg text-sm font-semibold flex items-center gap-1.5 text-white cursor-pointer disabled:opacity-50"
            style={{ background: "var(--color-primary)" }}
          >
            {batchRunning ? <Loader2 className="w-4 h-4 animate-spin" /> : <ArrowUpCircle className="w-4 h-4" />}
            Update All ({outdatedItems.length})
          </button>
        </div>
      </div>

      {/* Add External Source Form */}
      {showAddForm && (
        <form
          onSubmit={handleAddSource}
          className="p-4 rounded-xl border space-y-4"
          style={{ background: "var(--bg-surface)", borderColor: "var(--border-subtle)" }}
        >
          <div className="flex items-center justify-between">
            <h2 className="font-semibold text-base">Add External Extension Source</h2>
            <span className="text-xs" style={{ color: "var(--text-secondary)" }}>
              Supports any repo, static ZIP URL, or manifest feed
            </span>
          </div>

          <div className="grid grid-cols-1 md:grid-cols-3 gap-3">
            <div>
              <label className="block text-xs mb-1" style={{ color: "var(--text-secondary)" }}>
                Source Type
              </label>
              <select
                value={newKind}
                onChange={(e) => setNewKind(e.target.value as SourceKind)}
                className="w-full px-3 py-2 rounded-lg border text-sm"
                style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
              >
                <option value="local-cache">Local Package Cache Directory</option>
                <option value="manifest-feed">Manifest JSON Feed</option>
                <option value="gitea-release">Gitea Repo Release</option>
                <option value="static-zip">Static ZIP URL</option>
                <option value="github-release">GitHub Repo Release</option>
              </select>
            </div>

            <div>
              <label className="block text-xs mb-1" style={{ color: "var(--text-secondary)" }}>
                Display Label
              </label>
              <input
                type="text"
                value={newLabel}
                onChange={(e) => setNewLabel(e.target.value)}
                placeholder="e.g. Local Extension Packages Cache"
                className="w-full px-3 py-2 rounded-lg border text-sm"
                style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
              />
            </div>

            <div>
              <label className="block text-xs mb-1" style={{ color: "var(--text-secondary)" }}>
                {newKind === "local-cache"
                  ? "Local Cache Folder Path"
                  : newKind === "github-release"
                  ? "GitHub Repo (owner/repo or URL)"
                  : newKind === "gitea-release"
                  ? "Gitea Repo URL (https://host/owner/repo)"
                  : "URL"}
              </label>
              <input
                type="text"
                required
                value={newUrl}
                onChange={(e) => setNewUrl(e.target.value)}
                placeholder={
                  newKind === "local-cache"
                    ? "C:\\Users\\harls\\Server\\cove-data\\extension-packages"
                    : newKind === "github-release"
                    ? "owner/repo"
                    : newKind === "gitea-release"
                    ? "https://gitea.tail971353.ts.net/gitea-admin/my-plugin"
                    : newKind === "manifest-feed"
                    ? "https://.../releases/download/latest/latest-manifest.json"
                    : "https://.../extension-latest.zip"
                }
                className="w-full px-3 py-2 rounded-lg border text-sm"
                style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
              />
            </div>
          </div>

          {(newKind === "github-release" || newKind === "gitea-release") && (
            <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
              <div>
                <label className="block text-xs mb-1" style={{ color: "var(--text-secondary)" }}>
                  Tag Prefix (optional, for multi-extension repos)
                </label>
                <input
                  type="text"
                  value={newTagPrefix}
                  onChange={(e) => setNewTagPrefix(e.target.value)}
                  placeholder="e.g. my-plugin/"
                  className="w-full px-3 py-2 rounded-lg border text-sm"
                  style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
                />
              </div>
              <div>
                <label className="block text-xs mb-1" style={{ color: "var(--text-secondary)" }}>
                  Asset Pattern (optional)
                </label>
                <input
                  type="text"
                  value={newAssetPattern}
                  onChange={(e) => setNewAssetPattern(e.target.value)}
                  placeholder="e.g. *.zip or com.example.*.zip"
                  className="w-full px-3 py-2 rounded-lg border text-sm"
                  style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
                />
              </div>
            </div>
          )}

          <div className="flex justify-end gap-2">
            <button
              type="button"
              onClick={() => setShowAddForm(false)}
              className="px-3 py-1.5 rounded-lg text-sm border cursor-pointer"
              style={{ borderColor: "var(--border-subtle)" }}
            >
              Cancel
            </button>
            <button
              type="submit"
              disabled={savingSource}
              className="px-4 py-1.5 rounded-lg text-sm font-medium text-white cursor-pointer disabled:opacity-50"
              style={{ background: "var(--color-primary)" }}
            >
              {savingSource ? "Saving..." : "Save Source"}
            </button>
          </div>
        </form>
      )}

      {/* Gitea Auth Token Bar (only shown when a remote Gitea source is configured) */}
      {sources.some((s) => s.kind !== "local-cache" && s.url.toLowerCase().includes("gitea.")) && (
      <div
        className="p-3 rounded-xl border flex flex-wrap items-center justify-between gap-3"
        style={{ background: "var(--bg-surface)", borderColor: "var(--border-subtle)" }}
      >
        <div className="flex items-center gap-2 text-sm">
          <span className="font-medium">Gitea Read Token:</span>
          {hasGiteaToken ? (
            <span className="px-2 py-0.5 rounded text-xs font-medium bg-emerald-500/15 text-emerald-400 border border-emerald-500/30">
              Configured
            </span>
          ) : (
            <span className="px-2 py-0.5 rounded text-xs font-medium bg-amber-500/15 text-amber-400 border border-amber-500/30">
              Not set (required if Gitea has REQUIRE_SIGNIN_VIEW)
            </span>
          )}
        </div>
        <div className="flex items-center gap-2">
          <input
            type="password"
            value={giteaTokenInput}
            onChange={(e) => setGiteaTokenInput(e.target.value)}
            placeholder="Paste read-only Gitea token..."
            className="px-2.5 py-1.5 rounded-lg border text-xs w-56"
            style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
          />
          <button
            type="button"
            disabled={savingToken || !giteaTokenInput.trim()}
            onClick={() => handleSaveGiteaToken(giteaTokenInput)}
            className="px-3 py-1.5 rounded-lg text-xs font-medium text-white cursor-pointer disabled:opacity-50"
            style={{ background: "var(--color-primary)" }}
          >
            Save Token
          </button>
          {hasGiteaToken && (
            <button
              type="button"
              disabled={savingToken}
              onClick={() => handleSaveGiteaToken("")}
              className="px-2.5 py-1.5 rounded-lg text-xs border cursor-pointer disabled:opacity-50"
              style={{ borderColor: "var(--border-subtle)" }}
            >
              Clear
            </button>
          )}
        </div>
      </div>
      )}

      {/* Errors */}
      {checkErrors.length > 0 && (
        <div className="p-3 rounded-lg border border-red-500/40 bg-red-500/10 text-sm space-y-1">
          {checkErrors.map((err, i) => (
            <div key={i} className="flex items-center gap-2 text-red-400">
              <AlertCircle className="w-4 h-4 shrink-0" />
              <span>{err}</span>
            </div>
          ))}
        </div>
      )}

      {/* Tracked Sources */}
      <div
        className="p-4 rounded-xl border space-y-3"
        style={{ background: "var(--bg-surface)", borderColor: "var(--border-subtle)" }}
      >
        <div className="flex items-center justify-between">
          <h2 className="font-semibold text-sm uppercase tracking-wider" style={{ color: "var(--text-secondary)" }}>
            Tracked Sources ({sources.length})
          </h2>
          <button
            onClick={handleResetDefaults}
            className="text-xs flex items-center gap-1 cursor-pointer hover:underline"
            style={{ color: "var(--text-secondary)" }}
          >
            <RotateCcw className="w-3.5 h-3.5" />
            Ensure Default Feed
          </button>
        </div>

        <div className="divide-y" style={{ borderColor: "var(--border-subtle)" }}>
          {sources.map((src) => (
            <div
              key={src.id}
              className={`py-2.5 flex items-center justify-between gap-3 ${!src.enabled ? "opacity-50" : ""}`}
            >
              <div className="flex items-center gap-2.5 min-w-0">
                {src.kind === "github-release" ? (
                  <GitBranch className="w-4 h-4 shrink-0" style={{ color: "var(--text-secondary)" }} />
                ) : src.kind === "manifest-feed" ? (
                  <FileJson className="w-4 h-4 shrink-0" style={{ color: "var(--text-secondary)" }} />
                ) : (
                  <Globe className="w-4 h-4 shrink-0" style={{ color: "var(--text-secondary)" }} />
                )}
                <div className="min-w-0">
                  <div className="text-sm font-medium truncate">{src.label}</div>
                  <div className="text-xs truncate" style={{ color: "var(--text-secondary)" }}>
                    {src.url}
                    {src.tagPrefix ? ` • tag: ${src.tagPrefix}*` : ""}
                  </div>
                </div>
              </div>
              <div className="flex items-center gap-2">
                <button
                  type="button"
                  onClick={() => handleToggleSourceEnabled(src)}
                  className="px-2 py-1 rounded text-xs border cursor-pointer"
                  style={{
                    background: src.enabled ? "var(--bg-elevated)" : "transparent",
                    borderColor: "var(--border-subtle)",
                  }}
                  title={src.enabled ? "Disable source" : "Enable source"}
                >
                  {src.enabled ? "Enabled" : "Disabled"}
                </button>
                <button
                  type="button"
                  onClick={() => handleDeleteSource(src.id)}
                  title="Remove source"
                  aria-label={`Remove ${src.label}`}
                  className="p-1.5 rounded hover:bg-red-500/15 text-red-400 cursor-pointer"
                >
                  <Trash2 className="w-4 h-4" />
                </button>
              </div>
            </div>
          ))}
        </div>
      </div>

      {/* Discovered Extensions */}
      <div
        className="rounded-xl border overflow-hidden"
        style={{ background: "var(--bg-surface)", borderColor: "var(--border-subtle)" }}
      >
        {/* Filter & Search Toolbar */}
        <div
          className="px-4 py-3 border-b flex flex-wrap items-center justify-between gap-3"
          style={{ borderColor: "var(--border-subtle)" }}
        >
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="font-semibold text-sm uppercase tracking-wider mr-2" style={{ color: "var(--text-secondary)" }}>
              Extensions ({filteredItems.length}/{enrichedItems.length})
            </h2>

            {(
              [
                { id: "all", label: "All" },
                { id: "updates", label: `Updates (${outdatedItems.length})` },
                { id: "installed", label: "Installed" },
                { id: "available", label: "Not Installed" },
              ] as const
            ).map((tab) => (
              <button
                key={tab.id}
                type="button"
                onClick={() => setStatusFilter(tab.id)}
                className="px-2.5 py-1 rounded-md text-xs font-medium cursor-pointer border"
                style={
                  statusFilter === tab.id
                    ? { background: "var(--color-primary)", color: "#fff", borderColor: "transparent" }
                    : { background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }
                }
              >
                {tab.label}
              </button>
            ))}
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <select
              value={categoryFilter}
              onChange={(e) => setCategoryFilter(e.target.value as CategoryFilter)}
              className="px-2.5 py-1.5 rounded-lg border text-xs"
              style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
            >
              <option value="all">All Categories</option>
              <option value="downloaders">Downloaders</option>
              <option value="scrapers">Scrapers</option>
              <option value="tools">Tools & UI</option>
            </select>

            <div className="relative">
              <Search
                className="w-3.5 h-3.5 absolute left-2.5 top-1/2 -translate-y-1/2"
                style={{ color: "var(--text-secondary)" }}
              />
              <input
                type="text"
                value={searchQuery}
                onChange={(e) => setSearchQuery(e.target.value)}
                placeholder="Filter extensions..."
                className="pl-8 pr-3 py-1.5 rounded-lg border text-xs w-48"
                style={{ background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }}
              />
            </div>
          </div>
        </div>

        {loading || (checking && enrichedItems.length === 0) ? (
          <div className="p-8 text-center text-sm flex items-center justify-center gap-2" style={{ color: "var(--text-secondary)" }}>
            <Loader2 className="w-4 h-4 animate-spin" />
            Checking sources...
          </div>
        ) : filteredItems.length === 0 ? (
          <div className="p-8 text-center text-sm" style={{ color: "var(--text-secondary)" }}>
            {enrichedItems.length === 0
              ? "No extensions discovered yet. Add a source or publish a release to populate the feed."
              : "No extensions match your current filter."}
          </div>
        ) : (
          <div className="divide-y" style={{ borderColor: "var(--border-subtle)" }}>
            {filteredItems.map(({ key, item, installed, hasUpdate, isUpToDate, category }) => {
              const log = statusLog[key];
              const isInstalling = updatingKey === key;
              const releaseDate = formatReleaseDate(item.updatedAt);
              return (
                <div key={key} className="p-4 flex flex-wrap items-center justify-between gap-4">
                  <div className="min-w-0 flex-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-semibold text-sm">{item.name}</span>
                      {item.extensionId && (
                        <code className="text-xs px-1.5 py-0.5 rounded" style={{ background: "var(--bg-elevated)" }}>
                          {item.extensionId}
                        </code>
                      )}
                      <span
                        className="text-[11px] px-2 py-0.5 rounded capitalize"
                        style={{ background: "var(--bg-elevated)", color: "var(--text-secondary)" }}
                      >
                        {category === "tools" ? "Tool / UI" : category.slice(0, -1)}
                      </span>
                      {hasUpdate && (
                        <span className="text-xs px-2 py-0.5 rounded-full bg-amber-500/20 text-amber-400 font-medium">
                          Update: {installed?.version} → {item.remoteVersion}
                        </span>
                      )}
                      {isUpToDate && (
                        <span className="text-xs px-2 py-0.5 rounded-full bg-emerald-500/15 text-emerald-400 flex items-center gap-1">
                          <CheckCircle2 className="w-3 h-3" />
                          v{installed?.version}
                        </span>
                      )}
                      {!installed && item.remoteVersion && (
                        <span className="text-xs px-2 py-0.5 rounded-full bg-blue-500/15 text-blue-400">
                          Available: v{item.remoteVersion}
                        </span>
                      )}
                      {releaseDate && (
                        <span
                          className="text-[11px] px-1.5 py-0.5 rounded flex items-center gap-1"
                          style={{ background: "var(--bg-elevated)", color: "var(--text-secondary)" }}
                          title={`Released: ${releaseDate.full}`}
                        >
                          <Calendar className="w-3 h-3 shrink-0" />
                          {releaseDate.label}
                        </span>
                      )}
                      {item.minCoveVersion && (
                        <span className="text-[11px]" style={{ color: "var(--text-secondary)" }}>
                          Cove {item.minCoveVersion}+
                        </span>
                      )}
                    </div>

                    {item.description && (
                      <p className="text-xs mt-1 line-clamp-1" style={{ color: "var(--text-secondary)" }}>
                        {item.description}
                      </p>
                    )}

                    <div className="text-xs mt-1 flex flex-wrap items-center gap-3" style={{ color: "var(--text-secondary)" }}>
                      <span>Source: {item.sourceLabel}</span>
                      {log && (
                        <span className={log.ok ? "text-emerald-400" : "text-red-400"}>
                          • {log.message}
                        </span>
                      )}
                      {item.error && <span className="text-red-400">• {item.error}</span>}
                    </div>
                  </div>

                  <div>
                    <button
                      onClick={() => installFromUrl(item, key)}
                      disabled={isInstalling || batchRunning || !item.downloadUrl}
                      className="px-3 py-1.5 rounded-lg text-xs font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-50 border"
                      style={
                        hasUpdate || !installed
                          ? { background: "var(--color-primary)", color: "#fff", borderColor: "transparent" }
                          : { background: "var(--bg-elevated)", borderColor: "var(--border-subtle)" }
                      }
                    >
                      {isInstalling ? (
                        <Loader2 className="w-3.5 h-3.5 animate-spin" />
                      ) : (
                        <Download className="w-3.5 h-3.5" />
                      )}
                      {hasUpdate ? "Update" : installed ? "Reinstall" : "Install"}
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>
    </div>
  );
}
