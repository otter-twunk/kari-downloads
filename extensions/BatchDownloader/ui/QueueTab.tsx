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
} from "@cove/runtime/lucide-react";
import {
  type PersistentQueueItem,
  type PersistentQueueState,
  type WorkspaceTab,
  PaginationBar,
} from "./types";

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
  onClearQueue: (onlyFinished: boolean) => void;
  onSaveQueueItemForLater: (item: PersistentQueueItem) => Promise<void>;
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
  onClearQueue,
  onSaveQueueItemForLater,
  isSavingForLater,
  onJumpToTab,
}: QueueTabProps) {
  const [filter, setFilter] = useState<QueueFilter>("all");
  const [query, setQuery] = useState("");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);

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
      </div>

      {/* Full-Height Paginated Queue Table */}
      <div tabIndex={0} role="region" aria-labelledby="persistent-download-queue-heading" className="overflow-x-auto">
        <table className="w-full text-left text-xs border-separate border-spacing-0">
          <thead className="bg-surface text-muted uppercase text-[10px] tracking-wider border-b border-border">
            <tr>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Status</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Item / URL</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Route / Downloader</th>
              <th scope="col" className="py-2.5 px-3 border-b border-border">Entity</th>
              <th scope="col" className="py-2.5 px-3 text-right border-b border-border">Controls</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-border">
            {pagedItems.map((qItem) => {
              const isForwarded = qItem.stage === "ForwardedToCompanion";
              return (
                <tr key={qItem.id} className="hover:bg-surface/30 transition-colors">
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
                    <div className="inline-flex items-center gap-1.5">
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
                <td colSpan={5} className="py-8 text-center text-muted">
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
