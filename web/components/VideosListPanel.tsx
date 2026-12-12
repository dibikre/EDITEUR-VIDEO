import React, { useMemo, useState } from 'react';
import {
  ArrowDown,
  ArrowUp,
  Download,
  Film,
  GripVertical,
  Layers,
  Loader2,
  Plus,
  Settings,
  Trash2,
  X,
} from 'lucide-react';
import type { CompileStatusResponse, LoadedVideo } from '../types';
import { formatTimecode } from '../utils/timecode';

interface VideosListPanelProps {
  videos: LoadedVideo[];
  activeVideoId: string | null;
  compileOutputName: string;
  isCompiling: boolean;
  compileStatus: CompileStatusResponse | null;
  deleteAfterSave: boolean;
  isLoadingMedia: boolean;
  onSelectVideo: (videoId: string) => void;
  onToggleInclude: (videoId: string) => void;
  onRemoveVideo: (videoId: string) => void;
  onReorderVideos: (fromIndex: number, toIndex: number) => void;
  onAddVideosClick: () => void;
  onChangeCompileOutputName: (name: string) => void;
  onStartCompile: () => void;
  onCancelCompile: () => void;
  onOpenSettings: () => void;
}

export const VideosListPanel: React.FC<VideosListPanelProps> = ({
  videos,
  activeVideoId,
  compileOutputName,
  isCompiling,
  compileStatus,
  deleteAfterSave,
  isLoadingMedia,
  onSelectVideo,
  onToggleInclude,
  onRemoveVideo,
  onReorderVideos,
  onAddVideosClick,
  onChangeCompileOutputName,
  onStartCompile,
  onCancelCompile,
  onOpenSettings,
}) => {
  const [draggedIndex, setDraggedIndex] = useState<number | null>(null);
  const [dragOverIndex, setDragOverIndex] = useState<number | null>(null);

  const includedVideos = useMemo(
    () => videos.filter((v) => v.includedInCompilation),
    [videos],
  );

  const totalCompileDuration = useMemo(() => {
    return includedVideos.reduce((acc, video) => {
      const enabledDuration = video.segments
        .filter((s) => s.enabled)
        .reduce((sAcc, s) => sAcc + Math.max(0, s.end - s.start), 0);
      return acc + enabledDuration;
    }, 0);
  }, [includedVideos]);

  const compilePct = compileStatus ? Math.round(compileStatus.fraction * 100) : 0;

  return (
    <aside className="flex w-full shrink-0 flex-col border-t border-[#2E3440] bg-[#16191F] lg:w-[360px] lg:border-t-0 lg:border-l xl:w-[390px]">
      {/* Header */}
      <div className="flex items-center justify-between border-b border-[#2E3440] bg-[#1A1D23] px-3 py-2">
        <div className="flex items-center gap-2">
          <Layers className="h-4 w-4 text-[#3B82F6]" />
          <div>
            <div className="text-[11px] font-semibold tracking-wider text-[#EDF0F5]">
              VIDÉOS & COMPILATION ({videos.length})
            </div>
            <div className="text-[10px] text-[#9AA3B2]">
              Glisser-déposer pour définir l'ordre
            </div>
          </div>
        </div>

        <button
          type="button"
          onClick={onAddVideosClick}
          disabled={isLoadingMedia}
          className="inline-flex items-center gap-1 rounded border border-[#2E3440] bg-[#22262E] px-2 py-1 text-[11px] font-medium text-[#EDF0F5] hover:bg-[#2A2F3A] disabled:opacity-50"
          title="Ajouter une ou plusieurs vidéos"
        >
          <Plus className="h-3.5 w-3.5 text-[#60A5FA]" />
          Ajouter
        </button>
      </div>

      {/* Scrollable video list */}
      <div className="max-h-[260px] flex-1 space-y-1.5 overflow-y-auto p-2 lg:max-h-[calc(48vh-120px)]">
        {videos.length === 0 ? (
          <div className="flex flex-col items-center justify-center rounded border border-dashed border-[#2E3440] bg-[#121417]/60 px-4 py-8 text-center">
            <Film className="mb-2 h-6 w-6 text-[#555C69]" />
            <p className="text-xs text-[#9AA3B2]">
              Aucune vidéo dans la liste.
            </p>
            <p className="mt-1 text-[11px] text-[#666E7D]">
              Sélectionnez plusieurs vidéos avec « Ouvrir » ou « Ajouter » pour les ordonner et les compiler en 1 seule vidéo.
            </p>
          </div>
        ) : (
          videos.map((video, index) => {
            const isActive = video.media.id === activeVideoId;
            const isDragging = draggedIndex === index;
            const isDragOver = dragOverIndex === index && draggedIndex !== null && draggedIndex !== index;
            const enabledSegmentsCount = video.segments.filter((s) => s.enabled).length;
            const totalEnabledSec = video.segments
              .filter((s) => s.enabled)
              .reduce((acc, s) => acc + Math.max(0, s.end - s.start), 0);

            return (
              <div
                key={video.media.id}
                draggable={!isCompiling}
                onDragStart={(e) => {
                  setDraggedIndex(index);
                  e.dataTransfer.effectAllowed = 'move';
                  e.dataTransfer.setData('text/x-videosplitter-index', String(index));
                }}
                onDragOver={(e) => {
                  if (draggedIndex === null) return;
                  e.preventDefault();
                  e.dataTransfer.dropEffect = 'move';
                  if (dragOverIndex !== index) {
                    setDragOverIndex(index);
                  }
                }}
                onDragLeave={() => {
                  if (dragOverIndex === index) {
                    setDragOverIndex(null);
                  }
                }}
                onDrop={(e) => {
                  if (draggedIndex === null) return;
                  e.preventDefault();
                  e.stopPropagation();
                  if (draggedIndex !== index) {
                    onReorderVideos(draggedIndex, index);
                  }
                  setDraggedIndex(null);
                  setDragOverIndex(null);
                }}
                onDragEnd={() => {
                  setDraggedIndex(null);
                  setDragOverIndex(null);
                }}
                onClick={() => onSelectVideo(video.media.id)}
                className={`group flex cursor-pointer items-center gap-2 rounded border px-2 py-1.5 transition-colors ${
                  isActive
                    ? 'border-[#3B82F6] bg-[#1E3A5F]/45'
                    : 'border-[#2E3440] bg-[#1A1D23] hover:bg-[#22262E]'
                } ${isDragging ? 'opacity-45' : ''} ${
                  isDragOver ? 'ring-2 ring-[#3B82F6]' : ''
                } ${!video.includedInCompilation ? 'opacity-60' : ''}`}
              >
                <div
                  className="cursor-grab text-[#666E7D] group-hover:text-[#9AA3B2] active:cursor-grabbing"
                  title="Glisser pour déplacer"
                >
                  <GripVertical className="h-4 w-4" />
                </div>

                <input
                  type="checkbox"
                  checked={video.includedInCompilation}
                  onChange={() => onToggleInclude(video.media.id)}
                  onClick={(e) => e.stopPropagation()}
                  className="h-3.5 w-3.5 shrink-0 cursor-pointer accent-[#3B82F6]"
                  title="Inclure dans la compilation"
                  aria-label={`Inclure ${video.media.fileName} dans la compilation`}
                />

                <span className="font-mono-tabular w-5 shrink-0 text-[11px] font-semibold text-[#9AA3B2]">
                  #{index + 1}
                </span>

                <div className="min-w-0 flex-1">
                  <div className="flex items-center justify-between gap-1.5">
                    <span
                      className="truncate text-xs font-medium text-[#EDF0F5]"
                      title={video.media.fileName}
                    >
                      {video.media.fileName}
                    </span>
                  </div>

                  <div className="mt-0.5 flex flex-wrap items-center gap-1.5 text-[10px] text-[#9AA3B2]">
                    <span className="font-mono-tabular rounded border border-[#2E3440] bg-[#121417] px-1.5 py-0.5 font-semibold text-[#60A5FA]">
                      {video.media.width}×{video.media.height}
                    </span>
                    <span className="font-mono-tabular">
                      {formatTimecode(totalEnabledSec)}
                    </span>
                    {video.segments.length > 1 && (
                      <span className="text-[#666E7D]">
                        ({enabledSegmentsCount}/{video.segments.length} seg.)
                      </span>
                    )}
                  </div>
                </div>

                <div
                  className="flex shrink-0 items-center gap-0.5"
                  onClick={(e) => e.stopPropagation()}
                >
                  <button
                    type="button"
                    disabled={index === 0 || isCompiling}
                    onClick={() => onReorderVideos(index, index - 1)}
                    title="Monter"
                    className="rounded p-1 text-[#9AA3B2] hover:bg-[#2A2F3A] hover:text-[#EDF0F5] disabled:opacity-25"
                  >
                    <ArrowUp className="h-3 w-3" />
                  </button>
                  <button
                    type="button"
                    disabled={index === videos.length - 1 || isCompiling}
                    onClick={() => onReorderVideos(index, index + 1)}
                    title="Descendre"
                    className="rounded p-1 text-[#9AA3B2] hover:bg-[#2A2F3A] hover:text-[#EDF0F5] disabled:opacity-25"
                  >
                    <ArrowDown className="h-3 w-3" />
                  </button>
                  <button
                    type="button"
                    disabled={isCompiling}
                    onClick={() => onRemoveVideo(video.media.id)}
                    title="Retirer cette vidéo"
                    className="rounded p-1 text-[#9AA3B2] hover:bg-red-950/60 hover:text-red-300 disabled:opacity-25"
                  >
                    <Trash2 className="h-3 w-3" />
                  </button>
                </div>
              </div>
            );
          })
        )}
      </div>

      {/* Compilation Footer */}
      <div className="border-t border-[#2E3440] bg-[#1A1D23] p-2.5">
        <div className="mb-2 flex items-center justify-between gap-2 text-[11px] text-[#9AA3B2]">
          <span>
            {includedVideos.length} vidéo{includedVideos.length > 1 ? 's' : ''} incluse{includedVideos.length > 1 ? 's' : ''}
          </span>
          <span className="font-mono-tabular text-[#EDF0F5]">
            Total : {formatTimecode(totalCompileDuration)}
          </span>
        </div>

        <div className="mb-2 flex items-center gap-1.5">
          <input
            type="text"
            value={compileOutputName}
            onChange={(e) => onChangeCompileOutputName(e.target.value)}
            placeholder="compilation"
            disabled={isCompiling}
            aria-label="Nom du fichier compilé"
            className="font-mono-tabular min-w-0 flex-1 rounded border border-[#2E3440] bg-[#121417] px-2 py-1 text-xs text-[#EDF0F5] focus:border-[#3B82F6] focus:outline-none disabled:opacity-50"
          />
          <span className="font-mono-tabular text-xs text-[#666E7D]">.mp4</span>
        </div>

        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={onStartCompile}
            disabled={isCompiling || includedVideos.length === 0 || totalCompileDuration < 0.05}
            className="inline-flex flex-1 items-center justify-center gap-1.5 rounded border border-[#3B82F6] bg-[#3B82F6] px-3 py-1.5 text-xs font-semibold text-white hover:bg-[#60A5FA] disabled:border-[#242832] disabled:bg-[#181B20] disabled:text-[#555C69]"
          >
            {isCompiling ? (
              <>
                <Loader2 className="h-3.5 w-3.5 animate-spin" />
                Compilation {compilePct}%
              </>
            ) : (
              <>
                <Layers className="h-3.5 w-3.5" />
                Compiler en 1 vidéo
              </>
            )}
          </button>

          {isCompiling && (
            <button
              type="button"
              onClick={onCancelCompile}
              title="Annuler la compilation"
              className="inline-flex items-center justify-center rounded border border-[#2E3440] bg-[#22262E] px-2.5 py-1.5 text-xs text-[#EDF0F5] hover:bg-[#2A2F3A]"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          )}
        </div>

        {compileStatus && (
          <div className="mt-2 rounded border border-[#2E3440] bg-[#121417] p-2 text-xs">
            <div className="mb-1 flex items-center justify-between gap-2">
              <span className="truncate font-medium text-[#EDF0F5]">{compileStatus.fileName}</span>
              <span className="font-mono-tabular text-[11px] text-[#9AA3B2]">
                {compileStatus.status === 'completed'
                  ? 'Prêt'
                  : compileStatus.status === 'error'
                    ? 'Erreur'
                    : compileStatus.status === 'cancelled'
                      ? 'Annulé'
                      : `${compilePct}%`}
              </span>
            </div>

            <div className="h-1.5 w-full overflow-hidden rounded-full bg-[#22262E]">
              <div
                className={`h-full transition-all duration-150 ${
                  compileStatus.status === 'error'
                    ? 'bg-red-500'
                    : compileStatus.status === 'completed'
                      ? 'bg-emerald-500'
                      : 'bg-[#3B82F6]'
                }`}
                style={{ width: `${compilePct}%` }}
              />
            </div>

            {compileStatus.status === 'completed' && compileStatus.downloadUrl && (
              <a
                href={compileStatus.downloadUrl}
                download={compileStatus.fileName}
                className="mt-2 inline-flex items-center gap-1 text-[11px] font-medium text-[#60A5FA] hover:underline"
              >
                <Download className="h-3 w-3" />
                Télécharger la compilation ({compileStatus.fileName})
              </a>
            )}

            {compileStatus.error && (
              <p className="mt-1 text-[10px] text-red-400">{compileStatus.error}</p>
            )}
          </div>
        )}

        <div className="mt-2 flex items-center justify-between text-[10px] text-[#9AA3B2]">
          <span>
            {deleteAfterSave
              ? 'Suppression auto après enregistrement : activée'
              : 'Suppression auto : désactivée'}
          </span>
          <button
            type="button"
            onClick={onOpenSettings}
            className="inline-flex items-center gap-1 text-[#60A5FA] hover:underline"
          >
            <Settings className="h-3 w-3" />
            Paramètres
          </button>
        </div>
      </div>
    </aside>
  );
};
