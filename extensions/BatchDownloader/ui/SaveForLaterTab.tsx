import React, { useState, useEffect, useCallback, useMemo } from "@cove/runtime/react";
import { extensionFetch } from "@cove/runtime/api";
import {
  Bookmark,
  BookmarkPlus,
  Search,
  Download,
  Send,
  RefreshCw,
  Trash2,
  Archive,
  RotateCcw,
  Pencil,
  Check,
  X,
  ExternalLink,
  Loader2,
  AlertTriangle,
  CheckCircle2,
  Tag,
} from "@cove/runtime/lucide-react";
import {
  type SavedLinkItem,
  type SavedLinksPage,
  type SavedEntityType,
  type ItemPriority,
  type SavedStatus,
  type PersistentQueueState,
  formatShortDate,
  PaginationBar,
} from "./types";

interface SaveForLaterTabProps {
  refreshSignal: number;
  onCountsUpdated: (activeCount: number, totalCount: number) => void;
  onQueueUpdated: (queue: PersistentQueueState) => void;
}

const EMPTY_PAGE: SavedLinksPage = {
  items: [],
  totalCount: 0,
  filteredCount: 0,
  page: 1,
  pageSize: 50,
  totalPages: 1,
  counts: {
    total: 0,
    active: 0,
    saved: 0,
    queued: 0,
    forwarded: 0,
    downloaded: 0,
    archived: 0,
    supported: 0,
    unsupported: 0,
    companion: 0,
    hasScraper: 0,
  },
  domains: [],
  tags: [],
};

export function SaveForLaterTab({
  refreshSignal,
  onCountsUpdated,
  onQueueUpdated,
}: SaveForLaterTabProps) {
  // Query state
  const [statusFilter, setStatusFilter] = useState<string>("active");
  const [supportFilter, setSupportFilter] = useState<string>("all");
  const [domainFilter, setDomainFilter] = useState<string>("all");
  const [entityFilter, setEntityFilter] = useState<string>("all");
  const [tagFilter, setTagFilter] = useState<string>("all");
  const [searchText, setSearchText] = useState<string>("");
  const [sortBy, setSortBy] = useState<string>("addedAt");
  const [sortDir, setSortDir] = useState<"desc" | "asc">("desc");
  const [page, setPage] = useState<number>(1);
  const [pageSize, setPageSize] = useState<number>(50);

  // Data state
  const [data, setData] = useState<SavedLinksPage>(EMPTY_PAGE);
  const [isLoading, setIsLoading] = useState<boolean>(false);

  // Quick-add state
  const [quickInput, setQuickInput] = useState<string>("");
  const [quickTags, setQuickTags] = useState<string>("");
  const [quickNotes, setQuickNotes] = useState<string>("");
  const [fetchMetadata, setFetchMetadata] = useState<boolean>(true);
  const [showQuickExtras, setShowQuickExtras] = useState<boolean>(false);
  const [isAdding, setIsAdding] = useState<boolean>(false);
  const [feedback, setFeedback] = useState<{ ok: boolean; message: string } | null>(null);

  // Selection & Bulk state
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [bulkTagInput, setBulkTagInput] = useState<string>("");
  const [busyIds, setBusyIds] = useState<Set<string>>(new Set());
  const [isRecheckingAll, setIsRecheckingAll] = useState<boolean>(false);
  const [isBulkWorking, setIsBulkWorking] = useState<boolean>(false);

  // Inline Edit state
  const [editingId, setEditingId] = useState<string | null>(null);
  const [editTitle, setEditTitle] = useState<string>("");
  const [editNotes, setEditNotes] = useState<string>("");
  const [editTags, setEditTags] = useState<string>("");
  const [editEntityType, setEditEntityType] = useState<SavedEntityType>("Link");
  const [editPriority, setEditPriority] = useState<ItemPriority>("Normal");
  const [editStatus, setEditStatus] = useState<SavedStatus>("Saved");

  const fetchList = useCallback(async () => {
    setIsLoading(true);
    try {
      const params = new URLSearchParams();
      if (searchText.trim()) params.set("q", searchText.trim());
      params.set("status", statusFilter);
      if (supportFilter !== "all") params.set("support", supportFilter);
      if (domainFilter !== "all") params.set("domain", domainFilter);
      if (entityFilter !== "all") params.set("entityType", entityFilter);
      if (tagFilter !== "all") params.set("tag", tagFilter);
      params.set("sort", sortBy);
      params.set("dir", sortDir);
      params.set("page", String(page));
      params.set("pageSize", String(pageSize));

      const res = await extensionFetch(`/api/ext/batch-downloader/saved?${params.toString()}`);
      if (!res.ok) return;
      const json: SavedLinksPage = await res.json();
      setData(json);
      onCountsUpdated(json.counts.active, json.totalCount);
    } catch {
      // ignore transient errors
    } finally {
      setIsLoading(false);
    }
  }, [
    searchText,
    statusFilter,
    supportFilter,
    domainFilter,
    entityFilter,
    tagFilter,
    sortBy,
    sortDir,
    page,
    pageSize,
    onCountsUpdated,
  ]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      void fetchList();
    }, searchText ? 200 : 0);
    return () => window.clearTimeout(timer);
  }, [fetchList, refreshSignal, searchText]);

  const handleQuickAdd = async () => {
    if (!quickInput.trim()) return;
    setIsAdding(true);
    setFeedback(null);
    try {
      const tags = quickTags
        .split(",")
        .map((t) => t.trim())
        .filter(Boolean);
      const res = await extensionFetch("/api/ext/batch-downloader/saved", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          rawText: quickInput,
          tags,
          notes: quickNotes.trim() || undefined,
          fetchMetadata,
          sourceOrigin: "ManualUI",
        }),
      });
      const json = await res.json().catch(() => null);
      if (!res.ok) {
        setFeedback({ ok: false, message: json?.error || `Failed to save links (HTTP ${res.status}).` });
        return;
      }
      setQuickInput("");
      setQuickNotes("");
      const parts: string[] = [];
      if (json.addedCount > 0) parts.push(`Saved ${json.addedCount} link(s)`);
      if (json.duplicateCount > 0) parts.push(`${json.duplicateCount} already saved`);
      if (json.invalidCount > 0) parts.push(`${json.invalidCount} invalid`);
      setFeedback({
        ok: json.addedCount > 0 || json.duplicateCount > 0,
        message: parts.length > 0 ? parts.join(" · ") : "No valid HTTP/HTTPS URLs found.",
      });
      setPage(1);
      await fetchList();
    } catch {
      setFeedback({ ok: false, message: "Network error while saving links." });
    } finally {
      setIsAdding(false);
    }
  };

  const handleEnqueue = async (ids: string[]) => {
    if (ids.length === 0) return;
    setBusyIds((prev) => new Set([...prev, ...ids]));
    setFeedback(null);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved/enqueue", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          ids,
          autoStart: true,
          allowDuplicates: true,
          autoApplyMetadata: true,
        }),
      });
      const json = await res.json().catch(() => null);
      if (!res.ok) {
        setFeedback({ ok: false, message: json?.error || "Failed to enqueue items." });
        return;
      }
      if (json.queue) onQueueUpdated(json.queue);
      const parts: string[] = [];
      if (json.queuedCount > 0) parts.push(`Queued ${json.queuedCount} item(s)`);
      if (json.skippedCount > 0) parts.push(`skipped ${json.skippedCount} unsupported/duplicate`);
      setFeedback({ ok: json.queuedCount > 0, message: parts.join(" · ") || "No eligible items queued." });
      setSelectedIds((prev) => {
        const next = new Set(prev);
        for (const id of ids) next.delete(id);
        return next;
      });
      await fetchList();
    } finally {
      setBusyIds((prev) => {
        const next = new Set(prev);
        for (const id of ids) next.delete(id);
        return next;
      });
    }
  };

  const handleRecheck = async (ids?: string[]) => {
    if (ids && ids.length > 0) {
      setBusyIds((prev) => new Set([...prev, ...ids]));
    } else {
      setIsRecheckingAll(true);
    }
    setFeedback(null);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved/recheck", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          ids: ids && ids.length > 0 ? ids : undefined,
          fetchMetadata: true,
        }),
      });
      const json = await res.json().catch(() => null);
      if (res.ok && json) {
        setFeedback({
          ok: true,
          message: `Checked ${json.checkedCount} link(s) · ${json.newlySupportedCount} newly supported.`,
        });
        await fetchList();
      }
    } finally {
      if (ids && ids.length > 0) {
        setBusyIds((prev) => {
          const next = new Set(prev);
          for (const id of ids) next.delete(id);
          return next;
        });
      } else {
        setIsRecheckingAll(false);
      }
    }
  };

  const handleDelete = async (id: string) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/saved/${encodeURIComponent(id)}`, {
      method: "DELETE",
    });
    if (res.ok) {
      setSelectedIds((prev) => {
        const next = new Set(prev);
        next.delete(id);
        return next;
      });
      await fetchList();
    }
  };

  const handleBulk = async (action: string, value?: string) => {
    const ids = Array.from(selectedIds);
    if (ids.length === 0) return;
    setIsBulkWorking(true);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved/bulk", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ ids, action, value }),
      });
      if (res.ok) {
        if (action === "delete" || action === "archive" || action === "unarchive") {
          setSelectedIds(new Set());
        }
        if (action === "addTag") setBulkTagInput("");
        await fetchList();
      }
    } finally {
      setIsBulkWorking(false);
    }
  };

  const startEdit = (item: SavedLinkItem) => {
    setEditingId(item.id);
    setEditTitle(item.title);
    setEditNotes(item.notes ?? "");
    setEditTags(item.tags.join(", "));
    setEditEntityType(item.entityType);
    setEditPriority(item.priority);
    setEditStatus(item.status);
  };

  const saveEdit = async () => {
    if (!editingId) return;
    const tags = editTags
      .split(",")
      .map((t) => t.trim())
      .filter(Boolean);
    const res = await extensionFetch(`/api/ext/batch-downloader/saved/${encodeURIComponent(editingId)}`, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        title: editTitle.trim(),
        notes: editNotes,
        tags,
        entityType: editEntityType,
        priority: editPriority,
        status: editStatus,
      }),
    });
    if (res.ok) {
      setEditingId(null);
      await fetchList();
    }
  };

  const handleArchiveToggle = async (item: SavedLinkItem) => {
    const nextStatus: SavedStatus = item.status === "Archived" ? "Saved" : "Archived";
    const res = await extensionFetch(`/api/ext/batch-downloader/saved/${encodeURIComponent(item.id)}`, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ status: nextStatus }),
    });
    if (res.ok) await fetchList();
  };

  const handleExport = (format: "json" | "txt") => {
    window.open(`/api/ext/batch-downloader/saved/export?format=${format}`, "_blank");
  };

  const pageIds = useMemo(() => data.items.map((i) => i.id), [data.items]);
  const allPageSelected = pageIds.length > 0 && pageIds.every((id) => selectedIds.has(id));
  const selectedDownloadableIds = useMemo(
    () =>
      data.items
        .filter((i) => selectedIds.has(i.id) && (i.downloaderSupport === "Supported" || Boolean(i.companionTarget)))
        .map((i) => i.id),
    [data.items, selectedIds]
  );

  const toggleSelectAllPage = () => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (allPageSelected) {
        for (const id of pageIds) next.delete(id);
      } else {
        for (const id of pageIds) next.add(id);
      }
      return next;
    });
  };

  const toggleSelectOne = (id: string) => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };

  return (
    <div className="space-y-4">
      {/* Quick-Add Card */}
      <div className="rounded-xl border border-border bg-card p-4 space-y-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-2 text-sm font-semibold text-foreground">
            <BookmarkPlus className="w-4 h-4 text-accent" />
            Save Links for Later
          </div>
          <div className="flex items-center gap-3 text-xs">
            <label className="inline-flex items-center gap-1.5 text-muted cursor-pointer">
              <input
                type="checkbox"
                checked={fetchMetadata}
                onChange={(e) => setFetchMetadata(e.target.checked)}
                className="rounded border-border text-accent focus:ring-accent"
              />
              Attempt page metadata
            </label>
            <button
              type="button"
              onClick={() => setShowQuickExtras((prev) => !prev)}
              className="text-muted hover:text-foreground cursor-pointer"
            >
              {showQuickExtras ? "Hide tags/notes" : "+ Tags / Notes"}
            </button>
          </div>
        </div>

        <div className="flex flex-col sm:flex-row gap-2">
          <textarea
            value={quickInput}
            onChange={(e) => setQuickInput(e.target.value)}
            rows={2}
            placeholder="Paste one or more URLs (supported sites, X / Twitter status links, or unsupported sites without a scraper/downloader)..."
            className="flex-1 rounded-lg border border-border bg-background px-3 py-2 text-xs font-mono text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
          />
          <button
            type="button"
            disabled={isAdding || !quickInput.trim()}
            onClick={() => void handleQuickAdd()}
            className="inline-flex items-center justify-center gap-1.5 px-4 py-2 text-xs font-semibold rounded-lg bg-accent text-white hover:bg-accent-hover transition-colors disabled:opacity-50 cursor-pointer self-stretch sm:self-auto"
          >
            {isAdding ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <BookmarkPlus className="w-3.5 h-3.5" />}
            Save Link(s)
          </button>
        </div>

        {showQuickExtras && (
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-2 pt-1">
            <input
              type="text"
              value={quickTags}
              onChange={(e) => setQuickTags(e.target.value)}
              placeholder="Custom tags (comma-separated, e.g. watch-later, needs-downloader)"
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
            />
            <input
              type="text"
              value={quickNotes}
              onChange={(e) => setQuickNotes(e.target.value)}
              placeholder="Optional note..."
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
            />
          </div>
        )}

        {feedback && (
          <div
            className={`flex items-center justify-between rounded-md px-3 py-1.5 text-xs border ${
              feedback.ok
                ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
                : "border-amber-500/30 bg-amber-500/10 text-amber-300"
            }`}
          >
            <span>{feedback.message}</span>
            <button type="button" onClick={() => setFeedback(null)} className="opacity-75 hover:opacity-100 cursor-pointer">
              <X className="w-3.5 h-3.5" />
            </button>
          </div>
        )}
      </div>

      {/* Filterable List Card */}
      <div className="rounded-xl border border-border bg-card overflow-hidden">
        {/* Status Pills + Global Actions */}
        <div className="p-4 border-b border-border bg-surface/40 space-y-3">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div className="flex flex-wrap items-center gap-1.5 text-xs">
              {(
                [
                  { id: "active", label: `Active (${data.counts.active})` },
                  { id: "Saved", label: `Saved (${data.counts.saved})` },
                  { id: "Queued", label: `Queued (${data.counts.queued})` },
                  ...(data.counts.forwarded > 0 ? [{ id: "Forwarded", label: `Forwarded (${data.counts.forwarded})` }] : []),
                  { id: "Downloaded", label: `Downloaded (${data.counts.downloaded})` },
                  { id: "Archived", label: `Archived (${data.counts.archived})` },
                  { id: "all", label: `All (${data.counts.total})` },
                ] as Array<{ id: string; label: string }>
              ).map((chip) => (
                <button
                  key={chip.id}
                  type="button"
                  onClick={() => {
                    setStatusFilter(chip.id);
                    setPage(1);
                  }}
                  className={`px-2.5 py-1 rounded-full border font-medium cursor-pointer transition-colors ${
                    statusFilter === chip.id
                      ? "border-accent bg-accent/15 text-accent"
                      : "border-border bg-card text-muted hover:text-foreground"
                  }`}
                >
                  {chip.label}
                </button>
              ))}
            </div>

            <div className="flex flex-wrap items-center gap-2 text-xs">
              {data.counts.unsupported > 0 && (
                <button
                  type="button"
                  disabled={isRecheckingAll}
                  onClick={() => void handleRecheck()}
                  className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-foreground cursor-pointer disabled:opacity-50"
                  title="Re-check all unsupported links against newly installed downloaders & scrapers"
                >
                  {isRecheckingAll ? <Loader2 className="w-3 h-3 animate-spin" /> : <RefreshCw className="w-3 h-3" />}
                  Re-check Unsupported ({data.counts.unsupported})
                </button>
              )}
              <button
                type="button"
                onClick={() => handleExport("json")}
                className="px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-muted hover:text-foreground cursor-pointer"
              >
                Export JSON
              </button>
              <button
                type="button"
                onClick={() => handleExport("txt")}
                className="px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-muted hover:text-foreground cursor-pointer"
              >
                Export URLs
              </button>
            </div>
          </div>

          {/* Search & Faceted Dropdowns */}
          <div className="flex flex-wrap items-center gap-2 text-xs">
            <div className="relative flex-1 min-w-[200px]">
              <Search className="w-3.5 h-3.5 text-muted absolute left-2.5 top-1/2 -translate-y-1/2" />
              <input
                type="text"
                value={searchText}
                onChange={(e) => {
                  setSearchText(e.target.value);
                  setPage(1);
                }}
                placeholder="Search title, URL, domain, notes, tags..."
                className="w-full pl-8 pr-2.5 py-1.5 rounded-md border border-border bg-background text-xs text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
              />
            </div>

            <select
              value={supportFilter}
              onChange={(e) => {
                setSupportFilter(e.target.value);
                setPage(1);
              }}
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground"
            >
              <option value="all">All Support</option>
              <option value="supported">Downloadable ({data.counts.supported})</option>
              <option value="companion">x-archive Companion ({data.counts.companion})</option>
              <option value="unsupported">Needs Downloader ({data.counts.unsupported})</option>
              <option value="scraper">Has Scraper ({data.counts.hasScraper})</option>
              <option value="no-scraper">No Scraper</option>
            </select>

            <select
              value={domainFilter}
              onChange={(e) => {
                setDomainFilter(e.target.value);
                setPage(1);
              }}
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground max-w-[170px]"
            >
              <option value="all">All Domains</option>
              {data.domains.map((d) => (
                <option key={d.key} value={d.key}>
                  {d.key} ({d.count})
                </option>
              ))}
            </select>

            <select
              value={entityFilter}
              onChange={(e) => {
                setEntityFilter(e.target.value);
                setPage(1);
              }}
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground"
            >
              <option value="all">All Types</option>
              <option value="Video">Video</option>
              <option value="Gallery">Gallery</option>
              <option value="Image">Image</option>
              <option value="Audio">Audio</option>
              <option value="Link">Link</option>
            </select>

            {data.tags.length > 0 && (
              <select
                value={tagFilter}
                onChange={(e) => {
                  setTagFilter(e.target.value);
                  setPage(1);
                }}
                className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground max-w-[150px]"
              >
                <option value="all">All Tags</option>
                {data.tags.map((t) => (
                  <option key={t.key} value={t.key}>
                    #{t.key} ({t.count})
                  </option>
                ))}
              </select>
            )}

            <select
              value={`${sortBy}:${sortDir}`}
              onChange={(e) => {
                const [s, d] = e.target.value.split(":");
                setSortBy(s);
                setSortDir((d as "asc" | "desc") || "desc");
                setPage(1);
              }}
              className="rounded-md border border-border bg-background px-2.5 py-1.5 text-xs text-foreground"
            >
              <option value="addedAt:desc">Newest Added</option>
              <option value="addedAt:asc">Oldest Added</option>
              <option value="updatedAt:desc">Recently Updated</option>
              <option value="priority:desc">Priority (High first)</option>
              <option value="title:asc">Title (A–Z)</option>
              <option value="domain:asc">Domain (A–Z)</option>
            </select>
          </div>

          {/* Bulk Action Bar */}
          {selectedIds.size > 0 && (
            <div className="flex flex-wrap items-center justify-between gap-2 pt-2 border-t border-border/70 text-xs">
              <div className="flex items-center gap-2">
                <span className="font-semibold text-foreground">{selectedIds.size} selected</span>
                <button
                  type="button"
                  onClick={() => setSelectedIds(new Set())}
                  className="text-muted hover:text-foreground cursor-pointer"
                >
                  Clear
                </button>
              </div>
              <div className="flex flex-wrap items-center gap-2">
                {selectedDownloadableIds.length > 0 && (
                  <button
                    type="button"
                    disabled={isBulkWorking}
                    onClick={() => void handleEnqueue(selectedDownloadableIds)}
                    className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md bg-accent text-white font-semibold hover:bg-accent-hover cursor-pointer disabled:opacity-50"
                  >
                    <Download className="w-3 h-3" />
                    Send to Queue ({selectedDownloadableIds.length})
                  </button>
                )}
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void handleRecheck(Array.from(selectedIds))}
                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-foreground cursor-pointer disabled:opacity-50"
                >
                  <RefreshCw className="w-3 h-3" />
                  Re-check
                </button>
                <div className="inline-flex items-center gap-1">
                  <input
                    type="text"
                    value={bulkTagInput}
                    onChange={(e) => setBulkTagInput(e.target.value)}
                    placeholder="Add tag..."
                    className="w-24 rounded border border-border bg-background px-2 py-0.5 text-xs text-foreground"
                  />
                  <button
                    type="button"
                    disabled={isBulkWorking || !bulkTagInput.trim()}
                    onClick={() => void handleBulk("addTag", bulkTagInput.trim())}
                    className="px-2 py-1 rounded border border-border bg-card hover:bg-surface text-foreground cursor-pointer disabled:opacity-40"
                  >
                    + Tag
                  </button>
                </div>
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void handleBulk(statusFilter === "Archived" ? "unarchive" : "archive")}
                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-muted hover:text-foreground cursor-pointer"
                >
                  <Archive className="w-3 h-3" />
                  {statusFilter === "Archived" ? "Restore" : "Archive"}
                </button>
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void handleBulk("delete")}
                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-red-500/30 bg-red-500/10 text-red-400 hover:bg-red-500/20 cursor-pointer"
                >
                  <Trash2 className="w-3 h-3" />
                  Delete
                </button>
              </div>
            </div>
          )}
        </div>

        {/* Table */}
        <div className="overflow-x-auto">
          <table className="w-full text-left text-xs border-separate border-spacing-0">
            <thead className="bg-surface text-muted uppercase text-[10px] tracking-wider border-b border-border">
              <tr>
                <th scope="col" className="py-2.5 px-3 border-b border-border w-8">
                  <input
                    type="checkbox"
                    checked={allPageSelected}
                    onChange={toggleSelectAllPage}
                    aria-label="Select all on page"
                    className="rounded border-border text-accent focus:ring-accent"
                  />
                </th>
                <th scope="col" className="py-2.5 px-3 border-b border-border">Status</th>
                <th scope="col" className="py-2.5 px-3 border-b border-border">Title / Metadata</th>
                <th scope="col" className="py-2.5 px-3 border-b border-border">Route / Support</th>
                <th scope="col" className="py-2.5 px-3 border-b border-border">Type / Added</th>
                <th scope="col" className="py-2.5 px-3 text-right border-b border-border">Actions</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-border">
              {isLoading && data.items.length === 0 && (
                <tr>
                  <td colSpan={6} className="py-10 text-center text-muted">
                    <Loader2 className="w-5 h-5 animate-spin mx-auto mb-2 text-accent" />
                    Loading saved links...
                  </td>
                </tr>
              )}
              {!isLoading && data.items.length === 0 && (
                <tr>
                  <td colSpan={6} className="py-10 text-center text-muted space-y-1">
                    <Bookmark className="w-6 h-6 mx-auto opacity-60" />
                    <p className="font-medium text-foreground">No saved links found</p>
                    <p className="text-[11px]">Paste any URL above or bookmark links from Paste & Stage or Queue.</p>
                  </td>
                </tr>
              )}
              {data.items.map((item) => {
                const isCompanion = item.companionTarget === "x-archive";
                const canQueue = item.downloaderSupport === "Supported" || isCompanion;
                const isBusy = busyIds.has(item.id);
                const isEditing = editingId === item.id;

                return (
                  <React.Fragment key={item.id}>
                    <tr className="hover:bg-surface/30 transition-colors">
                      <td className="py-2.5 px-3 align-top">
                        <input
                          type="checkbox"
                          checked={selectedIds.has(item.id)}
                          onChange={() => toggleSelectOne(item.id)}
                          aria-label={`Select ${item.title}`}
                          className="rounded border-border text-accent focus:ring-accent mt-0.5"
                        />
                      </td>

                      {/* Status */}
                      <td className="py-2.5 px-3 whitespace-nowrap align-top">
                        <div className="space-y-1">
                          {item.status === "Queued" ? (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-accent/15 text-accent border border-accent/30 font-semibold">
                              Queued
                            </span>
                          ) : item.status === "Forwarded" ? (
                            <span
                              className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-indigo-500/15 text-indigo-300 border border-indigo-500/30 font-semibold"
                              title={item.companionBatchId ? `x-archive batch: ${item.companionBatchId}` : "Forwarded to x-archive"}
                            >
                              <Send className="w-3 h-3" />
                              Forwarded
                            </span>
                          ) : item.status === "Downloaded" ? (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-emerald-500/15 text-emerald-400 border border-emerald-500/25 font-semibold">
                              <CheckCircle2 className="w-3 h-3" />
                              Downloaded{item.importedEntityId ? ` #${item.importedEntityId}` : ""}
                            </span>
                          ) : item.status === "Archived" ? (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-surface text-muted border border-border">
                              Archived
                            </span>
                          ) : (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-surface text-foreground border border-border font-medium">
                              Saved
                            </span>
                          )}
                          {item.priority === "High" && (
                            <span className="block text-[10px] text-amber-400 font-semibold">★ High priority</span>
                          )}
                        </div>
                      </td>

                      {/* Title & Metadata */}
                      <td className="py-2.5 px-3 max-w-md align-top">
                        <div className="flex items-center gap-1.5">
                          <span className="font-medium text-foreground truncate" title={item.title}>
                            {item.title}
                          </span>
                          <a
                            href={item.url}
                            target="_blank"
                            rel="noreferrer"
                            className="text-muted hover:text-accent flex-shrink-0"
                            title="Open URL"
                          >
                            <ExternalLink className="w-3 h-3" />
                          </a>
                        </div>
                        <span className="font-mono text-[10px] text-muted truncate block" title={item.url}>
                          {item.url}
                        </span>
                        {(item.notes || item.description) && (
                          <p className="text-[11px] text-muted/90 truncate mt-0.5" title={item.notes || item.description || undefined}>
                            {item.notes || item.description}
                          </p>
                        )}
                        {item.tags.length > 0 && (
                          <div className="flex flex-wrap items-center gap-1 mt-1">
                            {item.tags.map((t) => (
                              <button
                                key={t}
                                type="button"
                                onClick={() => {
                                  setTagFilter(t);
                                  setPage(1);
                                }}
                                className="inline-flex items-center gap-0.5 px-1.5 py-0.2 rounded bg-surface border border-border text-[10px] text-muted hover:text-foreground cursor-pointer"
                              >
                                <Tag className="w-2.5 h-2.5" />
                                {t}
                              </button>
                            ))}
                          </div>
                        )}
                      </td>

                      {/* Support / Companion */}
                      <td className="py-2.5 px-3 whitespace-nowrap align-top">
                        <div className="space-y-1">
                          {isCompanion ? (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full bg-indigo-500/15 text-indigo-300 border border-indigo-500/30 text-[11px] font-medium">
                              <Send className="w-3 h-3" />
                              x-archive
                            </span>
                          ) : item.downloaderSupport === "Supported" ? (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full bg-emerald-500/15 text-emerald-300 border border-emerald-500/25 text-[11px] font-medium">
                              {item.matchedDownloaderName || "Downloader ready"}
                            </span>
                          ) : (
                            <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full bg-amber-500/10 text-amber-300 border border-amber-500/30 text-[11px] font-medium">
                              <AlertTriangle className="w-3 h-3" />
                              Needs Downloader
                            </span>
                          )}
                          {item.scraperSupport === "Supported" && (
                            <span className="block text-[10px] text-muted">
                              Scraper: {item.matchedScraperName || "Matched"}
                            </span>
                          )}
                        </div>
                      </td>

                      {/* Type & Date */}
                      <td className="py-2.5 px-3 whitespace-nowrap align-top text-muted">
                        <div className="text-foreground">{item.entityType}</div>
                        <div className="text-[10px]">{item.domain} · {formatShortDate(item.addedAt)}</div>
                        {item.downloadCount > 0 && (
                          <div className="text-[10px] text-muted">Queued {item.downloadCount}×</div>
                        )}
                      </td>

                      {/* Actions */}
                      <td className="py-2.5 px-3 text-right whitespace-nowrap align-top">
                        <div className="inline-flex items-center gap-1">
                          <button
                            type="button"
                            disabled={!canQueue || isBusy}
                            onClick={() => void handleEnqueue([item.id])}
                            title={
                              !canQueue
                                ? "No downloader installed for this site — click Re-check after installing one"
                                : isCompanion
                                ? "Route URL to x-archive companion"
                                : item.downloadCount > 0
                                ? "Re-add to download queue"
                                : "Add to download queue"
                            }
                            className={`inline-flex items-center gap-1 px-2 py-1 rounded border text-[11px] font-semibold transition-colors cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed ${
                              isCompanion
                                ? "border-indigo-500/40 bg-indigo-500/15 text-indigo-300 hover:bg-indigo-500/25"
                                : canQueue
                                ? "border-accent/40 bg-accent/15 text-accent hover:bg-accent/25"
                                : "border-border bg-surface text-muted"
                            }`}
                          >
                            {isBusy ? (
                              <Loader2 className="w-3 h-3 animate-spin" />
                            ) : isCompanion ? (
                              <Send className="w-3 h-3" />
                            ) : (
                              <Download className="w-3 h-3" />
                            )}
                            {isCompanion ? "x-archive" : item.downloadCount > 0 ? "Re-add" : "Download"}
                          </button>

                          <button
                            type="button"
                            onClick={() => (isEditing ? setEditingId(null) : startEdit(item))}
                            className="p-1 text-muted hover:text-foreground cursor-pointer"
                            title="Edit metadata"
                          >
                            <Pencil className="w-3.5 h-3.5" />
                          </button>

                          <button
                            type="button"
                            disabled={isBusy}
                            onClick={() => void handleRecheck([item.id])}
                            className="p-1 text-muted hover:text-foreground cursor-pointer disabled:opacity-40"
                            title="Re-check downloader/scraper support & metadata"
                          >
                            <RefreshCw className="w-3.5 h-3.5" />
                          </button>

                          <button
                            type="button"
                            onClick={() => void handleArchiveToggle(item)}
                            className="p-1 text-muted hover:text-foreground cursor-pointer"
                            title={item.status === "Archived" ? "Restore to Saved" : "Archive"}
                          >
                            {item.status === "Archived" ? (
                              <RotateCcw className="w-3.5 h-3.5" />
                            ) : (
                              <Archive className="w-3.5 h-3.5" />
                            )}
                          </button>

                          <button
                            type="button"
                            onClick={() => void handleDelete(item.id)}
                            className="p-1 text-muted hover:text-red-500 cursor-pointer"
                            title="Delete permanently"
                          >
                            <Trash2 className="w-3.5 h-3.5" />
                          </button>
                        </div>
                      </td>
                    </tr>

                    {/* Inline Edit Row */}
                    {isEditing && (
                      <tr className="bg-surface/50">
                        <td colSpan={6} className="p-3 border-b border-border">
                          <div className="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-4 gap-2.5 text-xs">
                            <div className="lg:col-span-2 space-y-1">
                              <label className="text-[11px] text-muted">Title</label>
                              <input
                                type="text"
                                value={editTitle}
                                onChange={(e) => setEditTitle(e.target.value)}
                                className="w-full rounded border border-border bg-background px-2.5 py-1 text-foreground"
                              />
                            </div>
                            <div className="space-y-1">
                              <label className="text-[11px] text-muted">Entity Type</label>
                              <select
                                value={editEntityType}
                                onChange={(e) => setEditEntityType(e.target.value as SavedEntityType)}
                                className="w-full rounded border border-border bg-background px-2 py-1 text-foreground"
                              >
                                <option value="Video">Video</option>
                                <option value="Gallery">Gallery</option>
                                <option value="Image">Image</option>
                                <option value="Audio">Audio</option>
                                <option value="Link">Link</option>
                              </select>
                            </div>
                            <div className="grid grid-cols-2 gap-2">
                              <div className="space-y-1">
                                <label className="text-[11px] text-muted">Priority</label>
                                <select
                                  value={editPriority}
                                  onChange={(e) => setEditPriority(e.target.value as ItemPriority)}
                                  className="w-full rounded border border-border bg-background px-2 py-1 text-foreground"
                                >
                                  <option value="Low">Low</option>
                                  <option value="Normal">Normal</option>
                                  <option value="High">High</option>
                                </select>
                              </div>
                              <div className="space-y-1">
                                <label className="text-[11px] text-muted">Status</label>
                                <select
                                  value={editStatus}
                                  onChange={(e) => setEditStatus(e.target.value as SavedStatus)}
                                  className="w-full rounded border border-border bg-background px-2 py-1 text-foreground"
                                >
                                  <option value="Saved">Saved</option>
                                  <option value="Queued">Queued</option>
                                  <option value="Forwarded">Forwarded</option>
                                  <option value="Downloaded">Downloaded</option>
                                  <option value="Archived">Archived</option>
                                </select>
                              </div>
                            </div>
                            <div className="lg:col-span-2 space-y-1">
                              <label className="text-[11px] text-muted">Notes</label>
                              <input
                                type="text"
                                value={editNotes}
                                onChange={(e) => setEditNotes(e.target.value)}
                                placeholder="Add notes..."
                                className="w-full rounded border border-border bg-background px-2.5 py-1 text-foreground"
                              />
                            </div>
                            <div className="lg:col-span-2 space-y-1">
                              <label className="text-[11px] text-muted">Custom Tags (comma-separated)</label>
                              <div className="flex items-center gap-2">
                                <input
                                  type="text"
                                  value={editTags}
                                  onChange={(e) => setEditTags(e.target.value)}
                                  placeholder="watch-later, needs-downloader"
                                  className="flex-1 rounded border border-border bg-background px-2.5 py-1 text-foreground"
                                />
                                <button
                                  type="button"
                                  onClick={() => void saveEdit()}
                                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded bg-accent text-white font-semibold hover:bg-accent-hover cursor-pointer"
                                >
                                  <Check className="w-3.5 h-3.5" />
                                  Save
                                </button>
                                <button
                                  type="button"
                                  onClick={() => setEditingId(null)}
                                  className="inline-flex items-center gap-1 px-2 py-1 rounded border border-border bg-card text-muted hover:text-foreground cursor-pointer"
                                >
                                  <X className="w-3.5 h-3.5" />
                                  Cancel
                                </button>
                              </div>
                            </div>
                          </div>
                        </td>
                      </tr>
                    )}
                  </React.Fragment>
                );
              })}
            </tbody>
          </table>
        </div>

        <PaginationBar
          page={data.page}
          totalPages={data.totalPages}
          totalItems={data.filteredCount}
          pageSize={pageSize}
          onPageChange={setPage}
          onPageSizeChange={(sz) => {
            setPageSize(sz);
            setPage(1);
          }}
        />
      </div>
    </div>
  );
}
