import React from 'react';
import { Settings, Trash2, X } from 'lucide-react';
import type { AppSettings, CompileTargetResolution } from '../types';

interface SettingsModalProps {
  isOpen: boolean;
  settings: AppSettings;
  onChangeSettings: (next: AppSettings) => void;
  onClose: () => void;
}

export const SettingsModal: React.FC<SettingsModalProps> = ({
  isOpen,
  settings,
  onChangeSettings,
  onClose,
}) => {
  if (!isOpen) return null;

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-4"
      onClick={onClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="settings-modal-title"
    >
      <div
        className="w-full max-w-md rounded-lg border border-[#2E3440] bg-[#1A1D23] shadow-2xl"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-center justify-between border-b border-[#2E3440] px-4 py-3">
          <div className="flex items-center gap-2">
            <Settings className="h-4 w-4 text-[#3B82F6]" />
            <h2 id="settings-modal-title" className="text-sm font-semibold text-[#EDF0F5]">
              Paramètres
            </h2>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="rounded p-1 text-[#9AA3B2] hover:bg-[#2A2F3A] hover:text-[#EDF0F5]"
            aria-label="Fermer les paramètres"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="space-y-4 p-4">
          {/* Delete compilation videos after saving */}
          <label className="flex cursor-pointer items-start gap-3 rounded border border-[#2E3440] bg-[#121417] p-3 hover:border-[#3B82F6]/60">
            <input
              type="checkbox"
              checked={settings.deleteCompilationVideosAfterSave}
              onChange={(e) =>
                onChangeSettings({
                  ...settings,
                  deleteCompilationVideosAfterSave: e.target.checked,
                })
              }
              className="mt-0.5 h-4 w-4 shrink-0 cursor-pointer accent-[#3B82F6]"
            />
            <div className="flex-1">
              <div className="flex items-center gap-1.5 text-xs font-medium text-[#EDF0F5]">
                <Trash2 className="h-3.5 w-3.5 text-amber-400" />
                Supprimer les vidéos de compilation après enregistrement
              </div>
              <p className="mt-1 text-[11px] leading-relaxed text-[#9AA3B2]">
                Lorsque la compilation en une seule vidéo est terminée et enregistrée, retire automatiquement les vidéos sources de la liste et les supprime du serveur.
              </p>
            </div>
          </label>

          {/* Target resolution for compilation */}
          <div className="rounded border border-[#2E3440] bg-[#121417] p-3">
            <label
              htmlFor="compile-resolution-select"
              className="block text-xs font-medium text-[#EDF0F5]"
            >
              Résolution de la compilation
            </label>
            <p className="mt-0.5 text-[11px] text-[#9AA3B2]">
              Si les vidéos ont des formats (largeur×hauteur) différents, elles sont ajustées automatiquement sans déformation.
            </p>
            <select
              id="compile-resolution-select"
              value={settings.compileResolution}
              onChange={(e) =>
                onChangeSettings({
                  ...settings,
                  compileResolution: e.target.value as CompileTargetResolution,
                })
              }
              className="mt-2 w-full rounded border border-[#2E3440] bg-[#1A1D23] px-2.5 py-1.5 text-xs text-[#EDF0F5] focus:border-[#3B82F6] focus:outline-none"
            >
              <option value="first">Format de la 1ère vidéo (recommandé)</option>
              <option value="max">Résolution maximale détectée</option>
              <option value="1080p">Full HD (1920×1080)</option>
              <option value="720p">HD (1280×720)</option>
            </select>
          </div>
        </div>

        <div className="flex justify-end border-t border-[#2E3440] px-4 py-2.5">
          <button
            type="button"
            onClick={onClose}
            className="rounded border border-[#3B82F6] bg-[#3B82F6] px-4 py-1.5 text-xs font-semibold text-white hover:bg-[#60A5FA]"
          >
            Fermer
          </button>
        </div>
      </div>
    </div>
  );
};
