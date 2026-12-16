"""
Video Compilation Tool
======================
Sélectionne une vidéo, affiche ses vignettes (1 toutes les 5s, max 100px de large),
permet de définir des intervalles et créer une compilation.

Dépendances : pip install Pillow PyQt6
FFmpeg doit être dans le PATH.
"""

import subprocess
import os
import threading
import tempfile
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
from datetime import datetime
import shutil

from PyQt6.QtWidgets import (
    QApplication, QMainWindow, QWidget, QVBoxLayout, QHBoxLayout, QGridLayout,
    QLabel, QPushButton, QLineEdit, QListWidget, QScrollArea, QProgressBar,
    QFileDialog, QMessageBox, QFrame, QSizePolicy, QDialog, QListWidgetItem,
    QToolTip
)
from PyQt6.QtCore import Qt, QTimer, pyqtSignal, pyqtSlot
from PyQt6.QtGui import QPixmap, QImage, QFont, QCloseEvent, QKeyEvent, QPainter, QPen, QColor

# ─────────────────────────────────────────────
# Palette couleurs (thème sombre)
# ─────────────────────────────────────────────
BG_DARK    = "#1a1a2e"
BG_PANEL   = "#16213e"
BG_CARD    = "#0f3460"
ACCENT     = "#e94560"
ACCENT2    = "#533483"
TEXT_MAIN  = "#eaeaea"
TEXT_MUTED = "#8a8a9a"
GREEN      = "#4caf82"
ORANGE     = "#f39c12"
SEL_START  = "#27ae60"
SEL_END    = "#e74c3c"
SEL_MID    = "#2980b9"

DEFAULT_VIDEO_DIR = r"C:\Users\msi\Videos\SCRIPTS\STC\C\complet\ANDRO\H264"

# Emplacements possibles de PotPlayer (le premier trouvé sera utilisé)
POTPLAYER_CANDIDATES = [
    r"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe",
    r"C:\Program Files\DAUM\PotPlayer\PotPlayer64.exe",
    r"C:\Program Files (x86)\DAUM\PotPlayer\PotPlayerMini.exe",
    r"C:\Program Files (x86)\DAUM\PotPlayer\PotPlayer.exe",
]

THUMB_INTERVAL = 5
THUMB_W = 100
COLUMNS = 14
LOAD_THUMBNAILS = True
MAX_THUMBS = 600

# Flag Windows pour ne pas ouvrir de fenêtre console
_NO_WINDOW = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0


def secs_to_hms(secs: float) -> str:
    secs = max(0, int(secs))
    h = secs // 3600
    m = (secs % 3600) // 60
    s = secs % 60
    return f"{h:02d}:{m:02d}:{s:02d}"


def bytes_to_readable(total_bytes: float) -> str:
    gb = total_bytes / (1024 ** 3)
    if gb >= 1:
        return f"{gb:.2f} GB"
    mb = total_bytes / (1024 ** 2)
    return f"{mb:.1f} MB"


def hms_to_secs(hms: str) -> float:
    hms = hms.strip()
    try:
        parts = hms.split(":")
        if len(parts) == 3:
            return int(parts[0]) * 3600 + int(parts[1]) * 60 + float(parts[2])
        elif len(parts) == 2:
            return int(parts[0]) * 60 + float(parts[1])
        else:
            return float(hms)
    except ValueError:
        return 0.0


def pil_to_qpixmap(img: Image.Image) -> QPixmap:
    img = img.convert("RGB")
    data = img.tobytes("raw", "RGB")
    qimg = QImage(data, img.width, img.height, img.width * 3, QImage.Format.Format_RGB888)
    return QPixmap.fromImage(qimg.copy())


def find_potplayer() -> "str | None":
    """Retourne le chemin du premier exécutable PotPlayer trouvé, sinon None."""
    for path in POTPLAYER_CANDIDATES:
        if os.path.isfile(path):
            return path
    return None


def build_stylesheet() -> str:
    return f"""
    QMainWindow, QWidget {{
        background-color: {BG_DARK};
        color: {TEXT_MAIN};
        font-family: "Segoe UI";
        font-size: 10pt;
    }}
    QFrame#topbar, QFrame#bottom_panel, QFrame#statusbar {{
        background-color: {BG_PANEL};
    }}
    QFrame#statusbar {{
        background-color: {BG_CARD};
    }}
    QPushButton {{
        background-color: {BG_CARD};
        color: {TEXT_MAIN};
        border: none;
        padding: 5px 10px;
        font-weight: bold;
    }}
    QPushButton:hover {{
        background-color: {ACCENT};
        color: white;
    }}
    QPushButton:disabled {{
        background-color: {BG_CARD};
        color: {TEXT_MUTED};
    }}
    QLineEdit {{
        background-color: {BG_CARD};
        color: {TEXT_MAIN};
        border: 1px solid {ACCENT2};
        padding: 4px;
        selection-background-color: {ACCENT};
    }}
    QListWidget {{
        background-color: {BG_CARD};
        color: {TEXT_MAIN};
        border: none;
        outline: none;
    }}
    QListWidget::item:selected {{
        background-color: {ACCENT2};
    }}
    QScrollArea {{
        border: none;
        background-color: {BG_DARK};
    }}
    QProgressBar {{
        background-color: {BG_CARD};
        border: none;
        height: 8px;
        text-align: center;
    }}
    QProgressBar::chunk {{
        background-color: {ACCENT};
    }}
    QScrollBar:vertical {{
        background: {BG_DARK};
        width: 12px;
    }}
    QScrollBar::handle:vertical {{
        background: {BG_CARD};
        min-height: 24px;
        border-radius: 4px;
    }}
    QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical {{
        height: 0px;
    }}
    """


# ─────────────────────────────────────────────
# Entrée de temps validée
# ─────────────────────────────────────────────
class TimeEntry(QLineEdit):
    def __init__(self, parent=None):
        super().__init__(parent)
        self.setText("00:00:00")
        self.setFixedWidth(90)
        self.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self._updating = False
        self._just_focused = False
        self.textChanged.connect(self._validate_color)

    # ─── Sélection totale au clic / au focus ───
    def focusInEvent(self, event):
        super().focusInEvent(event)
        self._just_focused = True
        QTimer.singleShot(0, self.selectAll)

    def mousePressEvent(self, event):
        super().mousePressEvent(event)
        self._just_focused = True
        QTimer.singleShot(0, self.selectAll)

    def keyPressEvent(self, event: QKeyEvent):
        key = event.key()
        if key in (
            Qt.Key.Key_Backspace, Qt.Key.Key_Delete,
            Qt.Key.Key_Left, Qt.Key.Key_Right,
            Qt.Key.Key_Home, Qt.Key.Key_End, Qt.Key.Key_Tab,
        ):
            self._just_focused = False
            super().keyPressEvent(event)
            return
        text = event.text()
        if not text.isdigit():
            return
        self._insert_digit(text)

    def _insert_digit(self, digit: str):
        if self._updating:
            return
        self._updating = True

        if self._just_focused:
            # Le champ vient d'être cliqué/sélectionné : on repart de zéro
            # et la saisie se fait depuis le début (hh -> mm -> ss).
            cur = "00:00:00"
            pos = 0
            self._just_focused = False
        else:
            cur = self.text()
            pos = self.cursorPosition()

        digits_only = cur.replace(":", "")
        prefix = cur[:pos]
        digit_pos = len(prefix.replace(":", ""))
        if digit_pos >= 6:
            self._updating = False
            return
        digits_only = digits_only[:digit_pos] + digit + digits_only[digit_pos:]
        digits_only = digits_only[:6]
        digits_only = digits_only.ljust(6, "0")
        formatted = f"{digits_only[0:2]}:{digits_only[2:4]}:{digits_only[4:6]}"
        self.setText(formatted)
        new_digit_pos = digit_pos + 1
        char_pos = new_digit_pos + (1 if new_digit_pos >= 3 else 0) + (1 if new_digit_pos >= 5 else 0)
        self.setCursorPosition(min(char_pos, 8))
        self._updating = False
        self._validate_color()

    def _validate_color(self):
        try:
            hms_to_secs(self.text())
            self.setStyleSheet(f"color: {TEXT_MAIN};")
        except Exception:
            self.setStyleSheet(f"color: {SEL_END};")

    def get(self) -> str:
        return self.text()

    def set(self, val: str):
        self.setText(val)
        self._validate_color()

    def get_secs(self) -> float:
        return hms_to_secs(self.get())


# ─────────────────────────────────────────────
# Carte vignette
# ─────────────────────────────────────────────
class ThumbCard(QFrame):
    def __init__(self, app: "VideoCompilationApp", ts: float, vid_idx: int, pixmap: QPixmap):
        super().__init__()
        self.app = app
        self.ts = ts
        self.vid_idx = vid_idx
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        self.setFixedWidth(THUMB_W)

        layout = QVBoxLayout(self)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(2)

        self.img_lbl = QLabel()
        self.img_lbl.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.img_lbl.setFixedWidth(THUMB_W)
        self.img_lbl.setPixmap(pixmap)
        layout.addWidget(self.img_lbl)

        self.ts_lbl = QLabel(secs_to_hms(ts))
        self.ts_lbl.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.ts_lbl.setFont(QFont("Segoe UI", 8))
        layout.addWidget(self.ts_lbl)

        self.set_bg(BG_CARD)

    def set_bg(self, color: str):
        self.setStyleSheet(f"ThumbCard {{ background-color: {color}; border: none; }}")
        self.img_lbl.setStyleSheet(f"background-color: {color}; border: none;")
        self.ts_lbl.setStyleSheet(f"background-color: {color}; color: {TEXT_MUTED}; border: none;")

    def mousePressEvent(self, event):
        if event.button() == Qt.MouseButton.LeftButton:
            self.app._thumb_left_click(self.ts, self.vid_idx)
        elif event.button() == Qt.MouseButton.RightButton:
            self.app._thumb_right_click(self.ts, self.vid_idx)
        super().mousePressEvent(event)

    def enterEvent(self, event):
        self.set_bg(ACCENT2)
        super().enterEvent(event)

    def leaveEvent(self, event):
        self.app._restore_card_color(self)
        super().leaveEvent(event)

    def scroll_to_this_card(self):
        """Fait défiler la zone pour afficher cette vignette"""
        self.app._scroll.ensureWidgetVisible(self)


class ConcatDialog(QDialog):
    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowTitle("Concaténer des vidéos")
        self.resize(600, 400)
        self.setStyleSheet(f"background-color: {BG_DARK}; color: {TEXT_MAIN};")
        
        layout = QVBoxLayout(self)
        
        lbl = QLabel("Sélectionnez les vidéos à concaténer (ordre d'apparition) :")
        lbl.setFont(QFont("Segoe UI", 10))
        layout.addWidget(lbl)
        
        self.list_widget = QListWidget()
        self.list_widget.setStyleSheet(f"background-color: {BG_PANEL}; border: 1px solid {ACCENT};")
        layout.addWidget(self.list_widget)
        
        btn_layout = QHBoxLayout()
        btn_add = QPushButton("➕ Ajouter vidéos")
        btn_up = QPushButton("⬆ Monter")
        btn_down = QPushButton("⬇ Descendre")
        btn_remove = QPushButton("🗑 Supprimer")
        
        for btn in (btn_add, btn_up, btn_down, btn_remove):
            btn.setStyleSheet(f"background-color: {BG_CARD}; color: {TEXT_MAIN}; padding: 6px; border-radius: 4px;")
            btn_layout.addWidget(btn)
            
        btn_add.clicked.connect(self.add_videos)
        btn_up.clicked.connect(self.move_up)
        btn_down.clicked.connect(self.move_down)
        btn_remove.clicked.connect(self.remove_video)
        layout.addLayout(btn_layout)
        
        self.btn_concat = QPushButton("Lancer la concaténation")
        self.btn_concat.setStyleSheet(f"background-color: {ACCENT}; color: {TEXT_MAIN}; padding: 10px; border-radius: 4px; font-weight: bold;")
        self.btn_concat.clicked.connect(self.run_concat)
        layout.addWidget(self.btn_concat)
        
    def add_videos(self):
        init_dir = ""
        app = self.parent()
        if app and hasattr(app, 'last_dir'):
            init_dir = os.path.join(app.last_dir, "compilation")
            if not os.path.isdir(init_dir):
                init_dir = os.path.join(app.last_dir, "compilations")
            if not os.path.isdir(init_dir):
                init_dir = app.last_dir
                
        paths, _ = QFileDialog.getOpenFileNames(self, "Ajouter des vidéos", init_dir, "Vidéos (*.mp4 *.mkv *.avi);;Tous (*.*)")
        for p in paths:
            self.list_widget.addItem(p)
            
    def move_up(self):
        row = self.list_widget.currentRow()
        if row > 0:
            item = self.list_widget.takeItem(row)
            self.list_widget.insertItem(row - 1, item)
            self.list_widget.setCurrentRow(row - 1)
            
    def move_down(self):
        row = self.list_widget.currentRow()
        if row >= 0 and row < self.list_widget.count() - 1:
            item = self.list_widget.takeItem(row)
            self.list_widget.insertItem(row + 1, item)
            self.list_widget.setCurrentRow(row + 1)
            
    def remove_video(self):
        row = self.list_widget.currentRow()
        if row >= 0:
            self.list_widget.takeItem(row)
            
    def run_concat(self):
        if self.list_widget.count() < 2:
            QMessageBox.warning(self, "Erreur", "Veuillez ajouter au moins 2 vidéos à concaténer.")
            return
            
        out_path, _ = QFileDialog.getSaveFileName(self, "Enregistrer la vidéo concaténée", "compilation_totale.mp4", "Vidéos (*.mp4)")
        if not out_path:
            return
            
        import tempfile
        import subprocess
        
        try:
            fd, list_path = tempfile.mkstemp(suffix=".txt", text=True)
            with os.fdopen(fd, 'w', encoding='utf-8') as f:
                for i in range(self.list_widget.count()):
                    p = self.list_widget.item(i).text().replace('\\', '/')
                    f.write(f"file '{p}'\n")
                    
            self.btn_concat.setText("Concaténation en cours...")
            self.btn_concat.setEnabled(False)
            QApplication.processEvents()
            
            cmd = ["ffmpeg", "-f", "concat", "-safe", "0", "-i", list_path, "-c", "copy", "-y", out_path]
            subprocess.run(cmd, check=True, creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
            
            QMessageBox.information(self, "Succès", "La vidéo a été concaténée avec succès !")
            self.accept()
        except Exception as e:
            QMessageBox.critical(self, "Erreur", f"Erreur lors de la concaténation : {e}")
        finally:
            self.btn_concat.setText("Lancer la concaténation")
            self.btn_concat.setEnabled(True)
            try:
                os.remove(list_path)
            except:
                pass


# ─────────────────────────────────────────────
# Bouton navigation vidéo clickable
# ─────────────────────────────────────────────
class BoutonNavigationVideo(QPushButton):
    def __init__(self, numerovideo: int, cheminvideo: str, app: "VideoCompilationApp"):
        super().__init__()
        self.numerovideo = numerovideo
        self.cheminvideo = cheminvideo
        self.app = app
        
        nomfichier = Path(cheminvideo).name
        self.setText(f"[Vidéo {numerovideo}] {nomfichier}")
        
        self.setStyleSheet(f"""
            QPushButton {{
                background-color: {BG_CARD};
                color: {TEXT_MAIN};
                border: 1px solid {ACCENT2};
                padding: 6px 10px;
                text-align: left;
                border-radius: 4px;
            }}
            QPushButton:hover {{
                background-color: {ACCENT2};
                border: 1px solid {ACCENT};
            }}
            QPushButton:pressed {{
                background-color: {ACCENT};
            }}
        """)
        
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        self.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Fixed)
        self.clicked.connect(self._au_clic)
    
    def _au_clic(self):
        """Navigue vers la première vignette de cette vidéo"""
        self.app._naviguer_vers_video(self.numerovideo)



# ─────────────────────────────────────────────
# Timeline horizontale : clic gauche = début, clic droit = fin
# ─────────────────────────────────────────────
class TimelineWidget(QWidget):
    """
    Barre de temps horizontale représentant toute la durée de la vidéo.
    - Clic gauche  -> définit le début de l'intervalle
    - Clic droit   -> définit la fin de l'intervalle
    - Survol       -> affiche la position temporelle en tooltip + ligne indicative
    """
    start_selected = pyqtSignal(float)  # secondes
    end_selected = pyqtSignal(float)    # secondes

    def __init__(self, parent=None):
        super().__init__(parent)
        self._duration = 0.0
        self._start_s = None
        self._end_s = None
        self._hover_x = None
        self._margin = 6
        self.setFixedHeight(34)
        self.setMouseTracking(True)
        self.setCursor(Qt.CursorShape.PointingHandCursor)

    def set_duration(self, duration_s: float):
        self._duration = max(0.0, duration_s)
        self._start_s = None
        self._end_s = None
        self.update()

    def set_selection(self, start_s: "float | None", end_s: "float | None"):
        self._start_s = start_s
        self._end_s = end_s
        self.update()

    def get_selection(self):
        """Retourne (start_s, end_s) tels que définis par les clics sur la timeline."""
        return self._start_s, self._end_s

    def _x_to_secs(self, x: float) -> float:
        if self._duration <= 0:
            return 0.0
        w = max(1, self.width() - 2 * self._margin)
        ratio = min(1.0, max(0.0, (x - self._margin) / w))
        return ratio * self._duration

    def _secs_to_x(self, secs: float) -> int:
        if self._duration <= 0:
            return self._margin
        w = max(1, self.width() - 2 * self._margin)
        ratio = min(1.0, max(0.0, secs / self._duration))
        return int(self._margin + ratio * w)

    def mousePressEvent(self, event):
        if self._duration <= 0:
            return
        secs = self._x_to_secs(event.position().x())
        if event.button() == Qt.MouseButton.LeftButton:
            self._start_s = secs
            self.start_selected.emit(secs)
        elif event.button() == Qt.MouseButton.RightButton:
            self._end_s = secs
            self.end_selected.emit(secs)
        self.update()

    def mouseMoveEvent(self, event):
        self._hover_x = event.position().x()
        if self._duration > 0:
            secs = self._x_to_secs(self._hover_x)
            QToolTip.showText(event.globalPosition().toPoint(), secs_to_hms(secs), self)
        self.update()

    def leaveEvent(self, event):
        self._hover_x = None
        QToolTip.hideText()
        self.update()

    def paintEvent(self, event):
        painter = QPainter(self)
        painter.setRenderHint(QPainter.RenderHint.Antialiasing)

        track_y = self.height() // 2 - 3
        track_h = 6
        track_w = max(1, self.width() - 2 * self._margin)

        # Fond de la piste
        painter.setPen(Qt.PenStyle.NoPen)
        painter.setBrush(QColor(BG_CARD))
        painter.drawRoundedRect(self._margin, track_y, track_w, track_h, 3, 3)

        # Zone sélectionnée (début -> fin)
        if self._duration > 0 and self._start_s is not None and self._end_s is not None \
                and self._end_s > self._start_s:
            x1 = self._secs_to_x(self._start_s)
            x2 = self._secs_to_x(self._end_s)
            painter.setBrush(QColor(SEL_MID))
            painter.drawRoundedRect(x1, track_y, max(2, x2 - x1), track_h, 3, 3)

        # Marqueur début
        if self._start_s is not None:
            x = self._secs_to_x(self._start_s)
            painter.setBrush(QColor(SEL_START))
            painter.drawEllipse(x - 5, track_y - 2, 10, 10)

        # Marqueur fin
        if self._end_s is not None:
            x = self._secs_to_x(self._end_s)
            painter.setBrush(QColor(SEL_END))
            painter.drawEllipse(x - 5, track_y - 2, 10, 10)

        # Ligne de survol
        if self._hover_x is not None and self._duration > 0:
            painter.setPen(QPen(QColor(TEXT_MUTED), 1))
            painter.drawLine(int(self._hover_x), 0, int(self._hover_x), self.height())

        painter.end()


# ─────────────────────────────────────────────
# Toast flottant pour saisir un ou plusieurs intervalles
# (reste au-dessus des autres fenêtres, ex: un lecteur vidéo)
# ─────────────────────────────────────────────
class IntervalToast(QWidget):
    """
    Petite fenêtre flottante, déplaçable à la souris, qui reste toujours
    au-dessus des autres fenêtres (même un lecteur vidéo externe).
    Permet d'ajouter plusieurs intervalles Début/Fin (comme dans l'app)
    puis de tout injecter d'un coup dans l'app principale via `validated`.
    La vidéo cible est déjà connue (fixée à l'ouverture), donc pas de
    sélecteur ni de titre affiché ici.
    """
    validated = pyqtSignal(list)  # [(start_hms, end_hms, video_idx), ...]

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowFlags(
            Qt.WindowType.Tool
            | Qt.WindowType.FramelessWindowHint
            | Qt.WindowType.WindowStaysOnTopHint
        )
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground)
        self._drag_pos = None
        self._timelines: dict[int, TimelineWidget] = {}
        self._local_intervals: list[tuple[str, str, int]] = []

        outer = QVBoxLayout(self)
        outer.setContentsMargins(0, 0, 0, 0)

        frame = QFrame()
        frame.setObjectName("toast_frame")
        frame.setStyleSheet(f"""
            QFrame#toast_frame {{
                background-color: {BG_PANEL};
                border: 2px solid {ACCENT2};
                border-radius: 10px;
            }}
        """)
        outer.addWidget(frame)

        layout = QVBoxLayout(frame)
        layout.setContentsMargins(12, 10, 12, 12)
        layout.setSpacing(8)

        # Pas de titre : juste un bouton de fermeture en haut à droite
        top_row = QHBoxLayout()
        top_row.addStretch()
        btn_close = QPushButton("✕")
        btn_close.setFixedSize(22, 22)
        btn_close.setStyleSheet(
            f"QPushButton {{ background-color: transparent; color: {TEXT_MUTED}; border: none; }}"
            f"QPushButton:hover {{ background-color: {SEL_END}; color: white; border-radius: 4px; }}"
        )
        btn_close.clicked.connect(self.hide)
        top_row.addWidget(btn_close)
        layout.addLayout(top_row)

        # Zone défilable contenant une jauge par vidéo ouverte (V1, V2, V3...)
        self._jauges_scroll = QScrollArea()
        self._jauges_scroll.setWidgetResizable(True)
        self._jauges_scroll.setFixedHeight(180)
        self._jauges_scroll.setStyleSheet("QScrollArea { background: transparent; border: none; }")

        self._jauges_container = QWidget()
        self._jauges_container.setStyleSheet("background: transparent;")
        self._jauges_layout = QVBoxLayout(self._jauges_container)
        self._jauges_layout.setContentsMargins(0, 0, 0, 0)
        self._jauges_layout.setSpacing(6)
        self._jauges_layout.addStretch()

        self._jauges_scroll.setWidget(self._jauges_container)
        layout.addWidget(self._jauges_scroll)

        # Liste des intervalles définis dans le toast (avant validation)
        self._list_local = QListWidget()
        self._list_local.setFixedHeight(90)
        layout.addWidget(self._list_local)

        btn_row = QHBoxLayout()
        btn_remove = self._compact_btn("🗑 Supprimer", self._remove_local_interval, "#7f1d1d")
        btn_clear = self._compact_btn("🗑 Tout effacer", self._clear_local_intervals, "#4a1d1d")
        btn_row.addWidget(btn_remove)
        btn_row.addWidget(btn_clear)
        layout.addLayout(btn_row)

        # Valider : envoie tous les intervalles du toast à l'app d'un coup
        self._btn_validate = QPushButton("✓  Valider")
        self._btn_validate.setStyleSheet(
            f"QPushButton {{ background-color: {GREEN}; color: white; font-weight: bold; "
            f"padding: 6px; border-radius: 5px; }}"
            f"QPushButton:hover {{ background-color: {ACCENT}; }}"
        )
        self._btn_validate.clicked.connect(self._on_validate)
        layout.addWidget(self._btn_validate)

        self.resize(910, 400)

    def _label(self, text: str) -> QLabel:
        lbl = QLabel(text)
        lbl.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        return lbl

    def _compact_btn(self, text: str, cmd, bg: str) -> QPushButton:
        btn = QPushButton(text)
        btn.setStyleSheet(f"QPushButton {{ background-color: {bg}; }}")
        btn.clicked.connect(cmd)
        return btn

    def set_videos(self, video_infos: list[dict]):
        """
        Reconstruit une jauge (TimelineWidget) par vidéo ouverte, avec un
        label 'V{numero}' à l'extrême gauche de chaque jauge.
        `video_infos` = self.video_infos de l'app (liste de dict avec "duration").
        """
        # Nettoyage des anciennes jauges
        while self._jauges_layout.count():
            item = self._jauges_layout.takeAt(0)
            w = item.widget()
            if w is not None:
                w.setParent(None)
                w.deleteLater()
        self._timelines.clear()

        for idx, info in enumerate(video_infos):
            row = QHBoxLayout()
            row.setSpacing(8)

            lbl_num = QLabel(f"V{idx + 1}")
            lbl_num.setFixedWidth(34)
            lbl_num.setAlignment(Qt.AlignmentFlag.AlignCenter)
            lbl_num.setStyleSheet(
                f"color: {TEXT_MAIN}; background-color: {BG_CARD}; "
                f"border-radius: 4px; font-weight: bold; padding: 3px 0;"
            )
            row.addWidget(lbl_num)

            timeline = TimelineWidget()
            timeline.set_duration(info["duration"])
            timeline.start_selected.connect(
                lambda secs, i=idx: self._on_timeline_start(i, secs))
            timeline.end_selected.connect(
                lambda secs, i=idx: self._on_timeline_end(i, secs))
            row.addWidget(timeline)

            self._timelines[idx] = timeline

            row_widget = QWidget()
            row_widget.setLayout(row)
            self._jauges_layout.insertWidget(self._jauges_layout.count() - 1, row_widget)

    def _on_timeline_start(self, video_idx: int, secs: float):
        # Le marqueur début est déjà posé visuellement par la jauge concernée ;
        # rien d'autre à faire ici.
        pass

    def _on_timeline_end(self, video_idx: int, secs: float):
        # Dès que début (clic gauche) + fin (clic droit) sont définis sur UNE
        # jauge précise, on ajoute directement l'intervalle pour CETTE vidéo.
        timeline = self._timelines.get(video_idx)
        if timeline is None:
            return
        start_s, end_s = timeline.get_selection()
        if start_s is not None and end_s is not None and end_s > start_s:
            self._add_local_interval(video_idx, secs_to_hms(start_s), secs_to_hms(end_s))

    def _add_local_interval(self, video_idx: int, start_hms: str, end_hms: str):
        triplet = (start_hms, end_hms, video_idx)
        if triplet in self._local_intervals:
            return
        self._local_intervals.append(triplet)
        self._list_local.addItem(f"V{video_idx + 1}   {start_hms} → {end_hms}")
        self._list_local.scrollToBottom()

    def _remove_local_interval(self):
        row = self._list_local.currentRow()
        if row < 0:
            return
        self._list_local.takeItem(row)
        self._local_intervals.pop(row)

    def _clear_local_intervals(self):
        self._list_local.clear()
        self._local_intervals.clear()

    def _on_validate(self):
        if not self._local_intervals:
            return

        # (start_hms, end_hms, video_idx) pour chaque intervalle, toutes vidéos confondues
        self.validated.emit(list(self._local_intervals))
        self._clear_local_intervals()

    # ─── Déplacement libre de la fenêtre (drag n'importe où) ───
    def mousePressEvent(self, event):
        if event.button() == Qt.MouseButton.LeftButton:
            self._drag_pos = event.globalPosition().toPoint() - self.frameGeometry().topLeft()
            event.accept()

    def mouseMoveEvent(self, event):
        if self._drag_pos is not None and event.buttons() & Qt.MouseButton.LeftButton:
            self.move(event.globalPosition().toPoint() - self._drag_pos)
            event.accept()

    def mouseReleaseEvent(self, event):
        self._drag_pos = None
        event.accept()


# ─────────────────────────────────────────────
# App principale
# ─────────────────────────────────────────────
class VideoCompilationApp(QMainWindow):
    _ui_signal = pyqtSignal(object)

    def __init__(self):
        super().__init__()
        self.setWindowTitle("Video Compilation Tool")
        self.resize(1650, 900)
        
        self._ui_signal.connect(self._execute_ui_task)
        self.setMinimumSize(900, 600)

        self.video_paths: list[str] = []
        self.video_infos: list[dict] = []
        self.last_dir = DEFAULT_VIDEO_DIR
        self.total_duration: float = 0.0
        self.thumb_h: int = 45
        self.thumbnails: list[dict] = []
        self.intervals: list[dict] = []
        self.temp_dir = os.path.join(tempfile.gettempdir(), "vidcomp_temp")
        self._thumb_dir = os.path.join(tempfile.gettempdir(), "vidcomp_thumbs")
        os.makedirs(self.temp_dir, exist_ok=True)
        self.loading = False
        self._proc_thumb = None
        self._abort_thumbs = False
        self._pending_delete: list[str] = []
        self._current_start_video_idx: int = -1
        self._lbl_empty: QLabel | None = None
        self._interval_toast: "IntervalToast | None" = None
        
        # NOUVEAU : Conteneur pour les boutons de navigation vidéo
        self._conteneur_navigation_videos = None
        # NOUVEAU : Dictionnaire pour mémoriser premier indice de vignette par vidéo
        self._index_premiere_vignette_par_video: dict[int, int] = {}

        self._build_ui()

    @pyqtSlot(object)
    def _execute_ui_task(self, fn):
        try:
            fn()
        except Exception as exc:
            import traceback
            traceback.print_exc()
            self._set_status(f"Erreur interne : {exc}", SEL_END)

    def _ui(self, fn):
        """Exécute fn dans le thread UI via le signal _ui_signal."""
        self._ui_signal.emit(fn)

    # ──────────────── Construction UI ────────────────

    def _build_ui(self):
        central = QWidget()
        self.setCentralWidget(central)
        root_layout = QVBoxLayout(central)
        root_layout.setContentsMargins(0, 0, 0, 0)
        root_layout.setSpacing(0)
        self._build_topbar(root_layout)
        self._build_thumb_area(root_layout)
        self._build_bottom_panel(root_layout)
        self._build_statusbar(root_layout)

    def _build_topbar(self, parent_layout: QVBoxLayout):
        bar = QFrame()
        bar.setObjectName("topbar")
        layout = QVBoxLayout(bar)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(0)
        
        # Première ligne : boutons et infos
        ligne1 = QFrame()
        ligne1.setObjectName("topbar")
        ligne1.setFixedHeight(52)
        layout_ligne1 = QHBoxLayout(ligne1)
        layout_ligne1.setContentsMargins(16, 0, 16, 0)

        title = QLabel("COMPILATION VIDEO")
        title.setFont(QFont("Segoe UI", 13, QFont.Weight.Bold))
        title.setStyleSheet(f"color: {ACCENT}; background: transparent;")
        layout_ligne1.addWidget(title)

        self._btn_open = self._btn("Ouvrir video", self._open_video)
        layout_ligne1.addWidget(self._btn_open)

        self._btn_concat = self._btn("Concatener videos", self._open_concat)
        layout_ligne1.addWidget(self._btn_concat)

        self._btn_mosaic = self._btn("Generer mosaique", self._generate_mosaic)
        layout_ligne1.addWidget(self._btn_mosaic)

        self._lbl_video = QLabel("Aucune video selectionnee")
        self._lbl_video.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        layout_ligne1.addWidget(self._lbl_video)

        self._lbl_duration = QLabel("")
        self._lbl_duration.setFont(QFont("Segoe UI", 8))
        self._lbl_duration.setStyleSheet(f"color: {ACCENT2}; background: transparent;")
        layout_ligne1.addWidget(self._lbl_duration)

        self._lbl_size = QLabel("")
        self._lbl_size.setFont(QFont("Segoe UI", 8))
        self._lbl_size.setStyleSheet(f"color: {ACCENT2}; background: transparent;")
        layout_ligne1.addWidget(self._lbl_size)

        layout_ligne1.addStretch()
        layout.addWidget(ligne1)
        
        # Barre de navigation supprimée de l'affichage pour gagner de l'espace vertical.
        # On garde le conteneur en mémoire (caché) pour ne pas casser
        # _rafraichir_navigation_videos() qui s'y réfère ailleurs dans le code.
        self._conteneur_navigation_videos = QWidget()
        layout_cont = QHBoxLayout(self._conteneur_navigation_videos)
        layout_cont.setContentsMargins(4, 2, 4, 2)
        layout_cont.setSpacing(6)
        self._conteneur_navigation_videos.setVisible(False)
        
        parent_layout.addWidget(bar)

    def _build_thumb_area(self, parent_layout: QVBoxLayout):
        wrapper = QWidget()
        layout = QVBoxLayout(wrapper)
        layout.setContentsMargins(10, 6, 10, 0)

        legend = QLabel("⬤ Clic gauche = Début   ⬤ Clic droit = Fin")
        legend.setFont(QFont("Segoe UI", 8))
        legend.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        layout.addWidget(legend)

        self._progress_bar = QProgressBar()
        self._progress_bar.setRange(0, 100)
        self._progress_bar.setFixedHeight(8)
        self._progress_bar.setVisible(False)
        layout.addWidget(self._progress_bar)

        self._scroll = QScrollArea()
        self._scroll.setWidgetResizable(True)
        self._scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)

        self._grid_widget = QWidget()
        self._grid_layout = QGridLayout(self._grid_widget)
        self._grid_layout.setSpacing(4)
        self._grid_layout.setAlignment(Qt.AlignmentFlag.AlignTop | Qt.AlignmentFlag.AlignHCenter)
        self._scroll.setWidget(self._grid_widget)
        layout.addWidget(self._scroll, stretch=1)

        self._show_empty_message("Ouvrez une vidéo pour voir les vignettes")
        parent_layout.addWidget(wrapper, stretch=1)

    def _build_bottom_panel(self, parent_layout: QVBoxLayout):
        panel = QFrame()
        panel.setObjectName("bottom_panel")
        panel_layout = QVBoxLayout(panel)
        panel_layout.setContentsMargins(8, 6, 8, 8)

        row1 = QHBoxLayout()
        row1.addWidget(self._make_label("Début :"))
        self._te_start = TimeEntry()
        row1.addWidget(self._te_start)
        row1.addSpacing(10)

        row1.addWidget(self._make_label("Fin :"))
        self._te_end = TimeEntry()
        row1.addWidget(self._te_end)
        row1.addSpacing(10)

        btn_add = self._btn("+ Ajouter l'intervalle", self._add_interval)
        btn_add.setStyleSheet(f"QPushButton {{ background-color: {ACCENT2}; }}")
        row1.addWidget(btn_add)

        btn_toast = self._btn("📌 Toast flottant", self._open_interval_toast)
        row1.addWidget(btn_toast)

        row1.addStretch()

        self._btn_delete_loaded = self._btn(
            "🗑  Supprimer les vidéos chargées",
            self._delete_all_loaded_videos,
            bg="#7f1d1d",
        )
        self._btn_delete_loaded.setVisible(False)
        row1.addWidget(self._btn_delete_loaded)

        self._btn_compile = self._btn("🎬  Créer la compilation", self._create_compilation)
        self._btn_compile.setStyleSheet(f"QPushButton {{ background-color: {ACCENT}; }}")
        row1.addWidget(self._btn_compile)
        panel_layout.addLayout(row1)

        row2 = QHBoxLayout()
        row2.addWidget(self._make_label("Intervalles :"))

        self._lb_intervals = QListWidget()
        self._lb_intervals.setFixedSize(320, 90)
        row2.addWidget(self._lb_intervals)

        btn_col = QVBoxLayout()
        btn_col.addWidget(self._btn("↑ Monter",       self._move_interval_up,   compact=True))
        btn_col.addWidget(self._btn("↓ Descendre",    self._move_interval_down, compact=True))
        btn_col.addWidget(self._btn("🗑 Supprimer",    self._remove_interval,    compact=True, bg="#7f1d1d"))
        btn_col.addWidget(self._btn("🗑 Tout effacer", self._clear_intervals,    compact=True, bg="#4a1d1d"))
        row2.addLayout(btn_col)

        self._lbl_total = QLabel("")
        self._lbl_total.setFont(QFont("Segoe UI", 8))
        self._lbl_total.setStyleSheet(f"color: {ORANGE}; background: transparent;")
        row2.addWidget(self._lbl_total)
        
        self._lw_formats = QListWidget()
        self._lw_formats.setFlow(QListWidget.Flow.LeftToRight)
        self._lw_formats.setWrapping(True)
        self._lw_formats.setResizeMode(QListWidget.ResizeMode.Adjust)
        self._lw_formats.setStyleSheet(f"background: transparent; border: none; outline: none;")
        self._lw_formats.setSelectionMode(QListWidget.SelectionMode.NoSelection)
        self._lw_formats.setSpacing(8)
        self._lw_formats.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.MinimumExpanding)
        row2.addWidget(self._lw_formats, stretch=1)

        panel_layout.addLayout(row2)
        parent_layout.addWidget(panel)

    def _build_statusbar(self, parent_layout: QVBoxLayout):
        bar = QFrame()
        bar.setObjectName("statusbar")
        bar.setFixedHeight(26)
        layout = QHBoxLayout(bar)
        layout.setContentsMargins(10, 0, 10, 0)
        self._lbl_status = QLabel("Prêt.")
        self._lbl_status.setFont(QFont("Segoe UI", 8))
        self._lbl_status.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        layout.addWidget(self._lbl_status)
        parent_layout.addWidget(bar)

    def _btn(self, text, cmd, compact=False, bg=BG_CARD):
        btn = QPushButton(text)
        btn.clicked.connect(lambda _checked=False: cmd())
        if compact:
            btn.setSizePolicy(QSizePolicy.Policy.Preferred, QSizePolicy.Policy.Fixed)
        if bg != BG_CARD:
            btn.setStyleSheet(f"QPushButton {{ background-color: {bg}; }}")
        return btn

    def _make_label(self, text: str) -> QLabel:
        lbl = QLabel(text)
        lbl.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        return lbl

    def _set_status(self, msg: str, color=TEXT_MUTED):
        self._lbl_status.setText(msg)
        self._lbl_status.setStyleSheet(f"color: {color}; background: transparent;")

    def _show_empty_message(self, text: str, color=TEXT_MUTED, size=14):
        self._clear_grid()
        self._lbl_empty = QLabel(text)
        self._lbl_empty.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self._lbl_empty.setFont(QFont("Segoe UI", size))
        self._lbl_empty.setStyleSheet(f"color: {color}; background: transparent; padding: 80px;")
        self._grid_layout.addWidget(self._lbl_empty, 0, 0, 1, COLUMNS)

    def _browse_videos(self):
        init = DEFAULT_VIDEO_DIR if os.path.isdir(DEFAULT_VIDEO_DIR) else os.path.expanduser("~")
        path, _ = QFileDialog.getOpenFileName(
            self,
            "Sélectionner une vidéo",
            init,
            "Vidéos (*.mp4 *.mkv *.avi *.mov *.wmv);;Tous (*.*)"
        )
        if path:
            self.last_dir = os.path.dirname(path)
            self.video_paths = [path]
            self._load_thumbnails()

    def _open_concat(self):
        dlg = ConcatDialog(self)
        dlg.exec()

    def _generate_mosaic(self):
        init = DEFAULT_VIDEO_DIR if os.path.isdir(DEFAULT_VIDEO_DIR) else os.path.expanduser("~")
        path, _ = QFileDialog.getOpenFileName(
            self,
            "Sélectionner une vidéo pour mosaïque",
            init,
            "Vidéos (*.mp4 *.mkv *.avi *.mov *.wmv *.webm *.ts);;Tous (*.*)"
        )
        if not path:
            return

        self._set_status(f"Génération de la mosaïque pour {Path(path).name}...", ORANGE)
        self._btn_mosaic.setEnabled(False)

        def worker():
            try:
                self._create_mosaic_process(path)
                self._ui(lambda: self._set_status("Mosaïque générée avec succès.", GREEN))
            except Exception as exc:
                msg = str(exc)
                self._ui(lambda msg=msg: QMessageBox.critical(
                    self, "Erreur", f"Erreur lors de la génération de la mosaïque:\n{msg}"))
                self._ui(lambda: self._set_status("Erreur lors de la génération de la mosaïque.", SEL_END))
            finally:
                self._ui(lambda: self._btn_mosaic.setEnabled(True))

        threading.Thread(target=worker, daemon=True).start()

    def _create_mosaic_process(self, video_path: str, custom_mosaic_dir=None):
        duration = self._ffprobe_duration(video_path)
        vw, vh = self._ffprobe_size(video_path)
        
        tile_w = 320
        tile_h = int(vh * (tile_w / vw)) if vw else 180
        
        video_name = Path(video_path).stem
        if custom_mosaic_dir:
            mosaic_dir = Path(custom_mosaic_dir)
        else:
            video_dir = Path(video_path).parent
            mosaic_dir = video_dir / "mozaique"
            
        mosaic_dir.mkdir(parents=True, exist_ok=True)
        out_path = mosaic_dir / f"{video_name}.webp"
        
        start_t = duration * 0.02
        end_t = duration * 0.98
        step = (end_t - start_t) / 35.0 if 35 else 0
        timestamps = [start_t + i * step for i in range(36)]
        
        from concurrent.futures import ThreadPoolExecutor
        
        with tempfile.TemporaryDirectory() as td:
            thumbs = [None] * 36
            
            def extract(i, t):
                img_path = os.path.join(td, f"thumb_{i}.jpg")
                cmd = [
                    "ffmpeg", "-y", "-v", "error", "-ss", str(t), "-i", video_path,
                    "-vframes", "1", "-vf", f"scale={tile_w}:{tile_h}",
                    "-q:v", "2", img_path
                ]
                subprocess.run(cmd, creationflags=_NO_WINDOW)
                if os.path.exists(img_path):
                    thumbs[i] = (img_path, t)

            with ThreadPoolExecutor(max_workers=8) as executor:
                for i, t in enumerate(timestamps):
                    executor.submit(extract, i, t)
            
            valid_thumbs = [th for th in thumbs if th is not None]
            if not valid_thumbs:
                raise RuntimeError("Aucune image n'a pu être extraite.")
                
            mosaic_w = tile_w * 6
            mosaic_h = tile_h * 6
            mosaic = Image.new("RGB", (mosaic_w, mosaic_h), "black")
            
            try:
                font = ImageFont.truetype("arial.ttf", 24)
            except OSError:
                font = ImageFont.load_default()
                
            for i, (p, t) in enumerate(valid_thumbs):
                row = i // 6
                col = i % 6
                x = col * tile_w
                y = row * tile_h
                with Image.open(p) as img:
                    draw = ImageDraw.Draw(img)
                    time_str = secs_to_hms(t)
                    bbox = draw.textbbox((0, 0), time_str, font=font)
                    tw = bbox[2] - bbox[0]
                    th = bbox[3] - bbox[1]
                    draw.rectangle([5, 5, 5 + tw + 6, 5 + th + 6], fill=(0,0,0,180))
                    draw.text((8, 8 - 2), time_str, fill="white", font=font)
                    mosaic.paste(img, (x, y))
            
            mosaic.save(out_path, format="WEBP", quality=80, method=6)

        return out_path

    # ──────────────── Ouverture vidéo ────────────────

    def _open_video(self):
        self._abort_thumbs = True
        if self._proc_thumb and self._proc_thumb.poll() is None:
            self._proc_thumb.kill()
            self._proc_thumb = None
        self.loading = False

        for pd in self._pending_delete:
            if os.path.exists(pd):
                self._delete_with_retry(pd)
        self._pending_delete.clear()

        init = DEFAULT_VIDEO_DIR if os.path.isdir(DEFAULT_VIDEO_DIR) else os.path.expanduser("~")
        paths, _ = QFileDialog.getOpenFileNames(
            self,
            "Sélectionner des vidéos",
            init,
            "Vidéos (*.mp4 *.mkv *.avi *.mov *.wmv *.flv *.webm *.m4v *.ts *.mts *.m2ts);;"
            "Transport Stream (*.ts *.mts *.m2ts);;"
            "Tous les fichiers (*.*)",
        )
        if paths:
            self._btn_delete_loaded.setVisible(False)
            self.video_paths = sorted(list(paths))
            self.last_dir = os.path.dirname(self.video_paths[0])
            if len(self.video_paths) == 1:
                self._lbl_video.setText(Path(self.video_paths[0]).name)
                self._lbl_video.setStyleSheet(f"color: {TEXT_MAIN}; background: transparent;")
            else:
                self._lbl_video.setText(f"{len(self.video_paths)} vidéos sélectionnées")
                self._lbl_video.setStyleSheet(f"color: {TEXT_MAIN}; background: transparent;")
            self._lb_intervals.clear()
            self.intervals.clear()
            self._update_total_label()
            self._load_thumbnails()

    # ──────────────── FFprobe ────────────────

    def _ffprobe_duration(self, path: str) -> float:
        r = subprocess.run(
            ["ffprobe", "-v", "error", "-show_entries", "format=duration",
             "-of", "default=noprint_wrappers=1:nokey=1", path],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=60, creationflags=_NO_WINDOW,
        )
        txt = r.stdout.strip()
        if not txt:
            raise RuntimeError(f"ffprobe: durée vide pour {Path(path).name}\n{r.stderr[:200]}")
        return float(txt)

    def _ffprobe_format_info(self, path: str) -> tuple[int, int, str, str]:
        import json as _json
        r = subprocess.run(
            ["ffprobe", "-v", "error", "-select_streams", "v:0",
             "-show_entries", "stream=width,height,codec_name,pix_fmt", "-of", "json", path],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
            timeout=60, creationflags=_NO_WINDOW,
        )
        try:
            data = _json.loads(r.stdout)
            stream = data["streams"][0]
            vw = int(stream["width"])
            vh = int(stream["height"])
            codec = str(stream.get("codec_name") or "").lower()
            pix_fmt = str(stream.get("pix_fmt") or "").lower()
            return vw, vh, codec, pix_fmt
        except Exception:
            return 1920, 1080, "", ""

    def _ffprobe_size(self, path: str) -> tuple[int, int]:
        vw, vh, _, _ = self._ffprobe_format_info(path)
        return vw, vh

    # ──────────────── Chargement vignettes ────────────────

    def _load_thumbnails(self):
        self.loading = True
        self._clear_grid()
        self.thumbnails.clear()
        self._show_empty_message("⏳ Lecture des informations vidéo…", ORANGE, 12)
        self._progress_bar.setValue(0)
        self._progress_bar.setVisible(True)
        self._set_status("Extraction des informations vidéo…", ORANGE)
        threading.Thread(target=self._thumb_thread, daemon=True).start()

    def _thumb_thread(self):
        import time as _time
        import re as _re

        self.video_infos.clear()
        self.total_duration = 0.0

        for i, path in enumerate(self.video_paths):
            self._ui(lambda i=i: self._set_status(
                f"Analyse vidéo {i+1}/{len(self.video_paths)}…", ORANGE))
            try:
                dur = self._ffprobe_duration(path)
                vw, vh, codec, pix_fmt = self._ffprobe_format_info(path)
                ext = Path(path).suffix.lower()
                format_key = (vw, vh, codec, pix_fmt, ext)
                self.video_infos.append({
                    "path": path,
                    "duration": dur,
                    "w": vw,
                    "h": vh,
                    "codec": codec,
                    "pix_fmt": pix_fmt,
                    "ext": ext,
                    "format_key": format_key,
                })
                self.total_duration += dur
            except Exception as e:
                name = Path(path).name
                self._ui(lambda e=e, n=name: self._set_status(f"⚠ Ignorée ({n}): {e}", SEL_END))

        if not self.video_infos:
            self._ui(lambda: self._set_status("❌ Aucune vidéo lisible.", SEL_END))
            self._ui(lambda: setattr(self, "loading", False))
            self._ui(lambda: self._progress_bar.setVisible(False))
            self._ui(lambda: self._update_formats_ui())
            return

        self.total_size_bytes = sum(
            os.path.getsize(info["path"]) for info in self.video_infos
            if os.path.exists(info["path"])
        )

        self._ui(lambda: self._lbl_duration.setText(
            f"Total: {secs_to_hms(self.total_duration)}"))
        self._ui(lambda: self._lbl_size.setText(
            f"  •  {bytes_to_readable(self.total_size_bytes)}"))

        self._ui(lambda: self._update_formats_ui())

        thumb_dir = self._thumb_dir
        if os.path.exists(thumb_dir):
            shutil.rmtree(thumb_dir, ignore_errors=True)
        os.makedirs(thumb_dir, exist_ok=True)
        # Vérification explicite
        if not os.path.exists(thumb_dir):
            self._ui(lambda: self._set_status(f"❌ Impossible de créer {thumb_dir}", SEL_END))
            return

        self._ui(self._clear_grid)
        self._abort_thumbs = False

        total_dur = sum(info["duration"] for info in self.video_infos)
        adapted_interval = 5

        total_overall_expected = 0
        video_params = []
        for info in self.video_infos:
            vw, vh, dur = info["w"], info["h"], info["duration"]
            effective_w, effective_h = THUMB_W, -2
            expected = max(1, int(dur) // adapted_interval)
            total_overall_expected += expected
            video_params.append((adapted_interval, effective_w, effective_h, expected))

        self._ui(lambda: self._set_status(
            f"Extraction de ~{total_overall_expected} vignettes "
            f"(1 toutes les {adapted_interval}s)…", ORANGE))

        global_idx = 0
        overall_progress = 0

        for vid_idx, (info, v_params) in enumerate(zip(self.video_infos, video_params)):
            if self._abort_thumbs:
                break

            adapted_interval, effective_w, effective_h, expected_thumbs = v_params
            self.thumb_h = effective_h
            path = info["path"]

            out_pattern = os.path.join(thumb_dir, f"v{vid_idx}_t_%06d.jpg")
            rate = f"1/{adapted_interval}"
            cmd = [
                "ffmpeg",
                "-skip_frame", "nokey",
                "-i", path,
                "-threads", "0",
                "-vf", f"fps={rate},scale={effective_w}:{effective_h}",
                "-q:v", "4",
                "-y",
                out_pattern,
            ]

            # ── Même logique que tkinter : stderr=PIPE, lecture ligne par ligne ──
            self._proc_thumb = subprocess.Popen(
                cmd,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                errors="replace",
                creationflags=_NO_WINDOW,
            )

            frame_re = _re.compile(r"frame=\s*(\d+)")
            last_update = _time.time()
            buf = ""
            last_loaded_frame = 0

            while True:
                if self._abort_thumbs:
                    self._proc_thumb.kill()
                    break
                ch = self._proc_thumb.stderr.read(1)
                if not ch:
                    break
                if ch in ("\r", "\n"):
                    m = frame_re.search(buf)
                    if m:
                        frame_n = int(m.group(1))
                        new_frames = []
                        while last_loaded_frame < frame_n - 1:
                            fname = f"v{vid_idx}_t_{last_loaded_frame + 1:06d}.jpg"
                            fpath = os.path.join(thumb_dir, fname)
                            ts = last_loaded_frame * adapted_interval
                            new_frames.append((fpath, ts, global_idx, vid_idx))
                            global_idx += 1
                            overall_progress += 1
                            last_loaded_frame += 1

                        if new_frames:
                            self._ui(lambda nf=new_frames, t=total_overall_expected:
                                     self._load_thumbs_batch(nf, t, False))

                        now = _time.time()
                        if now - last_update > 0.3:
                            last_update = now
                            prog = min(99, int(overall_progress / max(1, total_overall_expected) * 100))
                            msg = (f"Extraction vidéo {vid_idx+1}/{len(self.video_infos)} "
                                   f"({frame_n}/{expected_thumbs})…")
                            self._ui(lambda p=prog: self._progress_bar.setValue(p))
                            self._ui(lambda s=msg: self._set_status(s, ORANGE))
                    buf = ""
                else:
                    buf += ch

            self._proc_thumb.wait()
            self._proc_thumb = None

            if self._abort_thumbs:
                return

            # Extraction forcée de la dernière image
            last_thumb_path = os.path.join(thumb_dir, f"v{vid_idx}_last.jpg")
            seek_time = max(0.0, info["duration"] - 1.0)
            subprocess.run([
                "ffmpeg", "-y", "-ss", str(seek_time), "-i", path,
                "-vframes", "1", "-vf", f"scale={effective_w}:{effective_h}",
                "-q:v", "4", last_thumb_path
            ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=_NO_WINDOW)

            # ── Flush final (frames restantes après fin ffmpeg) ──
            try:
                all_files = sorted(
                    f for f in os.listdir(thumb_dir)
                    if f.startswith(f"v{vid_idx}_t_") and f.endswith(".jpg")
                )
            except OSError:
                all_files = []

            new_frames = []
            for i in range(last_loaded_frame, len(all_files)):
                fname = all_files[i]
                fpath = os.path.join(thumb_dir, fname)
                ts = i * adapted_interval
                new_frames.append((fpath, ts, global_idx, vid_idx))
                global_idx += 1
                overall_progress += 1
                
            if os.path.exists(last_thumb_path):
                new_frames.append((last_thumb_path, info["duration"], global_idx, vid_idx))
                global_idx += 1
                overall_progress += 1

            if new_frames:
                self._ui(lambda nf=new_frames, t=total_overall_expected:
                         self._load_thumbs_batch(nf, t, False))

        if not self._abort_thumbs:
            self._ui(lambda: self._on_load_complete(len(self.thumbnails)))

    # ──────────────── Affichage vignettes ────────────────

    def _clear_grid(self):
        while self._grid_layout.count():
            item = self._grid_layout.takeAt(0)
            widget = item.widget()
            if widget:
                widget.deleteLater()
        self._lbl_empty = None
        self._scroll.verticalScrollBar().setValue(0)

    def _load_thumbs_batch(self, batch: list, total: int, is_final: bool):
        for path, ts, global_idx, vid_idx in batch:
            self._add_thumb_card(path, ts, global_idx, vid_idx)
        if is_final:
            self._on_load_complete(len(self.thumbnails))

    def _add_thumb_card(self, path: str, ts: float, global_idx: int, vid_idx: int):
        if not os.path.exists(path):
            return
        try:
            if os.path.getsize(path) < 100:
                return
        except OSError:
            return

        try:
            img = Image.open(path)
            img.load()

            # Badge numéro de vidéo sur la première vignette de chaque vidéo
            is_first = not any(t.get("video_idx") == vid_idx for t in self.thumbnails)
            if is_first:
                draw = ImageDraw.Draw(img)
                try:
                    font = ImageFont.truetype("arial.ttf", 15)
                except OSError:
                    font = ImageFont.load_default()
                r = 12
                draw.ellipse([(2, 2), (2 + 2*r, 2 + 2*r)], fill="#e74c3c", outline="white", width=2)
                text = str(vid_idx + 1)
                bbox = draw.textbbox((0, 0), text, font=font)
                tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
                draw.text((2 + r - tw/2, 2 + r - th/2 - 1), text, fill="white", font=font)

            pixmap = pil_to_qpixmap(img)
        except Exception as e:
            import traceback
            print(f"Error loading thumb {path}: {e}")
            traceback.print_exc()
            return

        col = global_idx % COLUMNS
        row = global_idx // COLUMNS

        card = ThumbCard(self, ts, vid_idx, pixmap)
        self._grid_layout.addWidget(card, row, col)

        self.thumbnails.append({"ts": ts, "path": path, "card": card, "video_idx": vid_idx})

    def _on_load_complete(self, total: int):
        self.loading = False
        self._progress_bar.setVisible(False)
        self._set_status(
            f"OK {total} vignettes chargees • duree totale : {secs_to_hms(self.total_duration)}",
            GREEN,
        )
        self._refresh_highlights()
        # NOUVEAU : Rafraichir la navigation
        self._rafraichir_navigation_videos()

    # ──────────────── Clics sur vignettes ────────────────

    def _thumb_left_click(self, ts: float, vid_idx: int):
        self._current_start_video_idx = vid_idx
        self._te_start.set(secs_to_hms(ts))
        self._refresh_highlights()
        self._set_status(f"Début sélectionné : {secs_to_hms(ts)}", SEL_START)

    def _thumb_right_click(self, ts: float, vid_idx: int):
        self._te_end.set(secs_to_hms(ts))
        self._refresh_highlights()
        self._set_status(f"Fin sélectionnée : {secs_to_hms(ts)}", SEL_END)
        self._add_interval(auto=True, vid_idx=vid_idx)

    def _restore_card_color(self, card: ThumbCard):
        color = self._card_color_for(card.ts, card.vid_idx, self._te_start.get_secs(), self._te_end.get_secs())
        card.set_bg(color)

    def _refresh_highlights(self):
        start_s = self._te_start.get_secs()
        end_s   = self._te_end.get_secs()
        for info in self.thumbnails:
            info["card"].set_bg(self._card_color_for(info["ts"], info["video_idx"], start_s, end_s))

    def _card_color_for(self, ts: float, vid_idx: int, start_s: float, end_s: float) -> str:
        if self._current_start_video_idx == vid_idx and end_s > start_s:
            if abs(ts - start_s) < 1: return SEL_START
            if abs(ts - end_s)   < 1: return SEL_END
            if start_s < ts < end_s:  return SEL_MID
        for iv in self.intervals:
            if iv["video_idx"] == vid_idx:
                s, e = iv["start_s"], iv["end_s"]
                if e > s:
                    if abs(ts - s) < 1: return SEL_START
                    if abs(ts - e) < 1: return SEL_END
                    if s < ts < e:      return SEL_MID
        return BG_CARD

    # ──────────────── Gestion des intervalles ────────────────

    def _add_interval(self, auto=False, vid_idx=None):
        if not self.video_paths:
            if not auto: QMessageBox.warning(self, "Attention", "Ouvrez d'abord des vidéos.")
            return
        if vid_idx is None:
            vid_idx = self._current_start_video_idx
        if vid_idx == -1:
            if not auto: QMessageBox.warning(self, "Attention", "Sélectionnez d'abord un début sur une vignette.")
            return

        start_s = self._te_start.get_secs()
        end_s   = self._te_end.get_secs()
        if end_s <= start_s:
            if not auto: QMessageBox.warning(self, "Intervalle invalide", "La fin doit être après le début.")
            return
        dur = self.video_infos[vid_idx]["duration"]
        if end_s > dur + 1:
            if not auto: QMessageBox.warning(self, "Intervalle invalide", "La fin dépasse la durée de la vidéo.")
            return

        existing_idx = next(
            (i for i, iv in enumerate(self.intervals)
             if iv["video_idx"] == vid_idx and abs(iv["start_s"] - start_s) < 0.1),
            -1
        )
        if existing_idx != -1:
            self.intervals[existing_idx]["end_s"] = end_s
            self._set_status(f"Intervalle mis à jour [V{vid_idx+1}] : {secs_to_hms(start_s)} → {secs_to_hms(end_s)}", GREEN)
        else:
            self.intervals.append({"video_idx": vid_idx, "start_s": start_s, "end_s": end_s})
            self._set_status(f"Intervalle ajouté [V{vid_idx+1}] : {secs_to_hms(start_s)} → {secs_to_hms(end_s)}", GREEN)

        self._renumber_listbox()
        self._update_total_label()
        self._refresh_highlights()
        self._lb_intervals.scrollToBottom()

    def _launch_potplayer(self, video_path: str):
        """Lance la vidéo dans PotPlayer (ou le lecteur par défaut si introuvable)."""
        if not video_path or not os.path.exists(video_path):
            return
        potplayer = find_potplayer()
        try:
            if potplayer:
                subprocess.Popen(
                    [potplayer, video_path],
                    creationflags=_NO_WINDOW if os.name == "nt" else 0
                )
            elif os.name == "nt":
                os.startfile(video_path)  # fallback : lecteur associé par défaut
        except Exception as exc:
            QMessageBox.warning(
                self, "PotPlayer introuvable",
                f"Impossible de lancer PotPlayer automatiquement.\n"
                f"Vérifie/ajuste POTPLAYER_CANDIDATES en haut du script.\n\nDétail : {exc}"
            )

    def _open_interval_toast(self):
        """Ouvre (ou remonte au premier plan) le toast flottant d'intervalles."""
        if not self.video_paths:
            QMessageBox.warning(self, "Attention", "Ouvrez d'abord des vidéos.")
            return

        # Vidéo déjà connue : celle en cours de sélection, sinon la dernière ouverte
        vid_idx = self._current_start_video_idx
        if vid_idx == -1:
            vid_idx = len(self.video_infos) - 1

        # Lance la vidéo correspondante dans PotPlayer pour visionnage
        self._launch_potplayer(self.video_infos[vid_idx]["path"])

        if self._interval_toast is None:
            self._interval_toast = IntervalToast()
            self._interval_toast.validated.connect(self._on_toast_validated)

        # Une jauge par vidéo ouverte (V1, V2, V3...) affichée dans le toast
        self._interval_toast.set_videos(self.video_infos)

        # Positionne le toast près du coin haut-droit de l'écran (hors de l'app)
        screen = self.screen()
        if screen is not None:
            geo = screen.availableGeometry()
            x = geo.right() - self._interval_toast.width() - 40
            y = geo.top() + 80
            self._interval_toast.move(x, y)

        self._interval_toast.show()
        self._interval_toast.raise_()
        self._interval_toast.activateWindow()

    def _on_toast_validated(self, intervals: list):
        """Appelé quand on clique sur 'Valider' dans le toast flottant.
        Reçoit une liste d'intervalles (start_hms, end_hms, video_idx), pouvant
        provenir de plusieurs vidéos différentes, à ajouter d'un coup."""
        nb_ajoutes = 0
        videos_concernees = set()
        for start_hms, end_hms, vid_idx in intervals:
            if vid_idx < 0 or vid_idx >= len(self.video_infos):
                continue
            self._te_start.set(start_hms)
            self._te_end.set(end_hms)
            self._current_start_video_idx = vid_idx
            self._add_interval(auto=True, vid_idx=vid_idx)
            nb_ajoutes += 1
            videos_concernees.add(vid_idx + 1)

        videos_txt = ", ".join(f"V{n}" for n in sorted(videos_concernees))
        self._set_status(
            f"{nb_ajoutes} intervalle(s) reçu(s) du toast flottant [{videos_txt}]", GREEN
        )

    def _remove_interval(self):
        idx = self._lb_intervals.currentRow()
        if idx < 0: return
        self._lb_intervals.takeItem(idx)
        self.intervals.pop(idx)
        self._renumber_listbox()
        self._update_total_label()
        self._refresh_highlights()

    def _clear_intervals(self):
        if not self.intervals: return
        if QMessageBox.question(self, "Confirmer", "Effacer tous les intervalles ?") == QMessageBox.StandardButton.Yes:
            self._lb_intervals.clear()
            self.intervals.clear()
            self._update_total_label()
            self._refresh_highlights()

    def _move_interval_up(self):
        idx = self._lb_intervals.currentRow()
        if idx <= 0: return
        self.intervals[idx-1], self.intervals[idx] = self.intervals[idx], self.intervals[idx-1]
        self._renumber_listbox()
        self._lb_intervals.setCurrentRow(idx - 1)

    def _move_interval_down(self):
        idx = self._lb_intervals.currentRow()
        if idx < 0 or idx >= len(self.intervals) - 1: return
        self.intervals[idx+1], self.intervals[idx] = self.intervals[idx], self.intervals[idx+1]
        self._renumber_listbox()
        self._lb_intervals.setCurrentRow(idx + 1)

    def _renumber_listbox(self):
        self._lb_intervals.clear()
        for iv in self.intervals:
            dur = iv["end_s"] - iv["start_s"]
            self._lb_intervals.addItem(
                f"[V{iv['video_idx']+1}] {secs_to_hms(iv['start_s'])} → "
                f"{secs_to_hms(iv['end_s'])}  ({secs_to_hms(dur)})"
            )

    def _update_total_label(self):
        total = sum(iv["end_s"] - iv["start_s"] for iv in self.intervals)
        n = len(self.intervals)
        self._lbl_total.setText(f"Total : {n} segment(s)  •  {secs_to_hms(total)}" if n else "")

    def _update_formats_ui(self):
        for i in range(self._lw_formats.count()):
            w = self._lw_formats.itemWidget(self._lw_formats.item(i))
            if w:
                w.deleteLater()
        self._lw_formats.clear()
        
        for i, info in enumerate(self.video_infos):
            p = Path(info["path"])
            text = f"[video {i+1}: ({info['w']} x {info['h']}) {p.name} ]"
            
            w = QWidget()
            l = QHBoxLayout(w)
            l.setContentsMargins(0, 0, 0, 0)
            l.setSpacing(4)
            
            btn = QPushButton("X")
            btn.setFixedSize(20, 20)
            btn.setStyleSheet(f"background-color: transparent; color: {SEL_END}; font-weight: bold; border: none;")
            btn.setCursor(Qt.CursorShape.PointingHandCursor)
            btn.clicked.connect(lambda checked=False, idx=i: self._remove_video_by_index(idx))
            
            lbl = QPushButton(text)
            lbl.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent; text-align: left; border: none;")
            lbl.setCursor(Qt.CursorShape.PointingHandCursor)
            lbl.clicked.connect(lambda checked=False, idx=i: self._naviguer_vers_video(idx + 1))
            
            l.addWidget(btn)
            l.addWidget(lbl)
            
            w.adjustSize()
            item = QListWidgetItem()
            item.setSizeHint(w.sizeHint())
            self._lw_formats.addItem(item)
            self._lw_formats.setItemWidget(item, w)
        
        # NOUVEAU : Rafraichir la navigation vidéo
        self._rafraichir_navigation_videos()

    def _rafraichir_navigation_videos(self):
        """Vide et reconstruit la barre de navigation avec les vidéos actuelles"""
        # Vider le conteneur
        layout = self._conteneur_navigation_videos.layout()
        for i in reversed(range(layout.count())):
            item = layout.takeAt(i)
            if item.widget():
                item.widget().deleteLater()
        
        # Reconstruire la liste de boutons
        for i, info in enumerate(self.video_infos):
            btn = BoutonNavigationVideo(i + 1, info["path"], self)
            self._conteneur_navigation_videos.layout().addWidget(btn)
        
        # Espacer les boutons
        self._conteneur_navigation_videos.layout().addStretch()

    def _naviguer_vers_video(self, numerovideo: int):
        """Fait défiler vers la première vignette d'une vidéo"""
        indicevideo = numerovideo - 1  # Convertir de 1-based à 0-based
        
        # Trouver la première vignette de cette vidéo
        premiere_vignette = None
        for thumb in self.thumbnails:
            if thumb["video_idx"] == indicevideo:
                premiere_vignette = thumb["card"]
                break
        
        if premiere_vignette:
            # Faire défiler jusqu'à cette vignette
            self._scroll.ensureWidgetVisible(premiere_vignette)
            # Mettre en évidence la première vignette
            premiere_vignette.set_bg(ACCENT)
            QTimer.singleShot(1500, self._refresh_highlights)

    def _remove_video_by_index(self, idx: int):
        if idx < 0 or idx >= len(self.video_infos):
            return
            
        removed_path = self.video_paths.pop(idx)
        removed_info = self.video_infos.pop(idx)
        self.total_duration -= removed_info["duration"]
        if os.path.exists(removed_info["path"]):
            self.total_size_bytes -= os.path.getsize(removed_info["path"])
        self._lbl_duration.setText(f"Total: {secs_to_hms(self.total_duration)}")
        self._lbl_size.setText(f"  •  {bytes_to_readable(self.total_size_bytes)}")
        
        if os.path.exists(removed_path):
            self._delete_with_retry(removed_path)
        
        thumbs_to_keep = []
        for thumb in self.thumbnails:
            if thumb["video_idx"] == idx:
                thumb["card"].setParent(None)
                thumb["card"].deleteLater()
            else:
                if thumb["video_idx"] > idx:
                    thumb["video_idx"] -= 1
                    thumb["card"].vid_idx -= 1
                thumbs_to_keep.append(thumb)
        self.thumbnails = thumbs_to_keep
        
        while self._grid_layout.count():
            self._grid_layout.takeAt(0)
            
        for i, thumb in enumerate(self.thumbnails):
            col = i % COLUMNS
            row = i // COLUMNS
            self._grid_layout.addWidget(thumb["card"], row, col)
            
        intervals_to_keep = []
        for iv in self.intervals:
            if iv["video_idx"] == idx:
                continue
            if iv["video_idx"] > idx:
                iv["video_idx"] -= 1
            intervals_to_keep.append(iv)
        self.intervals = intervals_to_keep
        
        if self._current_start_video_idx == idx:
            self._current_start_video_idx = -1
        elif self._current_start_video_idx > idx:
            self._current_start_video_idx -= 1
            
        self._renumber_listbox()
        self._update_total_label()
        self._refresh_highlights()
        self._update_formats_ui()
        if not self.video_paths:
            self._btn_delete_loaded.setVisible(False)

    # ──────────────── Création de la compilation ────────────────

    def _create_compilation(self):
        if not self.video_paths:
            QMessageBox.warning(self, "Attention", "Ouvrez d'abord des vidéos.")
            return
        if not self.intervals:
            QMessageBox.warning(self, "Attention", "Ajoutez au moins un intervalle.")
            return

        # Regrouper les intervalles par format identique (quel que soit l'ordre)
        grouped: dict[tuple, list[dict]] = {}
        for iv in self.intervals:
            vid_idx = iv["video_idx"]
            info = self.video_infos[vid_idx]
            fmt_key = info.get("format_key") or (
                info.get("w", 0),
                info.get("h", 0),
                info.get("codec", ""),
                info.get("pix_fmt", ""),
                Path(info["path"]).suffix.lower(),
            )
            grouped.setdefault(fmt_key, []).append(iv)

        ts = datetime.now().strftime("%Y%m%d_%H%M%S")
        multi_formats = len(grouped) > 1
        jobs: list[tuple[list[dict], str]] = []

        for fmt_key, group_ivs in grouped.items():
            distinct_vids = list(dict.fromkeys(iv["video_idx"] for iv in group_ivs))
            first_path = Path(self.video_infos[distinct_vids[0]]["path"])
            output_dir = first_path.parent / "compilation"
            output_dir.mkdir(parents=True, exist_ok=True)

            base = first_path.stem
            ext = first_path.suffix
            if len(distinct_vids) > 1:
                base += "_multi"
            if multi_formats:
                vw, vh = fmt_key[0], fmt_key[1]
                codec = fmt_key[2]
                fmt_tag = f"{vw}x{vh}_{codec}" if codec else f"{vw}x{vh}"
                out = output_dir / f"{base}_{fmt_tag}_{ts}{ext}"
            else:
                out = output_dir / f"{base}_{ts}{ext}"

            jobs.append((group_ivs, str(out)))

        self._btn_compile.setEnabled(False)
        self._btn_delete_loaded.setVisible(False)
        self._set_status("Extraction des segments…", ORANGE)
        threading.Thread(target=self._compile_thread, args=(jobs,), daemon=True).start()

    def _compile_thread(self, jobs: list[tuple[list[dict], str]]):
        try:
            total_all = sum(len(group_ivs) for group_ivs, _ in jobs)
            done_all = 0
            output_paths: list[str] = []

            for g_idx, (group_ivs, output_path) in enumerate(jobs):
                clips_dir = os.path.join(self.temp_dir, f"clips_{g_idx}")
                os.makedirs(clips_dir, exist_ok=True)
                concat_file = os.path.join(self.temp_dir, f"concat_{g_idx}.txt")
                clip_paths: list[str] = []

                try:
                    for i, iv in enumerate(group_ivs):
                        done_all += 1
                        cur_done = done_all
                        self._ui(lambda d=cur_done, t=total_all: self._set_status(
                            f"Extraction segment {d}/{t}…", ORANGE))
                        vid_idx = iv["video_idx"]
                        v_path = self.video_infos[vid_idx]["path"]
                        clip = os.path.join(clips_dir, f"clip_{i:04d}{Path(v_path).suffix}")
                        dur = iv["end_s"] - iv["start_s"]

                        result = subprocess.run(
                            ["ffmpeg", "-ss", str(iv["start_s"]), "-i", v_path,
                             "-t", str(dur), "-map", "0", "-map_metadata", "0", "-c", "copy",
                             "-avoid_negative_ts", "make_zero", "-reset_timestamps", "1",
                             "-y", clip],
                            capture_output=True, text=True, encoding="utf-8", errors="replace",
                            timeout=600, creationflags=_NO_WINDOW,
                        )
                        if result.returncode != 0:
                            raise RuntimeError(f"FFmpeg erreur segment {cur_done}:\n{result.stderr[-500:]}")
                        clip_paths.append(clip)

                    self._ui(lambda g=g_idx, n=len(jobs): self._set_status(
                        f"Assemblage ({g+1}/{n})…" if n > 1 else "Assemblage…", ORANGE))
                    with open(concat_file, "w", encoding="utf-8") as f:
                        for cp in clip_paths:
                            f.write(f"file '{cp.replace(chr(92), '/')}'\n")

                    result = subprocess.run(
                        ["ffmpeg", "-f", "concat", "-safe", "0", "-i", concat_file,
                         "-map", "0", "-map_metadata", "0", "-c", "copy",
                         "-fflags", "+genpts", "-avoid_negative_ts", "make_zero",
                         "-y", output_path],
                        capture_output=True, text=True, encoding="utf-8", errors="replace",
                        timeout=600, creationflags=_NO_WINDOW,
                    )
                    if result.returncode != 0:
                        raise RuntimeError(f"FFmpeg concat erreur:\n{result.stderr[-500:]}")
                    output_paths.append(output_path)
                finally:
                    shutil.rmtree(clips_dir, ignore_errors=True)
                    if os.path.exists(concat_file):
                        try:
                            os.remove(concat_file)
                        except OSError:
                            pass

            self._ui(lambda paths=output_paths: self._compile_success(paths))

        except Exception as exc:
            msg = str(exc)
            self._ui(lambda msg=msg: self._compile_error(msg))

    def _compile_success(self, output_paths: list[str]):
        self._btn_compile.setEnabled(True)

        total_size = sum(os.path.getsize(p) for p in output_paths if os.path.exists(p))
        taille_txt = bytes_to_readable(total_size)

        if len(output_paths) == 1:
            self._set_status(
                f"✓ Compilation sauvegardée : {output_paths[0]}  •  {taille_txt}",
                GREEN,
            )
        else:
            dest_dir = str(Path(output_paths[0]).parent)
            self._set_status(
                f"✓ {len(output_paths)} compilations sauvegardées dans {dest_dir}  •  {taille_txt}",
                GREEN,
            )

        for p in self.video_paths:
            if p and os.path.exists(p) and p not in self._pending_delete:
                self._pending_delete.append(p)

        self._btn_delete_loaded.setVisible(bool(self.video_paths))

    def _delete_all_loaded_videos(self):
        if not self.video_paths:
            self._btn_delete_loaded.setVisible(False)
            return

        count = len(self.video_paths)
        reply = QMessageBox.question(
            self,
            "Supprimer les vidéos chargées",
            f"Supprimer définitivement du disque les {count} vidéo(s) chargée(s) ?",
        )
        if reply != QMessageBox.StandardButton.Yes:
            return

        self._abort_thumbs = True
        if self._proc_thumb and self._proc_thumb.poll() is None:
            self._proc_thumb.kill()
            self._proc_thumb = None
        self.loading = False

        paths_to_delete = list(self.video_paths)
        for p in paths_to_delete:
            if p in self._pending_delete:
                self._pending_delete.remove(p)
            if p and os.path.exists(p):
                self._delete_with_retry(p)

        self.video_paths.clear()
        self.video_infos.clear()
        self.intervals.clear()
        self.thumbnails.clear()
        self.total_duration = 0.0
        self.total_size_bytes = 0
        self._current_start_video_idx = -1

        self._lb_intervals.clear()
        self._update_total_label()
        self._update_formats_ui()
        self._lbl_video.setText("Aucune video selectionnee")
        self._lbl_video.setStyleSheet(f"color: {TEXT_MUTED}; background: transparent;")
        self._lbl_duration.setText("")
        self._lbl_size.setText("")
        self._progress_bar.setVisible(False)
        self._btn_delete_loaded.setVisible(False)
        self._show_empty_message("Ouvrez une vidéo pour voir les vignettes")
        self._set_status(f"Suppression demandée pour {count} vidéo(s) chargée(s).", ORANGE)

    def _compile_error(self, msg: str):
        self._btn_compile.setEnabled(True)
        self._set_status("Erreur lors de la compilation.", SEL_END)
        QMessageBox.critical(self, "Erreur FFmpeg", msg)

    def _delete_with_retry(self, path: str, retries: int = 8, delay: float = 0.5):
        orig_name = Path(path).name

        def attempt(n: int):
            try:
                os.remove(path)
                self._set_status(f"✓ Vidéo originale supprimée : {orig_name}", ORANGE)
            except PermissionError:
                if n < retries:
                    QTimer.singleShot(int(delay * 1000), lambda: attempt(n + 1))
                else:
                    QMessageBox.critical(self, "Erreur",
                        f"Impossible de supprimer après {retries} tentatives.\n{path}")
            except Exception as e:
                QMessageBox.critical(self, "Erreur", f"Impossible de supprimer :\n{e}")

        attempt(0)

    def closeEvent(self, event: QCloseEvent):
        self._abort_thumbs = True
        if self._proc_thumb and self._proc_thumb.poll() is None:
            self._proc_thumb.kill()
        shutil.rmtree(self._thumb_dir, ignore_errors=True)
        shutil.rmtree(self.temp_dir, ignore_errors=True)
        event.accept()


# ─────────────────────────────────────────────
# Lancement
# ─────────────────────────────────────────────
if __name__ == "__main__":
    try:
        from PIL import Image  # noqa: F401
    except ImportError:
        import sys
        print("Pillow est requis : pip install Pillow")
        sys.exit(1)

    try:
        subprocess.run(["ffmpeg", "-version"], capture_output=True, timeout=5,
                       creationflags=_NO_WINDOW)
    except FileNotFoundError:
        import sys
        print("FFmpeg est introuvable. Assurez-vous qu'il est dans le PATH.")
        sys.exit(1)

    import sys
    app = QApplication(sys.argv)
    app.setStyle("Fusion")
    app.setStyleSheet(build_stylesheet())

    window = VideoCompilationApp()
    window.showMaximized()
    sys.exit(app.exec())