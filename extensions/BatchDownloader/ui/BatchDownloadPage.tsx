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

interface PersistedGenerateOptions {
  thumbnails: boolean;
  previews: boolean;
  sprites: boolean;
  phashes: boolean;
  md5: boolean;
}

const DEFAULT_GENERATE: PersistedGenerateOptions = {
  thumbnails: true,
  previews: false,
  sprites: false,
  phashes: false,
  md5: false,
};

interface PersistedStagingState {
  inputText: string;
  dismissedUrls: string[];
  items: ParsedUrlItem[];
  defaultEntity: DownloadEntityType;
  autoApplyMetadata: boolean;
  allowDuplicates: boolean;
  generate?: PersistedGenerateOptions;
  updatedAt?: string;
}

const EMPTY_STAGING: PersistedStagingState = {
  inputText: "",
  dismissedUrls: [],
  items: [],
  defaultEntity: "auto",
  autoApplyMetadata: true,
  allowDuplicates: false,
  generate: DEFAULT_GENERATE,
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
      generate: parsed.generate && typeof parsed.generate === "object"
        ? {
            thumbnails: Boolean(parsed.generate.thumbnails),
            previews: Boolean(parsed.generate.previews),
            sprites: Boolean(parsed.generate.sprites),
            phashes: Boolean(parsed.generate.phashes),
            md5: Boolean(parsed.generate.md5),
          }
        : DEFAULT_GENERATE,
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
  const inspectAbortRef = useRef<AbortController | null>(null);

  // Staging state (persisted in localStorage + server staging.v1)
  const [inputText, setInputTextState] = useState(initialStaging.inputText);
  const [dismissedUrls, setDismissedUrls] = useState<Set<string>>(() => new Set(initialStaging.dismissedUrls));
  const [defaultEntity, setDefaultEntity] = useState<DownloadEntityType>(initialStaging.defaultEntity);
  const [autoApplyMetadata, setAutoApplyMetadata] = useState(initialStaging.autoApplyMetadata);
  const [allowDuplicates, setAllowDuplicates] = useState(initialStaging.allowDuplicates);

  const setInputText = useCallback((next: string) => {
    stagingDirtyRef.current = true;
    setInputTextState(next);
  }, []);

  // Metadata Tagging State
  const [selectedTags, setSelectedTags] = useState<EntityReferenceOption[]>([]);
  const [selectedStudioId, setSelectedStudioId] = useState<number | null>(null);
  const [selectedGroupId, setSelectedGroupId] = useState<number | null>(null);
  const [selectedPerformers, setSelectedPerformers] = useState<EntityReferenceOption[]>([]);

  // Generation options (persisted in localStorage + staging.v1 + live queue)
  const initialGen = initialStaging.generate ?? DEFAULT_GENERATE;
  const [genThumbnails, setGenThumbnails] = useState(initialGen.thumbnails);
  const [genPreviews, setGenPreviews] = useState(initialGen.previews);
  const [genSprites, setGenSprites] = useState(initialGen.sprites);
  const [genPhashes, setGenPhashes] = useState(initialGen.phashes);
  const [genMd5, setGenMd5] = useState(initialGen.md5);
  const [isApplyingGenerate, setIsApplyingGenerate] = useState(false);
  const [generateFeedback, setGenerateFeedback] = useState<string | null>(null);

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

  const stagingRevisionRef = useRef<number | null>(null);

  const persistStagingToServer = useCallback(async (payload: PersistedStagingState) => {
    saveCachedStaging(payload);
    try {
      const headers: Record<string, string> = { "Content-Type": "application/json" };
      if (stagingRevisionRef.current != null) {
        headers["If-Match"] = `"staging-${stagingRevisionRef.current}"`;
      }
      const res = await extensionFetch("/api/ext/batch-downloader/staging", {
        method: "PUT",
        headers,
        body: JSON.stringify(payload),
      });
      if (res.ok) {
        const saved = (await res.json()) as { revision?: number };
        if (typeof saved?.revision === "number") {
          stagingRevisionRef.current = saved.revision;
        }
      } else if (res.status === 412) {
        const conflict = (await res.json()) as { currentRevision?: number; state?: Partial<PersistedStagingState> & { revision?: number } };
        if (typeof conflict?.currentRevision === "number") {
          stagingRevisionRef.current = conflict.currentRevision;
        }
        if (conflict?.state) {
          const serverItems = sanitizeStagedItems(conflict.state.items);
          setItems(serverItems);
        }
      }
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
      const data = (await res.json()) as Partial<PersistedStagingState> & { revision?: number };
      if (typeof data?.revision === "number") {
        stagingRevisionRef.current = data.revision;
      }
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
          if (data?.generate && typeof data.generate === "object") {
            setGenThumbnails(Boolean(data.generate.thumbnails));
            setGenPreviews(Boolean(data.generate.previews));
            setGenSprites(Boolean(data.generate.sprites));
            setGenPhashes(Boolean(data.generate.phashes));
            setGenMd5(Boolean(data.generate.md5));
          }
          saveCachedStaging({
            inputText: serverText,
            dismissedUrls: Array.isArray(data?.dismissedUrls) ? data.dismissedUrls : [],
            items: serverItems,
            defaultEntity: (data?.defaultEntity as DownloadEntityType) || "auto",
            autoApplyMetadata: typeof data?.autoApplyMetadata === "boolean" ? data.autoApplyMetadata : true,
            allowDuplicates: typeof data?.allowDuplicates === "boolean" ? data.allowDuplicates : false,
            generate: data?.generate ?? initialGen,
            updatedAt: data?.updatedAt,
          });
        } else if (data?.generate && typeof data.generate === "object") {
          setGenThumbnails(Boolean(data.generate.thumbnails));
          setGenPreviews(Boolean(data.generate.previews));
          setGenSprites(Boolean(data.generate.sprites));
          setGenPhashes(Boolean(data.generate.phashes));
          setGenMd5(Boolean(data.generate.md5));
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

  const currentGenerateOptions = useMemo<PersistedGenerateOptions>(
    () => ({
      thumbnails: genThumbnails,
      previews: genPreviews,
      sprites: genSprites,
      phashes: genPhashes,
      md5: genMd5,
    }),
    [genThumbnails, genPreviews, genSprites, genPhashes, genMd5]
  );

  useEffect(() => {
    const payload: PersistedStagingState = {
      inputText,
      dismissedUrls: Array.from(dismissedUrls),
      items: items.map((i) => (i.status === "inspecting" ? { ...i, status: "pending" } : i)),
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
      generate: currentGenerateOptions,
    };
    saveCachedStaging(payload);

    if (!stagingHydratedRef.current) return;
    const timer = window.setTimeout(() => {
      void persistStagingToServer(payload);
    }, 500);
    return () => window.clearTimeout(timer);
  }, [
    inputText,
    dismissedUrls,
    items,
    defaultEntity,
    autoApplyMetadata,
    allowDuplicates,
    currentGenerateOptions,
    persistStagingToServer,
  ]);

  const handleApplyGenerateOptions = async () => {
    setIsApplyingGenerate(true);
    setGenerateFeedback(null);
    try {
      await persistStagingToServer({
        inputText,
        dismissedUrls: Array.from(dismissedUrls),
        items: items.map((i) => (i.status === "inspecting" ? { ...i, status: "pending" } : i)),
        defaultEntity,
        autoApplyMetadata,
        allowDuplicates,
        generate: currentGenerateOptions,
      });

      const res = await extensionFetch("/api/ext/batch-downloader/queue/generate-options", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(currentGenerateOptions),
      });
      if (res.ok) {
        const nextQueue = await res.json();
        applyQueueState(nextQueue);
        setGenerateFeedback(
          nextQueue.runningCount > 0 || nextQueue.pendingCount > 0
            ? "Applied — takes effect after current download"
            : "Saved for future downloads"
        );
      } else {
        setGenerateFeedback("Saved locally (queue update failed)");
      }
    } catch {
      setGenerateFeedback("Saved locally (network error)");
    } finally {
      setIsApplyingGenerate(false);
    }
  };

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

  // Extract URLs currently typed/pasted in the input box (staged only when submitted)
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
    return Array.from(new Set(cleaned));
  }, [inputText]);

  // Update targetEntity on existing staged items when defaultEntity changes
  useEffect(() => {
    setItems((prevItems) => {
      let changed = false;
      const next = prevItems.map((existing) => {
        if (existing.manualEntityOverride) return existing;
        const effectiveTarget =
          defaultEntity === "auto"
            ? ((existing.detectedEntity as ParsedUrlItem["targetEntity"]) || "Video")
            : defaultEntity;
        if (existing.targetEntity === effectiveTarget) return existing;
        changed = true;
        return { ...existing, targetEntity: effectiveTarget };
      });
      return changed ? next : prevItems;
    });
  }, [defaultEntity]);

  const stageUrlsFromInput = useCallback((): ParsedUrlItem[] => {
    if (extractedUrls.length === 0) return items;

    const existingKeys = new Set(items.map((item) => item.rawUrl.toLowerCase()));
    const additions: ParsedUrlItem[] = [];
    for (const url of extractedUrls) {
      if (existingKeys.has(url.toLowerCase())) continue;
      existingKeys.add(url.toLowerCase());
      additions.push({
        id: url,
        rawUrl: url,
        normalizedUrl: url,
        companionTarget: isXStatusUrl(url) ? "x-archive" : null,
        targetEntity: defaultEntity === "auto" ? "Video" : defaultEntity,
        status: "pending",
      });
    }

    const nextItems = additions.length > 0 ? [...items, ...additions] : items;
    stagingDirtyRef.current = true;
    setItems(nextItems);
    setInputTextState("");
    setDismissedUrls(new Set());
    void persistStagingToServer({
      inputText: "",
      dismissedUrls: [],
      items: nextItems,
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
    return nextItems;
  }, [
    extractedUrls,
    items,
    defaultEntity,
    autoApplyMetadata,
    allowDuplicates,
    persistStagingToServer,
  ]);

  const cancelInspection = useCallback(() => {
    if (inspectAbortRef.current) {
      inspectAbortRef.current.abort();
      inspectAbortRef.current = null;
    }
    setItems((prev) =>
      prev.map((item) =>
        item.status === "inspecting"
          ? { ...item, status: "pending", statusMessage: "Inspection stopped — click Retry" }
          : item
      )
    );
    setIsInspecting(false);
  }, []);

  // Preflight inspection with per-URL timeout and abort support so stalled requests never lock the UI
  const inspectUrls = async (subset?: ParsedUrlItem[]) => {
    const targetItems = subset
      ? subset
      : extractedUrls.length > 0
      ? stageUrlsFromInput()
      : items;
    if (targetItems.length === 0) return;

    if (inspectAbortRef.current) {
      inspectAbortRef.current.abort();
    }
    const runAbort = new AbortController();
    inspectAbortRef.current = runAbort;
    setIsInspecting(true);

    const targetRawSet = new Set(targetItems.map((i) => i.rawUrl));
    setItems((prev) =>
      prev.map((item) =>
        targetRawSet.has(item.rawUrl)
          ? { ...item, status: "inspecting" as const, statusMessage: undefined }
          : item
      )
    );

    const snapshot = targetItems.map((item) => ({ ...item, status: "inspecting" as const }));
    const concurrency = Math.min(4, snapshot.length);
    let cursor = 0;

    const updateOne = (rawUrl: string, patch: Partial<ParsedUrlItem>) => {
      setItems((prev) =>
        prev.map((item) => (item.rawUrl === rawUrl ? { ...item, ...patch } : item))
      );
    };

    const fetchWithTimeout = async (url: string, init: RequestInit, timeoutMs: number) => {
      const itemAbort = new AbortController();
      const onParentAbort = () => itemAbort.abort();
      runAbort.signal.addEventListener("abort", onParentAbort, { once: true });
      const timer = window.setTimeout(() => itemAbort.abort(), timeoutMs);
      try {
        return await extensionFetch(url, { ...init, signal: itemAbort.signal });
      } finally {
        window.clearTimeout(timer);
        runAbort.signal.removeEventListener("abort", onParentAbort);
      }
    };

    const worker = async () => {
      while (cursor < snapshot.length && !runAbort.signal.aborted) {
        const index = cursor++;
        const item = snapshot[index];
        try {
          const res = await fetchWithTimeout(
            "/api/ext/batch-downloader/match",
            {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({ urls: [item.rawUrl] }),
            },
            35000
          );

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
                const preflightRes = await fetchWithTimeout(
                  "/api/system/downloaders/preflight",
                  {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ url: normalizedUrl, entity: targetEntity }),
                  },
                  12000
                );
                if (preflightRes.ok) {
                  const preflight = await preflightRes.json();
                  isDuplicate = Boolean(preflight.isDuplicate);
                  duplicateReason = preflight.duplicateReason || undefined;
                }
              } catch {
                // ignore preflight failure/timeout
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
              status: matched?.error ? "error" : "unsupported",
              statusMessage: matched?.error || "No downloader matched this URL",
            });
          }
        } catch (err: any) {
          if (runAbort.signal.aborted) {
            updateOne(item.rawUrl, {
              status: "pending",
              statusMessage: "Inspection stopped — click Retry",
            });
          } else if (err?.name === "AbortError") {
            updateOne(item.rawUrl, {
              status: "error",
              statusMessage: "Inspection timed out — click Retry",
            });
          } else {
            updateOne(item.rawUrl, {
              status: "error",
              statusMessage: err?.message || "Failed to inspect URL",
            });
          }
        }
      }
    };

    try {
      await Promise.all(Array.from({ length: concurrency }, () => worker()));
    } finally {
      if (inspectAbortRef.current === runAbort) {
        inspectAbortRef.current = null;
        setIsInspecting(false);
      }
    }
  };

  const inspectPendingOrFailed = () => {
    const retryable = items.filter((i) => i.status === "pending" || i.status === "error" || i.status === "inspecting");
    if (retryable.length > 0) {
      void inspectUrls(retryable);
    }
  };

  const removeItems = (rawUrls: string[]) => {
    if (rawUrls.length === 0) return;
    const removeSet = new Set(rawUrls);
    const nextItems = items.filter((item) => !removeSet.has(item.rawUrl));
    stagingDirtyRef.current = true;
    setItems(nextItems);
    void persistStagingToServer({
      inputText,
      dismissedUrls: [],
      items: nextItems,
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
  };

  const removeItem = (rawUrl: string) => {
    const nextItems = items.filter((item) => item.rawUrl !== rawUrl);
    stagingDirtyRef.current = true;
    setItems(nextItems);
    void persistStagingToServer({
      inputText,
      dismissedUrls: [],
      items: nextItems,
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
  };

  const removeUnsupported = () => {
    const nextItems = items.filter((i) => i.status !== "unsupported" && i.status !== "error");
    if (nextItems.length === items.length) return;
    stagingDirtyRef.current = true;
    setItems(nextItems);
    void persistStagingToServer({
      inputText,
      dismissedUrls: [],
      items: nextItems,
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
  };

  const removeDuplicates = () => {
    const nextItems = items.filter((i) => !i.isDuplicate);
    if (nextItems.length === items.length) return;
    stagingDirtyRef.current = true;
    setItems(nextItems);
    void persistStagingToServer({
      inputText,
      dismissedUrls: [],
      items: nextItems,
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
  };

  const clearStagedItems = () => {
    if (items.length === 0) return;
    stagingDirtyRef.current = true;
    setItems([]);
    setDismissedUrls(new Set());
    void persistStagingToServer({
      inputText,
      dismissedUrls: [],
      items: [],
      defaultEntity,
      autoApplyMetadata,
      allowDuplicates,
    });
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
          stagingDirtyRef.current = true;
          setItems(remainingItems);
          void persistStagingToServer({
            inputText,
            dismissedUrls: [],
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

  const handleSaveQueueItemsForLater = async (qItems: PersistentQueueItem[]) => {
    if (qItems.length === 0) return;
    setIsSavingForLater(true);
    try {
      const res = await extensionFetch("/api/ext/batch-downloader/saved", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          items: qItems.map((qItem) => ({
            url: qItem.url,
            title: qItem.label && !qItem.label.startsWith("Forward to x-archive") ? qItem.label : undefined,
            entityType: qItem.entity,
            downloaderId: qItem.downloaderId,
            downloaderName: qItem.downloaderName,
            qualityId: qItem.qualityId || undefined,
          })),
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

  const handleSaveQueueItemForLater = async (qItem: PersistentQueueItem) =>
    handleSaveQueueItemsForLater([qItem]);

  const handleAddToQueue = async (autoStart = true, subset?: ParsedUrlItem[]) => {
    const sourceItems = subset ?? items;
    const eligibleItems = sourceItems.filter(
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

        stagingDirtyRef.current = true;
        setItems(remainingItems);
        void persistStagingToServer({
          inputText,
          dismissedUrls: [],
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

  const handleBulkQueueSkip = async (itemIds: string[]) => {
    let latest: PersistentQueueState | null = null;
    for (const id of itemIds) {
      const res = await extensionFetch(`/api/ext/batch-downloader/queue/skip/${encodeURIComponent(id)}`, { method: "POST" });
      if (res.ok) latest = await res.json();
    }
    if (latest) applyQueueState(latest);
  };

  const handleBulkQueueRetry = async (itemIds: string[]) => {
    let latest: PersistentQueueState | null = null;
    for (const id of itemIds) {
      const res = await extensionFetch(`/api/ext/batch-downloader/queue/retry/${encodeURIComponent(id)}`, { method: "POST" });
      if (res.ok) latest = await res.json();
    }
    if (latest) applyQueueState(latest);
  };

  const handleBulkQueueRemove = async (itemIds: string[]) => {
    let latest: PersistentQueueState | null = null;
    for (const id of itemIds) {
      const res = await extensionFetch(`/api/ext/batch-downloader/queue/${encodeURIComponent(id)}`, { method: "DELETE" });
      if (res.ok) latest = await res.json();
    }
    if (latest) applyQueueState(latest);
  };

  const handleReorderQueue = async (
    itemIds: string[],
    action: "move-top" | "move-bottom" | "move-up" | "move-down" | "move-before" | "move-after",
    targetItemId?: string
  ) => {
    if (itemIds.length === 0) return;
    const res = await extensionFetch("/api/ext/batch-downloader/queue/reorder", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ itemIds, action, targetItemId }),
    });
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
          selectedTags={selectedTags}
          setSelectedTags={setSelectedTags}
          selectedStudioId={selectedStudioId}
          setSelectedStudioId={setSelectedStudioId}
          selectedGroupId={selectedGroupId}
          setSelectedGroupId={setSelectedGroupId}
          selectedPerformers={selectedPerformers}
          setSelectedPerformers={setSelectedPerformers}
          genThumbnails={genThumbnails}
          setGenThumbnails={(val) => {
            stagingDirtyRef.current = true;
            setGenerateFeedback(null);
            setGenThumbnails(val);
          }}
          genPreviews={genPreviews}
          setGenPreviews={(val) => {
            stagingDirtyRef.current = true;
            setGenerateFeedback(null);
            setGenPreviews(val);
          }}
          genSprites={genSprites}
          setGenSprites={(val) => {
            stagingDirtyRef.current = true;
            setGenerateFeedback(null);
            setGenSprites(val);
          }}
          genPhashes={genPhashes}
          setGenPhashes={(val) => {
            stagingDirtyRef.current = true;
            setGenerateFeedback(null);
            setGenPhashes(val);
          }}
          genMd5={genMd5}
          setGenMd5={(val) => {
            stagingDirtyRef.current = true;
            setGenerateFeedback(null);
            setGenMd5(val);
          }}
          onApplyGenerateOptions={handleApplyGenerateOptions}
          isApplyingGenerate={isApplyingGenerate}
          generateFeedback={generateFeedback}
          submitSummary={submitSummary}
          setSubmitSummary={setSubmitSummary}
          unsupportedCount={unsupportedCount}
          duplicateCount={duplicateCount}
          removeItem={removeItem}
          removeItems={removeItems}
          removeUnsupported={removeUnsupported}
          removeDuplicates={removeDuplicates}
          clearStagedItems={clearStagedItems}
          detectedInputCount={extractedUrls.length}
          onStageInputUrls={stageUrlsFromInput}
          onInspectUrls={inspectUrls}
          onInspectPendingOrFailed={inspectPendingOrFailed}
          onCancelInspection={cancelInspection}
          onQueueSelected={(selected, autoStart) => void handleAddToQueue(autoStart, selected)}
          isInspecting={isInspecting}
          isSubmitting={isSubmitting}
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
          onBulkSkipItems={handleBulkQueueSkip}
          onBulkRetryItems={handleBulkQueueRetry}
          onBulkRemoveItems={handleBulkQueueRemove}
          onReorderItems={handleReorderQueue}
          onClearQueue={handleClearQueue}
          onSaveQueueItemForLater={handleSaveQueueItemForLater}
          onSaveQueueItemsForLater={handleSaveQueueItemsForLater}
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
