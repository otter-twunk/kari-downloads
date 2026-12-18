import React, { useState, useMemo, useEffect, useCallback, useRef } from "@cove/runtime/react";
import { extensionFetch } from "@cove/runtime/api";
import {
  Download,
  Loader2,
  RefreshCw,
  Play,
  Pause,
  Plus,
  Layers,
  ListOrdered,
  Bookmark,
} from "@cove/runtime/lucide-react";
import {
  useDocumentTitle,
  type EntityReferenceOption,
} from "@cove/runtime/components";
import {
  type DownloadEntityType,
  type ParsedUrlItem,
  type PersistentQueueItem,
  type PersistentQueueState,
  type SiteSessionStatusV2,
  type WorkspaceTab,
  isXStatusUrl,
} from "./types";
import { StageTab } from "./StageTab";
import { QueueTab } from "./QueueTab";
import { SaveForLaterTab } from "./SaveForLaterTab";

const LOCAL_CACHE_KEY = "cove.batchDownloader.queue.v1";
const STAGING_CACHE_KEY = "cove.batchDownloader.staging.v1";

interface PersistedStagingState {
  inputText: string;
  dismissedUrls: string[];
  items: ParsedUrlItem[];
  defaultEntity: DownloadEntityType;
  autoApplyMetadata: boolean;
  allowDuplicates: boolean;
  updatedAt?: string;
}

const EMPTY_STAGING: PersistedStagingState = {
  inputText: "",
  dismissedUrls: [],
  items: [],
  defaultEntity: "auto",
  autoApplyMetadata: true,
  allowDuplicates: false,
};

function sanitizeStagedItems(rawItems: unknown): ParsedUrlItem[] {
  if (!Array.isArray(rawItems)) return [];
  return rawItems
    .filter((i): i is ParsedUrlItem => Boolean(i && typeof i === "object" && typeof (i as ParsedUrlItem).rawUrl === "string"))
    .map((i) => ({
      ...i,
      status: i.status === "inspecting" ? "pending" : i.status,
    }));
}

function loadCachedStaging(): PersistedStagingState {
  try {
    const raw = window.localStorage.getItem(STAGING_CACHE_KEY);
    if (!raw) return EMPTY_STAGING;
    const parsed = JSON.parse(raw) as Partial<PersistedStagingState>;
    if (!parsed || typeof parsed !== "object") return EMPTY_STAGING;
    return {
      inputText: typeof parsed.inputText === "string" ? parsed.inputText : "",
      dismissedUrls: Array.isArray(parsed.dismissedUrls) ? parsed.dismissedUrls.filter((u): u is string => typeof u === "string") : [],
      items: sanitizeStagedItems(parsed.items),
      defaultEntity: (parsed.defaultEntity as DownloadEntityType) || "auto",
      autoApplyMetadata: typeof parsed.autoApplyMetadata === "boolean" ? parsed.autoApplyMetadata : true,
      allowDuplicates: typeof parsed.allowDuplicates === "boolean" ? parsed.allowDuplicates : false,
      updatedAt: parsed.updatedAt,
    };
  } catch {
    return EMPTY_STAGING;
  }
}

function saveCachedStaging(state: PersistedStagingState): void {
  try {
    window.localStorage.setItem(STAGING_CACHE_KEY, JSON.stringify(state));
  } catch {
    // ignore storage errors
  }
}

const EMPTY_QUEUE: PersistentQueueState = {
  runnerStatus: "Idle",
  finishAfterCurrent: false,
  totalCount: 0,
  pendingCount: 0,
  runningCount: 0,
  completedCount: 0,
  skippedCount: 0,
  failedCount: 0,
  items: [],
};

function loadCachedQueue(): PersistentQueueState {
  try {
    const raw = window.localStorage.getItem(LOCAL_CACHE_KEY);
    if (!raw) return EMPTY_QUEUE;
    const parsed = JSON.parse(raw) as PersistentQueueState;
    if (!parsed || !Array.isArray(parsed.items)) return EMPTY_QUEUE;
    return parsed;
  } catch {
    return EMPTY_QUEUE;
  }
}

export function BatchDownloadPage() {
  useDocumentTitle("Paste & Download");

  const [activeTab, setActiveTab] = useState<WorkspaceTab>("stage");
  const [savedActiveCount, setSavedActiveCount] = useState<number>(0);
  const [savedRefreshSignal, setSavedRefreshSignal] = useState<number>(0);
  const [isSavingForLater, setIsSavingForLater] = useState<boolean>(false);

  const initialStaging = useMemo(() => loadCachedStaging(), []);
  const stagingHydratedRef = useRef(false);
  const stagingDirtyRef = useRef(false);

  // Staging state (persisted in localStorage + server staging.v1)
  const [inputText, setInputTextState] = useState(initialStaging.inputText);
  const [dismissedUrls, setDismissedUrls] = useState<Set<string>>(() => new Set(initialStaging.dismissedUrls));
  const [defaultEntity, setDefaultEntity] = useState<DownloadEntityType>(initialStaging.defaultEntity);
  const [autoApplyMetadata, setAutoApplyMetadata] = useState(initialStaging.autoApplyMetadata);
  const [allowDuplicates, setAllowDuplicates] = useState(initialStaging.allowDuplicates);
  const [showAdvancedGen, setShowAdvancedGen] = useState(false);

  const setInputText = useCallback((next: string) => {
    stagingDirtyRef.current = true;
    setInputTextState(next);
  }, []);

  // Metadata Tagging State
  const [selectedTags, setSelectedTags] = useState<EntityReferenceOption[]>([]);
  const [selectedStudioId, setSelectedStudioId] = useState<number | null>(null);
  const [selectedGroupId, setSelectedGroupId] = useState<number | null>(null);
  const [selectedPerformers, setSelectedPerformers] = useState<EntityReferenceOption[]>([]);

  // Generation options
  const [genThumbnails, setGenThumbnails] = useState(true);
  const [genPreviews, setGenPreviews] = useState(false);
  const [genSprites, setGenSprites] = useState(false);
  const [genPhashes, setGenPhashes] = useState(false);
  const [genMd5, setGenMd5] = useState(false);

  // Staging Items table
  const [items, setItems] = useState<ParsedUrlItem[]>(initialStaging.items);
  const [isInspecting, setIsInspecting] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);

  // Persistent Download Queue & Sessions State
  const [queueState, setQueueState] = useState<PersistentQueueState>(loadCachedQueue);
  const [sessions, setSessions] = useState<SiteSessionStatusV2[]>([]);
  const [testingSiteKey, setTestingSiteKey] = useState<string | null>(null);
  const [showCookieImport, setShowCookieImport] = useState(false);
  const [importSiteKey, setImportSiteKey] = useState("");
  const [importRetainHours, setImportRetainHours] = useState(168);
  const [importUserAgent, setImportUserAgent] = useState(() =>
    typeof navigator !== "undefined" ? navigator.userAgent : ""
  );
  const [importCookiesText, setImportCookiesText] = useState("");
  const [isImportingCookies, setIsImportingCookies] = useState(false);
  const [importFeedback, setImportFeedback] = useState<{ ok: boolean; message: string } | null>(null);
  const [submitSummary, setSubmitSummary] = useState<{
    queued: number;
    skipped: Array<{ url: string; reason: string }>;
  } | null>(null);

  const applyQueueState = useCallback((next: PersistentQueueState) => {
    setQueueState(next);
    try {
      window.localStorage.setItem(LOCAL_CACHE_KEY, JSON.stringify(next));
    } catch {
      // ignore storage errors
    }
  }, []);

  const fetchSessions = useCallback(async () => {
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/sessions/v2");
      if (!res.ok) return;
      const data = await res.json();
      if (Array.isArray(data?.sessions)) {
        setSessions(data.sessions);
      }
    } catch {
      // ignore transient fetch errors
    }
  }, []);

  const fetchQueueState = useCallback(async () => {
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/queue");
      if (!res.ok) return;
      const data: PersistentQueueState = await res.json();
      applyQueueState(data);
    } catch {
      // ignore transient fetch errors
    }
  }, [applyQueueState]);

  const fetchSavedSummaryCount = useCallback(async () => {
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved?status=active&page=1&pageSize=10");
      if (!res.ok) return;
      const data = await res.json();
      if (typeof data?.counts?.active === "number") {
        setSavedActiveCount(data.counts.active);
      }
    } catch {
      // ignore transient fetch errors
    }
  }, []);

  const persistStagingToServer = useCallback(async (payload: PersistedStagingState) => {
    saveCachedStaging(payload);
    try {
      await extensionFetch("/api/ext/batch-downloader/staging", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload),
      });
    } catch {
      // localStorage already saved; next edit or reload will re-sync
    }
  }, []);

  const fetchStagingState = useCallback(async () => {
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/staging");
      if (!res.ok) {
        stagingHydratedRef.current = true;
        return;
      }
      const data = (await res.json()) as Partial<PersistedStagingState>;
      if (!stagingDirtyRef.current) {
        const serverItems = sanitizeStagedItems(data?.items);
        const serverText = typeof data?.inputText === "string" ? data.inputText : "";
        const serverHasContent = serverItems.length > 0 || serverText.trim().length > 0;
        const localHasContent = initialStaging.items.length > 0 || initialStaging.inputText.trim().length > 0;

        if (serverHasContent) {
          setInputTextState(serverText);
          setDismissedUrls(new Set(Array.isArray(data?.dismissedUrls) ? data.dismissedUrls : []));
          setItems(serverItems);
          if (data?.defaultEntity) setDefaultEntity(data.defaultEntity);
          if (typeof data?.autoApplyMetadata === "boolean") setAutoApplyMetadata(data.autoApplyMetadata);
          if (typeof data?.allowDuplicates === "boolean") setAllowDuplicates(data.allowDuplicates);
          saveCachedStaging({
            inputText: serverText,
            dismissedUrls: Array.isArray(data?.dismissedUrls) ? data.dismissedUrls : [],
            items: serverItems,
            defaultEntity: (data?.defaultEntity as DownloadEntityType) || "auto",
            autoApplyMetadata: typeof data?.autoApplyMetadata === "boolean" ? data.autoApplyMetadata : true,
            allowDuplicates: typeof data?.allowDuplicates === "boolean" ? data.allowDuplicates : false,
            updatedAt: data?.updatedAt,
          });
        } else if (localHasContent) {
          // Local cache has staged URLs not yet synced to server: push them up instead of losing them.
          void persistStagingToServer(initialStaging);
        }
      }
    } catch {
      // Keep localStorage state on transient network error
    } finally {
      stagingHydratedRef.current = true;
    }
  }, [initialStaging, persistStagingToServer]);

  useEffect(() => {
    void fetchQueueState();
    void fetchSessions();
    void fetchSavedSummaryCount();
    void fetchStagingState();
  }, [fetchQueueState, fetchSessions, fetchSavedSummaryCount, fetchStagingState]);

  useEffect(() => {
    const payload: PersistedStagingState = {
      inputText,
      dismissedUrls: Array.from(dismissedUrls),
      items: items.map((i) => (i.status === "inspecting" ? { ...i, status: "pending" } : i)),
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    };
    saveCachedStaging(payload);

    if (!stagingHydratedRef.current) return;
    const timer = window.setTimeout(() => {
      void persistStagingToServer(payload);
    }, 500);
    return () => window.clearTimeout(timer);
  }, [inputText, dismissedUrls, items, defaultEntity, autoApplyMetadata, allowDuplicates, persistStagingToServer]);

  useEffect(() => {
    if (
      queueState.runnerStatus !== "Running" &&
      queueState.runnerStatus !== "WaitingForAccess" &&
      queueState.runningCount === 0
    ) {
      return;
    }

    const interval = window.setInterval(() => {
      void fetchQueueState();
      void fetchSessions();
    }, queueState.runnerStatus === "WaitingForAccess" ? 3000 : 1500);

    return () => window.clearInterval(interval);
  }, [fetchQueueState, fetchSessions, queueState.runnerStatus, queueState.runningCount]);

  // Extract URLs from raw text
  const extractedUrls = useMemo(() => {
    if (!inputText.trim()) return [];
    const urlRegex = /https?:\/\/[^\s<>"'{}|\\^`\]\)]+/g;
    const matches = inputText.match(urlRegex) ?? [];
    const cleaned = matches
      .map((u) => u.replace(/[.,;:!?)\]}>]+$/, "").trim())
      .filter((u) => {
        try {
          const parsed = new URL(u);
          return parsed.protocol === "http:" || parsed.protocol === "https:";
        } catch {
          return false;
        }
      });
    return Array.from(new Set(cleaned)).filter((u) => !dismissedUrls.has(u));
  }, [inputText, dismissedUrls]);

  useEffect(() => {
    setItems((prevItems) => {
      const prevMap = new Map(prevItems.map((item) => [item.rawUrl, item]));
      return extractedUrls.map((url) => {
        const existing = prevMap.get(url);
        if (existing) {
          if (existing.manualEntityOverride) {
            return existing;
          }
          const effectiveTarget =
            defaultEntity === "auto"
              ? ((existing.detectedEntity as ParsedUrlItem["targetEntity"]) || "Video")
              : defaultEntity;
          return { ...existing, targetEntity: effectiveTarget };
        }
        return {
          id: url,
          rawUrl: url,
          normalizedUrl: url,
          companionTarget: isXStatusUrl(url) ? "x-archive" : null,
          targetEntity: defaultEntity === "auto" ? "Video" : defaultEntity,
          status: "pending",
        };
      });
    });
  }, [extractedUrls, defaultEntity]);

  // Preflight inspection
  const inspectUrls = async () => {
    if (items.length === 0) return;
    setIsInspecting(true);

    const snapshot = items.map((item) => ({ ...item, status: "inspecting" as const }));
    setItems(snapshot);

    const concurrency = Math.min(4, snapshot.length);
    let cursor = 0;

    const updateOne = (rawUrl: string, patch: Partial<ParsedUrlItem>) => {
      setItems((prev) =>
        prev.map((item) => (item.rawUrl === rawUrl ? { ...item, ...patch } : item))
      );
    };

    const worker = async () => {
      while (cursor < snapshot.length) {
        const index = cursor++;
        const item = snapshot[index];
        try {
          const res = await extensionFetch("/api/ext/batch-downloader/match", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ urls: [item.rawUrl] }),
          });

          if (!res.ok) throw new Error(`HTTP ${res.status}`);
          const payload = await res.json();
          const matched = Array.isArray(payload?.matches) ? payload.matches[0] : null;

          if (matched?.matched) {
            const detected = matched.supportedEntity || "Video";
            const normalizedUrl = matched.normalizedUrl || item.rawUrl;
            const targetEntity = item.manualEntityOverride
              ? item.targetEntity
              : defaultEntity === "auto"
              ? detected
              : defaultEntity;
            const companionTarget = matched.companionTarget || (isXStatusUrl(item.rawUrl) ? "x-archive" : null);

            let isDuplicate = false;
            let duplicateReason: string | undefined;
            if (!companionTarget) {
              try {
                const preflightRes = await extensionFetch("/api/system/downloaders/preflight", {
                  method: "POST",
                  headers: { "Content-Type": "application/json" },
                  body: JSON.stringify({ url: normalizedUrl, entity: targetEntity }),
                });
                if (preflightRes.ok) {
                  const preflight = await preflightRes.json();
                  isDuplicate = Boolean(preflight.isDuplicate);
                  duplicateReason = preflight.duplicateReason || undefined;
                }
              } catch {
                // ignore preflight failure
              }
            }

            updateOne(item.rawUrl, {
              downloaderId: matched.downloaderId,
              downloaderName: matched.downloaderName,
              companionTarget,
              detectedEntity: detected,
              normalizedUrl,
              sourceUrl: matched.sourceUrl || undefined,
              label: matched.label || undefined,
              qualityOptions: matched.qualityOptions ?? [],
              selectedQualityId: item.selectedQualityId ?? "",
              targetEntity,
              isDuplicate,
              duplicateReason,
              status: "matched",
              statusMessage: undefined,
            });
          } else {
            updateOne(item.rawUrl, {
              status: "unsupported",
              statusMessage: "No downloader matched this URL",
            });
          }
        } catch (err: any) {
          updateOne(item.rawUrl, {
            status: "error",
            statusMessage: err?.message || "Failed to inspect URL",
          });
        }
      }
    };

    await Promise.all(Array.from({ length: concurrency }, () => worker()));
    setIsInspecting(false);
  };

  const removeItem = (rawUrl: string) => {
    setDismissedUrls((prev) => {
      const next = new Set(prev);
      next.add(rawUrl);
      return next;
    });
    setItems((prev) => prev.filter((item) => item.rawUrl !== rawUrl));
  };

  const removeUnsupported = () => {
    const toRemove = items
      .filter((i) => i.status === "unsupported" || i.status === "error")
      .map((i) => i.rawUrl);
    if (toRemove.length === 0) return;
    setDismissedUrls((prev) => {
      const next = new Set(prev);
      for (const u of toRemove) next.add(u);
      return next;
    });
    setItems((prev) => prev.filter((i) => i.status !== "unsupported" && i.status !== "error"));
  };

  const removeDuplicates = () => {
    const toRemove = items.filter((i) => i.isDuplicate).map((i) => i.rawUrl);
    if (toRemove.length === 0) return;
    setDismissedUrls((prev) => {
      const next = new Set(prev);
      for (const u of toRemove) next.add(u);
      return next;
    });
    setItems((prev) => prev.filter((i) => !i.isDuplicate));
  };

  const unsupportedCount = useMemo(
    () => items.filter((i) => i.status === "unsupported" || i.status === "error").length,
    [items]
  );

  const duplicateCount = useMemo(
    () => items.filter((i) => i.isDuplicate).length,
    [items]
  );

  const handleSaveItemsForLater = async (itemsToSave: ParsedUrlItem[], removeAfterSave: boolean) => {
    if (itemsToSave.length === 0) return;
    setIsSavingForLater(true);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          items: itemsToSave.map((item) => ({
            url: item.normalizedUrl || item.rawUrl,
            title: item.label && !item.label.startsWith("Forward to x-archive") ? item.label : undefined,
            entityType: item.status === "unsupported" ? "Link" : item.targetEntity,
            downloaderId: item.downloaderId,
            downloaderName: item.downloaderName,
            qualityId: item.selectedQualityId || undefined,
          })),
          studioId: selectedStudioId,
          groupId: selectedGroupId,
          tagIds: selectedTags.map((t) => t.id),
          performerIds: selectedPerformers.map((p) => p.id),
          fetchMetadata: true,
          sourceOrigin: "StageTab",
        }),
      });
      if (res.ok) {
        if (removeAfterSave) {
          const savedSet = new Set(itemsToSave.map((i) => i.rawUrl));
          const remainingItems = items.filter((i) => !savedSet.has(i.rawUrl));
          const nextText = remainingItems.map((i) => i.rawUrl).join("\n");
          const nextDismissed = remainingItems.length === 0 ? new Set<string>() : new Set([...dismissedUrls, ...savedSet]);
          stagingDirtyRef.current = true;
          setDismissedUrls(nextDismissed);
          setItems(remainingItems);
          setInputTextState(nextText);
          void persistStagingToServer({
            inputText: nextText,
            dismissedUrls: Array.from(nextDismissed),
            items: remainingItems,
            defaultEntity,
            autoApplyMetadata,
            allowDuplicates,
          });
        }
        setSavedRefreshSignal((s) => s + 1);
        void fetchSavedSummaryCount();
      }
    } finally {
      setIsSavingForLater(false);
    }
  };

  const handleSaveQueueItemForLater = async (qItem: PersistentQueueItem) => {
    setIsSavingForLater(true);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          items: [
            {
              url: qItem.url,
              title: qItem.label && !qItem.label.startsWith("Forward to x-archive") ? qItem.label : undefined,
              entityType: qItem.entity,
              downloaderId: qItem.downloaderId,
              downloaderName: qItem.downloaderName,
              qualityId: qItem.qualityId || undefined,
            },
          ],
          fetchMetadata: true,
          sourceOrigin: "QueueTab",
        }),
      });
      if (res.ok) {
        setSavedRefreshSignal((s) => s + 1);
        void fetchSavedSummaryCount();
      }
    } finally {
      setIsSavingForLater(false);
    }
  };

  const handleAddToQueue = async (autoStart = true) => {
    const eligibleItems = items.filter(
      (item) =>
        item.status !== "unsupported" &&
        item.status !== "error" &&
        (allowDuplicates || !item.isDuplicate)
    );

    if (eligibleItems.length === 0) return;
    setIsSubmitting(true);
    setSubmitSummary(null);

    try {
      const tagIds = selectedTags.map((t) => t.id);
      const performerIds = selectedPerformers.map((p) => p.id);

      const res = await extensionFetch("/api/ext/batch-downloader/queue", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          items: eligibleItems.map((item) => ({
            url: item.normalizedUrl,
            rawUrl: item.rawUrl,
            sourceUrl: item.sourceUrl || undefined,
            label: item.label || item.rawUrl,
            downloaderId: item.downloaderId || undefined,
            downloaderName: item.downloaderName || undefined,
            entity: item.manualEntityOverride
              ? item.targetEntity
              : defaultEntity === "auto"
              ? item.detectedEntity || "auto"
              : defaultEntity,
            qualityId: item.selectedQualityId || null,
          })),
          entity: defaultEntity,
          studioId: selectedStudioId,
          groupId: selectedGroupId,
          tagIds,
          performerIds,
          autoApplyMetadata,
          allowDuplicates,
          autoStart,
          generate: {
            thumbnails: genThumbnails,
            previews: genPreviews,
            sprites: genSprites,
            phashes: genPhashes,
            md5: genMd5,
          },
        }),
      });

      if (!res.ok) {
        const errJson = await res.json().catch(() => ({}));
        throw new Error(errJson.error || `Failed to queue downloads (${res.status})`);
      }

      const result = await res.json();
      if (result.queue) {
        applyQueueState(result.queue);
      } else {
        await fetchQueueState();
      }

      setSubmitSummary({
        queued: result.queuedCount ?? 0,
        skipped: result.skipped || [],
      });

      if ((result.queuedCount ?? 0) > 0) {
        const queuedUrls = new Set<string>(
          Array.isArray(result.queued)
            ? result.queued
                .map((q: any) => (typeof q?.url === "string" ? q.url.toLowerCase() : ""))
                .filter(Boolean)
            : []
        );
        const skippedUrls = new Set<string>(
          Array.isArray(result.skipped)
            ? result.skipped
                .map((s: any) => (typeof s?.url === "string" ? s.url.toLowerCase() : ""))
                .filter(Boolean)
            : []
        );
        const eligibleRawSet = new Set(eligibleItems.map((i) => i.rawUrl));

        // Only remove items that were actually accepted into the queue; preserve any skipped,
        // unsupported, errored, or duplicate items so no URL is ever silently lost.
        const remainingItems = items.filter((item) => {
          if (!eligibleRawSet.has(item.rawUrl)) return true;
          const rawLower = item.rawUrl.toLowerCase();
          const normLower = (item.normalizedUrl || "").toLowerCase();
          if (skippedUrls.has(rawLower) || (normLower && skippedUrls.has(normLower))) return true;
          if (queuedUrls.size > 0 && !queuedUrls.has(rawLower) && (!normLower || !queuedUrls.has(normLower))) {
            return true;
          }
          return false;
        });

        const nextText = remainingItems.map((i) => i.rawUrl).join("\n");
        const nextDismissed = remainingItems.length === 0 ? new Set<string>() : dismissedUrls;
        stagingDirtyRef.current = true;
        setInputTextState(nextText);
        setDismissedUrls(nextDismissed);
        setItems(remainingItems);
        void persistStagingToServer({
          inputText: nextText,
          dismissedUrls: Array.from(nextDismissed),
          items: remainingItems,
          defaultEntity,
          autoApplyMetadata,
          allowDuplicates,
        });
      }
    } catch (err: any) {
      alert(`Error adding to download queue: ${err.message}`);
    } finally {
      setIsSubmitting(false);
    }
  };

  // Queue handlers
  const handlePauseQueue = async () => {
    const res = await extensionFetch("/api/ext/batch-downloader/queue/pause", { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleResumeQueue = async () => {
    const res = await extensionFetch("/api/ext/batch-downloader/queue/resume", { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleToggleFinishAfterCurrent = async () => {
    const res = await extensionFetch("/api/ext/batch-downloader/queue/finish-after-current", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ enabled: !queueState.finishAfterCurrent }),
    });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleSkipCurrent = async () => {
    const res = await extensionFetch("/api/ext/batch-downloader/queue/skip-current", { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleSkipItem = async (itemId: string) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/queue/skip/${encodeURIComponent(itemId)}`, { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleRetryItem = async (itemId: string) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/queue/retry/${encodeURIComponent(itemId)}`, { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleRetryAllFailed = async () => {
    const res = await extensionFetch("/api/ext/batch-downloader/queue/retry-failed", { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleRemoveQueueItem = async (itemId: string) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/queue/${encodeURIComponent(itemId)}`, { method: "DELETE" });
    if (res.ok) applyQueueState(await res.json());
  };

  const handleClearQueue = async (onlyFinished: boolean) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/queue/clear?onlyFinished=${onlyFinished}`, { method: "POST" });
    if (res.ok) applyQueueState(await res.json());
  };

  // Session handlers
  const handleDeleteSession = async (siteKey: string) => {
    const res = await extensionFetch(`/api/ext/batch-downloader/sessions/v2/${encodeURIComponent(siteKey)}`, { method: "DELETE" });
    if (res.ok) void fetchSessions();
  };

  const handleTestSession = async (siteKey: string) => {
    setTestingSiteKey(siteKey);
    try {
      const res = await extensionFetch(`/api/ext/batch-downloader/sessions/v2/${encodeURIComponent(siteKey)}/test`, { method: "POST" });
      if (res.ok) void fetchSessions();
    } finally {
      setTestingSiteKey(null);
    }
  };

  const handleCookieFileUpload = async (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    if (!file) return;
    try {
      const text = await file.text();
      setImportCookiesText(text);
      setImportFeedback(null);
    } catch {
      setImportFeedback({ ok: false, message: "Could not read cookie file." });
    } finally {
      e.target.value = "";
    }
  };

  const handleImportCookies = async () => {
    if (!importCookiesText.trim()) {
      setImportFeedback({ ok: false, message: "Paste or upload a Netscape cookies.txt export first." });
      return;
    }
    setIsImportingCookies(true);
    setImportFeedback(null);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/sessions/v2/import-netscape", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          cookiesText: importCookiesText,
          siteKey: importSiteKey || undefined,
          userAgent: importUserAgent.trim() || undefined,
          retainHours: importRetainHours,
        }),
      });
      const data = await res.json().catch(() => null);
      if (!res.ok) {
        setImportFeedback({ ok: false, message: data?.error || `Cookie import failed (HTTP ${res.status}).` });
        return;
      }
      setImportCookiesText("");
      const importedSites = Array.isArray(data?.imported)
        ? data.imported.map((s: SiteSessionStatusV2) => s.siteKey)
        : [];
      setImportFeedback({
        ok: true,
        message: `Imported ${importedSites.length} site session(s): ${importedSites.join(", ")} (ignored ${data?.ignoredLines ?? 0} non-matching/tracker lines).`,
      });
      void fetchSessions();
    } catch {
      setImportFeedback({ ok: false, message: "Network error importing cookies." });
    } finally {
      setIsImportingCookies(false);
    }
  };

  const isQueueRunning = queueState.runnerStatus === "Running";
  const isQueuePaused = queueState.runnerStatus === "Paused";
  const activeQueueCount = queueState.runningCount + queueState.pendingCount;
  const processedQueueCount =
    queueState.completedCount + queueState.skippedCount + queueState.failedCount;
  const overallQueuePercent =
    queueState.totalCount > 0 ? Math.round((processedQueueCount / queueState.totalCount) * 100) : 0;

  return (
    <div className="max-w-6xl mx-auto p-6 space-y-5">
      {/* Header + Persistent Live Queue Pill + Contextual Stage Actions */}
      <div className="flex flex-col md:flex-row md:items-center justify-between gap-4 border-b border-border pb-4">
        <div>
          <h1 className="text-2xl font-bold tracking-tight text-foreground flex items-center gap-2">
            <Download className="w-6 h-6 text-accent" />
            Paste & Download
          </h1>
          <p className="text-sm text-muted">
            Stage media links, manage your persistent download queue, and organize saved links for later.
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {/* Persistent Live Queue Status Pill (visible on all tabs when active) */}
          {(isQueueRunning || isQueuePaused || activeQueueCount > 0) && activeTab !== "queue" && (
            <div className="inline-flex items-center gap-2 px-3 py-1.5 rounded-lg border border-border bg-card text-xs">
              <button
                type="button"
                onClick={() => setActiveTab("queue")}
                className="inline-flex items-center gap-1.5 text-foreground hover:text-accent font-medium cursor-pointer"
              >
                {isQueueRunning ? (
                  <Loader2 className="w-3.5 h-3.5 animate-spin text-accent" />
                ) : (
                  <Pause className="w-3.5 h-3.5 text-amber-400" />
                )}
                <span>
                  Queue: {processedQueueCount}/{queueState.totalCount} ({overallQueuePercent}%)
                </span>
              </button>
              <button
                type="button"
                onClick={isQueueRunning ? handlePauseQueue : handleResumeQueue}
                className="px-1.5 py-0.5 rounded bg-surface hover:bg-border text-[11px] font-semibold text-foreground cursor-pointer"
                title={isQueueRunning ? "Pause queue" : "Resume queue"}
              >
                {isQueueRunning ? <Pause className="w-3 h-3" /> : <Play className="w-3 h-3" />}
              </button>
            </div>
          )}

          {/* Contextual Stage Actions */}
          {activeTab === "stage" && items.length > 0 && (
            <>
              <button
                type="button"
                onClick={inspectUrls}
                disabled={isInspecting || isSubmitting}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium rounded-lg border border-border bg-card hover:bg-surface text-foreground transition-colors disabled:opacity-50 cursor-pointer"
              >
                {isInspecting ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <RefreshCw className="w-3.5 h-3.5" />}
                Inspect
              </button>
              {!isQueueRunning && !isQueuePaused && (
                <button
                  type="button"
                  onClick={() => handleAddToQueue(false)}
                  disabled={isSubmitting || items.length === 0}
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium rounded-lg border border-border bg-card hover:bg-surface text-foreground transition-colors disabled:opacity-50 cursor-pointer"
                >
                  <Plus className="w-3.5 h-3.5" />
                  Add (Paused)
                </button>
              )}
              <button
                type="button"
                onClick={() => handleAddToQueue(true)}
                disabled={isSubmitting || items.length === 0}
                className="inline-flex items-center gap-1.5 px-4 py-1.5 text-xs font-semibold rounded-lg bg-accent text-white hover:bg-accent-hover transition-colors disabled:opacity-50 shadow-sm cursor-pointer"
              >
                {isSubmitting ? (
                  <Loader2 className="w-3.5 h-3.5 animate-spin" />
                ) : isQueueRunning || isQueuePaused ? (
                  <Plus className="w-3.5 h-3.5" />
                ) : (
                  <Download className="w-3.5 h-3.5" />
                )}
                {isQueueRunning || isQueuePaused
                  ? `Append ${items.length} to Queue`
                  : `Queue & Start (${items.length})`}
              </button>
            </>
          )}
        </div>
      </div>

      {/* Slim Collapsible Site Sessions Strip */}
      <div className="rounded-xl border border-border bg-card/60 px-4 py-2 space-y-2.5 text-xs">
        <div className="flex flex-wrap items-center gap-2">
          <span className="font-medium text-muted mr-1">Site Sessions:</span>
          {sessions.length === 0 && <span className="text-muted/80">None stored</span>}
          {sessions.map((s) => {
            const hasBarrier = s.barrierState && s.barrierState !== "READY";
            const tone = s.requiresUserAction || hasBarrier
              ? "border-amber-500/40 bg-amber-500/10 text-amber-300"
              : s.verificationState === "VALIDATED"
                ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
                : "border-border bg-surface text-foreground";
            const statusLabel = hasBarrier
              ? s.barrierState
              : s.verificationState === "VALIDATED"
                ? `${s.usableUnpartitionedCookieCount} usable · Validated`
                : `${s.usableUnpartitionedCookieCount} usable · Unverified`;
            return (
              <span
                key={s.siteKey}
                title={`Retain until ${new Date(s.retainUntil).toLocaleString()}`}
                className={`inline-flex items-center gap-1.5 px-2.5 py-0.5 rounded-full border ${tone}`}
              >
                <span className="font-medium">{s.siteKey}</span>
                <span className="opacity-80">{statusLabel}</span>
                {s.canProbe && (
                  <button
                    type="button"
                    disabled={testingSiteKey === s.siteKey}
                    onClick={() => handleTestSession(s.siteKey)}
                    className="ml-0.5 px-1.5 rounded bg-card/80 hover:bg-card text-[10px] font-semibold cursor-pointer disabled:opacity-50"
                  >
                    {testingSiteKey === s.siteKey ? "..." : "Test"}
                  </button>
                )}
                <button
                  type="button"
                  onClick={() => handleDeleteSession(s.siteKey)}
                  className="ml-0.5 hover:text-foreground cursor-pointer"
                >
                  ×
                </button>
              </span>
            );
          })}
          <button
            type="button"
            onClick={() => {
              setShowCookieImport((prev) => !prev);
              setImportFeedback(null);
            }}
            className="ml-auto px-2.5 py-1 rounded-lg border border-border bg-surface hover:bg-card text-foreground font-medium cursor-pointer"
          >
            {showCookieImport ? "Close Cookie Import" : "Import cookies.txt"}
          </button>
        </div>

        {showCookieImport && (
          <div className="pt-2.5 border-t border-border/70 space-y-2.5">
            <div className="flex flex-wrap items-center gap-2">
              <label className="flex items-center gap-1.5 text-muted">
                <span>Site:</span>
                <select
                  value={importSiteKey}
                  onChange={(e) => setImportSiteKey(e.target.value)}
                  className="rounded-md border border-border bg-surface px-2 py-1 text-xs text-foreground"
                >
                  <option value="">Auto-detect all supported sites</option>
                  <option value="boyfriend.tv">boyfriend.tv</option>
                  <option value="thisvid.com">thisvid.com</option>
                  <option value="gay0day.com">gay0day.com</option>
                  <option value="gayfappy.com">gayfappy.com</option>
                  <option value="gayporntube.com">gayporntube.com</option>
                  <option value="justthegays.com">justthegays.com</option>
                  <option value="justthegays.tv">justthegays.tv</option>
                </select>
              </label>
              <label className="flex items-center gap-1.5 text-muted">
                <span>Retain:</span>
                <select
                  value={importRetainHours}
                  onChange={(e) => setImportRetainHours(Number(e.target.value))}
                  className="rounded-md border border-border bg-surface px-2 py-1 text-xs text-foreground"
                >
                  <option value={24}>24 hours</option>
                  <option value={168}>7 days</option>
                  <option value={336}>14 days</option>
                  <option value={720}>30 days</option>
                </select>
              </label>
              <label className="px-2.5 py-1 rounded-md border border-border bg-surface hover:bg-card text-foreground cursor-pointer">
                <span>Load .txt file</span>
                <input type="file" accept=".txt,text/plain" onChange={handleCookieFileUpload} className="hidden" />
              </label>
            </div>
            <textarea
              value={importCookiesText}
              onChange={(e) => setImportCookiesText(e.target.value)}
              rows={4}
              placeholder="Paste Netscape cookies.txt or Cookie-Editor JSON export here"
              className="w-full rounded-lg border border-border bg-surface p-2 font-mono text-[11px] text-foreground placeholder:text-muted/70"
            />
            <div className="flex flex-wrap items-center gap-2">
              <input
                type="text"
                value={importUserAgent}
                onChange={(e) => setImportUserAgent(e.target.value)}
                placeholder="Browser User-Agent (optional)"
                className="flex-1 min-w-[220px] rounded-md border border-border bg-surface px-2.5 py-1 text-xs text-foreground placeholder:text-muted/70"
              />
              <button
                type="button"
                disabled={isImportingCookies || !importCookiesText.trim()}
                onClick={handleImportCookies}
                className="px-3 py-1 rounded-lg bg-accent text-accent-foreground font-semibold hover:opacity-90 cursor-pointer disabled:opacity-50"
              >
                {isImportingCookies ? "Importing..." : "Import to Vault"}
              </button>
            </div>
            {importFeedback && (
              <div
                className={`rounded-md px-2.5 py-1.5 border ${
                  importFeedback.ok
                    ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
                    : "border-rose-500/40 bg-rose-500/10 text-rose-300"
                }`}
              >
                {importFeedback.message}
              </div>
            )}
          </div>
        )}
      </div>

      {/* 3-Tab Workspace Navigation */}
      <div role="tablist" aria-label="Batch Downloader sections" className="flex items-center gap-1 border-b border-border">
        <button
          role="tab"
          type="button"
          aria-selected={activeTab === "stage"}
          onClick={() => setActiveTab("stage")}
          className={`inline-flex items-center gap-2 px-4 py-2.5 text-xs font-semibold border-b-2 transition-colors cursor-pointer ${
            activeTab === "stage"
              ? "border-accent text-accent"
              : "border-transparent text-muted hover:text-foreground"
          }`}
        >
          <Layers className="w-3.5 h-3.5" />
          Paste & Stage
          {items.length > 0 && (
            <span className="px-1.5 py-0.2 rounded-full bg-accent/15 text-accent text-[10px]">
              {items.length}
            </span>
          )}
        </button>

        <button
          role="tab"
          type="button"
          aria-selected={activeTab === "queue"}
          onClick={() => setActiveTab("queue")}
          className={`inline-flex items-center gap-2 px-4 py-2.5 text-xs font-semibold border-b-2 transition-colors cursor-pointer ${
            activeTab === "queue"
              ? "border-accent text-accent"
              : "border-transparent text-muted hover:text-foreground"
          }`}
        >
          {isQueueRunning ? (
            <Loader2 className="w-3.5 h-3.5 animate-spin text-accent" />
          ) : (
            <ListOrdered className="w-3.5 h-3.5" />
          )}
          Queue
          {queueState.totalCount > 0 && (
            <span className="px-1.5 py-0.2 rounded-full bg-surface border border-border text-[10px] text-foreground">
              {activeQueueCount > 0 ? `${activeQueueCount} / ${queueState.totalCount}` : queueState.totalCount}
            </span>
          )}
        </button>

        <button
          role="tab"
          type="button"
          aria-selected={activeTab === "saved"}
          onClick={() => setActiveTab("saved")}
          className={`inline-flex items-center gap-2 px-4 py-2.5 text-xs font-semibold border-b-2 transition-colors cursor-pointer ${
            activeTab === "saved"
              ? "border-accent text-accent"
              : "border-transparent text-muted hover:text-foreground"
          }`}
        >
          <Bookmark className="w-3.5 h-3.5" />
          Save for Later
          {savedActiveCount > 0 && (
            <span className="px-1.5 py-0.2 rounded-full bg-accent/15 text-accent text-[10px]">
              {savedActiveCount}
            </span>
          )}
        </button>
      </div>

      {/* Tab Content */}
      {activeTab === "stage" && (
        <StageTab
          inputText={inputText}
          setInputText={setInputText}
          dismissedUrls={dismissedUrls}
          setDismissedUrls={setDismissedUrls}
          items={items}
          setItems={setItems}
          defaultEntity={defaultEntity}
          setDefaultEntity={setDefaultEntity}
          autoApplyMetadata={autoApplyMetadata}
          setAutoApplyMetadata={setAutoApplyMetadata}
          allowDuplicates={allowDuplicates}
          setAllowDuplicates={setAllowDuplicates}
          showAdvancedGen={showAdvancedGen}
          setShowAdvancedGen={setShowAdvancedGen}
          selectedTags={selectedTags}
          setSelectedTags={setSelectedTags}
          selectedStudioId={selectedStudioId}
          setSelectedStudioId={setSelectedStudioId}
          selectedGroupId={selectedGroupId}
          setSelectedGroupId={setSelectedGroupId}
          selectedPerformers={selectedPerformers}
          setSelectedPerformers={setSelectedPerformers}
          genThumbnails={genThumbnails}
          setGenThumbnails={setGenThumbnails}
          genPreviews={genPreviews}
          setGenPreviews={setGenPreviews}
          genSprites={genSprites}
          setGenSprites={setGenSprites}
          genPhashes={genPhashes}
          setGenPhashes={setGenPhashes}
          genMd5={genMd5}
          setGenMd5={setGenMd5}
          submitSummary={submitSummary}
          setSubmitSummary={setSubmitSummary}
          unsupportedCount={unsupportedCount}
          duplicateCount={duplicateCount}
          removeItem={removeItem}
          removeUnsupported={removeUnsupported}
          removeDuplicates={removeDuplicates}
          onSaveItemsForLater={handleSaveItemsForLater}
          isSavingForLater={isSavingForLater}
        />
      )}

      {activeTab === "queue" && (
        <QueueTab
          queueState={queueState}
          onPauseQueue={handlePauseQueue}
          onResumeQueue={handleResumeQueue}
          onToggleFinishAfterCurrent={handleToggleFinishAfterCurrent}
          onSkipCurrent={handleSkipCurrent}
          onSkipItem={handleSkipItem}
          onRetryItem={handleRetryItem}
          onRetryAllFailed={handleRetryAllFailed}
          onRemoveQueueItem={handleRemoveQueueItem}
          onClearQueue={handleClearQueue}
          onSaveQueueItemForLater={handleSaveQueueItemForLater}
          isSavingForLater={isSavingForLater}
          onJumpToTab={setActiveTab}
        />
      )}

      {activeTab === "saved" && (
        <SaveForLaterTab
          refreshSignal={savedRefreshSignal}
          onCountsUpdated={(active) => setSavedActiveCount(active)}
          onQueueUpdated={applyQueueState}
        />
      )}
    </div>
  );
}
