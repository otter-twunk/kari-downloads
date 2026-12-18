import React, { useMemo, useState, useEffect } from "@cove/runtime/react";
import {
  CheckCircle2,
  AlertCircle,
  Loader2,
  Trash2,
  ExternalLink,
  RefreshCw,
  Play,
  Pause,
  SkipForward,
  Flag,
  Search,
  BookmarkPlus,
  Send,
  Layers,
  GripVertical,
  ArrowUp,
  ArrowDown,
  ChevronsUp,
  ChevronsDown,
} from "@cove/runtime/lucide-react";
import {
  type PersistentQueueItem,
  type PersistentQueueState,
  type WorkspaceTab,
  PaginationBar,
} from "./types";

export type QueueReorderAction =
  | "move-top"
  | "move-bottom"
  | "move-up"
  | "move-down"
  | "move-before"
  | "move-after";

interface QueueTabProps {
  queueState: PersistentQueueState;
  onPauseQueue: () => void;
  onResumeQueue: () => void;
  onToggleFinishAfterCurrent: () => void;
  onSkipCurrent: () => void;
  onSkipItem: (id: string) => void;
  onRetryItem: (id: string) => void;
  onRetryAllFailed: () => void;
  onRemoveQueueItem: (id: string) => void;
  onBulkSkipItems: (ids: string[]) => Promise<void>;
  onBulkRetryItems: (ids: string[]) => Promise<void>;
  onBulkRemoveItems: (ids: string[]) => Promise<void>;
  onReorderItems: (ids: string[], action: QueueReorderAction, targetItemId?: string) => Promise<void>;
  onClearQueue: (onlyFinished: boolean) => void;
  onSaveQueueItemForLater: (item: PersistentQueueItem) => Promise<void>;
  onSaveQueueItemsForLater: (items: PersistentQueueItem[]) => Promise<void>;
  isSavingForLater: boolean;
  onJumpToTab: (tab: WorkspaceTab) => void;
}

type QueueFilter = "all" | "active" | "forwarded" | "completed" | "failed";

export function QueueTab({
  queueState,
  onPauseQueue,
  onResumeQueue,
  onToggleFinishAfterCurrent,
  onSkipCurrent,
  onSkipItem,
  onRetryItem,
  onRetryAllFailed,
  onRemoveQueueItem,
  onBulkSkipItems,
  onBulkRetryItems,
  onBulkRemoveItems,
  onReorderItems,
  onClearQueue,
  onSaveQueueItemForLater,
  onSaveQueueItemsForLater,
  isSavingForLater,
  onJumpToTab,
}: QueueTabProps) {
  const [filter, setFilter] = useState<QueueFilter>("all");
  const [query, setQuery] = useState("");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [isBulkWorking, setIsBulkWorking] = useState(false);
  const [draggingIds, setDraggingIds] = useState<string[]>([]);
  const [dropTarget, setDropTarget] = useState<{ id: string; position: "before" | "after" } | null>(null);

  // Prune selections when queue items are removed
  useEffect(() => {
    const valid = new Set(queueState.items.map((i) => i.id));
    setSelectedIds((prev) => {
      if (prev.size === 0) return prev;
      let changed = false;
      const next = new Set<string>();
      for (const id of prev) {
        if (valid.has(id)) next.add(id);
        else changed = true;
      }
      return changed ? next : prev;
    });
  }, [queueState.items]);

  const processedQueueCount =
    queueState.completedCount + queueState.skippedCount + queueState.failedCount;
  const overallQueuePercent =
    queueState.totalCount > 0
      ? Math.round((processedQueueCount / queueState.totalCount) * 100)
      : 0;
  const isQueueRunning = queueState.runnerStatus === "Running";
  const isQueuePaused = queueState.runnerStatus === "Paused";
  const isQueueWaiting = queueState.runnerStatus === "WaitingForAccess";

  const forwardedCount = useMemo(
    () => queueState.items.filter((i) => i.stage === "ForwardedToCompanion").length,
    [queueState.items]
  );

  const filteredItems = useMemo(() => {
    const needle = query.trim().toLowerCase();
    return queueState.items.filter((qItem) => {
      const isForwarded = qItem.stage === "ForwardedToCompanion";
      if (filter === "active" && qItem.status !== "Pending" && qItem.status !== "Running") return false;
      if (filter === "forwarded" && !isForwarded) return false;
      if (filter === "completed" && (qItem.status !== "Completed" || isForwarded)) return false;
      if (filter === "failed" && qItem.status !== "Failed" && qItem.status !== "Skipped") return false;
      if (needle) {
        const hay = `${qItem.label} ${qItem.url} ${qItem.downloaderName ?? ""} ${qItem.statusMessage ?? ""}`.toLowerCase();
        if (!hay.includes(needle)) return false;
      }
      return true;
    });
  }, [queueState.items, filter, query]);

  const totalPages = Math.max(1, Math.ceil(filteredItems.length / pageSize));
  useEffect(() => {
    if (page > totalPages) setPage(totalPages);
  }, [page, totalPages]);

  const pagedItems = useMemo(() => {
    const start = (page - 1) * pageSize;
    return filteredItems.slice(start, start + pageSize);
  }, [filteredItems, page, pageSize]);

  const allPageSelected =
    pagedItems.length > 0 && pagedItems.every((i) => selectedIds.has(i.id));

  const selectedItems = useMemo(
    () => queueState.items.filter((i) => selectedIds.has(i.id)),
    [queueState.items, selectedIds]
  );

  const selectedRetryableIds = useMemo(
    () => selectedItems.filter((i) => i.status === "Failed" || i.status === "Skipped").map((i) => i.id),
    [selectedItems]
  );

  const selectedSkippableIds = useMemo(
    () => selectedItems.filter((i) => i.status === "Pending" || i.status === "Running").map((i) => i.id),
    [selectedItems]
  );

  const toggleSelectAllPage = () => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (allPageSelected) {
        for (const item of pagedItems) next.delete(item.id);
      } else {
        for (const item of pagedItems) next.add(item.id);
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

  const runBulk = async (action: () => Promise<void>, clearAfter = true) => {
    setIsBulkWorking(true);
    try {
      await action();
      if (clearAfter) setSelectedIds(new Set());
    } finally {
      setIsBulkWorking(false);
    }
  };

  const handleRowDragStart = (e: React.DragEvent<HTMLTableRowElement>, rowId: string) => {
    const movingIds = selectedIds.has(rowId)
      ? queueState.items.filter((i) => selectedIds.has(i.id)).map((i) => i.id)
      : [rowId];
    setDraggingIds(movingIds);
    e.dataTransfer.effectAllowed = "move";
    e.dataTransfer.setData("text/plain", movingIds.join(","));
  };

  const handleRowDragOver = (e: React.DragEvent<HTMLTableRowElement>, targetId: string) => {
    if (draggingIds.length === 0 || draggingIds.includes(targetId)) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = "move";
    const rect = e.currentTarget.getBoundingClientRect();
    const position: "before" | "after" = e.clientY < rect.top + rect.height / 2 ? "before" : "after";
    setDropTarget((prev) =>
      prev && prev.id === targetId && prev.position === position ? prev : { id: targetId, position }
    );
  };

  const handleRowDrop = (e: React.DragEvent<HTMLTableRowElement>, targetId: string) => {
    e.preventDefault();
    if (draggingIds.length === 0 || draggingIds.includes(targetId)) {
      setDraggingIds([]);
      setDropTarget(null);
      return;
    }
    const action: QueueReorderAction =
      dropTarget?.id === targetId && dropTarget.position === "after" ? "move-after" : "move-before";
    const idsToMove = [...draggingIds];
    setDraggingIds([]);
    setDropTarget(null);
    void runBulk(() => onReorderItems(idsToMove, action, targetId), false);
  };

  const handleRowDragEnd = () => {
    setDraggingIds([]);
    setDropTarget(null);
  };

  if (queueState.totalCount === 0) {
    return (
      <div className="rounded-xl border border-border bg-card p-10 text-center space-y-3">
        <Layers className="w-8 h-8 text-muted mx-auto" />
        <h2 className="text-sm font-semibold text-foreground">Download queue is empty</h2>
        <p className="text-xs text-muted max-w-md mx-auto">
          Paste URLs in <strong className="text-foreground">Paste & Stage</strong> or re-add items from{" "}
          <strong className="text-foreground">Save for Later</strong> to start downloading.
        </p>
        <div className="flex items-center justify-center gap-2 pt-2">
          <button
            type="button"
            onClick={() => onJumpToTab("stage")}
            className="px-3 py-1.5 text-xs font-semibold rounded-lg bg-accent text-white hover:bg-accent-hover cursor-pointer"
          >
            Go to Paste & Stage
          </button>
          <button
            type="button"
            onClick={() => onJumpToTab("saved")}
            className="px-3 py-1.5 text-xs font-medium rounded-lg border border-border bg-surface hover:bg-card text-foreground cursor-pointer"
          >
            Open Save for Later
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className="rounded-xl border border-border bg-card overflow-hidden">
      {/* Queue Control Header */}
      <div className="p-4 border-b border-border bg-surface/40 space-y-3">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex items-center gap-2.5">
            {isQueueRunning ? (
              <Loader2 className="w-5 h-5 animate-spin text-accent" />
            ) : isQueuePaused || isQueueWaiting ? (
              <Pause className="w-5 h-5 text-amber-400" />
            ) : (
              <CheckCircle2 className="w-5 h-5 text-emerald-400" />
            )}
            <div>
              <div className="flex items-center gap-2 flex-wrap">
                <h2 id="persistent-download-queue-heading" className="text-sm font-bold text-foreground">
                  Persistent Download Queue
                </h2>
                <span className="text-xs px-2 py-0.5 rounded-full bg-accent/15 text-accent border border-accent/25 font-semibold">
                  {processedQueueCount}/{queueState.totalCount} ({overallQueuePercent}%)
                </span>
                {isQueuePaused && (
                  <span className="text-xs px-2 py-0.5 rounded-full bg-amber-500/15 text-amber-400 border border-amber-500/30 font-semibold">
                    Paused
                  </span>
                )}
                {isQueueWaiting && (
                  <span className="text-xs px-2 py-0.5 rounded-full bg-amber-500/15 text-amber-400 border border-amber-500/30 font-semibold">
                    Waiting for Site Cooldown / Access
                  </span>
                )}
                {isQueueRunning && queueState.finishAfterCurrent && (
                  <span className="text-xs px-2 py-0.5 rounded-full bg-amber-500/15 text-amber-400 border border-amber-500/30 font-semibold">
                    Finishing after current job...
                  </span>
                )}
              </div>
              <p className="text-xs text-muted">
                {isQueueRunning
                  ? queueState.finishAfterCurrent
                    ? "Completing active download, then pausing automatically"
                    : `${queueState.runningCount} downloading • ${queueState.pendingCount} pending in queue`
                  : isQueueWaiting
                  ? `Waiting for site cooldown / access barrier (${queueState.pendingCount} pending — will auto-resume when ready)`
                  : isQueuePaused
                  ? `Queue paused with ${queueState.pendingCount} pending item(s)`
                  : queueState.pendingCount > 0
                  ? `${queueState.pendingCount} pending item(s) ready to start`
                  : "All queued items processed"}
              </p>
            </div>
          </div>

          {/* Queue Action Controls */}
          <div className="flex flex-wrap items-center gap-2">
            {isQueueRunning ? (
              <>
                <button
                  type="button"
                  onClick={onPauseQueue}
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg border border-amber-500/30 bg-amber-500/15 text-amber-400 hover:bg-amber-500/25 transition-colors cursor-pointer"
                >
                  <Pause className="w-3.5 h-3.5" />
                  Pause
                </button>
                <button
                  type="button"
                  onClick={onSkipCurrent}
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg border border-border bg-card hover:bg-surface text-foreground transition-colors cursor-pointer"
                >
                  <SkipForward className="w-3.5 h-3.5" />
                  Skip Current
                </button>
                <button
                  type="button"
                  onClick={onToggleFinishAfterCurrent}
                  className={`inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg border transition-colors cursor-pointer ${
                    queueState.finishAfterCurrent
                      ? "border-amber-500 bg-amber-500/20 text-amber-300"
                      : "border-border bg-card hover:bg-surface text-muted hover:text-foreground"
                  }`}
                >
                  <Flag className="w-3.5 h-3.5" />
                  {queueState.finishAfterCurrent ? "Finishing After Current ✓" : "Finish After Current"}
                </button>
              </>
            ) : (
              queueState.pendingCount > 0 && (
                <>
                  <button
                    type="button"
                    onClick={onResumeQueue}
                    className="inline-flex items-center gap-1.5 px-3.5 py-1.5 text-xs font-bold rounded-lg bg-accent hover:bg-accent-hover text-white transition-colors cursor-pointer"
                  >
                    <Play className="w-3.5 h-3.5 fill-current" />
                    {isQueuePaused
                      ? `Resume Queue (${queueState.pendingCount})`
                      : `Start Queue (${queueState.pendingCount})`}
                  </button>
                  <button
                    type="button"
                    onClick={onSkipCurrent}
                    className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold rounded-lg border border-border bg-card hover:bg-surface text-foreground transition-colors cursor-pointer"
                  >
                    <SkipForward className="w-3.5 h-3.5" />
                    Skip Next
                  </button>
                </>
              )
            )}
          </div>
        </div>

        {/* Overall Progress Bar */}
        <div className="w-full bg-border rounded-full h-2 overflow-hidden">
          <div className="bg-accent h-2 transition-all duration-300" style={{ width: `${overallQueuePercent}%` }} />
        </div>

        {/* Filter Chips + Search + Cleanup */}
        <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
          <div className="flex flex-wrap items-center gap-1.5">
            {(
              [
                { id: "all", label: `All (${queueState.totalCount})` },
                { id: "active", label: `Active / Pending (${queueState.pendingCount + queueState.runningCount})` },
                ...(forwardedCount > 0 ? [{ id: "forwarded", label: `Forwarded (${forwardedCount})` }] : []),
                { id: "completed", label: `Completed (${Math.max(0, queueState.completedCount - forwardedCount)})` },
                { id: "failed", label: `Failed / Skipped (${queueState.failedCount + queueState.skippedCount})` },
              ] as Array<{ id: QueueFilter; label: string }>
            ).map((chip) => (
              <button
                key={chip.id}
                type="button"
                onClick={() => {
                  setFilter(chip.id);
                  setPage(1);
                }}
                className={`px-2.5 py-1 rounded-full border font-medium cursor-pointer transition-colors ${
                  filter === chip.id
                    ? "border-accent bg-accent/15 text-accent"
                    : "border-border bg-card text-muted hover:text-foreground"
                }`}
              >
                {chip.label}
              </button>
            ))}
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <div className="relative min-w-[180px]">
              <Search className="w-3.5 h-3.5 text-muted absolute left-2.5 top-1/2 -translate-y-1/2" />
              <input
                type="text"
                value={query}
                onChange={(e) => {
                  setQuery(e.target.value);
                  setPage(1);
                }}
                placeholder="Filter queue..."
                className="w-full pl-8 pr-2.5 py-1 rounded-md border border-border bg-background text-xs text-foreground placeholder:text-muted focus:outline-none focus:ring-1 focus:ring-accent"
              />
            </div>

            {(queueState.failedCount > 0 || queueState.skippedCount > 0) && (
              <button
                type="button"
                onClick={onRetryAllFailed}
                className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-foreground transition-colors cursor-pointer"
              >
                <RefreshCw className="w-3 h-3" />
                Retry Failed / Skipped
              </button>
            )}
            {processedQueueCount > 0 && (
              <button
                type="button"
                onClick={() => onClearQueue(true)}
                className="px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-muted hover:text-foreground transition-colors cursor-pointer"
              >
                Clear Finished ({processedQueueCount})
              </button>
            )}
            <button
              type="button"
              onClick={() => onClearQueue(false)}
              className="px-2.5 py-1 rounded-md border border-red-500/25 bg-red-500/10 hover:bg-red-500/20 text-red-400 transition-colors cursor-pointer"
            >
              Clear All
            </button>
          </div>
        </div>

        {/* Bulk Action Bar for Selected Queue Items */}
        {selectedIds.size > 0 && (
          <div className="flex flex-wrap items-center justify-between gap-2 pt-2 border-t border-border/60 text-xs">
            <div className="flex items-center gap-2">
              <span className="font-semibold text-foreground">{selectedIds.size} selected</span>
              {filteredItems.length > pagedItems.length && selectedIds.size < filteredItems.length && (
                <button
                  type="button"
                  onClick={() => setSelectedIds(new Set(filteredItems.map((i) => i.id)))}
                  className="text-accent hover:underline cursor-pointer"
                >
                  Select all {filteredItems.length} filtered
                </button>
              )}
              <button
                type="button"
                onClick={() => setSelectedIds(new Set())}
                className="text-muted hover:text-foreground cursor-pointer"
              >
                Clear selection
              </button>
            </div>
            <div className="flex flex-wrap items-center gap-1.5">
              <div className="inline-flex items-center rounded-md border border-border bg-card overflow-hidden">
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onReorderItems(selectedItems.map((i) => i.id), "move-top"), false)}
                  className="inline-flex items-center gap-1 px-2 py-1 hover:bg-surface text-foreground transition-colors cursor-pointer disabled:opacity-50"
                  title="Move selected items to top of queue"
                >
                  <ChevronsUp className="w-3.5 h-3.5" />
                  Top
                </button>
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onReorderItems(selectedItems.map((i) => i.id), "move-up"), false)}
                  className="inline-flex items-center gap-1 px-2 py-1 border-l border-border hover:bg-surface text-foreground transition-colors cursor-pointer disabled:opacity-50"
                  title="Move selected items up"
                >
                  <ArrowUp className="w-3.5 h-3.5" />
                </button>
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onReorderItems(selectedItems.map((i) => i.id), "move-down"), false)}
                  className="inline-flex items-center gap-1 px-2 py-1 border-l border-border hover:bg-surface text-foreground transition-colors cursor-pointer disabled:opacity-50"
                  title="Move selected items down"
                >
                  <ArrowDown className="w-3.5 h-3.5" />
                </button>
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onReorderItems(selectedItems.map((i) => i.id), "move-bottom"), false)}
                  className="inline-flex items-center gap-1 px-2 py-1 border-l border-border hover:bg-surface text-foreground transition-colors cursor-pointer disabled:opacity-50"
                  title="Move selected items to bottom of queue"
                >
                  <ChevronsDown className="w-3.5 h-3.5" />
                  Bottom
                </button>
              </div>
              {selectedRetryableIds.length > 0 && (
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onBulkRetryItems(selectedRetryableIds))}
                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md bg-accent text-white hover:bg-accent-hover font-semibold transition-colors cursor-pointer disabled:opacity-50"
                >
                  <RefreshCw className="w-3 h-3" />
                  Retry Selected ({selectedRetryableIds.length})
                </button>
              )}
              {selectedSkippableIds.length > 0 && (
                <button
                  type="button"
                  disabled={isBulkWorking}
                  onClick={() => void runBulk(() => onBulkSkipItems(selectedSkippableIds))}
                  className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-foreground font-medium transition-colors cursor-pointer disabled:opacity-50"
                >
                  <SkipForward className="w-3 h-3" />
                  Skip Selected ({selectedSkippableIds.length})
                </button>
              )}
              <button
                type="button"
                disabled={isBulkWorking || isSavingForLater}
                onClick={() => void runBulk(() => onSaveQueueItemsForLater(selectedItems), false)}
                className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-border bg-card hover:bg-surface text-foreground font-medium transition-colors cursor-pointer disabled:opacity-50"
              >
                <BookmarkPlus className="w-3 h-3 text-accent" />
                Save for Later ({selectedItems.length})
              </button>
              <button
                type="button"
                disabled={isBulkWorking}
                onClick={() => void runBulk(() => onBulkRemoveItems(selectedItems.map((i) => i.id)))}
                className="inline-flex items-center gap-1 px-2.5 py-1 rounded-md border border-red-500/25 bg-red-500/10 hover:bg-red-500/20 text-red-400 font-medium transition-colors cursor-pointer disabled:opacity-50"
              >
                <Trash2 className="w-3 h-3" />
                Remove ({selectedItems.length})
              </button>
            </div>
          </div>
        )}
      </div>

      {/* Full-Height Paginated Queue Table */}
      <div tabIndex={0} role="region" aria-labelledby="persistent-download-queue-heading" className="overflow-x-auto">
        <table className="w-full text-left text-xs border-separate border-spacing-0">
          <thead className="bg-surface text-muted uppercase text-[10px] tracking-wider border-b border-border">
            <tr>
              <th scope="col" className="py-2.5 px-3 border-b border-border w-8">
                <input
                  type="checkbox"
                  checked={allPageSelected}
                  onChange={toggleSelectAllPage}
                  aria-label="Select all queue items on page"
                  className="rounded border-border text-accent focus:ring-accent cursor-pointer"
                />
              </th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Status</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Item / URL</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Route / Downloader</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Entity</th>
              <th scope="col" className="py-2.5 px-3 text-right border-b border-border">Controls</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-border">
            {pagedItems.map((qItem, rowIdx) => {
              const isForwarded = qItem.stage === "ForwardedToCompanion";
              const isSelected = selectedIds.has(qItem.id);
              const isDragging = draggingIds.includes(qItem.id);
              const isDropBefore = dropTarget?.id === qItem.id && dropTarget.position === "before";
              const isDropAfter = dropTarget?.id === qItem.id && dropTarget.position === "after";
              const globalIdx = queueState.items.findIndex((x) => x.id === qItem.id);
              return (
                <tr
                  key={qItem.id}
                  draggable={!isBulkWorking}
                  onDragStart={(e) => handleRowDragStart(e, qItem.id)}
                  onDragOver={(e) => handleRowDragOver(e, qItem.id)}
                  onDrop={(e) => handleRowDrop(e, qItem.id)}
                  onDragEnd={handleRowDragEnd}
                  className={`hover:bg-surface/30 transition-colors ${isSelected ? "bg-accent/5" : ""} ${
                    isDragging ? "opacity-50" : ""
                  } ${isDropBefore ? "shadow-[inset_0_2px_0_0_var(--accent,#6366f1)]" : ""} ${
                    isDropAfter ? "shadow-[inset_0_-2px_0_0_var(--accent,#6366f1)]" : ""
                  }`}
                >
                  <td className="py-2.5 px-3 whitespace-nowrap">
                    <div className="inline-flex items-center gap-1.5">
                      <span
                        className="text-muted/70 hover:text-foreground cursor-grab active:cursor-grabbing"
                        title={
                          isSelected && selectedIds.size > 1
                            ? `Drag to reorder ${selectedIds.size} selected items`
                            : "Drag to reorder"
                        }
                      >
                        <GripVertical className="w-3.5 h-3.5" />
                      </span>
                      <input
                        type="checkbox"
                        checked={isSelected}
                        onChange={() => toggleSelectOne(qItem.id)}
                        aria-label={`Select ${qItem.label || qItem.url}`}
                        className="rounded border-border text-accent focus:ring-accent cursor-pointer"
                      />
                    </div>
                  </td>
                  <td className="py-2.5 px-3 whitespace-nowrap">
                    {qItem.status === "Running" ? (
                      <div className="space-y-1 min-w-[110px]">
                        <span className="inline-flex items-center gap-1.5 text-accent font-semibold">
                          <Loader2 className="w-3.5 h-3.5 animate-spin" />
                          {Math.round(qItem.progress)}%
                        </span>
                        <div className="w-full bg-border rounded-full h-1.5 overflow-hidden">
                          <div
                            className="bg-accent h-1.5 transition-all duration-300"
                            style={{ width: `${Math.min(100, Math.max(0, qItem.progress))}%` }}
                          />
                        </div>
                      </div>
                    ) : isForwarded ? (
                      <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-indigo-500/15 text-indigo-300 border border-indigo-500/30 font-semibold">
                        <Send className="w-3 h-3" />
                        Forwarded
                      </span>
                    ) : qItem.status === "Completed" ? (
                      <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-emerald-500/15 text-emerald-400 border border-emerald-500/25 font-semibold">
                        <CheckCircle2 className="w-3 h-3" />
                        Completed
                      </span>
                    ) : qItem.status === "Skipped" ? (
                      <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-surface text-muted border border-border font-medium">
                        <SkipForward className="w-3 h-3" />
                        Skipped
                      </span>
                    ) : qItem.status === "Failed" ? (
                      <span
                        className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-red-500/15 text-red-400 border border-red-500/25 font-semibold"
                        title={qItem.statusMessage}
                      >
                        <AlertCircle className="w-3 h-3" />
                        Failed
                      </span>
                    ) : qItem.stage === "WaitingForAccess" ? (
                      <span
                        className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-amber-500/15 text-amber-300 border border-amber-500/30 font-semibold"
                        title={qItem.statusMessage || "Waiting for site cooldown / access"}
                      >
                        Waiting ({qItem.accessCode || "Cooldown"})
                      </span>
                    ) : (
                      <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-surface text-muted border border-border">
                        Pending
                      </span>
                    )}
                  </td>

                  <td className="py-2.5 px-3 max-w-sm truncate">
                    <div className="flex items-center gap-1.5">
                      <span className="font-medium text-foreground truncate" title={qItem.label}>
                        {qItem.label || qItem.url}
                      </span>
                      <a
                        href={qItem.url}
                        target="_blank"
                        rel="noreferrer"
                        className="text-muted hover:text-accent flex-shrink-0"
                      >
                        <ExternalLink className="w-3 h-3" />
                      </a>
                    </div>
                    {qItem.statusMessage && (
                      <span className="text-[10px] text-muted truncate block" title={qItem.statusMessage}>
                        {qItem.statusMessage}
                      </span>
                    )}
                  </td>

                  <td className="py-2.5 px-3 whitespace-nowrap text-muted">
                    {isForwarded ? "x-archive companion" : qItem.downloaderName || qItem.downloaderId}
                  </td>

                  <td className="py-2.5 px-3 whitespace-nowrap">
                    <span className="px-2 py-0.5 rounded bg-surface border border-border text-foreground text-[11px]">
                      {isForwarded ? "Companion" : qItem.entity}
                      {qItem.importedEntityId ? ` #${qItem.importedEntityId}` : ""}
                    </span>
                  </td>

                  <td className="py-2.5 px-3 text-right whitespace-nowrap">
                    <div className="inline-flex items-center gap-1">
                      <button
                        type="button"
                        disabled={isBulkWorking || globalIdx <= 0}
                        onClick={() => void runBulk(() => onReorderItems([qItem.id], "move-up"), false)}
                        className="text-muted hover:text-foreground transition-colors p-1 cursor-pointer disabled:opacity-30"
                        title="Move up in queue"
                        aria-label={`Move ${qItem.label || qItem.url} up`}
                      >
                        <ArrowUp className="w-3.5 h-3.5" />
                      </button>
                      <button
                        type="button"
                        disabled={isBulkWorking || globalIdx < 0 || globalIdx >= queueState.items.length - 1}
                        onClick={() => void runBulk(() => onReorderItems([qItem.id], "move-down"), false)}
                        className="text-muted hover:text-foreground transition-colors p-1 cursor-pointer disabled:opacity-30"
                        title="Move down in queue"
                        aria-label={`Move ${qItem.label || qItem.url} down`}
                      >
                        <ArrowDown className="w-3.5 h-3.5" />
                      </button>
                      {(qItem.status === "Pending" || qItem.status === "Running") && (
                        <button
                          type="button"
                          onClick={() => onSkipItem(qItem.id)}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-border bg-card hover:bg-surface text-muted hover:text-foreground transition-colors cursor-pointer"
                          title="Skip this download"
                        >
                          <SkipForward className="w-3 h-3" />
                          Skip
                        </button>
                      )}
                      {(qItem.status === "Failed" || qItem.status === "Skipped") && (
                        <button
                          type="button"
                          onClick={() => onRetryItem(qItem.id)}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-border bg-card hover:bg-surface text-foreground transition-colors cursor-pointer"
                          title="Retry this download"
                        >
                          <RefreshCw className="w-3 h-3" />
                          Retry
                        </button>
                      )}
                      <button
                        type="button"
                        disabled={isSavingForLater}
                        onClick={() => void onSaveQueueItemForLater(qItem)}
                        className="text-muted hover:text-accent transition-colors p-1 cursor-pointer disabled:opacity-40"
                        title="Save to Save for Later"
                        aria-label={`Save ${qItem.label || qItem.url} for later`}
                      >
                        <BookmarkPlus className="w-3.5 h-3.5" />
                      </button>
                      <button
                        type="button"
                        onClick={() => onRemoveQueueItem(qItem.id)}
                        className="text-muted hover:text-red-500 transition-colors p-1 cursor-pointer"
                        title="Remove from persistent queue"
                        aria-label={`Remove ${qItem.label || qItem.url} from queue`}
                      >
                        <Trash2 className="w-3.5 h-3.5" />
                      </button>
                    </div>
                  </td>
                </tr>
              );
            })}
            {pagedItems.length === 0 && (
              <tr>
                <td colSpan={6} className="py-8 text-center text-muted">
                  No queue items match your current filter.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>

      <PaginationBar
        page={page}
        totalPages={totalPages}
        totalItems={filteredItems.length}
        pageSize={pageSize}
        onPageChange={setPage}
        onPageSizeChange={(sz) => {
          setPageSize(sz);
          setPage(1);
        }}
      />
    </div>
  );
}
