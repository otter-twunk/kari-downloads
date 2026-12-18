import React from "@cove/runtime/react";
import { ChevronLeft, ChevronRight } from "@cove/runtime/lucide-react";

export type DownloadEntityType = "auto" | "Video" | "Gallery" | "Image" | "Audio";
export type SavedEntityType = "Video" | "Gallery" | "Image" | "Audio" | "Link";
export type SavedStatus = "Saved" | "Queued" | "Forwarded" | "Downloaded" | "Archived";
export type ItemPriority = "Low" | "Normal" | "High";
export type WorkspaceTab = "stage" | "queue" | "saved";

export interface ParsedUrlItem {
  id: string;
  rawUrl: string;
  normalizedUrl: string;
  sourceUrl?: string;
  label?: string;
  downloaderId?: string;
  downloaderName?: string;
  companionTarget?: string | null;
  detectedEntity?: string;
  targetEntity: "Video" | "Gallery" | "Image" | "Audio";
  manualEntityOverride?: boolean;
  qualityOptions?: Array<{ id: string; label: string }>;
  selectedQualityId?: string;
  status: "pending" | "inspecting" | "matched" | "unsupported" | "error";
  statusMessage?: string;
  isDuplicate?: boolean;
  duplicateReason?: string;
}

export interface PersistentQueueItem {
  id: string;
  url: string;
  rawUrl: string;
  sourceUrl?: string;
  label: string;
  downloaderId: string;
  downloaderName?: string;
  entity: "Video" | "Gallery" | "Image" | "Audio";
  entityId?: number | null;
  qualityId?: string | null;
  status: "Pending" | "Running" | "Completed" | "Skipped" | "Failed";
  stage?: "Pending" | "WaitingForAccess" | "Downloading" | "Completed" | "ForwardedToCompanion" | "Failed" | "Skipped";
  accessCode?: string | null;
  retryAt?: string | null;
  progress: number;
  statusMessage?: string;
  importedEntityId?: number | null;
  addedAt: string;
  completedAt?: string | null;
}

export interface PersistentQueueState {
  runnerStatus: "Idle" | "Running" | "Paused" | "WaitingForAccess";
  finishAfterCurrent: boolean;
  activeJobId?: string | null;
  totalCount: number;
  pendingCount: number;
  runningCount: number;
  completedCount: number;
  skippedCount: number;
  failedCount: number;
  items: PersistentQueueItem[];
  updatedAt?: string;
}

export interface SiteSessionStatusV2 {
  siteKey: string;
  sessionId: string;
  revision: number;
  capturedAt: string;
  retainUntil: string;
  usableUnpartitionedCookieCount: number;
  browserOnlyCookieCount: number;
  cookieNames: string[];
  verificationState: "UNVERIFIED" | "VALIDATED" | "REQUIRES_USER";
  lastValidatedAt?: string | null;
  nextCookieExpiry?: string | null;
  barrierState: string;
  barrierMessage?: string | null;
  barrierRetryAt?: string | null;
  canProbe: boolean;
  requiresUserAction: boolean;
  storeState: string;
}

export interface SavedLinkItem {
  id: string;
  url: string;
  rawUrl: string;
  domain: string;
  title: string;
  description?: string | null;
  notes?: string | null;
  sourceSite?: string | null;
  thumbnailUrl?: string | null;
  entityType: SavedEntityType;
  tags: string[];
  priority: ItemPriority;
  studioId?: number | null;
  groupId?: number | null;
  tagIds?: number[] | null;
  performerIds?: number[] | null;
  qualityId?: string | null;
  downloaderSupport: "Supported" | "Unsupported" | "Unknown";
  matchedDownloaderId?: string | null;
  matchedDownloaderName?: string | null;
  companionTarget?: string | null;
  companionBatchId?: string | null;
  scraperSupport: "Supported" | "Unsupported" | "Unknown";
  matchedScraperId?: string | null;
  matchedScraperName?: string | null;
  metadataFetchStatus: "Fetched" | "Skipped" | "Blocked" | "Failed";
  lastCheckedAt?: string | null;
  status: SavedStatus;
  downloadCount: number;
  importedEntityId?: number | null;
  lastQueueItemId?: string | null;
  sourceOrigin: string;
  addedAt: string;
  updatedAt: string;
  lastQueuedAt?: string | null;
  forwardedAt?: string | null;
  downloadedAt?: string | null;
}

export interface SavedLinksSummaryCounts {
  total: number;
  active: number;
  saved: number;
  queued: number;
  forwarded: number;
  downloaded: number;
  archived: number;
  supported: number;
  unsupported: number;
  companion: number;
  hasScraper: number;
}

export interface SavedLinksFacetCount {
  key: string;
  count: number;
}

export interface SavedLinksPage {
  items: SavedLinkItem[];
  totalCount: number;
  filteredCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
  counts: SavedLinksSummaryCounts;
  domains: SavedLinksFacetCount[];
  tags: SavedLinksFacetCount[];
}

const X_STATUS_REGEX =
  /^https?:\/\/(?:(?:www|m|mobile)\.)?(?:x\.com|twitter\.com|fxtwitter\.com|vxtwitter\.com|fixupx\.com|fixvx\.com)\/(?:[A-Za-z0-9_]{1,32}|i\/web)\/status\/\d+/i;

export function isXStatusUrl(url?: string | null): boolean {
  return Boolean(url && X_STATUS_REGEX.test(url.trim()));
}

export function formatShortDate(iso?: string | null): string {
  if (!iso) return "—";
  try {
    const d = new Date(iso);
    return d.toLocaleDateString(undefined, { month: "short", day: "numeric" });
  } catch {
    return "—";
  }
}

export function PaginationBar({
  page,
  totalPages,
  totalItems,
  pageSize,
  onPageChange,
  onPageSizeChange,
}: {
  page: number;
  totalPages: number;
  totalItems: number;
  pageSize: number;
  onPageChange: (nextPage: number) => void;
  onPageSizeChange: (nextSize: number) => void;
}) {
  if (totalItems === 0) return null;
  const start = (page - 1) * pageSize + 1;
  const end = Math.min(totalItems, page * pageSize);

  return (
    <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-2.5 border-t border-border bg-surface/40 text-xs text-muted">
      <div className="flex items-center gap-3">
        <span>
          Showing <strong className="text-foreground">{start}–{end}</strong> of{" "}
          <strong className="text-foreground">{totalItems}</strong>
        </span>
        <label className="inline-flex items-center gap-1.5">
          <span>Per page:</span>
          <select
            value={pageSize}
            onChange={(e) => onPageSizeChange(Number(e.target.value))}
            className="rounded border border-border bg-background px-1.5 py-0.5 text-xs text-foreground focus:outline-none"
          >
            <option value={25}>25</option>
            <option value={50}>50</option>
            <option value={100}>100</option>
          </select>
        </label>
      </div>

      <div className="inline-flex items-center gap-1.5">
        <button
          type="button"
          disabled={page <= 1}
          onClick={() => onPageChange(page - 1)}
          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-border bg-card hover:bg-surface text-foreground disabled:opacity-40 cursor-pointer disabled:cursor-default"
        >
          <ChevronLeft className="w-3.5 h-3.5" />
          Prev
        </button>
        <span className="px-2 text-foreground font-medium">
          Page {page} / {Math.max(1, totalPages)}
        </span>
        <button
          type="button"
          disabled={page >= totalPages}
          onClick={() => onPageChange(page + 1)}
          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-border bg-card hover:bg-surface text-foreground disabled:opacity-40 cursor-pointer disabled:cursor-default"
        >
          Next
          <ChevronRight className="w-3.5 h-3.5" />
        </button>
      </div>
    </div>
  );
}
