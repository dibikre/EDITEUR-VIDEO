import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  ChevronLeft,
  ChevronRight,
  Download,
  Film,
  FolderOpen,
  Magnet,
  Pause,
  Play,
  Redo2,
  Scissors,
  Settings,
  Trash2,
  Undo2,
  Volume2,
  VolumeX,
  ZoomIn,
  ZoomOut,
  Maximize2,
  Loader2,
  ArrowLeftToLine,
  ArrowRightToLine,
} from 'lucide-react';
import type {
  AppSettings,
  CompileStatusResponse,
  ExportMode,
  ExportStatusResponse,
  LoadedVideo,
  MediaInfo,
  Segment,
  SpriteStatus,
} from './types';
import { SeekBar } from './components/SeekBar';
import { Timeline } from './components/Timeline';
import { SegmentsPanel } from './components/SegmentsPanel';
import { VideosListPanel } from './components/VideosListPanel';
import { SettingsModal } from './components/SettingsModal';
import { formatTimecode, snapToNearestKeyframe } from './utils/timecode';

const MIN_SEGMENT_DURATION = 0.1;
const MAX_HISTORY = 200;
const SETTINGS_STORAGE_KEY = 'videosplitter_settings_v1';

const DEFAULT_SETTINGS: AppSettings = {
  deleteCompilationVideosAfterSave: false,
  compileResolution: 'first',
};

function loadInitialSettings(): AppSettings {
  try {
    const raw = localStorage.getItem(SETTINGS_STORAGE_KEY);
    if (!raw) return DEFAULT_SETTINGS;
    const parsed = JSON.parse(raw) as Partial<AppSettings>;
    return {
      deleteCompilationVideosAfterSave: Boolean(parsed.deleteCompilationVideosAfterSave),
      compileResolution:
        parsed.compileResolution === 'max' ||
        parsed.compileResolution === '1080p' ||
        parsed.compileResolution === '720p'
          ? parsed.compileResolution
          : 'first',
    };
  } catch {
    return DEFAULT_SETTINGS;
  }
}

function createSegmentId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `seg_${Date.now()}_${Math.random().toString(36).slice(2, 8)}`;
}

function cloneSegments(list: Segment[]): Segment[] {
  return list.map((s) => ({ ...s }));
}

export function App() {
  const videoRef = useRef<HTMLVideoElement>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  const historyMapRef = useRef<Map<string, { past: Segment[][]; future: Segment[][] }>>(new Map());

  const [videos, setVideos] = useState<LoadedVideo[]>([]);
  const videosRef = useRef<LoadedVideo[]>([]);
  videosRef.current = videos;

  const [activeVideoId, setActiveVideoId] = useState<string | null>(null);
  const activeVideoIdRef = useRef<string | null>(null);
  activeVideoIdRef.current = activeVideoId;

  const [isLoadingMedia, setIsLoadingMedia] = useState(false);
  const [isDraggingFile, setIsDraggingFile] = useState(false);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [statusNotice, setStatusNotice] = useState<string | null>(null);

  // Playback state
  const [isPlaying, setIsPlaying] = useState(false);
  const [volume, setVolume] = useState(1);
  const [isMuted, setIsMuted] = useState(false);
  const [playbackRate, setPlaybackRate] = useState(1);

  // Editing state
  const [snapToKeyframes, setSnapToKeyframes] = useState(true);
  const [canUndo, setCanUndo] = useState(false);
  const [canRedo, setCanRedo] = useState(false);

  // Export (single video split) state
  const [exportMode, setExportMode] = useState<ExportMode>('fast');
  const [crf, setCrf] = useState(18);
  const [template, setTemplate] = useState('{nom}_part{NN}');
  const [exportJobId, setExportJobId] = useState<string | null>(null);
  const [exportStatus, setExportStatus] = useState<ExportStatusResponse | null>(null);
  const [isExporting, setIsExporting] = useState(false);

  // Compilation state
  const [compileOutputName, setCompileOutputName] = useState('compilation');
  const [compileJobId, setCompileJobId] = useState<string | null>(null);
  const [compileStatus, setCompileStatus] = useState<CompileStatusResponse | null>(null);
  const [isCompiling, setIsCompiling] = useState(false);
  const handledCompileJobRef = useRef<string | null>(null);

  // Settings state
  const [settings, setSettings] = useState<AppSettings>(loadInitialSettings);
  const settingsRef = useRef<AppSettings>(settings);
  settingsRef.current = settings;
  const [isSettingsOpen, setIsSettingsOpen] = useState(false);

  const handleChangeSettings = useCallback((next: AppSettings) => {
    setSettings(next);
    try {
      localStorage.setItem(SETTINGS_STORAGE_KEY, JSON.stringify(next));
    } catch {
      // Ignore storage quota errors
    }
  }, []);

  const activeVideo = useMemo(
    () => videos.find((v) => v.media.id === activeVideoId) ?? null,
    [videos, activeVideoId],
  );

  const media = activeVideo?.media ?? null;
  const streamUrl = activeVideo?.streamUrl ?? null;
  const spriteStatus = activeVideo?.spriteStatus ?? null;
  const segments = activeVideo?.segments ?? [];
  const selectedSegmentId = activeVideo?.selectedSegmentId ?? null;
  const currentTime = activeVideo?.currentTime ?? 0;
  const zoom = activeVideo?.zoom ?? 1;
  const duration = media?.duration ?? 0;

  const getHistoryFor = (videoId: string) => {
    let entry = historyMapRef.current.get(videoId);
    if (!entry) {
      entry = { past: [], future: [] };
      historyMapRef.current.set(videoId, entry);
    }
    return entry;
  };

  const syncHistoryFlags = useCallback((videoId: string | null) => {
    if (!videoId) {
      setCanUndo(false);
      setCanRedo(false);
      return;
    }
    const entry = historyMapRef.current.get(videoId);
    setCanUndo((entry?.past.length ?? 0) > 0);
    setCanRedo((entry?.future.length ?? 0) > 0);
  }, []);

  const updateVideoById = useCallback(
    (videoId: string, updater: (video: LoadedVideo) => LoadedVideo) => {
      setVideos((prev) => prev.map((v) => (v.media.id === videoId ? updater(v) : v)));
    },
    [],
  );

  const commitSegments = useCallback(
    (next: Segment[], prevSnapshot?: Segment[], nextSelectedId?: string | null) => {
      const vidId = activeVideoIdRef.current;
      if (!vidId) return;
      const currentVid = videosRef.current.find((v) => v.media.id === vidId);
      if (!currentVid) return;

      const snapshot = prevSnapshot ?? currentVid.segments;
      const entry = getHistoryFor(vidId);
      entry.past.push(cloneSegments(snapshot));
      if (entry.past.length > MAX_HISTORY) {
        entry.past.shift();
      }
      entry.future = [];
      syncHistoryFlags(vidId);

      updateVideoById(vidId, (v) => ({
        ...v,
        segments: next,
        selectedSegmentId:
          nextSelectedId !== undefined
            ? nextSelectedId
            : next.some((s) => s.id === v.selectedSegmentId)
              ? v.selectedSegmentId
              : (next[0]?.id ?? null),
      }));
    },
    [syncHistoryFlags, updateVideoById],
  );

  const handleUndo = useCallback(() => {
    const vidId = activeVideoIdRef.current;
    if (!vidId) return;
    const currentVid = videosRef.current.find((v) => v.media.id === vidId);
    if (!currentVid) return;

    const entry = getHistoryFor(vidId);
    const prev = entry.past.pop();
    if (!prev) return;

    entry.future.push(cloneSegments(currentVid.segments));
    syncHistoryFlags(vidId);

    updateVideoById(vidId, (v) => ({
      ...v,
      segments: prev,
      selectedSegmentId: prev.some((s) => s.id === v.selectedSegmentId)
        ? v.selectedSegmentId
        : (prev[0]?.id ?? null),
    }));
  }, [syncHistoryFlags, updateVideoById]);

  const handleRedo = useCallback(() => {
    const vidId = activeVideoIdRef.current;
    if (!vidId) return;
    const currentVid = videosRef.current.find((v) => v.media.id === vidId);
    if (!currentVid) return;

    const entry = getHistoryFor(vidId);
    const next = entry.future.pop();
    if (!next) return;

    entry.past.push(cloneSegments(currentVid.segments));
    syncHistoryFlags(vidId);

    updateVideoById(vidId, (v) => ({
      ...v,
      segments: next,
      selectedSegmentId: next.some((s) => s.id === v.selectedSegmentId)
        ? v.selectedSegmentId
        : (next[0]?.id ?? null),
    }));
  }, [syncHistoryFlags, updateVideoById]);

  // Smooth playhead animation frame loop while playing
  useEffect(() => {
    if (!isPlaying) return;
    let rafId = 0;
    const tick = () => {
      const vid = videoRef.current;
      const vidId = activeVideoIdRef.current;
      if (vid && vidId) {
        const t = vid.currentTime;
        setVideos((prev) =>
          prev.map((v) => (v.media.id === vidId ? { ...v, currentTime: t } : v)),
        );
      }
      rafId = requestAnimationFrame(tick);
    };
    rafId = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(rafId);
  }, [isPlaying]);

  // Poll sprite sheet generation for any video whose sprites aren't done
  const pendingSpriteIdsKey = videos
    .filter((v) => !v.spriteStatus?.done)
    .map((v) => v.media.id)
    .join(',');

  useEffect(() => {
    if (!pendingSpriteIdsKey) return;
    const pendingIds = pendingSpriteIdsKey.split(',').filter(Boolean);
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;

    const pollAll = async () => {
      let anyStillPending = false;
      await Promise.all(
        pendingIds.map(async (id) => {
          try {
            const res = await fetch(`/api/videos/${id}/sprites`);
            if (!res.ok) return;
            const data = (await res.json()) as SpriteStatus;
            if (cancelled) return;
            setVideos((prev) =>
              prev.map((v) => (v.media.id === id ? { ...v, spriteStatus: data } : v)),
            );
            if (!data.done) {
              anyStillPending = true;
            }
          } catch {
            anyStillPending = true;
          }
        }),
      );
      if (!cancelled && anyStillPending) {
        timer = setTimeout(pollAll, 800);
      }
    };

    void pollAll();
    return () => {
      cancelled = true;
      if (timer) clearTimeout(timer);
    };
  }, [pendingSpriteIdsKey]);

  // Poll single-video export job status
  useEffect(() => {
    if (!exportJobId) return;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;

    const poll = async () => {
      try {
        const res = await fetch(`/api/export/${exportJobId}/status`);
        if (!res.ok) return;
        const data = (await res.json()) as ExportStatusResponse;
        if (cancelled) return;
        setExportStatus(data);
        if (data.done) {
          setIsExporting(false);
        } else {
          timer = setTimeout(poll, 400);
        }
      } catch {
        if (!cancelled) {
          timer = setTimeout(poll, 800);
        }
      }
    };

    void poll();
    return () => {
      cancelled = true;
      if (timer) clearTimeout(timer);
    };
  }, [exportJobId]);

  const removeVideosFromWorkspace = useCallback(
    async (idsToRemove: string[]) => {
      if (idsToRemove.length === 0) return;
      const removeSet = new Set(idsToRemove);

      await Promise.all(
        idsToRemove.map((id) =>
          fetch(`/api/videos/${id}`, { method: 'DELETE' }).catch(() => {}),
        ),
      );

      for (const id of idsToRemove) {
        historyMapRef.current.delete(id);
      }

      const currentActiveId = activeVideoIdRef.current;
      const remaining = videosRef.current.filter((v) => !removeSet.has(v.media.id));

      if (currentActiveId && removeSet.has(currentActiveId)) {
        const vid = videoRef.current;
        if (vid) {
          vid.pause();
          vid.removeAttribute('src');
          vid.load();
        }
        setIsPlaying(false);
        const nextActive = remaining[0]?.media.id ?? null;
        setActiveVideoId(nextActive);
        syncHistoryFlags(nextActive);
      }

      setVideos(remaining);
    },
    [syncHistoryFlags],
  );

  // Poll compilation job status
  useEffect(() => {
    if (!compileJobId) return;
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | null = null;

    const poll = async () => {
      try {
        const res = await fetch(`/api/compile/${compileJobId}/status`);
        if (!res.ok) return;
        const data = (await res.json()) as CompileStatusResponse;
        if (cancelled) return;
        setCompileStatus(data);
        if (data.done) {
          setIsCompiling(false);
          if (
            data.status === 'completed' &&
            data.downloadUrl &&
            handledCompileJobRef.current !== data.jobId
          ) {
            handledCompileJobRef.current = data.jobId;

            // Trigger download/save of the compiled video
            const link = document.createElement('a');
            link.href = data.downloadUrl;
            link.download = data.fileName;
            document.body.appendChild(link);
            link.click();
            link.remove();

            if (settingsRef.current.deleteCompilationVideosAfterSave) {
              const count = data.videoIds.length;
              await removeVideosFromWorkspace(data.videoIds);
              if (!cancelled) {
                setStatusNotice(
                  `Compilation enregistrée (${data.fileName}) — ${count} vidéo(s) source supprimée(s).`,
                );
              }
            } else {
              setStatusNotice(`Compilation prête et enregistrée (${data.fileName}).`);
            }
          }
        } else {
          timer = setTimeout(poll, 400);
        }
      } catch {
        if (!cancelled) {
          timer = setTimeout(poll, 800);
        }
      }
    };

    void poll();
    return () => {
      cancelled = true;
      if (timer) clearTimeout(timer);
    };
  }, [compileJobId, removeVideosFromWorkspace]);

  const appendLoadedMedia = useCallback(
    (loadedMedia: MediaInfo, url: string, activateIfEmpty = true) => {
      const initialSegment: Segment = {
        id: createSegmentId(),
        name: 'Segment 1',
        start: 0,
        end: loadedMedia.duration,
        enabled: true,
      };
      const newEntry: LoadedVideo = {
        media: loadedMedia,
        streamUrl: url,
        spriteStatus: null,
        segments: [initialSegment],
        selectedSegmentId: initialSegment.id,
        currentTime: 0,
        zoom: 1,
        includedInCompilation: true,
      };
      historyMapRef.current.set(loadedMedia.id, { past: [], future: [] });

      setVideos((prev) => [...prev, newEntry]);
      if (activateIfEmpty && !activeVideoIdRef.current) {
        activeVideoIdRef.current = loadedMedia.id;
        setActiveVideoId(loadedMedia.id);
        setIsPlaying(false);
        syncHistoryFlags(loadedMedia.id);
      }
      setErrorMessage(null);
    },
    [syncHistoryFlags],
  );

  const handleSelectVideo = useCallback(
    (videoId: string) => {
      if (videoId === activeVideoIdRef.current) return;
      const vid = videoRef.current;
      if (vid) {
        vid.pause();
      }
      setIsPlaying(false);
      setActiveVideoId(videoId);
      syncHistoryFlags(videoId);
    },
    [syncHistoryFlags],
  );

  const handleRemoveVideo = useCallback(
    async (videoId: string) => {
      await removeVideosFromWorkspace([videoId]);
    },
    [removeVideosFromWorkspace],
  );

  const handleToggleInclude = useCallback(
    (videoId: string) => {
      updateVideoById(videoId, (v) => ({
        ...v,
        includedInCompilation: !v.includedInCompilation,
      }));
    },
    [updateVideoById],
  );

  const handleReorderVideos = useCallback((fromIndex: number, toIndex: number) => {
    setVideos((prev) => {
      if (
        fromIndex < 0 ||
        toIndex < 0 ||
        fromIndex >= prev.length ||
        toIndex >= prev.length ||
        fromIndex === toIndex
      ) {
        return prev;
      }
      const next = [...prev];
      const [moved] = next.splice(fromIndex, 1);
      if (!moved) return prev;
      next.splice(toIndex, 0, moved);
      return next;
    });
  }, []);

  const handleClearAllVideos = async () => {
    const vid = videoRef.current;
    if (vid) {
      vid.pause();
      vid.removeAttribute('src');
      vid.load();
    }

    if (isExporting && exportJobId) {
      try {
        await fetch(`/api/export/${exportJobId}/cancel`, { method: 'POST' });
      } catch {
        // Ignore
      }
    }

    if (isCompiling && compileJobId) {
      try {
        await fetch(`/api/compile/${compileJobId}/cancel`, { method: 'POST' });
      } catch {
        // Ignore
      }
    }

    await Promise.all(
      videos.map((v) => fetch(`/api/videos/${v.media.id}`, { method: 'DELETE' }).catch(() => {})),
    );

    historyMapRef.current.clear();
    setVideos([]);
    setActiveVideoId(null);
    setIsPlaying(false);
    setExportJobId(null);
    setExportStatus(null);
    setIsExporting(false);
    setCompileJobId(null);
    setCompileStatus(null);
    setIsCompiling(false);
    setErrorMessage(null);
    setStatusNotice(null);
    syncHistoryFlags(null);
  };

  const handleUploadFiles = async (fileList: FileList | File[]) => {
    const files = Array.from(fileList);
    if (files.length === 0) return;

    setIsLoadingMedia(true);
    setErrorMessage(null);
    const errors: string[] = [];
    let addedCount = 0;

    try {
      for (let i = 0; i < files.length; i++) {
        const file = files[i]!;
        setStatusNotice(
          files.length > 1
            ? `Chargement (${i + 1}/${files.length}) : ${file.name}…`
            : `Chargement de ${file.name}…`,
        );

        try {
          const formData = new FormData();
          formData.append('video', file);
          const res = await fetch('/api/videos/upload', {
            method: 'POST',
            body: formData,
          });
          const data = (await res.json()) as {
            media?: MediaInfo;
            streamUrl?: string;
            error?: string;
          };
          if (!res.ok || !data.media || !data.streamUrl) {
            throw new Error(data.error || `Impossible de charger ${file.name}.`);
          }
          appendLoadedMedia(data.media, data.streamUrl, true);
          addedCount += 1;
        } catch (err) {
          errors.push(err instanceof Error ? err.message : `Erreur sur ${file.name}`);
        }
      }

      if (addedCount > 0) {
        setStatusNotice(
          addedCount > 1
            ? `${addedCount} vidéos ajoutées à la compilation.`
            : `Vidéo ajoutée à la liste.`,
        );
      } else {
        setStatusNotice(null);
      }

      if (errors.length > 0) {
        setErrorMessage(errors.join(' • '));
      }
    } finally {
      setIsLoadingMedia(false);
    }
  };

  const handleLoadDemo = async () => {
    setIsLoadingMedia(true);
    setErrorMessage(null);
    setStatusNotice('Génération de la vidéo de démonstration…');
    try {
      const res = await fetch('/api/videos/demo', { method: 'POST' });
      const data = (await res.json()) as { media?: MediaInfo; streamUrl?: string; error?: string };
      if (!res.ok || !data.media || !data.streamUrl) {
        throw new Error(data.error || 'Échec de génération de la vidéo démo.');
      }
      appendLoadedMedia(data.media, data.streamUrl, true);
      setStatusNotice('Vidéo de démonstration ajoutée.');
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : 'Erreur de génération démo.');
      setStatusNotice(null);
    } finally {
      setIsLoadingMedia(false);
    }
  };

  const seekTo = useCallback(
    (targetTime: number) => {
      const vidId = activeVideoIdRef.current;
      if (!vidId || duration <= 0) return;
      const clamped = Math.max(0, Math.min(duration, targetTime));
      updateVideoById(vidId, (v) => ({ ...v, currentTime: clamped }));
      const vid = videoRef.current;
      if (vid && Number.isFinite(clamped)) {
        vid.currentTime = clamped;
      }
    },
    [duration, updateVideoById],
  );

  const togglePlayPause = useCallback(() => {
    const vid = videoRef.current;
    if (!vid || !media) return;
    if (vid.paused) {
      void vid.play().catch(() => {});
    } else {
      vid.pause();
    }
  }, [media]);

  const stepFrame = useCallback(
    (deltaFrames: number) => {
      const vid = videoRef.current;
      if (!vid || !media) return;
      if (!vid.paused) vid.pause();
      const frameStep = 1 / Math.max(1, media.fps || 30);
      seekTo(vid.currentTime + deltaFrames * frameStep);
    },
    [media, seekTo],
  );

  // Sync video audio/rate properties when active video changes
  useEffect(() => {
    const vid = videoRef.current;
    if (!vid) return;
    vid.volume = volume;
    vid.muted = isMuted;
    vid.playbackRate = playbackRate;
  }, [volume, isMuted, playbackRate, streamUrl]);

  // Split segment at playhead
  const handleSplit = useCallback(() => {
    if (!media || duration <= 0) return;
    const rawCut = snapToKeyframes ? snapToNearestKeyframe(currentTime, media.keyframes) : currentTime;
    const idx = segments.findIndex((s) => rawCut >= s.start && rawCut <= s.end);
    if (idx === -1) return;
    const target = segments[idx]!;
    if (rawCut - target.start < MIN_SEGMENT_DURATION || target.end - rawCut < MIN_SEGMENT_DURATION) {
      setStatusNotice('Position trop proche d’un bord (durée minimale 0,1 s).');
      return;
    }

    const left: Segment = {
      ...target,
      end: rawCut,
    };
    const right: Segment = {
      id: createSegmentId(),
      name: `Segment ${segments.length + 1}`,
      start: rawCut,
      end: target.end,
      enabled: target.enabled,
    };

    const next = [...segments.slice(0, idx), left, right, ...segments.slice(idx + 1)];
    commitSegments(next, undefined, right.id);
    setStatusNotice(`Coupe ajoutée à ${formatTimecode(rawCut, true)}`);
  }, [media, duration, snapToKeyframes, currentTime, segments, commitSegments]);

  // Set In (I)
  const handleSetIn = useCallback(() => {
    if (!media || duration <= 0) return;
    const cut = snapToKeyframes ? snapToNearestKeyframe(currentTime, media.keyframes) : currentTime;
    const idx = segments.findIndex((s) => cut >= s.start && cut <= s.end);
    if (idx === -1) return;
    const target = segments[idx]!;

    if (idx === 0) {
      if (cut - target.start < MIN_SEGMENT_DURATION || target.end - cut < MIN_SEGMENT_DURATION) {
        setStatusNotice('Impossible de rogner le début ici (durée minimale 0,1 s).');
        return;
      }
      const trimmedOut: Segment = {
        id: createSegmentId(),
        name: 'Intro rognée',
        start: 0,
        end: cut,
        enabled: false,
      };
      const kept: Segment = {
        ...target,
        start: cut,
      };
      const next = [trimmedOut, kept, ...segments.slice(1)];
      commitSegments(next, undefined, kept.id);
      setStatusNotice(`Point d'entrée fixé à ${formatTimecode(cut, true)}`);
    } else {
      const prevSeg = segments[idx - 1]!;
      if (cut - prevSeg.start < MIN_SEGMENT_DURATION || target.end - cut < MIN_SEGMENT_DURATION) {
        setStatusNotice('Déplacement impossible (durée minimale 0,1 s).');
        return;
      }
      const next = cloneSegments(segments);
      next[idx - 1]!.end = cut;
      next[idx]!.start = cut;
      commitSegments(next);
      setStatusNotice(`Point d'entrée ajusté à ${formatTimecode(cut, true)}`);
    }
  }, [media, duration, snapToKeyframes, currentTime, segments, commitSegments]);

  // Set Out (O)
  const handleSetOut = useCallback(() => {
    if (!media || duration <= 0) return;
    const cut = snapToKeyframes ? snapToNearestKeyframe(currentTime, media.keyframes) : currentTime;
    const idx = segments.findIndex((s) => cut >= s.start && cut <= s.end);
    if (idx === -1) return;
    const target = segments[idx]!;

    if (idx === segments.length - 1) {
      if (cut - target.start < MIN_SEGMENT_DURATION || target.end - cut < MIN_SEGMENT_DURATION) {
        setStatusNotice('Impossible de rogner la fin ici (durée minimale 0,1 s).');
        return;
      }
      const kept: Segment = {
        ...target,
        end: cut,
      };
      const trimmedOut: Segment = {
        id: createSegmentId(),
        name: 'Fin rognée',
        start: cut,
        end: target.end,
        enabled: false,
      };
      const next = [...segments.slice(0, idx), kept, trimmedOut];
      commitSegments(next, undefined, kept.id);
      setStatusNotice(`Point de sortie fixé à ${formatTimecode(cut, true)}`);
    } else {
      const nextSeg = segments[idx + 1]!;
      if (cut - target.start < MIN_SEGMENT_DURATION || nextSeg.end - cut < MIN_SEGMENT_DURATION) {
        setStatusNotice('Déplacement impossible (durée minimale 0,1 s).');
        return;
      }
      const next = cloneSegments(segments);
      next[idx]!.end = cut;
      next[idx + 1]!.start = cut;
      commitSegments(next);
      setStatusNotice(`Point de sortie ajusté à ${formatTimecode(cut, true)}`);
    }
  }, [media, duration, snapToKeyframes, currentTime, segments, commitSegments]);

  // Remove cut marker (merge selected segment with previous or next)
  const handleRemoveMarker = useCallback(() => {
    if (segments.length <= 1) return;
    const idx = segments.findIndex((s) => s.id === selectedSegmentId);
    const mergeIdx = idx > 0 ? idx - 1 : 0;
    const left = segments[mergeIdx]!;
    const right = segments[mergeIdx + 1]!;
    const merged: Segment = {
      ...left,
      end: right.end,
      enabled: left.enabled || right.enabled,
    };
    const next = [...segments.slice(0, mergeIdx), merged, ...segments.slice(mergeIdx + 2)];
    commitSegments(next, undefined, merged.id);
    setStatusNotice('Marqueur supprimé et segments fusionnés.');
  }, [segments, selectedSegmentId, commitSegments]);

  // Dragging marker on timeline
  const markerDragStartSnapshotRef = useRef<Segment[] | null>(null);
  const handleMoveMarker = useCallback(
    (boundaryIndex: number, newTime: number, commit: boolean) => {
      const vidId = activeVideoIdRef.current;
      if (!vidId) return;

      setVideos((prev) =>
        prev.map((v) => {
          if (v.media.id !== vidId) return v;
          const current = v.segments;
          if (!markerDragStartSnapshotRef.current) {
            markerDragStartSnapshotRef.current = cloneSegments(current);
          }
          const left = current[boundaryIndex];
          const right = current[boundaryIndex + 1];
          if (!left || !right) return v;

          const minT = left.start + MIN_SEGMENT_DURATION;
          const maxT = right.end - MIN_SEGMENT_DURATION;
          const clamped = Math.max(minT, Math.min(maxT, newTime));

          const next = cloneSegments(current);
          next[boundaryIndex]!.end = clamped;
          next[boundaryIndex + 1]!.start = clamped;

          if (commit) {
            const snapshot = markerDragStartSnapshotRef.current;
            markerDragStartSnapshotRef.current = null;
            if (snapshot) {
              const entry = getHistoryFor(vidId);
              entry.past.push(snapshot);
              if (entry.past.length > MAX_HISTORY) {
                entry.past.shift();
              }
              entry.future = [];
              syncHistoryFlags(vidId);
            }
          }

          return { ...v, segments: next };
        }),
      );
    },
    [syncHistoryFlags],
  );

  const handleToggleSegment = useCallback(
    (id: string) => {
      const next = segments.map((s) => (s.id === id ? { ...s, enabled: !s.enabled } : s));
      commitSegments(next);
    },
    [segments, commitSegments],
  );

  const handleRenameSegment = useCallback((id: string, name: string) => {
    const vidId = activeVideoIdRef.current;
    if (!vidId) return;
    setVideos((prev) =>
      prev.map((v) =>
        v.media.id === vidId
          ? { ...v, segments: v.segments.map((s) => (s.id === id ? { ...s, name } : s)) }
          : v,
      ),
    );
  }, []);

  const handleSelectSegment = useCallback(
    (id: string) => {
      const vidId = activeVideoIdRef.current;
      if (!vidId) return;
      updateVideoById(vidId, (v) => ({ ...v, selectedSegmentId: id }));
      const seg = segments.find((s) => s.id === id);
      if (seg) {
        seekTo(seg.start);
      }
    },
    [segments, seekTo, updateVideoById],
  );

  const handleSetZoom = useCallback(
    (updater: number | ((z: number) => number)) => {
      const vidId = activeVideoIdRef.current;
      if (!vidId) return;
      updateVideoById(vidId, (v) => ({
        ...v,
        zoom: typeof updater === 'function' ? updater(v.zoom) : updater,
      }));
    },
    [updateVideoById],
  );

  const handleExport = async () => {
    if (!media) return;
    const enabledSegments = segments.filter((s) => s.enabled);
    if (enabledSegments.length === 0) {
      setErrorMessage('Aucun segment activé à exporter.');
      return;
    }

    setErrorMessage(null);
    setIsExporting(true);
    setExportStatus(null);

    try {
      const payload = {
        videoId: media.id,
        mode: exportMode,
        crf,
        template,
        segments: enabledSegments.map((seg, i) => ({
          id: seg.id,
          name: seg.name,
          start: seg.start,
          end: seg.end,
          index: i + 1,
        })),
      };

      const res = await fetch('/api/export', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      const data = (await res.json()) as { jobId?: string; error?: string };
      if (!res.ok || !data.jobId) {
        throw new Error(data.error || 'Impossible de démarrer l’export.');
      }
      setExportJobId(data.jobId);
    } catch (err) {
      setIsExporting(false);
      setErrorMessage(err instanceof Error ? err.message : 'Erreur au lancement de l’export.');
    }
  };

  const handleCancelExport = async () => {
    if (!exportJobId) return;
    try {
      await fetch(`/api/export/${exportJobId}/cancel`, { method: 'POST' });
    } catch {
      // Polling will update status
    }
  };

  const handleStartCompile = async () => {
    const included = videos.filter((v) => v.includedInCompilation);
    if (included.length === 0) {
      setErrorMessage('Sélectionnez au moins une vidéo à inclure dans la compilation.');
      return;
    }

    const items = included
      .map((v) => ({
        videoId: v.media.id,
        segments: v.segments
          .filter((s) => s.enabled)
          .map((s) => ({ start: s.start, end: s.end })),
      }))
      .filter((item) => item.segments.length > 0);

    if (items.length === 0) {
      setErrorMessage('Aucun segment activé dans les vidéos sélectionnées.');
      return;
    }

    setErrorMessage(null);
    setIsCompiling(true);
    setCompileStatus(null);
    handledCompileJobRef.current = null;
    setStatusNotice('Compilation en cours…');

    try {
      const res = await fetch('/api/compile', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          items,
          outputName: compileOutputName,
          crf,
          targetResolution: settings.compileResolution,
        }),
      });
      const data = (await res.json()) as { jobId?: string; error?: string };
      if (!res.ok || !data.jobId) {
        throw new Error(data.error || 'Impossible de lancer la compilation.');
      }
      setCompileJobId(data.jobId);
    } catch (err) {
      setIsCompiling(false);
      setStatusNotice(null);
      setErrorMessage(err instanceof Error ? err.message : 'Erreur au lancement de la compilation.');
    }
  };

  const handleCancelCompile = async () => {
    if (!compileJobId) return;
    try {
      await fetch(`/api/compile/${compileJobId}/cancel`, { method: 'POST' });
    } catch {
      // Polling will update status
    }
  };

  // Global keyboard shortcuts matching SPEC §5.2 & §5.6
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable)) {
        return;
      }

      if (e.code === 'Space') {
        e.preventDefault();
        togglePlayPause();
      } else if (e.key === 'ArrowLeft') {
        e.preventDefault();
        if (e.shiftKey) {
          seekTo(currentTime - 5);
        } else {
          stepFrame(-1);
        }
      } else if (e.key === 'ArrowRight') {
        e.preventDefault();
        if (e.shiftKey) {
          seekTo(currentTime + 5);
        } else {
          stepFrame(1);
        }
      } else if (e.key === 'Home') {
        e.preventDefault();
        seekTo(0);
      } else if (e.key === 'End') {
        e.preventDefault();
        seekTo(duration);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
        e.preventDefault();
        if (e.shiftKey) {
          handleRedo();
        } else {
          handleUndo();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'y') {
        e.preventDefault();
        handleRedo();
      } else if (!e.ctrlKey && !e.metaKey && !e.altKey) {
        const lower = e.key.toLowerCase();
        if (lower === 's') {
          e.preventDefault();
          handleSplit();
        } else if (lower === 'i') {
          e.preventDefault();
          handleSetIn();
        } else if (lower === 'o') {
          e.preventDefault();
          handleSetOut();
        } else if (lower === 'e' && selectedSegmentId) {
          e.preventDefault();
          handleToggleSegment(selectedSegmentId);
        }
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [
    togglePlayPause,
    seekTo,
    stepFrame,
    currentTime,
    duration,
    handleUndo,
    handleRedo,
    handleSplit,
    handleSetIn,
    handleSetOut,
    handleToggleSegment,
    selectedSegmentId,
  ]);

  const mediaSummary = useMemo(() => {
    if (!media) return null;
    return `${media.width}×${media.height} • ${media.fps} fps • ${media.videoCodec.toUpperCase()}${
      media.audioCodec ? ` / ${media.audioCodec.toUpperCase()}` : ''
    }`;
  }, [media]);

  const thumbnailStatusText = useMemo(() => {
    if (!media || !spriteStatus) return null;
    if (spriteStatus.error) return 'Vignettes indisponibles';
    if (spriteStatus.done) return `${spriteStatus.readySheets.length} planche(s) prête(s)`;
    return `Vignettes : ${Math.round(spriteStatus.progress * 100)}%`;
  }, [media, spriteStatus]);

  return (
    <div
      className="flex min-h-screen flex-col bg-[#121417] text-[#EDF0F5]"
      onDragOver={(e) => {
        if (!e.dataTransfer.types.includes('Files')) return;
        e.preventDefault();
        setIsDraggingFile(true);
      }}
      onDragLeave={(e) => {
        if (e.currentTarget === e.target) setIsDraggingFile(false);
      }}
      onDrop={(e) => {
        if (!e.dataTransfer.types.includes('Files')) return;
        e.preventDefault();
        setIsDraggingFile(false);
        const droppedFiles = e.dataTransfer.files ? Array.from(e.dataTransfer.files) : [];
        if (droppedFiles.length > 0) {
          void handleUploadFiles(droppedFiles);
        }
      }}
    >
      <input
        ref={fileInputRef}
        type="file"
        multiple
        accept="video/*,.mp4,.mkv,.mov,.avi,.webm,.m4v,.ts,.wmv,.flv,.mpg,.mpeg"
        className="sr-only"
        tabIndex={-1}
        aria-hidden="true"
        onChange={(e) => {
          const selectedFiles = e.target.files ? Array.from(e.target.files) : [];
          e.target.value = '';
          if (selectedFiles.length > 0) {
            void handleUploadFiles(selectedFiles);
          }
        }}
      />

      {/* 1. Top Toolbar */}
      <header className="flex flex-wrap items-center justify-between gap-3 border-b border-[#2E3440] bg-[#1A1D23] px-3 py-2">
        <div className="flex flex-wrap items-center gap-2">
          <div className="mr-2 flex items-center gap-1.5 font-semibold tracking-tight text-[#EDF0F5]">
            <Scissors className="h-4 w-4 text-[#3B82F6]" />
            <span>VideoSplitter</span>
          </div>

          <button
            type="button"
            onClick={() => fileInputRef.current?.click()}
            disabled={isLoadingMedia}
            title="Ouvrir une ou plusieurs vidéos"
            className="inline-flex items-center gap-1.5 rounded border border-[#2E3440] bg-[#22262E] px-3 py-1.5 text-xs font-medium text-[#EDF0F5] hover:bg-[#2A2F3A] disabled:opacity-50"
          >
            <FolderOpen className="h-3.5 w-3.5" />
            Ouvrir
          </button>

          <button
            type="button"
            onClick={() => void handleLoadDemo()}
            disabled={isLoadingMedia}
            className="inline-flex items-center gap-1.5 rounded border border-[#2E3440] bg-[#22262E] px-3 py-1.5 text-xs font-medium text-[#EDF0F5] hover:bg-[#2A2F3A] disabled:opacity-50"
          >
            <Film className="h-3.5 w-3.5 text-[#60A5FA]" />
            Vidéo démo
          </button>

          <button
            type="button"
            onClick={() => void handleExport()}
            disabled={!media || isExporting || segments.filter((s) => s.enabled).length === 0}
            className="inline-flex items-center gap-1.5 rounded border border-[#3B82F6] bg-[#3B82F6] px-3 py-1.5 text-xs font-semibold text-white hover:bg-[#60A5FA] disabled:border-[#242832] disabled:bg-[#181B20] disabled:text-[#555C69]"
          >
            <Download className="h-3.5 w-3.5" />
            Exporter
          </button>

          {videos.length > 0 && (
            <button
              type="button"
              onClick={() => void handleClearAllVideos()}
              title="Supprimer toutes les vidéos chargées"
              className="inline-flex items-center gap-1.5 rounded border border-red-900/60 bg-red-950/30 px-2.5 py-1.5 text-xs font-medium text-red-200 hover:bg-red-950/60"
            >
              <Trash2 className="h-3.5 w-3.5" />
              Tout vider
            </button>
          )}

          <div className="mx-1.5 h-5 w-px bg-[#2E3440]" />

          <div className="flex items-center gap-3 text-xs">
            <span className="text-[#9AA3B2]">Mode :</span>
            <label className="inline-flex cursor-pointer items-center gap-1.5">
              <input
                type="radio"
                name="topExportMode"
                checked={exportMode === 'fast'}
                onChange={() => setExportMode('fast')}
                className="accent-[#3B82F6]"
              />
              <span>Rapide</span>
            </label>
            <label className="inline-flex cursor-pointer items-center gap-1.5">
              <input
                type="radio"
                name="topExportMode"
                checked={exportMode === 'precise'}
                onChange={() => setExportMode('precise')}
                className="accent-[#3B82F6]"
              />
              <span>Précis</span>
            </label>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-3 text-xs text-[#9AA3B2]">
          {statusNotice && <span className="text-[#60A5FA]">{statusNotice}</span>}
          {thumbnailStatusText && <span>{thumbnailStatusText}</span>}
          {mediaSummary && (
            <span className="font-mono-tabular rounded border border-[#2E3440] bg-[#121417] px-2 py-0.5 text-[11px] text-[#EDF0F5]">
              {media?.fileName} • {mediaSummary}
            </span>
          )}
          <button
            type="button"
            onClick={() => setIsSettingsOpen(true)}
            title="Paramètres"
            className="inline-flex items-center gap-1.5 rounded border border-[#2E3440] bg-[#22262E] px-2.5 py-1.5 text-xs font-medium text-[#EDF0F5] hover:bg-[#2A2F3A]"
          >
            <Settings className="h-3.5 w-3.5 text-[#9AA3B2]" />
            Paramètres
          </button>
        </div>
      </header>

      {errorMessage && (
        <div className="flex items-center justify-between border-b border-red-900/60 bg-red-950/50 px-3 py-1.5 text-xs text-red-200">
          <span>{errorMessage}</span>
          <button
            type="button"
            onClick={() => setErrorMessage(null)}
            className="ml-4 text-red-300 underline hover:text-white"
          >
            Fermer
          </button>
        </div>
      )}

      {/* 2. Video Player Zone + Multi-Video Compilation List */}
      <div className="relative flex flex-1 flex-col border-b border-[#242832] lg:flex-row">
        <div
          onClick={() => {
            if (streamUrl) togglePlayPause();
          }}
          className={`relative flex min-h-[260px] flex-1 items-center justify-center overflow-hidden bg-[#090A0C] ${
            streamUrl ? 'cursor-pointer' : ''
          }`}
        >
          {streamUrl ? (
            <video
              key={media?.id}
              ref={videoRef}
              src={streamUrl}
              onLoadedMetadata={(e) => {
                if (currentTime > 0 && Number.isFinite(currentTime)) {
                  e.currentTarget.currentTime = currentTime;
                }
              }}
              onPlay={() => setIsPlaying(true)}
              onPause={() => setIsPlaying(false)}
              onEnded={() => setIsPlaying(false)}
              onTimeUpdate={(e) => {
                const vidId = activeVideoIdRef.current;
                const t = e.currentTarget.currentTime;
                if (vidId) {
                  setVideos((prev) =>
                    prev.map((v) => (v.media.id === vidId ? { ...v, currentTime: t } : v)),
                  );
                }
              }}
              className="max-h-[48vh] w-full object-contain"
            />
          ) : (
            <div className="flex flex-col items-center gap-3 px-6 py-12 text-center">
              {isLoadingMedia ? (
                <>
                  <Loader2 className="h-8 w-8 animate-spin text-[#3B82F6]" />
                  <p className="text-sm text-[#9AA3B2]">Analyse FFprobe et préparation des vidéos…</p>
                </>
              ) : (
                <>
                  <p className="text-sm text-[#9AA3B2]">
                    Déposez une ou plusieurs vidéos ici, cliquez sur <strong className="text-[#EDF0F5]">Ouvrir</strong> ou testez avec la vidéo de démonstration.
                  </p>
                  <div className="flex flex-wrap items-center justify-center gap-2">
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        fileInputRef.current?.click();
                      }}
                      className="inline-flex items-center gap-1.5 rounded border border-[#2E3440] bg-[#1A1D23] px-3 py-1.5 text-xs font-medium hover:bg-[#22262E]"
                    >
                      <FolderOpen className="h-3.5 w-3.5" />
                      Choisir des fichiers vidéo
                    </button>
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        void handleLoadDemo();
                      }}
                      className="inline-flex items-center gap-1.5 rounded border border-[#3B82F6]/60 bg-[#1E3A5F]/50 px-3 py-1.5 text-xs font-medium text-[#EDF0F5] hover:bg-[#1E3A5F]"
                    >
                      <Film className="h-3.5 w-3.5 text-[#60A5FA]" />
                      Charger la vidéo démo (24s)
                    </button>
                  </div>
                </>
              )}
            </div>
          )}

          {isDraggingFile && (
            <div className="pointer-events-none absolute inset-0 z-40 flex items-center justify-center border-2 border-dashed border-[#3B82F6] bg-[#121417]/80">
              <span className="rounded bg-[#1A1D23] px-4 py-2 text-sm font-medium text-[#EDF0F5] shadow">
                Relâchez pour ajouter les vidéos
              </span>
            </div>
          )}
        </div>

        <VideosListPanel
          videos={videos}
          activeVideoId={activeVideoId}
          compileOutputName={compileOutputName}
          isCompiling={isCompiling}
          compileStatus={compileStatus}
          deleteAfterSave={settings.deleteCompilationVideosAfterSave}
          isLoadingMedia={isLoadingMedia}
          onSelectVideo={handleSelectVideo}
          onToggleInclude={handleToggleInclude}
          onRemoveVideo={(id) => void handleRemoveVideo(id)}
          onReorderVideos={handleReorderVideos}
          onAddVideosClick={() => fileInputRef.current?.click()}
          onChangeCompileOutputName={setCompileOutputName}
          onStartCompile={() => void handleStartCompile()}
          onCancelCompile={() => void handleCancelCompile()}
          onOpenSettings={() => setIsSettingsOpen(true)}
        />
      </div>

      {/* 3. Playback Controls & SeekBar */}
      <section className="border-b border-[#2E3440] bg-[#1A1D23] px-3 py-2">
        <div className="mb-1.5 flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-1.5">
            <button
              type="button"
              onClick={() => stepFrame(-1)}
              disabled={!media}
              title="Image précédente (Flèche gauche)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <ChevronLeft className="h-3.5 w-3.5" />
              Image
            </button>

            <button
              type="button"
              onClick={togglePlayPause}
              disabled={!media}
              title="Lecture / Pause (Espace)"
              className="inline-flex min-w-[88px] items-center justify-center gap-1.5 rounded border border-[#2E3440] bg-[#22262E] px-2.5 py-1 text-xs font-medium hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              {isPlaying ? <Pause className="h-3.5 w-3.5" /> : <Play className="h-3.5 w-3.5" />}
              {isPlaying ? 'Pause' : 'Lecture'}
            </button>

            <button
              type="button"
              onClick={() => stepFrame(1)}
              disabled={!media}
              title="Image suivante (Flèche droite)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              Image
              <ChevronRight className="h-3.5 w-3.5" />
            </button>

            <span className="font-mono-tabular ml-3 text-xs text-[#EDF0F5]">
              {formatTimecode(currentTime, true)} <span className="text-[#666E7D]">/</span>{' '}
              {formatTimecode(duration)}
            </span>
          </div>

          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setIsMuted((m) => !m)}
              disabled={!media}
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
              aria-label={isMuted ? 'Activer le son' : 'Couper le son'}
            >
              {isMuted || volume === 0 ? (
                <VolumeX className="h-3.5 w-3.5 text-[#9AA3B2]" />
              ) : (
                <Volume2 className="h-3.5 w-3.5 text-[#EDF0F5]" />
              )}
            </button>
            <input
              type="range"
              min={0}
              max={1}
              step={0.05}
              value={isMuted ? 0 : volume}
              disabled={!media}
              onChange={(e) => {
                const v = Number(e.target.value);
                setVolume(v);
                if (v > 0 && isMuted) setIsMuted(false);
              }}
              className="w-20 cursor-pointer accent-[#3B82F6] disabled:opacity-40"
              aria-label="Volume"
            />

            <label className="flex items-center gap-1.5 text-xs text-[#9AA3B2]">
              <span>Vitesse :</span>
              <select
                value={playbackRate}
                disabled={!media}
                onChange={(e) => setPlaybackRate(Number(e.target.value))}
                className="rounded border border-[#2E3440] bg-[#22262E] px-1.5 py-1 text-xs text-[#EDF0F5] focus:border-[#3B82F6] focus:outline-none disabled:opacity-40"
              >
                <option value={0.5}>0.5x</option>
                <option value={1}>1x</option>
                <option value={1.5}>1.5x</option>
                <option value={2}>2x</option>
              </select>
            </label>
          </div>
        </div>

        <SeekBar
          currentTime={currentTime}
          duration={duration}
          disabled={!media}
          spriteStatus={spriteStatus}
          onSeek={seekTo}
        />
      </section>

      {/* 4. Timeline Editing Tools + Timeline */}
      <section className="border-b border-[#2E3440] bg-[#121417] px-3 py-2">
        <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-1.5">
            <button
              type="button"
              onClick={handleSplit}
              disabled={!media}
              title="Couper au playhead (S)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2.5 py-1 text-xs font-medium hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <Scissors className="h-3.5 w-3.5 text-[#F59E0B]" />
              Split (S)
            </button>

            <button
              type="button"
              onClick={handleSetIn}
              disabled={!media}
              title="Définir le début au playhead (I)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <ArrowLeftToLine className="h-3.5 w-3.5" />
              In (I)
            </button>

            <button
              type="button"
              onClick={handleSetOut}
              disabled={!media}
              title="Définir la fin au playhead (O)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <ArrowRightToLine className="h-3.5 w-3.5" />
              Out (O)
            </button>

            <button
              type="button"
              onClick={handleRemoveMarker}
              disabled={!media || segments.length <= 1}
              title="Supprimer un marqueur (fusionner les segments)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <Trash2 className="h-3.5 w-3.5" />
              Supprimer coupe
            </button>

            <div className="mx-1 h-4 w-px bg-[#2E3440]" />

            <button
              type="button"
              onClick={handleUndo}
              disabled={!canUndo}
              title="Annuler (Ctrl+Z)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <Undo2 className="h-3.5 w-3.5" />
              Annuler
            </button>

            <button
              type="button"
              onClick={handleRedo}
              disabled={!canRedo}
              title="Rétablir (Ctrl+Y)"
              className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-xs hover:bg-[#2A2F3A] disabled:opacity-40"
            >
              <Redo2 className="h-3.5 w-3.5" />
              Rétablir
            </button>
          </div>

          <div className="flex items-center gap-2">
            <label className="inline-flex cursor-pointer items-center gap-1.5 rounded border border-[#2E3440] bg-[#1A1D23] px-2 py-1 text-xs text-[#9AA3B2]">
              <input
                type="checkbox"
                checked={snapToKeyframes}
                onChange={(e) => setSnapToKeyframes(e.target.checked)}
                className="accent-[#F59E0B]"
              />
              <Magnet className="h-3.5 w-3.5 text-[#F59E0B]" />
              <span>Aimanter aux keyframes</span>
            </label>

            <div className="flex items-center gap-1">
              <button
                type="button"
                onClick={() => handleSetZoom((z) => Math.max(1, Number((z / 1.5).toFixed(2))))}
                disabled={!media || zoom <= 1}
                title="Zoom arrière"
                className="rounded border border-[#2E3440] bg-[#22262E] p-1 hover:bg-[#2A2F3A] disabled:opacity-40"
              >
                <ZoomOut className="h-3.5 w-3.5" />
              </button>
              <span className="font-mono-tabular w-11 text-center text-[11px] text-[#9AA3B2]">
                {zoom.toFixed(1)}x
              </span>
              <button
                type="button"
                onClick={() => handleSetZoom((z) => Math.min(16, Number((z * 1.5).toFixed(2))))}
                disabled={!media || zoom >= 16}
                title="Zoom avant"
                className="rounded border border-[#2E3440] bg-[#22262E] p-1 hover:bg-[#2A2F3A] disabled:opacity-40"
              >
                <ZoomIn className="h-3.5 w-3.5" />
              </button>
              <button
                type="button"
                onClick={() => handleSetZoom(1)}
                disabled={!media || zoom === 1}
                title="Ajuster à la fenêtre"
                className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-[11px] hover:bg-[#2A2F3A] disabled:opacity-40"
              >
                <Maximize2 className="h-3 w-3" />
                Ajuster
              </button>
            </div>
          </div>
        </div>

        <Timeline
          duration={duration}
          currentTime={currentTime}
          segments={segments}
          selectedSegmentId={selectedSegmentId}
          keyframes={media?.keyframes ?? []}
          snapToKeyframes={snapToKeyframes}
          spriteStatus={spriteStatus}
          zoom={zoom}
          onZoomChange={(nextZoom) => handleSetZoom(nextZoom)}
          onSeek={seekTo}
          onSelectSegment={handleSelectSegment}
          onMoveMarker={handleMoveMarker}
        />
      </section>

      {/* 5. Bottom Panels: Segments, Export Options, Progress */}
      <SegmentsPanel
        segments={segments}
        selectedSegmentId={selectedSegmentId}
        exportMode={exportMode}
        crf={crf}
        template={template}
        exportStatus={exportStatus}
        isExporting={isExporting}
        onSelectSegment={handleSelectSegment}
        onToggleSegment={handleToggleSegment}
        onRenameSegment={handleRenameSegment}
        onChangeCrf={setCrf}
        onChangeTemplate={setTemplate}
        onCancelExport={() => void handleCancelExport()}
      />

      {/* 6. Settings Modal */}
      <SettingsModal
        isOpen={isSettingsOpen}
        settings={settings}
        onChangeSettings={handleChangeSettings}
        onClose={() => setIsSettingsOpen(false)}
      />
    </div>
  );
}
