import React, { useMemo, useState, useEffect } from "@cove/runtime/react";
import {
  CheckCircle2,
  AlertCircle,
  AlertTriangle,
  Loader2,
  Trash2,
  ExternalLink,
  Layers,
  Tag,
  Film,
  Sparkles,
  Sliders,
  CopyCheck,
  BookmarkPlus,
  Search,
  Send,
  Plus,
  RefreshCw,
  Download,
  X,
} from "@cove/runtime/lucide-react";
import {
  EntityReferenceMultiSelector,
  EntityReferenceSelector,
  type EntityReferenceOption,
} from "@cove/runtime/components";
import {
  type DownloadEntityType,
  type ParsedUrlItem,
  isXStatusUrl,
  PaginationBar,
} from "./types";

interface StageTabProps {
  inputText: string;
  setInputText: (val: string) => void;
  dismissedUrls: Set<string>;
  setDismissedUrls: React.Dispatch<React.SetStateAction<Set<string>>>;
  items: ParsedUrlItem[];
  setItems: React.Dispatch<React.SetStateAction<ParsedUrlItem[]>>;
  defaultEntity: DownloadEntityType;
  setDefaultEntity: (val: DownloadEntityType) => void;
  autoApplyMetadata: boolean;
  setAutoApplyMetadata: (val: boolean) => void;
  allowDuplicates: boolean;
  setAllowDuplicates: (val: boolean) => void;
  selectedTags: EntityReferenceOption[];
  setSelectedTags: (val: EntityReferenceOption[]) => void;
  selectedStudioId: number | null;
  setSelectedStudioId: (val: number | null) => void;
  selectedGroupId: number | null;
  setSelectedGroupId: (val: number | null) => void;
  selectedPerformers: EntityReferenceOption[];
  setSelectedPerformers: (val: EntityReferenceOption[]) => void;
  genThumbnails: boolean;
  setGenThumbnails: (val: boolean) => void;
  genPreviews: boolean;
  setGenPreviews: (val: boolean) => void;
  genSprites: boolean;
  setGenSprites: (val: boolean) => void;
  genPhashes: boolean;
  setGenPhashes: (val: boolean) => void;
  genMd5: boolean;
  setGenMd5: (val: boolean) => void;
  onApplyGenerateOptions: () => Promise<void>;
  isApplyingGenerate: boolean;
  generateFeedback: string | null;
  submitSummary: { queued: number; skipped: Array<{ url: string; reason: string }> } | null;
  setSubmitSummary: (val: { queued: number; skipped: Array<{ url: string; reason: string }> } | null) => void;
  unsupportedCount: number;
  duplicateCount: number;
  removeItem: (rawUrl: string) => void;
  removeItems: (rawUrls: string[]) => void;
  removeUnsupported: () => void;
  removeDuplicates: () => void;
  clearStagedItems: () => void;
  detectedInputCount: number;
  onStageInputUrls: () => void;
  onInspectUrls: (subset?: ParsedUrlItem[]) => void;
  onInspectPendingOrFailed: () => void;
  onCancelInspection: () => void;
  onQueueSelected: (selected: ParsedUrlItem[], autoStart: boolean) => void;
  isInspecting: boolean;
  isSubmitting: boolean;
  onSaveItemsForLater: (itemsToSave: ParsedUrlItem[], removeAfterSave: boolean) => Promise<void>;
  isSavingForLater: boolean;
}

type StageFilter = "all" | "matched" | "companion" | "unsupported" | "duplicate";

export function StageTab(props: StageTabProps) {
  const {
    inputText,
    setInputText,
    dismissedUrls,
    setDismissedUrls,
    items,
    setItems,
    defaultEntity,
    setDefaultEntity,
    autoApplyMetadata,
    setAutoApplyMetadata,
    allowDuplicates,
    setAllowDuplicates,
    selectedTags,
    setSelectedTags,
    selectedStudioId,
    setSelectedStudioId,
    selectedGroupId,
    setSelectedGroupId,
    selectedPerformers,
    setSelectedPerformers,
    genThumbnails,
    setGenThumbnails,
    genPreviews,
    setGenPreviews,
    genSprites,
    setGenSprites,
    genPhashes,
    setGenPhashes,
    genMd5,
    setGenMd5,
    onApplyGenerateOptions,
    isApplyingGenerate,
    generateFeedback,
    submitSummary,
    setSubmitSummary,
    unsupportedCount,
    duplicateCount,
    removeItem,
    removeItems,
    removeUnsupported,
    removeDuplicates,
    clearStagedItems,
    detectedInputCount,
    onStageInputUrls,
    onInspectUrls,
    onInspectPendingOrFailed,
    onCancelInspection,
    onQueueSelected,
    isInspecting,
    isSubmitting,
    onSaveItemsForLater,
    isSavingForLater,
  } = props;

  const [stageFilter, setStageFilter] = useState<StageFilter>("all");
  const [stageQuery, setStageQuery] = useState("");
  const [stagePage, setStagePage] = useState(1);
  const [stagePageSize, setStagePageSize] = useState(50);
  const [selectedUrls, setSelectedUrls] = useState<Set<string>>(new Set());

  // Prune selections when items are queued/removed
  useEffect(() => {
    const valid = new Set(items.map((i) => i.rawUrl));
    setSelectedUrls((prev) => {
      if (prev.size === 0) return prev;
      let changed = false;
      const next = new Set<string>();
      for (const u of prev) {
        if (valid.has(u)) next.add(u);
        else changed = true;
      }
      return changed ? next : prev;
    });
  }, [items]);

  const retryableCount = useMemo(
    () => items.filter((i) => i.status === "pending" || i.status === "error" || i.status === "inspecting").length,
    [items]
  );
  const matchedCount = useMemo(
    () => items.filter((i) => i.status === "matched").length,
    [items]
  );

  const companionCount = useMemo(
    () =>
      items.filter(
        (i) =>
          i.companionTarget === "x-archive" ||
          i.downloaderId === "karinauts.downloaders.xcom.video" ||
          isXStatusUrl(i.rawUrl)
      ).length,
    [items]
  );

  const filteredItems = useMemo(() => {
    const needle = stageQuery.trim().toLowerCase();
    return items.filter((item) => {
      const isCompanion =
        item.companionTarget === "x-archive" ||
        item.downloaderId === "karinauts.downloaders.xcom.video" ||
        isXStatusUrl(item.rawUrl);
      if (stageFilter === "matched" && item.status !== "matched") return false;
      if (stageFilter === "companion" && !isCompanion) return false;
      if (stageFilter === "unsupported" && item.status !== "unsupported" && item.status !== "error") return false;
      if (stageFilter === "duplicate" && !item.isDuplicate) return false;
      if (needle) {
        const hay = `${item.label ?? ""} ${item.rawUrl} ${item.downloaderName ?? ""}`.toLowerCase();
        if (!hay.includes(needle)) return false;
      }
      return true;
    });
  }, [items, stageFilter, stageQuery]);

  const totalPages = Math.max(1, Math.ceil(filteredItems.length / stagePageSize));
  useEffect(() => {
    if (stagePage > totalPages) setStagePage(totalPages);
  }, [stagePage, totalPages]);

  const pagedItems = useMemo(() => {
    const start = (stagePage - 1) * stagePageSize;
    return filteredItems.slice(start, start + stagePageSize);
  }, [filteredItems, stagePage, stagePageSize]);

  const allPageSelected =
    pagedItems.length > 0 && pagedItems.every((i) => selectedUrls.has(i.rawUrl));

  const selectedItems = useMemo(
    () => items.filter((i) => selectedUrls.has(i.rawUrl)),
    [items, selectedUrls]
  );

  const selectedQueueableCount = useMemo(
    () =>
      selectedItems.filter(
        (i) => i.status !== "unsupported" && i.status !== "error" && (allowDuplicates || !i.isDuplicate)
      ).length,
    [selectedItems, allowDuplicates]
  );

  const toggleSelectAllPage = () => {
    setSelectedUrls((prev) => {
      const next = new Set(prev);
      if (allPageSelected) {
        for (const item of pagedItems) next.delete(item.rawUrl);
      } else {
        for (const item of pagedItems) next.add(item.rawUrl);
      }
      return next;
    });
  };

  const toggleSelectOne = (rawUrl: string) => {
    setSelectedUrls((prev) => {
      const next = new Set(prev);
      if (next.has(rawUrl)) next.delete(rawUrl);
      else next.add(rawUrl);
      return next;
    });
  };

  return (
    <div className="space-y-6">
      {/* Submission Feedback (height-capped for overlength skipped lists) */}
      {submitSummary && (
        <div className="rounded-xl border border-border bg-card p-4 space-y-2">
          <div className="flex items-center justify-between">
            <div className="flex items-center gap-2 text-sm font-medium text-foreground">
              <CheckCircle2 className="w-4 h-4 text-green-500" />
              Added {submitSummary.queued} {submitSummary.queued === 1 ? "item" : "items"} to the persistent download queue.
            </div>
            <button
              type="button"
              onClick={() => setSubmitSummary(null)}
              className="text-xs text-muted hover:text-foreground cursor-pointer"
            >
              Dismiss
            </button>
          </div>
          {submitSummary.skipped.length > 0 && (
            <div className="space-y-1 mt-2">
              <span className="text-xs font-semibold uppercase text-muted">
                Issues / Skipped ({submitSummary.skipped.length}):
              </span>
              <ul className="text-xs text-muted space-y-1 max-h-40 overflow-y-auto pr-1">
                {submitSummary.skipped.map((issue, idx) => (
                  <li key={idx} className="flex items-center gap-1.5 text-amber-500">
                    <AlertTriangle className="w-3 h-3 flex-shrink-0" />
                    <span className="truncate">{issue.url}: {issue.reason}</span>
                  </li>
                ))}
              </ul>
            </div>
          )}
        </div>
      )}

      {/* Input & Options Grid */}
      <div className="grid grid-cols-1 lg:grid-cols-3 gap-6">
        {/* Left Column: Paste Area & Metadata Tagging */}
        <div className="lg:col-span-2 space-y-6">
          {/* Paste Card */}
          <div className="rounded-xl border border-border bg-card p-4 space-y-3">
            <div className="flex items-center justify-between">
              <label className="text-sm font-semibold text-foreground flex items-center gap-2">
                <Layers className="w-4 h-4 text-accent" />
                Add URLs to Stage
              </label>
              <div className="flex items-center gap-2">
                {detectedInputCount > 0 && (
                  <span className="text-xs px-2 py-0.5 rounded-full bg-surface text-foreground border border-border font-medium">
                    {detectedInputCount} {detectedInputCount === 1 ? "URL" : "URLs"} in box
                  </span>
                )}
                {items.length > 0 && (
                  <span className="text-xs px-2 py-0.5 rounded-full bg-accent/10 text-accent font-medium">
                    {items.length} staged
                  </span>
                )}
                {inputText && (
                  <button
                    type="button"
                    onClick={() => {
                      setInputText("");
                      setDismissedUrls(new Set());
                    }}
                    className="text-xs text-muted hover:text-foreground transition-colors cursor-pointer"
                  >
                    Clear Box
                  </button>
                )}
              </div>
            </div>

            <textarea
              value={inputText}
              onChange={(e) => {
                setInputText(e.target.value);
              }}
              placeholder="Paste URLs here, then click Stage URLs (or Inspect) to add them to your persistent Staged URLs list..."
              rows={5}
              className="w-full rounded-lg border border-border bg-background p-3 text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent font-mono text-xs"
            />

            <div className="flex flex-wrap items-center justify-between gap-2 pt-0.5">
              <div className="flex flex-wrap items-center gap-2">
                <button
                  type="button"
                  onClick={onStageInputUrls}
                  disabled={detectedInputCount === 0 || isSubmitting}
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg bg-accent text-white hover:bg-accent-hover transition-colors disabled:opacity-50 shadow-sm cursor-pointer"
                >
                  <Plus className="w-3.5 h-3.5" />
                  {detectedInputCount > 0
                    ? `Stage ${detectedInputCount} ${detectedInputCount === 1 ? "URL" : "URLs"}`
                    : "Stage URLs"}
                </button>
                <button
                  type="button"
                  onClick={() => onInspectUrls()}
                  disabled={(items.length === 0 && detectedInputCount === 0) || isInspecting || isSubmitting}
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium rounded-lg border border-border bg-surface hover:bg-card text-foreground transition-colors disabled:opacity-50 cursor-pointer"
                >
                  {isInspecting ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <RefreshCw className="w-3.5 h-3.5" />}
                  {isInspecting
                    ? "Inspecting..."
                    : detectedInputCount > 0 && items.length === 0
                    ? `Stage & Inspect (${detectedInputCount})`
                    : items.length > 0
                    ? `Inspect Staged (${items.length + detectedInputCount})`
                    : "Inspect"}
                </button>
                {isInspecting && (
                  <button
                    type="button"
                    onClick={onCancelInspection}
                    className="inline-flex items-center gap-1 px-2.5 py-1.5 text-xs font-medium rounded-lg border border-amber-500/30 bg-amber-500/10 text-amber-300 hover:bg-amber-500/20 transition-colors cursor-pointer"
                    title="Stop stalled inspection and reset pending items"
                  >
                    <X className="w-3.5 h-3.5" />
                    Stop / Reset
                  </button>
                )}
                {!isInspecting && retryableCount > 0 && matchedCount > 0 && (
                  <button
                    type="button"
                    onClick={onInspectPendingOrFailed}
                    disabled={isSubmitting}
                    className="inline-flex items-center gap-1 px-2.5 py-1.5 text-xs font-medium rounded-lg border border-amber-500/30 bg-amber-500/10 text-amber-300 hover:bg-amber-500/20 transition-colors disabled:opacity-50 cursor-pointer"
                    title="Re-inspect only pending or failed URLs"
                  >
                    <RefreshCw className="w-3.5 h-3.5" />
                    Retry Pending / Failed ({retryableCount})
                  </button>
                )}
              </div>
              <p className="text-[11px] text-muted">
                Staged URLs persist automatically across reloads &amp; restarts.
              </p>
            </div>

            <p className="text-[11px] text-muted">
              Supports installed Cove downloaders, X / Twitter status links (routed to the <span className="text-foreground font-medium">x-archive</span> companion), and any unsupported links you want to park in <span className="text-foreground font-medium">Save for Later</span>.
            </p>
          </div>

          {/* Metadata Tagging Card */}
          <div className="rounded-xl border border-border bg-card p-4 space-y-4">
            <div className="flex items-center justify-between">
              <h2 className="text-sm font-semibold text-foreground flex items-center gap-2">
                <Tag className="w-4 h-4 text-accent" />
                Initial Metadata Tagging
              </h2>
              <span className="text-xs text-muted">Applied when queued or saved for later</span>
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-3 gap-4">
              <div className="space-y-1.5">
                <label className="text-xs font-medium text-foreground">Studio</label>
                <EntityReferenceSelector
                  entityType="studio"
                  value={selectedStudioId}
                  onChange={(val) => setSelectedStudioId(val)}
                  placeholder="Select studio..."
                />
              </div>

              <div className="space-y-1.5">
                <label className="text-xs font-medium text-foreground">Group / Series</label>
                <EntityReferenceSelector
                  entityType="group"
                  value={selectedGroupId}
                  onChange={(val) => setSelectedGroupId(val)}
                  placeholder="Add to group..."
                />
              </div>

              <div className="space-y-1.5">
                <label className="text-xs font-medium text-foreground">Entity Type</label>
                <select
                  value={defaultEntity}
                  onChange={(e) => setDefaultEntity(e.target.value as DownloadEntityType)}
                  className="w-full rounded-lg border border-border bg-background px-3 py-2 text-sm text-foreground focus:outline-none focus:ring-1 focus:ring-accent"
                >
                  <option value="auto">Auto-detect from Downloader</option>
                  <option value="Video">Video</option>
                  <option value="Gallery">Gallery</option>
                  <option value="Image">Image</option>
                  <option value="Audio">Audio</option>
                </select>
              </div>
            </div>

            <div className="space-y-1.5">
              <label className="text-xs font-medium text-foreground">Tags</label>
              <EntityReferenceMultiSelector
                entityType="tag"
                values={selectedTags}
                onChange={(vals) => setSelectedTags(vals)}
                placeholder="Search or add tags..."
              />
            </div>

            <div className="space-y-1.5">
              <label className="text-xs font-medium text-foreground">Performers</label>
              <EntityReferenceMultiSelector
                entityType="performer"
                values={selectedPerformers}
                onChange={(vals) => setSelectedPerformers(vals)}
                placeholder="Search or add performers..."
              />
            </div>
          </div>
        </div>

        {/* Right Column: Settings & Generation */}
        <div className="space-y-6">
          <div className="rounded-xl border border-border bg-card p-4 space-y-4">
            <h2 className="text-sm font-semibold text-foreground flex items-center gap-2">
              <Sliders className="w-4 h-4 text-accent" />
              Download & Scraping Settings
            </h2>

            <div className="space-y-3">
              <label className="flex items-start gap-2.5 cursor-pointer">
                <input
                  type="checkbox"
                  checked={autoApplyMetadata}
                  onChange={(e) => setAutoApplyMetadata(e.target.checked)}
                  className="rounded border-border mt-0.5 text-accent focus:ring-accent"
                />
                <div>
                  <span className="text-xs font-medium text-foreground block">Auto-apply metadata</span>
                  <span className="text-[11px] text-muted">Run metadata scrapers after download finishes</span>
                </div>
              </label>

              <label className="flex items-start gap-2.5 cursor-pointer">
                <input
                  type="checkbox"
                  checked={allowDuplicates}
                  onChange={(e) => setAllowDuplicates(e.target.checked)}
                  className="rounded border-border mt-0.5 text-accent focus:ring-accent"
                />
                <div>
                  <span className="text-xs font-medium text-foreground block">Allow duplicate downloads</span>
                  <span className="text-[11px] text-muted">Queue even if URL already exists in library</span>
                </div>
              </label>
            </div>

            <hr className="border-border/60" />

            <div className="space-y-2.5">
              <div className="flex items-center justify-between gap-2">
                <span className="flex items-center gap-1.5 text-xs font-semibold text-foreground">
                  <Sparkles className="w-3.5 h-3.5 text-accent" />
                  Post-Download Generation
                </span>
                <span className="text-[10px] text-muted">Persistent</span>
              </div>

              <div className="space-y-2">
                <label className="flex items-center gap-2 text-xs text-foreground cursor-pointer">
                  <input type="checkbox" checked={genThumbnails} onChange={(e) => setGenThumbnails(e.target.checked)} className="rounded border-border text-accent focus:ring-accent" />
                  Generate covers &amp; thumbnails
                </label>
                <label className="flex items-center gap-2 text-xs text-foreground cursor-pointer">
                  <input type="checkbox" checked={genPreviews} onChange={(e) => setGenPreviews(e.target.checked)} className="rounded border-border text-accent focus:ring-accent" />
                  Generate video previews
                </label>
                <label className="flex items-center gap-2 text-xs text-foreground cursor-pointer">
                  <input type="checkbox" checked={genSprites} onChange={(e) => setGenSprites(e.target.checked)} className="rounded border-border text-accent focus:ring-accent" />
                  Generate scrub sprites
                </label>
                <label className="flex items-center gap-2 text-xs text-foreground cursor-pointer">
                  <input type="checkbox" checked={genPhashes} onChange={(e) => setGenPhashes(e.target.checked)} className="rounded border-border text-accent focus:ring-accent" />
                  Compute perceptual hashes
                </label>
                <label className="flex items-center gap-2 text-xs text-foreground cursor-pointer">
                  <input type="checkbox" checked={genMd5} onChange={(e) => setGenMd5(e.target.checked)} className="rounded border-border text-accent focus:ring-accent" />
                  Compute MD5 checksums
                </label>
              </div>

              <div className="pt-1 flex flex-col gap-1.5">
                <button
                  type="button"
                  disabled={isApplyingGenerate}
                  onClick={() => void onApplyGenerateOptions()}
                  className="w-full inline-flex items-center justify-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg border border-accent/40 bg-accent/10 hover:bg-accent/20 text-accent transition-colors cursor-pointer disabled:opacity-50"
                >
                  {isApplyingGenerate ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <CheckCircle2 className="w-3.5 h-3.5" />}
                  {isApplyingGenerate ? "Applying..." : "Apply to Active Queue"}
                </button>
                {generateFeedback && (
                  <span className="text-[11px] text-emerald-400">{generateFeedback}</span>
                )}
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* Staged URL Preflight Inspection Table (paginated & filterable) */}
      {items.length > 0 && (
        <div className="rounded-xl border border-border bg-card overflow-hidden">
          <div className="p-4 border-b border-border space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h3 id="download-staging-heading" className="text-sm font-semibold text-foreground flex items-center gap-2">
                <Film className="w-4 h-4 text-accent" />
                Staged URLs ({items.length})
              </h3>
              <div className="flex flex-wrap items-center gap-2">
                <button
                  type="button"
                  disabled={isSavingForLater}
                  onClick={() => void onSaveItemsForLater(items, true)}
                  className="inline-flex items-center gap-1.5 text-xs px-2.5 py-1 rounded-md border border-border bg-surface hover:bg-card text-foreground transition-colors cursor-pointer disabled:opacity-50"
                >
                  <BookmarkPlus className="w-3.5 h-3.5 text-accent" />
                  Save All for Later
                </button>
                {unsupportedCount > 0 && (
                  <>
                    <button
                      type="button"
                      disabled={isSavingForLater}
                      onClick={() =>
                        void onSaveItemsForLater(
                          items.filter((i) => i.status === "unsupported" || i.status === "error"),
                          true
                        )
                      }
                      className="inline-flex items-center gap-1.5 text-xs px-2.5 py-1 rounded-md border border-amber-500/30 bg-amber-500/10 text-amber-300 hover:bg-amber-500/20 transition-colors cursor-pointer disabled:opacity-50"
                    >
                      <BookmarkPlus className="w-3.5 h-3.5" />
                      Save Unsupported ({unsupportedCount})
                    </button>
                    <button
                      type="button"
                      onClick={removeUnsupported}
                      className="text-xs px-2.5 py-1 rounded-md border border-border bg-surface text-muted hover:text-foreground transition-colors cursor-pointer"
                    >
                      Remove Unsupported ({unsupportedCount})
                    </button>
                  </>
                )}
                {duplicateCount > 0 && (
                  <button
                    type="button"
                    onClick={removeDuplicates}
                    className="text-xs px-2.5 py-1 rounded-md border border-border bg-surface text-muted hover:text-foreground transition-colors cursor-pointer"
                  >
                    Remove Duplicates ({duplicateCount})
                  </button>
                )}
                <button
                  type="button"
                  onClick={clearStagedItems}
                  disabled={isInspecting || isSubmitting}
                  className="text-xs px-2.5 py-1 rounded-md border border-border bg-surface text-muted hover:text-red-400 transition-colors cursor-pointer disabled:opacity-50"
                >
                  Clear Staged
                </button>
              </div>
            </div>

            {/* Filter & Search bar when staged list grows */}
            {items.length > 5 && (
              <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
                <div className="flex flex-wrap items-center gap-1.5 text-xs">
                  {(
                    [
                      { id: "all", label: `All (${items.length})` },
                      { id: "matched", label: "Matched" },
                      ...(companionCount > 0 ? [{ id: "companion", label: `x-archive (${companionCount})` }] : []),
                      ...(unsupportedCount > 0 ? [{ id: "unsupported", label: `Unsupported (${unsupportedCount})` }] : []),
                      ...(duplicateCount > 0 ? [{ id: "duplicate", label: `In Library (${duplicateCount})` }] : []),
                    ] as Array<{ id: StageFilter; label: string }>
                  ).map((chip) => (
                    <button
                      key={chip.id}
                      type="button"
                      onClick={() => {
                        setStageFilter(chip.id);
                        setStagePage(1);
                      }}
                      className={`px-2.5 py-1 rounded-full border text-xs font-medium cursor-pointer transition-colors ${
                        stageFilter === chip.id
                          ? "border-accent bg-accent/15 text-accent"
                          : "border-border bg-surface text-muted hover:text-foreground"
                      }`}
                    >
                      {chip.label}
                    </button>
                  ))}
                </div>
                <div className="relative min-w-[200px]">
                  <Search className="w-3.5 h-3.5 text-muted absolute left-2.5 top-1/2 -translate-y-1/2" />
                  <input
                    type="text"
                    value={stageQuery}
                    onChange={(e) => {
                      setStageQuery(e.target.value);
                      setStagePage(1);
                    }}
                    placeholder="Filter staged URLs..."
                    className="w-full pl-8 pr-2.5 py-1 rounded-md border border-border bg-background text-xs text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
                  />
                </div>
              </div>
            )}
            {/* Bulk Action Bar for Selected Staged URLs */}
            {selectedUrls.size > 0 && (
              <div className="flex flex-wrap items-center justify-between gap-2 pt-2 border-t border-border/60 text-xs">
                <div className="flex items-center gap-2">
                  <span className="font-semibold text-foreground">{selectedUrls.size} selected</span>
                  {filteredItems.length > pagedItems.length && selectedUrls.size < filteredItems.length && (
                    <button
                      type="button"
                      onClick={() => setSelectedUrls(new Set(filteredItems.map((i) => i.rawUrl)))}
                      className="text-accent hover:underline cursor-pointer"
                    >
                      Select all {filteredItems.length} filtered
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => setSelectedUrls(new Set())}
                    className="text-muted hover:text-foreground cursor-pointer"
                  >
                    Clear selection
                  </button>
                </div>
                <div className="flex flex-wrap items-center gap-1.5">
                  {selectedQueueableCount > 0 && (
                    <>
                      <button
                        type="button"
                        disabled={isSubmitting}
                        onClick={() => {
                          onQueueSelected(selectedItems, true);
                          setSelectedUrls(new Set());
                        }}
                        className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md bg-accent text-white hover:bg-accent-hover font-semibold transition-colors cursor-pointer disabled:opacity-50"
                      >
                        <Download className="w-3 h-3" />
                        Queue &amp; Start ({selectedQueueableCount})
                      </button>
                      <button
                        type="button"
                        disabled={isSubmitting}
                        onClick={() => {
                          onQueueSelected(selectedItems, false);
                          setSelectedUrls(new Set());
                        }}
                        className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-surface hover:bg-card text-foreground font-medium transition-colors cursor-pointer disabled:opacity-50"
                      >
                        <Plus className="w-3 h-3" />
                        Queue Paused
                      </button>
                    </>
                  )}
                  <button
                    type="button"
                    disabled={isInspecting || isSubmitting}
                    onClick={() => onInspectUrls(selectedItems)}
                    className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-surface hover:bg-card text-foreground font-medium transition-colors cursor-pointer disabled:opacity-50"
                  >
                    <RefreshCw className="w-3 h-3" />
                    Inspect Selected
                  </button>
                  <button
                    type="button"
                    disabled={isSavingForLater}
                    onClick={async () => {
                      await onSaveItemsForLater(selectedItems, true);
                      setSelectedUrls(new Set());
                    }}
                    className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-surface hover:bg-card text-foreground font-medium transition-colors cursor-pointer disabled:opacity-50"
                  >
                    <BookmarkPlus className="w-3 h-3 text-accent" />
                    Save for Later
                  </button>
                  <button
                    type="button"
                    disabled={isSubmitting}
                    onClick={() => {
                      removeItems(selectedItems.map((i) => i.rawUrl));
                      setSelectedUrls(new Set());
                    }}
                    className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-red-500/25 bg-red-500/10 hover:bg-red-500/20 text-red-400 font-medium transition-colors cursor-pointer disabled:opacity-50"
                  >
                    <Trash2 className="w-3 h-3" />
                    Remove ({selectedItems.length})
                  </button>
                </div>
              </div>
            )}
          </div>

          <div
            tabIndex={0}
            role="region"
            aria-labelledby="download-staging-heading"
            className="overflow-x-auto"
          >
            <table className="w-full text-left text-xs border-separate border-spacing-0">
              <thead className="bg-surface text-muted uppercase text-[10px] tracking-wider border-b border-border">
                <tr>
                  <th scope="col" className="py-2.5 px-3 border-b border-border w-8">
                    <input
                      type="checkbox"
                      checked={allPageSelected}
                      onChange={toggleSelectAllPage}
                      aria-label="Select all staged URLs on page"
                      className="rounded border-border text-accent focus:ring-accent cursor-pointer"
                    />
                  </th>
                  <th scope="col" className="py-2.5 px-3 border-b border-border">Status</th>
                  <th scope="col" className="py-2.5 px-3 border-b border-border">URL / Label</th>
                  <th scope="col" className="py-2.5 px-3 border-b border-border">Route / Downloader</th>
                  <th scope="col" className="py-2.5 px-3 border-b border-border">Entity</th>
                  <th scope="col" className="py-2.5 px-3 border-b border-border">Quality</th>
                  <th scope="col" className="py-2.5 px-3 text-right border-b border-border">Actions</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-border">
                {pagedItems.map((item) => {
                  const isCompanion =
                    item.companionTarget === "x-archive" ||
                    item.downloaderId === "karinauts.downloaders.xcom.video" ||
                    isXStatusUrl(item.rawUrl);
                  const isSelected = selectedUrls.has(item.rawUrl);
                  return (
                    <tr
                      key={item.id}
                      className={`hover:bg-surface/30 transition-colors ${isSelected ? "bg-accent/5" : ""}`}
                    >
                      <td className="py-2.5 px-3 whitespace-nowrap">
                        <input
                          type="checkbox"
                          checked={isSelected}
                          onChange={() => toggleSelectOne(item.rawUrl)}
                          aria-label={`Select ${item.label || item.rawUrl}`}
                          className="rounded border-border text-accent focus:ring-accent cursor-pointer"
                        />
                      </td>
                      <td className="py-2.5 px-3 whitespace-nowrap">
                        {item.status === "inspecting" ? (
                          <Loader2 className="w-4 h-4 animate-spin text-accent" />
                        ) : item.status === "matched" ? (
                          <div className="flex items-center gap-1.5">
                            <CheckCircle2 className="w-4 h-4 text-green-500" />
                            {item.isDuplicate && (
                              <span
                                className="inline-flex items-center gap-1 text-[10px] px-1.5 py-0.5 rounded bg-amber-500/15 text-amber-400 border border-amber-500/30"
                                title={item.duplicateReason || "URL already downloaded in library"}
                              >
                                <CopyCheck className="w-3 h-3" />
                                In Library
                              </span>
                            )}
                          </div>
                        ) : item.status === "unsupported" ? (
                          <span title={item.statusMessage}>
                            <AlertTriangle className="w-4 h-4 text-amber-500" />
                          </span>
                        ) : item.status === "error" ? (
                          <span title={item.statusMessage}>
                            <AlertCircle className="w-4 h-4 text-red-500" />
                          </span>
                        ) : (
                          <span className="w-2 h-2 rounded-full bg-muted block" />
                        )}
                      </td>

                      <td className="py-2.5 px-3 max-w-sm truncate">
                        <div className="flex items-center gap-1.5">
                          <span className="font-mono text-[11px] text-foreground truncate" title={item.rawUrl}>
                            {item.label || item.rawUrl}
                          </span>
                          <a
                            href={item.rawUrl}
                            target="_blank"
                            rel="noreferrer"
                            className="text-muted hover:text-accent flex-shrink-0"
                          >
                            <ExternalLink className="w-3 h-3" />
                          </a>
                        </div>
                        {item.label && (
                          <span className="font-mono text-[10px] text-muted truncate block" title={item.rawUrl}>
                            {item.rawUrl}
                          </span>
                        )}
                      </td>

                      <td className="py-2.5 px-3 whitespace-nowrap">
                        {isCompanion ? (
                          <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full bg-indigo-500/15 text-indigo-300 border border-indigo-500/30 font-medium text-[11px]">
                            <Send className="w-3 h-3" />
                            x-archive companion
                          </span>
                        ) : (
                          <span className="text-muted">
                            {item.downloaderName || (item.status === "matched" ? "Matched" : "—")}
                          </span>
                        )}
                      </td>

                      <td className="py-2.5 px-3 whitespace-nowrap">
                        {isCompanion ? (
                          <span className="text-muted text-[11px]">Companion</span>
                        ) : (
                          <select
                            value={item.targetEntity}
                            onChange={(e) => {
                              const val = e.target.value as ParsedUrlItem["targetEntity"];
                              setItems((prev) =>
                                prev.map((i) =>
                                  i.rawUrl === item.rawUrl
                                    ? { ...i, targetEntity: val, manualEntityOverride: true }
                                    : i
                                )
                              );
                            }}
                            className="rounded border border-border bg-background px-2 py-1 text-xs text-foreground focus:outline-none"
                          >
                            <option value="Video">Video</option>
                            <option value="Gallery">Gallery</option>
                            <option value="Image">Image</option>
                            <option value="Audio">Audio</option>
                          </select>
                        )}
                      </td>

                      <td className="py-2.5 px-3 whitespace-nowrap">
                        {isCompanion ? (
                          <span className="text-muted text-[11px]">Managed by x-archive</span>
                        ) : item.qualityOptions && item.qualityOptions.length > 0 ? (
                          <select
                            value={item.selectedQualityId ?? ""}
                            onChange={(e) => {
                              const val = e.target.value;
                              setItems((prev) =>
                                prev.map((i) =>
                                  i.rawUrl === item.rawUrl ? { ...i, selectedQualityId: val } : i
                                )
                              );
                            }}
                            className="rounded border border-border bg-background px-2 py-1 text-xs text-foreground focus:outline-none"
                          >
                            <option value="">Auto (Max Height)</option>
                            {item.qualityOptions.map((q) => (
                              <option key={q.id} value={q.id}>
                                {q.label}
                              </option>
                            ))}
                          </select>
                        ) : (
                          <span className="text-muted text-[11px]">Auto (Max Height)</span>
                        )}
                      </td>

                      <td className="py-2.5 px-3 text-right whitespace-nowrap">
                        <div className="inline-flex items-center gap-1">
                          <button
                            type="button"
                            disabled={isInspecting || isSubmitting}
                            onClick={() => onInspectUrls([item])}
                            className="text-muted hover:text-accent transition-colors p-1 cursor-pointer disabled:opacity-40"
                            title="Retry / refresh inspection for this URL"
                            aria-label={`Inspect ${item.label || item.rawUrl}`}
                          >
                            <RefreshCw className="w-3.5 h-3.5" />
                          </button>
                          <button
                            type="button"
                            disabled={isSavingForLater}
                            onClick={() => void onSaveItemsForLater([item], true)}
                            className="text-muted hover:text-accent transition-colors p-1 cursor-pointer disabled:opacity-40"
                            title="Move to Save for Later"
                            aria-label={`Save ${item.label || item.rawUrl} for later`}
                          >
                            <BookmarkPlus className="w-3.5 h-3.5" />
                          </button>
                          <button
                            type="button"
                            onClick={() => removeItem(item.rawUrl)}
                            className="text-muted hover:text-red-500 transition-colors p-1 cursor-pointer"
                            title="Remove from staged list"
                            aria-label={`Remove ${item.label || item.rawUrl} from staged list`}
                          >
                            <Trash2 className="w-3.5 h-3.5" />
                          </button>
                        </div>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>

          <PaginationBar
            page={stagePage}
            totalPages={totalPages}
            totalItems={filteredItems.length}
            pageSize={stagePageSize}
            onPageChange={setStagePage}
            onPageSizeChange={(sz) => {
              setStagePageSize(sz);
              setStagePage(1);
            }}
          />
        </div>
      )}
    </div>
  );
}
