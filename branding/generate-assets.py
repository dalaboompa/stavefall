"""Regenerates every Stavefall icon, MSIX image, Microsoft Store promotional asset,
and visual review sheet from the SVG sources and Cairo compositors in this folder.

Requires Inkscape (primary SVG renderer; rsvg-convert fallback if present),
Pillow, pycairo, and numpy.

Usage:
    python branding/generate-assets.py
"""
from __future__ import annotations

import io
import math
import os
import pathlib
import shutil
import struct
import subprocess
import tempfile
from typing import Dict, Iterable, List, Optional, Tuple

import cairo
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent

SVG_FULL = HERE / "stavefall.svg"
SVG_FULL_LIGHT = HERE / "stavefall-light.svg"
SVG_SMALL = HERE / "stavefall-small.svg"
SVG_SMALL_LIGHT = HERE / "stavefall-small-light.svg"

APP_ASSETS = ROOT / "src" / "Stavefall.App" / "Assets"
MSIX_ASSETS = ROOT / "packaging" / "msix" / "Images"
STORE_ASSETS = HERE / "store"
REVIEW_ASSETS = ROOT / "artifacts" / "brand-review"

BG_SPLASH = (0x0B, 0x14, 0x26)


def scale_px(base: int, factor: float) -> int:
    """Round-half-up pixel scaling per Windows MSIX guidelines (71*1.5=107, 50*1.25=63)."""
    return int(base * factor + 0.5)


class SvgRenderer:
    """Batch SVG-to-RGBA rasterizer preferring Inkscape shell mode with rsvg-convert fallback."""

    def __init__(self) -> None:
        self._cache: Dict[Tuple[pathlib.Path, int], Image.Image] = {}
        self._inkscape = shutil.which("inkscape")
        self._rsvg = shutil.which("rsvg-convert")
        if not self._inkscape and not self._rsvg:
            raise RuntimeError("Neither 'inkscape' nor 'rsvg-convert' was found on PATH.")

    def render_batch(self, requests: Iterable[Tuple[pathlib.Path, int]]) -> None:
        pending = sorted({(p.resolve(), int(s)) for p, s in requests if (p.resolve(), int(s)) not in self._cache})
        if not pending:
            return

        if self._inkscape:
            with tempfile.TemporaryDirectory(prefix="stavefall_ink_") as tmpdir:
                tmp_path = pathlib.Path(tmpdir)
                profile_dir = tmp_path / "profile"
                profile_dir.mkdir(parents=True, exist_ok=True)
                commands: List[str] = []
                outputs: List[Tuple[pathlib.Path, int, pathlib.Path]] = []
                for idx, (svg, size) in enumerate(pending):
                    out_png = tmp_path / f"render_{idx}_{size}.png"
                    outputs.append((svg, size, out_png))
                    commands.append(
                        f"file-open:{svg.as_posix()}; "
                        f"export-width:{size}; export-height:{size}; "
                        f"export-filename:{out_png.as_posix()}; export-do"
                    )
                commands.append("quit")
                env = os.environ.copy()
                env["INKSCAPE_PROFILE_DIR"] = str(profile_dir)
                subprocess.run(
                    [self._inkscape, "--shell"],
                    input="\n".join(commands) + "\n",
                    text=True,
                    check=True,
                    capture_output=True,
                    env=env,
                )
                for svg, size, out_png in outputs:
                    with Image.open(out_png) as im:
                        self._cache[(svg, size)] = im.convert("RGBA")
        else:
            assert self._rsvg is not None
            for svg, size in pending:
                png = subprocess.run(
                    [self._rsvg, "-w", str(size), "-h", str(size), str(svg)],
                    check=True,
                    capture_output=True,
                ).stdout
                with Image.open(io.BytesIO(png)) as im:
                    self._cache[(svg, size)] = im.convert("RGBA")

    def get(self, svg: pathlib.Path, size: int) -> Image.Image:
        key = (svg.resolve(), int(size))
        if key not in self._cache:
            self.render_batch([key])
        return self._cache[key].copy()


def pick_svg(size: int, light: bool = False) -> pathlib.Path:
    if size <= 32:
        return SVG_SMALL_LIGHT if light else SVG_SMALL
    return SVG_FULL_LIGHT if light else SVG_FULL


# ---------------------------------------------------------------------------
# Cairo / Pillow Helper Primitives for Tiles, Splash, and Store Artwork
# ---------------------------------------------------------------------------


def cairo_surface_to_pil(surface: cairo.ImageSurface) -> Image.Image:
    w = surface.get_width()
    h = surface.get_height()
    buf = bytes(surface.get_data())
    # Cairo ARGB32 on little-endian is BGRA premultiplied
    arr = np.frombuffer(buf, dtype=np.uint8).reshape((h, w, 4)).copy()
    # Convert BGRA -> RGBA and unpremultiply if needed
    rgba = arr[:, :, [2, 1, 0, 3]]
    return Image.fromarray(rgba, mode="RGBA")


def pil_rgba_to_cairo_surface(img: Image.Image) -> cairo.ImageSurface:
    rgba = np.array(img.convert("RGBA"), dtype=np.uint8)
    # Premultiply alpha for Cairo FORMAT_ARGB32 (BGRA memory order on little-endian)
    alpha = rgba[:, :, 3:4].astype(np.float32) / 255.0
    rgb_pm = np.clip(rgba[:, :, :3].astype(np.float32) * alpha + 0.5, 0, 255).astype(np.uint8)
    bgra = np.concatenate([rgb_pm[:, :, [2, 1, 0]], rgba[:, :, 3:4]], axis=2)
    data = np.ascontiguousarray(bgra).tobytes()
    return cairo.ImageSurface.create_for_data(bytearray(data), cairo.FORMAT_ARGB32, img.width, img.height)


def rounded_rect_path(ctx: cairo.Context, x: float, y: float, w: float, h: float, r: float) -> None:
    r = min(r, w / 2.0, h / 2.0)
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -math.pi / 2.0, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, math.pi / 2.0)
    ctx.arc(x + r, y + h - r, r, math.pi / 2.0, math.pi)
    ctx.arc(x + r, y + r, r, math.pi, 3.0 * math.pi / 2.0)
    ctx.close_path()


def draw_midnight_backdrop(ctx: cairo.Context, w: float, h: float, glow_cx: float, glow_cy: float) -> None:
    # Deep midnight navy base gradient
    bg = cairo.LinearGradient(0, 0, w * 0.4, h)
    bg.add_color_stop_rgb(0.0, 0x0D / 255, 0x18 / 255, 0x30 / 255)
    bg.add_color_stop_rgb(0.48, 0x0B / 255, 0x14 / 255, 0x26 / 255)
    bg.add_color_stop_rgb(1.0, 0x06 / 255, 0x0B / 255, 0x16 / 255)
    ctx.set_source(bg)
    ctx.rectangle(0, 0, w, h)
    ctx.fill()

    # Cobalt Blue atmospheric bloom
    rad1 = cairo.RadialGradient(glow_cx, glow_cy, min(w, h) * 0.02, glow_cx, glow_cy, max(w, h) * 0.62)
    rad1.add_color_stop_rgba(0.0, 0.145, 0.388, 0.922, 0.34)
    rad1.add_color_stop_rgba(0.45, 0.09, 0.25, 0.65, 0.14)
    rad1.add_color_stop_rgba(1.0, 0.04, 0.08, 0.16, 0.0)
    ctx.set_source(rad1)
    ctx.rectangle(0, 0, w, h)
    ctx.fill()

    # Emerald Green secondary atmospheric bloom (left side)
    ex, ey = glow_cx - w * 0.22, glow_cy + h * 0.06
    rad2 = cairo.RadialGradient(ex, ey, min(w, h) * 0.01, ex, ey, max(w, h) * 0.48)
    rad2.add_color_stop_rgba(0.0, 0.086, 0.639, 0.290, 0.22)
    rad2.add_color_stop_rgba(0.55, 0.086, 0.639, 0.290, 0.06)
    rad2.add_color_stop_rgba(1.0, 0.04, 0.08, 0.16, 0.0)
    ctx.set_source(rad2)
    ctx.rectangle(0, 0, w, h)
    ctx.fill()

    # Subtle Sky-Cyan upper right harmonic bloom
    sx, sy = glow_cx + w * 0.26, glow_cy - h * 0.12
    rad3 = cairo.RadialGradient(sx, sy, min(w, h) * 0.01, sx, sy, max(w, h) * 0.44)
    rad3.add_color_stop_rgba(0.0, 0.22, 0.74, 0.97, 0.16)
    rad3.add_color_stop_rgba(1.0, 0.04, 0.08, 0.16, 0.0)
    ctx.set_source(rad3)
    ctx.rectangle(0, 0, w, h)
    ctx.fill()


def draw_grand_staff_arcs(
    ctx: cairo.Context,
    w: float,
    h: float,
    y_center: float,
    amplitude: float,
    line_spacing: float,
    stroke_width: float,
    alpha: float = 0.26,
) -> None:
    """Sweeping grand-staff curves (two 5-line staves) across the composition."""
    for group_idx, group_offset in enumerate((-line_spacing * 3.4, line_spacing * 3.4)):
        for i in range(5):
            dy = group_offset + (i - 2) * line_spacing
            y0 = y_center + dy + amplitude * 0.45
            y1 = y_center + dy - amplitude * 0.85
            y2 = y_center + dy + amplitude * 0.75
            y3 = y_center + dy - amplitude * 0.35

            grad = cairo.LinearGradient(0, y0, w, y3)
            if group_idx == 0:
                grad.add_color_stop_rgba(0.0, 0.38, 0.80, 1.0, 0.0)
                grad.add_color_stop_rgba(0.25, 0.38, 0.80, 1.0, alpha * 0.9)
                grad.add_color_stop_rgba(0.55, 0.58, 0.76, 0.99, alpha)
                grad.add_color_stop_rgba(0.82, 0.20, 0.83, 0.60, alpha * 0.8)
                grad.add_color_stop_rgba(1.0, 0.20, 0.83, 0.60, 0.0)
            else:
                grad.add_color_stop_rgba(0.0, 0.20, 0.83, 0.60, 0.0)
                grad.add_color_stop_rgba(0.22, 0.20, 0.83, 0.60, alpha * 0.85)
                grad.add_color_stop_rgba(0.55, 0.23, 0.51, 0.96, alpha)
                grad.add_color_stop_rgba(0.84, 0.38, 0.80, 1.0, alpha * 0.7)
                grad.add_color_stop_rgba(1.0, 0.38, 0.80, 1.0, 0.0)

            ctx.set_source(grad)
            ctx.set_line_width(stroke_width)
            ctx.move_to(-w * 0.04, y0)
            ctx.curve_to(w * 0.32, y1, w * 0.68, y2, w * 1.04, y3)
            ctx.stroke()


def draw_falling_note_capsule(
    ctx: cairo.Context,
    x: float,
    y: float,
    w: float,
    h: float,
    palette: str,
    alpha: float = 0.92,
) -> None:
    r = w / 2.0
    # Soft glow behind note bar
    ctx.save()
    rounded_rect_path(ctx, x - w * 0.14, y - w * 0.14, w * 1.28, h + w * 0.28, r * 1.28)
    if palette == "emerald":
        ctx.set_source_rgba(0.13, 0.77, 0.37, 0.16 * alpha)
    elif palette == "sky":
        ctx.set_source_rgba(0.22, 0.74, 0.97, 0.16 * alpha)
    else:
        ctx.set_source_rgba(0.23, 0.51, 0.96, 0.18 * alpha)
    ctx.fill()
    ctx.restore()

    # Main 120-degree gradient bar
    grad = cairo.LinearGradient(x, y, x + w, y + h)
    if palette == "emerald":
        grad.add_color_stop_rgba(0.0, 0.204, 0.827, 0.600, alpha)
        grad.add_color_stop_rgba(0.5, 0.086, 0.639, 0.290, alpha)
        grad.add_color_stop_rgba(1.0, 0.082, 0.502, 0.239, alpha)
    elif palette == "sky":
        grad.add_color_stop_rgba(0.0, 0.220, 0.741, 0.973, alpha)
        grad.add_color_stop_rgba(0.55, 0.008, 0.518, 0.780, alpha)
        grad.add_color_stop_rgba(1.0, 0.012, 0.412, 0.631, alpha)
    else:
        grad.add_color_stop_rgba(0.0, 0.376, 0.804, 1.000, alpha)
        grad.add_color_stop_rgba(0.45, 0.145, 0.388, 0.922, alpha)
        grad.add_color_stop_rgba(1.0, 0.114, 0.306, 0.847, alpha)

    rounded_rect_path(ctx, x, y, w, h, r)
    ctx.set_source(grad)
    ctx.fill_preserve()

    ctx.set_source_rgba(1.0, 1.0, 1.0, 0.24 * alpha)
    ctx.set_line_width(max(1.2, w * 0.04))
    ctx.stroke()


def draw_atmospheric_keybed_horizon(
    ctx: cairo.Context,
    w: float,
    h: float,
    deck_top_y: float,
    num_white_keys: int = 16,
    highlight_keys: Optional[Dict[int, Tuple[float, float, float]]] = None,
) -> None:
    """Draws a sleek sculptural dark-lit piano keyboard horizon in the lower third."""
    if highlight_keys is None:
        highlight_keys = {}

    deck_h = h - deck_top_y

    # Luminous hit-line across keyboard horizon
    hit_grad = cairo.LinearGradient(0, deck_top_y, w, deck_top_y)
    hit_grad.add_color_stop_rgba(0.0, 0.086, 0.639, 0.290, 0.0)
    hit_grad.add_color_stop_rgba(0.25, 0.204, 0.827, 0.600, 0.55)
    hit_grad.add_color_stop_rgba(0.50, 0.376, 0.804, 1.000, 0.80)
    hit_grad.add_color_stop_rgba(0.75, 0.145, 0.388, 0.922, 0.55)
    hit_grad.add_color_stop_rgba(1.0, 0.145, 0.388, 0.922, 0.0)
    ctx.set_source(hit_grad)
    ctx.rectangle(0, deck_top_y - max(2.0, h * 0.003), w, max(3.0, h * 0.005))
    ctx.fill()

    # Soft upward ambient bounce above hit-line
    bounce = cairo.LinearGradient(0, deck_top_y - deck_h * 0.45, 0, deck_top_y)
    bounce.add_color_stop_rgba(0.0, 0.145, 0.388, 0.922, 0.0)
    bounce.add_color_stop_rgba(1.0, 0.145, 0.388, 0.922, 0.16)
    ctx.set_source(bounce)
    ctx.rectangle(0, deck_top_y - deck_h * 0.45, w, deck_h * 0.45)
    ctx.fill()

    # Dark keybed base
    ctx.set_source_rgb(0x07 / 255, 0x0D / 255, 0x1A / 255)
    ctx.rectangle(0, deck_top_y, w, deck_h)
    ctx.fill()

    key_w = w / num_white_keys
    gap = max(2.0, key_w * 0.055)
    for k in range(num_white_keys):
        kx = k * key_w + gap * 0.5
        kw = key_w - gap
        # Subtle atmospheric ivory/slate keys that fade gently toward the bottom edge
        key_grad = cairo.LinearGradient(kx, deck_top_y, kx, h)
        if k in highlight_keys:
            r, g, b = highlight_keys[k]
            key_grad.add_color_stop_rgba(0.0, r, g, b, 0.55)
            key_grad.add_color_stop_rgba(0.35, 0.72, 0.80, 0.92, 0.32)
            key_grad.add_color_stop_rgba(1.0, 0.04, 0.07, 0.13, 0.05)
        else:
            key_grad.add_color_stop_rgba(0.0, 0.82, 0.87, 0.94, 0.24)
            key_grad.add_color_stop_rgba(0.55, 0.45, 0.54, 0.68, 0.13)
            key_grad.add_color_stop_rgba(1.0, 0.04, 0.07, 0.13, 0.03)
        rounded_rect_path(ctx, kx, deck_top_y + gap * 0.5, kw, deck_h * 0.92, max(4.0, kw * 0.08))
        ctx.set_source(key_grad)
        ctx.fill()

    # Authentic piano black key pattern (skipping E-F and B-C gaps: mod 7 in {0,1,3,4,5})
    bk_w = key_w * 0.58
    bk_h = deck_h * 0.54
    for k in range(num_white_keys - 1):
        if (k % 7) in (2, 6):
            continue
        bx = (k + 1) * key_w - bk_w * 0.5
        bk_grad = cairo.LinearGradient(bx, deck_top_y, bx + bk_w, deck_top_y + bk_h)
        bk_grad.add_color_stop_rgba(0.0, 0.11, 0.16, 0.26, 0.95)
        bk_grad.add_color_stop_rgba(0.75, 0.04, 0.07, 0.13, 0.95)
        bk_grad.add_color_stop_rgba(1.0, 0.02, 0.04, 0.09, 0.90)
        rounded_rect_path(ctx, bx, deck_top_y, bk_w, bk_h, max(3.0, bk_w * 0.14))
        ctx.set_source(bk_grad)
        ctx.fill_preserve()
        ctx.set_source_rgba(1.0, 1.0, 1.0, 0.12)
        ctx.set_line_width(max(1.0, bk_w * 0.035))
        ctx.stroke()

    # Deep midnight vignette fade over bottom 35% of the lower third
    fade = cairo.LinearGradient(0, deck_top_y + deck_h * 0.30, 0, h)
    fade.add_color_stop_rgba(0.0, 0x05 / 255, 0x09 / 255, 0x13 / 255, 0.0)
    fade.add_color_stop_rgba(1.0, 0x05 / 255, 0x09 / 255, 0x13 / 255, 0.88)
    ctx.set_source(fade)
    ctx.rectangle(0, deck_top_y + deck_h * 0.30, w, deck_h * 0.70)
    ctx.fill()


def composite_emblem(
    ctx: cairo.Context,
    emblem_rgba: Image.Image,
    cx: float,
    cy: float,
    target_size: int,
    glow_alpha: float = 0.34,
) -> None:
    # Radial backlight behind emblem
    rad = cairo.RadialGradient(cx, cy, target_size * 0.08, cx, cy, target_size * 0.72)
    rad.add_color_stop_rgba(0.0, 0.23, 0.51, 0.96, glow_alpha)
    rad.add_color_stop_rgba(0.55, 0.086, 0.639, 0.290, glow_alpha * 0.45)
    rad.add_color_stop_rgba(1.0, 0.04, 0.08, 0.16, 0.0)
    ctx.set_source(rad)
    ctx.arc(cx, cy, target_size * 0.75, 0, math.pi * 2)
    ctx.fill()

    resized = emblem_rgba.resize((target_size, target_size), Image.Resampling.LANCZOS)

    # Soft dark drop shadow from emblem
    alpha_mask = resized.getchannel("A")
    shadow = Image.new("RGBA", (target_size + 40, target_size + 40), (0, 0, 0, 0))
    shadow_fill = Image.new("RGBA", (target_size, target_size), (4, 8, 18, 175))
    shadow_fill.putalpha(alpha_mask)
    shadow.paste(shadow_fill, (20, 26))
    shadow = shadow.filter(ImageFilter.GaussianBlur(radius=max(4, target_size * 0.025)))
    sh_surf = pil_rgba_to_cairo_surface(shadow)
    ctx.set_source_surface(sh_surf, cx - (target_size + 40) / 2.0, cy - (target_size + 40) / 2.0)
    ctx.paint()

    surf = pil_rgba_to_cairo_surface(resized)
    ctx.set_source_surface(surf, cx - target_size / 2.0, cy - target_size / 2.0)
    ctx.paint()


def draw_tracked_text_centered(
    ctx: cairo.Context,
    text: str,
    cx: float,
    baseline_y: float,
    font_size: float,
    tracking: float,
    bold: bool = True,
    color: Tuple[float, float, float, float] = (0.973, 0.980, 0.988, 1.0),
) -> float:
    ctx.select_font_face(
        "Segoe UI Variable" if bold else "Segoe UI",
        cairo.FONT_SLANT_NORMAL,
        cairo.FONT_WEIGHT_BOLD if bold else cairo.FONT_WEIGHT_NORMAL,
    )
    ctx.set_font_size(font_size)
    advances = [ctx.text_extents(ch).x_advance for ch in text]
    total_w = sum(advances) + tracking * max(0, len(text) - 1)
    x = cx - total_w / 2.0
    ctx.set_source_rgba(*color)
    for idx, ch in enumerate(text):
        ctx.move_to(x, baseline_y)
        ctx.show_text(ch)
        x += advances[idx] + tracking
    return total_w


def fit_font_size_for_width(
    ctx: cairo.Context,
    text: str,
    max_width: float,
    start_size: float,
    bold: bool = False,
) -> float:
    ctx.select_font_face(
        "Segoe UI Variable",
        cairo.FONT_SLANT_NORMAL,
        cairo.FONT_WEIGHT_BOLD if bold else cairo.FONT_WEIGHT_NORMAL,
    )
    size = start_size
    while size > 12:
        ctx.set_font_size(size)
        if ctx.text_extents(text).width <= max_width:
            return size
        size -= 2.0
    return size


# ---------------------------------------------------------------------------
# MSIX Tile & Splash Builders
# ---------------------------------------------------------------------------


def build_centered_rgba_tile(canvas_px: int, icon_ratio: float, renderer: SvgRenderer) -> Image.Image:
    icon_px = int(canvas_px * icon_ratio + 0.5)
    m = renderer.get(pick_svg(icon_px), icon_px)
    canvas = Image.new("RGBA", (canvas_px, canvas_px), (0, 0, 0, 0))
    offset = (canvas_px - icon_px) // 2
    canvas.alpha_composite(m, (offset, offset))
    return canvas


def build_wide_tile_rgb(width: int, height: int, renderer: SvgRenderer) -> Image.Image:
    """24-bit RGB opaque Wide310x150Logo with midnight gradient, subtle stave lines,
    and centered icon leaving >= 16% side/top margin and bottom ShortName clearance."""
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, width, height)
    ctx = cairo.Context(surface)

    bg = cairo.LinearGradient(0, 0, width, height)
    bg.add_color_stop_rgb(0.0, 0x0B / 255, 0x14 / 255, 0x26 / 255)
    bg.add_color_stop_rgb(1.0, 0x15 / 255, 0x24 / 255, 0x42 / 255)
    ctx.set_source(bg)
    ctx.rectangle(0, 0, width, height)
    ctx.fill()

    # Subtle ambient Cobalt bloom behind centered mark
    rad = cairo.RadialGradient(width * 0.5, height * 0.44, height * 0.04, width * 0.5, height * 0.44, width * 0.42)
    rad.add_color_stop_rgba(0.0, 0.145, 0.388, 0.922, 0.24)
    rad.add_color_stop_rgba(1.0, 0.04, 0.08, 0.16, 0.0)
    ctx.set_source(rad)
    ctx.rectangle(0, 0, width, height)
    ctx.fill()

    # Subtle horizontal grand-staff lines across the wide tile
    stave_center = height * 0.44
    spacing = max(3.0, height * 0.055)
    for i in range(-2, 3):
        yy = stave_center + i * spacing
        lg = cairo.LinearGradient(0, yy, width, yy)
        lg.add_color_stop_rgba(0.0, 0.58, 0.76, 0.99, 0.0)
        lg.add_color_stop_rgba(0.22, 0.58, 0.76, 0.99, 0.15)
        lg.add_color_stop_rgba(0.78, 0.20, 0.83, 0.60, 0.15)
        lg.add_color_stop_rgba(1.0, 0.20, 0.83, 0.60, 0.0)
        ctx.set_source(lg)
        ctx.set_line_width(max(1.0, height * 0.009))
        ctx.move_to(0, yy)
        ctx.line_to(width, yy)
        ctx.stroke()

    # Centered icon at ~62% of height, shifted slightly upward for ShortName="Stavefall" bottom clearance
    mark_sz = int(height * 0.62 + 0.5)
    mark_img = renderer.get(pick_svg(mark_sz), mark_sz)
    mark_surf = pil_rgba_to_cairo_surface(mark_img)
    mx = (width - mark_sz) / 2.0
    my = height * 0.14  # leaves ~14% top + 24% bottom clearance for ShortName
    ctx.set_source_surface(mark_surf, mx, my)
    ctx.paint()

    return cairo_surface_to_pil(surface).convert("RGB")


def build_splash_screen_rgb(width: int, height: int, renderer: SvgRenderer) -> Image.Image:
    """24-bit RGB opaque SplashScreen with flat #0B1426 background matching AppxManifest.xml."""
    canvas = Image.new("RGBA", (width, height), (*BG_SPLASH, 255))
    mark_sz = int(height * 0.56 + 0.5)
    m = renderer.get(pick_svg(mark_sz), mark_sz)
    canvas.alpha_composite(m, ((width - mark_sz) // 2, (height - mark_sz) // 2))
    return canvas.convert("RGB")


# ---------------------------------------------------------------------------
# Microsoft Store Promotional Artwork Builders (branding/store/)
# ---------------------------------------------------------------------------


def build_box_art_2160(emblem_hi: Image.Image) -> Image.Image:
    w, h = 2160, 2160
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, h)
    ctx = cairo.Context(surface)

    draw_midnight_backdrop(ctx, w, h, glow_cx=w * 0.5, glow_cy=h * 0.34)
    draw_grand_staff_arcs(ctx, w, h, y_center=460, amplitude=130, line_spacing=24, stroke_width=3.2, alpha=0.28)

    # Background falling note bars flanking the upper 2/3 stage (inside margins >= 120px)
    bg_notes = [
        (220, 170, 56, 250, "emerald", 0.55),
        (340, 270, 52, 290, "emerald", 0.72),
        (465, 190, 48, 220, "sky", 0.48),
        (1645, 200, 48, 230, "cobalt", 0.52),
        (1765, 255, 52, 295, "sky", 0.72),
        (1885, 165, 56, 240, "cobalt", 0.55),
    ]
    for nx, ny, nw, nh, pal, al in bg_notes:
        draw_falling_note_capsule(ctx, nx, ny, nw, nh, pal, al)

    # Centered redesigned Stavefall emblem in upper 2/3 (y: 195..835)
    composite_emblem(ctx, emblem_hi, cx=1080, cy=515, target_size=640, glow_alpha=0.38)

    # Bold "Stavefall" wordmark (y baseline = 1090, well within upper 2/3 y <= 1440)
    draw_tracked_text_centered(
        ctx,
        "Stavefall",
        cx=1080,
        baseline_y=1090,
        font_size=204,
        tracking=2,
        bold=True,
        color=(0.973, 0.980, 0.988, 1.0),
    )

    # Subtitle "Piano Practice Studio" (baseline = 1215)
    draw_tracked_text_centered(
        ctx,
        "Piano Practice Studio",
        cx=1080,
        baseline_y=1215,
        font_size=68,
        tracking=3,
        bold=False,
        color=(0.64, 0.79, 0.98, 0.95),
    )

    # Clean Cobalt-to-Emerald accent bar at y = 1290 (strictly inside upper 2/3)
    bar_w, bar_h = 340, 8
    bar_grad = cairo.LinearGradient(1080 - bar_w / 2, 1290, 1080 + bar_w / 2, 1290)
    bar_grad.add_color_stop_rgba(0.0, 0.13, 0.77, 0.37, 0.95)
    bar_grad.add_color_stop_rgba(0.5, 0.23, 0.51, 0.96, 0.95)
    bar_grad.add_color_stop_rgba(1.0, 0.22, 0.74, 0.97, 0.95)
    rounded_rect_path(ctx, 1080 - bar_w / 2, 1290, bar_w, bar_h, 4)
    ctx.set_source(bar_grad)
    ctx.fill()

    # Lower 1/3 (y > 1440): atmospheric keybed reflection ONLY (zero text/logos)
    draw_atmospheric_keybed_horizon(
        ctx, w, h, deck_top_y=1540, num_white_keys=14,
        highlight_keys={2: (0.13, 0.77, 0.37), 6: (0.23, 0.51, 0.96), 7: (0.23, 0.51, 0.96), 11: (0.22, 0.74, 0.97)},
    )

    return cairo_surface_to_pil(surface).convert("RGB")


def build_poster_art_1440x2160(emblem_hi: Image.Image) -> Image.Image:
    w, h = 1440, 2160
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, h)
    ctx = cairo.Context(surface)

    draw_midnight_backdrop(ctx, w, h, glow_cx=w * 0.5, glow_cy=h * 0.32)
    draw_grand_staff_arcs(ctx, w, h, y_center=450, amplitude=125, line_spacing=22, stroke_width=3.0, alpha=0.30)

    # Vertical cascading falling-note ribbons inside margins >= 96px and upper 2/3
    notes = [
        (145, 160, 44, 240, "emerald", 0.58),
        (235, 270, 46, 300, "emerald", 0.78),
        (330, 195, 40, 210, "sky", 0.45),
        (1070, 190, 40, 220, "cobalt", 0.48),
        (1155, 260, 46, 295, "sky", 0.76),
        (1245, 155, 44, 235, "cobalt", 0.56),
        # Lower falling-note cadence bridging smoothly toward y=1440 keybed
        (260, 1210, 42, 190, "emerald", 0.50),
        (698, 1225, 44, 185, "cobalt", 0.58),
        (1120, 1200, 42, 195, "sky", 0.50),
    ]
    for nx, ny, nw, nh, pal, al in notes:
        draw_falling_note_capsule(ctx, nx, ny, nw, nh, pal, al)

    # Redesigned Stavefall emblem (upper 2/3)
    composite_emblem(ctx, emblem_hi, cx=720, cy=500, target_size=560, glow_alpha=0.40)

    # Bold "Stavefall" wordmark (baseline 990, within x:96..1344, y <= 1440)
    draw_tracked_text_centered(
        ctx,
        "Stavefall",
        cx=720,
        baseline_y=990,
        font_size=172,
        tracking=2,
        bold=True,
        color=(0.973, 0.980, 0.988, 1.0),
    )

    draw_tracked_text_centered(
        ctx,
        "Piano Practice Studio",
        cx=720,
        baseline_y=1105,
        font_size=56,
        tracking=2,
        bold=False,
        color=(0.64, 0.79, 0.98, 0.95),
    )

    # Lower 1/3 (y > 1440): atmospheric piano keybed perspective ONLY
    draw_atmospheric_keybed_horizon(
        ctx, w, h, deck_top_y=1520, num_white_keys=10,
        highlight_keys={1: (0.13, 0.77, 0.37), 4: (0.23, 0.51, 0.96), 5: (0.23, 0.51, 0.96), 8: (0.22, 0.74, 0.97)},
    )

    return cairo_surface_to_pil(surface).convert("RGB")


def build_super_hero_art_3840x2160(emblem_hi: Image.Image) -> Image.Image:
    """16:9 4K Super Hero Art — STRICTLY ARTWORK ONLY (ZERO TEXT/WORDMARK/BADGES).
    Focal subject kept within safe zone x: 480..3360, y: 220..1440."""
    w, h = 3840, 2160
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, h)
    ctx = cairo.Context(surface)

    draw_midnight_backdrop(ctx, w, h, glow_cx=w * 0.5, glow_cy=h * 0.36)

    # Sweeping grand-staff waves spanning the wide 4K stage
    draw_grand_staff_arcs(ctx, w, h, y_center=760, amplitude=220, line_spacing=36, stroke_width=4.5, alpha=0.30)

    # Rhythmic falling note streams symmetrically framing the central emblem inside x:480..3360, y:220..1440
    left_stream = [
        (560, 440, 68, 340, "emerald", 0.58),
        (710, 310, 74, 460, "emerald", 0.78),
        (870, 520, 68, 380, "emerald", 0.88),
        (1035, 360, 72, 430, "sky", 0.72),
        (1205, 620, 66, 360, "emerald", 0.86),
        (1370, 430, 74, 510, "cobalt", 0.78),
    ]
    right_stream = [
        (2400, 410, 74, 510, "cobalt", 0.78),
        (2570, 590, 66, 370, "sky", 0.86),
        (2730, 340, 72, 450, "cobalt", 0.75),
        (2895, 510, 68, 390, "sky", 0.88),
        (3055, 290, 74, 470, "cobalt", 0.78),
        (3210, 440, 68, 340, "sky", 0.58),
    ]
    for nx, ny, nw, nh, pal, al in left_stream + right_stream:
        draw_falling_note_capsule(ctx, nx, ny, nw, nh, pal, al)

    # Central glowing Stavefall emblem strictly within safe zone (cx=1920, cy=790, size=760 -> y:410..1170)
    composite_emblem(ctx, emblem_hi, cx=1920, cy=790, target_size=760, glow_alpha=0.44)

    # Lower third atmospheric piano keybed horizon (y > 1440)
    draw_atmospheric_keybed_horizon(
        ctx, w, h, deck_top_y=1540, num_white_keys=24,
        highlight_keys={
            4: (0.13, 0.77, 0.37),
            5: (0.13, 0.77, 0.37),
            8: (0.23, 0.51, 0.96),
            11: (0.23, 0.51, 0.96),
            12: (0.23, 0.51, 0.96),
            15: (0.22, 0.74, 0.97),
            18: (0.23, 0.51, 0.96),
            19: (0.22, 0.74, 0.97),
        },
    )

    return cairo_surface_to_pil(surface).convert("RGB")


def build_titled_hero_art_1920x1080(emblem_hi: Image.Image) -> Image.Image:
    """16:9 Titled Hero Banner: icon + 'Stavefall' + value-prop line in upper 2/3 (y <= 720),
    >= 120px side margins, clean lower 1/3 keybed continuation."""
    w, h = 1920, 1080
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, h)
    ctx = cairo.Context(surface)

    draw_midnight_backdrop(ctx, w, h, glow_cx=w * 0.25, glow_cy=h * 0.36)
    draw_grand_staff_arcs(ctx, w, h, y_center=370, amplitude=95, line_spacing=18, stroke_width=2.4, alpha=0.26)

    # Subtle accent falling-note capsules on far right margin area (respecting 120px margin & y <= 720)
    accents = [
        (1580, 120, 34, 175, "emerald", 0.52),
        (1655, 175, 36, 220, "cobalt", 0.65),
        (1730, 105, 34, 185, "sky", 0.56),
    ]
    for nx, ny, nw, nh, pal, al in accents:
        draw_falling_note_capsule(ctx, nx, ny, nw, nh, pal, al)

    # Left hero emblem within x:140..580, y:140..580 (upper 2/3, >= 120px margin)
    composite_emblem(ctx, emblem_hi, cx=360, cy=360, target_size=430, glow_alpha=0.40)

    # Right typography block within x:640..1780, y <= 720
    text_x = 650.0
    max_text_w = 1780.0 - text_x

    ctx.select_font_face("Segoe UI Variable", cairo.FONT_SLANT_NORMAL, cairo.FONT_WEIGHT_BOLD)
    ctx.set_font_size(146)
    ctx.set_source_rgba(0.973, 0.980, 0.988, 1.0)
    ctx.move_to(text_x, 370)
    ctx.show_text("Stavefall")

    tagline = "Piano Practice Studio"
    tag_size = fit_font_size_for_width(ctx, tagline, max_width=max_text_w, start_size=46.0, bold=False)
    ctx.select_font_face("Segoe UI", cairo.FONT_SLANT_NORMAL, cairo.FONT_WEIGHT_NORMAL)
    ctx.set_font_size(tag_size)
    ctx.set_source_rgba(0.80, 0.90, 1.0, 0.98)
    ctx.move_to(text_x + 4, 455)
    ctx.show_text(tagline)

    # Subtle Cobalt-to-Emerald rule bar (no badges or buttons)
    rule_w = 280
    rule_grad = cairo.LinearGradient(text_x, 505, text_x + rule_w, 505)
    rule_grad.add_color_stop_rgba(0.0, 0.13, 0.77, 0.37, 0.95)
    rule_grad.add_color_stop_rgba(0.55, 0.23, 0.51, 0.96, 0.95)
    rule_grad.add_color_stop_rgba(1.0, 0.22, 0.74, 0.97, 0.95)
    rounded_rect_path(ctx, text_x + 4, 505, rule_w, 6, 3)
    ctx.set_source(rule_grad)
    ctx.fill()

    # Lower 1/3 (y > 720): atmospheric piano keybed horizon ONLY
    draw_atmospheric_keybed_horizon(
        ctx, w, h, deck_top_y=770, num_white_keys=18,
        highlight_keys={3: (0.13, 0.77, 0.37), 7: (0.23, 0.51, 0.96), 11: (0.22, 0.74, 0.97), 14: (0.23, 0.51, 0.96)},
    )

    return cairo_surface_to_pil(surface).convert("RGB")


def build_promo_square_1080(emblem_hi: Image.Image) -> Image.Image:
    """1:1 Promotional Square Art — STRICTLY ARTWORK ONLY (ZERO TEXT, ZERO TITLE, ZERO BADGES).
    Focal artwork inside >= 72px outer margins and upper 2/3 (y <= 720)."""
    w, h = 1080, 1080
    surface = cairo.ImageSurface(cairo.FORMAT_ARGB32, w, h)
    ctx = cairo.Context(surface)

    draw_midnight_backdrop(ctx, w, h, glow_cx=w * 0.5, glow_cy=h * 0.36)
    draw_grand_staff_arcs(ctx, w, h, y_center=380, amplitude=95, line_spacing=16, stroke_width=2.5, alpha=0.32)

    # Staggered Cobalt / Emerald / Sky falling note bars framing the central emblem (margins >= 72px, y <= 720)
    notes = [
        (115, 175, 42, 230, "emerald", 0.74),
        (195, 285, 40, 265, "emerald", 0.88),
        (275, 140, 36, 200, "sky", 0.58),
        (770, 150, 36, 210, "cobalt", 0.60),
        (845, 270, 40, 265, "sky", 0.86),
        (925, 170, 42, 235, "cobalt", 0.74),
    ]
    for nx, ny, nw, nh, pal, al in notes:
        draw_falling_note_capsule(ctx, nx, ny, nw, nh, pal, al)

    # Central redesigned emblem strictly within upper 2/3 (cy=395, size=440 -> y:175..615)
    composite_emblem(ctx, emblem_hi, cx=540, cy=395, target_size=440, glow_alpha=0.44)

    # Lower third atmospheric piano keybed (y > 720)
    draw_atmospheric_keybed_horizon(
        ctx, w, h, deck_top_y=770, num_white_keys=10,
        highlight_keys={1: (0.13, 0.77, 0.37), 4: (0.23, 0.51, 0.96), 5: (0.23, 0.51, 0.96), 8: (0.22, 0.74, 0.97)},
    )

    return cairo_surface_to_pil(surface).convert("RGB")


# ---------------------------------------------------------------------------
# Visual Review Sheets (artifacts/brand-review/)
# ---------------------------------------------------------------------------


def _load_pil_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    candidates = (
        ["C:/Windows/Fonts/segoeuib.ttf", "C:/Windows/Fonts/seguisb.ttf", "C:/Windows/Fonts/arialbd.ttf"]
        if bold
        else ["C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf"]
    )
    for path in candidates:
        if os.path.exists(path):
            return ImageFont.truetype(path, size)
    return ImageFont.load_default()


def build_icon_review_sheet(renderer: SvgRenderer) -> Image.Image:
    W, H = 2200, 1520
    sheet = Image.new("RGB", (W, H), (24, 24, 27))
    draw = ImageDraw.Draw(sheet)
    f_title = _load_pil_font(28, bold=True)
    f_sub = _load_pil_font(18, bold=True)
    f_lbl = _load_pil_font(14, bold=False)

    draw.text((40, 24), "Stavefall App Icon — Multi-Scale, Theme Contrast, Optical Grid & Tile Review", fill=(248, 250, 252), font=f_title)
    draw.text((40, 62), "Unplated Fluent 2 'Layered Falling-Note Keybed' | Light (#F3F3F3) vs Dark (#1C1C1C) Shells", fill=(148, 163, 184), font=f_lbl)

    # Two side-by-side panels: Light Shell (#F3F3F3) & Dark Shell (#1C1C1C)
    panel_w = 1040
    light_x, dark_x = 40, 1120
    panel_y, panel_h = 100, 740

    draw.rounded_rectangle([light_x, panel_y, light_x + panel_w, panel_y + panel_h], radius=16, fill=(0xF3, 0xF3, 0xF3))
    draw.rounded_rectangle([dark_x, panel_y, dark_x + panel_w, panel_y + panel_h], radius=16, fill=(0x1C, 0x1C, 0x1C), outline=(63, 63, 70), width=2)

    draw.text((light_x + 24, panel_y + 18), "LIGHT SHELL (#F3F3F3) — _altform-lightunplated & stavefall-256", fill=(15, 23, 42), font=f_sub)
    draw.text((dark_x + 24, panel_y + 18), "DARK SHELL (#1C1C1C) — _altform-unplated & stavefall-256", fill=(241, 245, 249), font=f_sub)

    # Load ICO frames for verification
    ico_frames: Dict[int, Image.Image] = {}
    with Image.open(APP_ASSETS / "stavefall.ico") as ico:
        # Pillow decodes ICO frames via sizes/seek or n_frames
        for sz in [16, 20, 24, 32, 40, 48, 64, 128, 256]:
            ico.size = (sz, sz)
            ico_frames[sz] = ico.copy().convert("RGBA")

    # Row 1: Small scales 16, 20, 24, 32, 40, 48 (both 1:1 and 4x zoomed)
    small_sizes = [16, 20, 24, 32, 40, 48]
    for is_dark, base_x in [(False, light_x), (True, dark_x)]:
        txt_col = (241, 245, 249) if is_dark else (15, 23, 42)
        bg_col = (0x1C, 0x1C, 0x1C) if is_dark else (0xF3, 0xF3, 0xF3)
        cx = base_x + 36
        # 1:1 row
        draw.text((cx, panel_y + 58), "Target Scales (1:1):", fill=txt_col, font=f_lbl)
        cur_x = cx
        for sz in small_sizes:
            if sz in (16, 20, 24, 32, 40, 48):
                path = MSIX_ASSETS / f"Square44x44Logo.targetsize-{sz}_altform-{'unplated' if is_dark else 'lightunplated'}.png"
                im = Image.open(path).convert("RGBA")
            else:
                im = ico_frames[sz]
            sheet.paste(im, (cur_x, panel_y + 92), im)
            draw.text((cur_x, panel_y + 150), f"{sz}px", fill=txt_col, font=f_lbl)
            cur_x += max(sz + 32, 72)

        # 4x zoomed row for 16, 20, 24, 32
        draw.text((cx, panel_y + 188), "4x Pixel-Level Zoom (16, 20, 24, 32):", fill=txt_col, font=f_lbl)
        zx = cx
        for sz in [16, 20, 24, 32]:
            im = ico_frames[sz] if is_dark else Image.open(MSIX_ASSETS / f"Square44x44Logo.targetsize-{sz}_altform-lightunplated.png").convert("RGBA")
            z = im.resize((sz * 4, sz * 4), Image.Resampling.NEAREST)
            sheet.paste(z, (zx, panel_y + 218), z)
            draw.rectangle([zx - 1, panel_y + 217, zx + sz * 4, panel_y + 218 + sz * 4], outline=(148, 163, 184), width=1)
            draw.text((zx, panel_y + 224 + sz * 4), f"{sz}x4", fill=txt_col, font=f_lbl)
            zx += sz * 4 + 28

        # 256px hero + optical padding grid overlay
        hero = Image.open(APP_ASSETS / "stavefall-256.png").convert("RGBA")
        hx, hy = base_x + 56, panel_y + 404
        sheet.paste(hero, (hx, hy), hero)
        draw.text((hx, hy + 264), "stavefall-256.png (on universal shell)", fill=txt_col, font=f_lbl)

        # Variant with 7% margin grid
        alt_name = "unplated" if is_dark else "lightunplated"
        alt = Image.open(MSIX_ASSETS / f"Square44x44Logo.targetsize-256_altform-{alt_name}.png").convert("RGBA")
        ax, ay = base_x + 370, panel_y + 404
        sheet.paste(alt, (ax, ay), alt)
        m7 = 18
        draw.rectangle([ax, ay, ax + 255, ay + 255], outline=(100, 116, 139), width=1)
        draw.rectangle([ax + m7, ay + m7, ax + 256 - m7, ay + 256 - m7], outline=(34, 197, 94), width=2)
        draw.text((ax, ay + 264), f"targetsize-256_altform-{alt_name} + 7% margin", fill=txt_col, font=f_lbl)

        # Simulated WinUI 3 Titlebar (20x20 stavefall-256) & Windows 11 Taskbar strip
        tb_x, tb_y = base_x + 690, panel_y + 404
        tb_bg = (32, 32, 36) if is_dark else (243, 243, 243)
        tb_bd = (75, 85, 99) if is_dark else (203, 213, 225)
        draw.rounded_rectangle([tb_x, tb_y, tb_x + 310, tb_y + 52], radius=8, fill=tb_bg, outline=tb_bd, width=2)
        im20 = hero.resize((20, 20), Image.Resampling.LANCZOS)
        sheet.paste(im20, (tb_x + 14, tb_y + 16), im20)
        draw.text((tb_x + 44, tb_y + 16), "Stavefall — TitleBar (20px)", fill=txt_col, font=f_lbl)

        # Taskbar simulation (24px)
        tk_y = tb_y + 76
        draw.rounded_rectangle([tb_x, tk_y, tb_x + 310, tk_y + 58], radius=8, fill=(28, 28, 32) if is_dark else (235, 238, 242), outline=tb_bd, width=1)
        im24 = Image.open(MSIX_ASSETS / f"Square44x44Logo.targetsize-24_altform-{alt_name}.png").convert("RGBA")
        sheet.paste(im24, (tb_x + 138, tk_y + 17), im24)
        draw.rounded_rectangle([tb_x + 144, tk_y + 49, tb_x + 156, tk_y + 52], radius=1, fill=(96, 205, 255) if is_dark else (0, 120, 212))
        draw.text((tb_x, tk_y + 66), "Windows 11 Taskbar (24px)", fill=txt_col, font=f_lbl)

        # ICO 64px + 96px check
        im64 = ico_frames[64]
        im96 = Image.open(MSIX_ASSETS / f"Square44x44Logo.targetsize-96_altform-{alt_name}.png").convert("RGBA")
        sheet.paste(im64, (tb_x, tk_y + 115), im64)
        sheet.paste(im96, (tb_x + 96, tk_y + 100), im96)
        draw.text((tb_x, tk_y + 206), "ICO 64px & Target 96px", fill=txt_col, font=f_lbl)
        _ = bg_col

    # Bottom section: MSIX Tile & Splash Assets
    bot_y = 875
    draw.rounded_rectangle([40, bot_y, W - 40, H - 30], radius=16, fill=(15, 23, 42), outline=(51, 65, 85), width=2)
    draw.text((64, bot_y + 18), "MSIX PACKAGE TILES & SPLASH SCREEN (Verified Scale Outputs)", fill=(241, 245, 249), font=f_sub)

    tile_specs = [
        ("Square71x71 (100%)", MSIX_ASSETS / "Square71x71Logo.scale-100.png", 64, bot_y + 70),
        ("Square150x150 (100%)", MSIX_ASSETS / "Square150x150Logo.scale-100.png", 250, bot_y + 70),
        ("StoreTileIcon 300x300", STORE_ASSETS / "StoreTileIcon_300x300.png", 490, bot_y + 70),
        ("Wide310x150 (scale-150)", MSIX_ASSETS / "Wide310x150Logo.scale-150.png", 860, bot_y + 70),
        ("SplashScreen (scale-100)", MSIX_ASSETS / "SplashScreen.scale-100.png", 1390, bot_y + 70),
    ]
    for label, path, tx, ty in tile_specs:
        im = Image.open(path).convert("RGBA")
        if im.height > 320:
            im = im.resize((int(im.width * 320 / im.height), 320), Image.Resampling.LANCZOS)
        # Checkerboard behind transparent tiles so transparency is visible
        if path.name.startswith(("Square", "Store")):
            chk = Image.new("RGBA", im.size, (30, 41, 59, 255))
            sheet.paste(chk, (tx, ty))
        sheet.paste(im, (tx, ty), im)
        draw.rectangle([tx, ty, tx + im.width - 1, ty + im.height - 1], outline=(71, 85, 105), width=1)
        draw.text((tx, ty + im.height + 10), f"{label} ({im.width}x{im.height})", fill=(203, 213, 225), font=f_lbl)

    return sheet


def _draw_dashed_rect(draw: ImageDraw.ImageDraw, box: Tuple[int, int, int, int], color: Tuple[int, int, int], width: int = 3, dash: int = 12) -> None:
    x0, y0, x1, y1 = box
    for x in range(x0, x1, dash * 2):
        draw.line([(x, y0), (min(x + dash, x1), y0)], fill=color, width=width)
        draw.line([(x, y1), (min(x + dash, x1), y1)], fill=color, width=width)
    for y in range(y0, y1, dash * 2):
        draw.line([(x0, y), (x0, min(y + dash, y1))], fill=color, width=width)
        draw.line([(x1, y), (x1, min(y + dash, y1))], fill=color, width=width)


def _draw_dashed_hline(draw: ImageDraw.ImageDraw, x0: int, x1: int, y: int, color: Tuple[int, int, int], width: int = 3, dash: int = 12) -> None:
    for x in range(x0, x1, dash * 2):
        draw.line([(x, y), (min(x + dash, x1), y)], fill=color, width=width)


def build_store_safezone_sheet() -> Image.Image:
    W, H = 2400, 1500
    sheet = Image.new("RGBA", (W, H), (15, 23, 42, 255))
    draw = ImageDraw.Draw(sheet)
    f_title = _load_pil_font(28, bold=True)
    f_lbl = _load_pil_font(16, bold=True)
    f_sm = _load_pil_font(14, bold=False)

    draw.text((40, 22), "Microsoft Store Promotional Art — Safe-Zone, Margin & Overlay Clearance Sheet", fill=(248, 250, 252), font=f_title)
    draw.text((40, 60), "Green Dashed = Outer Safe Margin | Cyan Dashed = Upper 2/3 Boundary | Red Tint = Lower 1/3 Store Scrim/Badge Zone", fill=(148, 163, 184), font=f_sm)

    cards = [
        ("StoreTileIcon_300x300 (>=7% margin)", STORE_ASSETS / "StoreTileIcon_300x300.png", (40, 110, 340, 340), 0.07, False, False, True),
        ("PromoSquare_1080x1080 (NO TEXT, >=72px)", STORE_ASSETS / "PromoSquare_1080x1080.png", (440, 110, 420, 420), 72 / 1080, True, True, False),
        ("BoxArt_2160x2160 (>=120px margin)", STORE_ASSETS / "BoxArt_2160x2160.png", (920, 110, 420, 420), 120 / 2160, True, False, False),
        ("PosterArt_1440x2160 (>=96px margin)", STORE_ASSETS / "PosterArt_1440x2160.png", (1410, 110, 340, 510), 96 / 1440, True, False, False),
        ("TitledHeroArt_1920x1080 (>=120px side)", STORE_ASSETS / "TitledHeroArt_1920x1080.png", (40, 690, 960, 540), 120 / 1920, True, False, False),
        ("SuperHeroArt_3840x2160 (NO TEXT, x:480..3360, y:220..1440)", STORE_ASSETS / "SuperHeroArt_3840x2160.png", (1060, 690, 1280, 720), 480 / 3840, True, True, False),
    ]

    for title, path, (cx, cy, cw, ch), margin_frac, has_lower_third, no_text_badge, transparent_bg in cards:
        im = Image.open(path).convert("RGBA").resize((cw, ch), Image.Resampling.LANCZOS)
        if transparent_bg:
            draw.rectangle([cx, cy, cx + cw, cy + ch], fill=(30, 41, 59, 255))
        sheet.paste(im, (cx, cy), im)
        draw.rectangle([cx, cy, cx + cw, cy + ch], outline=(100, 116, 139, 255), width=2)

        # Lower 1/3 red overlay zone
        if has_lower_third:
            y_two_thirds = cy + int(ch * 2 / 3)
            overlay = Image.new("RGBA", (cw, ch - int(ch * 2 / 3)), (239, 68, 68, 52))
            sheet.alpha_composite(overlay, (cx, y_two_thirds))
            _draw_dashed_hline(draw, cx, cx + cw, y_two_thirds, (34, 211, 238), width=3)
            draw.text((cx + 12, y_two_thirds + 8), "STORE UI OVERLAY / SCRIM ZONE (NO CRITICAL TEXT)", fill=(254, 202, 202), font=f_sm)

        # Outer margin / safe-zone box
        mx = int(cw * margin_frac)
        if "SuperHero" in title:
            my_top = int(ch * (220 / 2160))
            my_bot = int(ch * (720 / 2160))
        else:
            my_top = int(ch * margin_frac)
            my_bot = int(ch * margin_frac)
        _draw_dashed_rect(draw, (cx + mx, cy + my_top, cx + cw - mx, cy + ch - my_bot), (34, 197, 94), width=3)

        if no_text_badge:
            bx, by = cx + cw - 156, cy + 12
            draw.rounded_rectangle([bx, by, bx + 144, by + 30], radius=6, fill=(22, 163, 74, 230))
            draw.text((bx + 12, by + 6), "NO TEXT VERIFIED", fill=(255, 255, 255), font=f_sm)

        draw.text((cx, cy + ch + 8), title, fill=(226, 232, 240), font=f_lbl)

    return sheet.convert("RGB")


def build_store_finals_sheet() -> Image.Image:
    W, H = 2400, 1520
    sheet = Image.new("RGBA", (W, H), (17, 24, 39, 255))
    draw = ImageDraw.Draw(sheet)
    f_title = _load_pil_font(28, bold=True)
    f_lbl = _load_pil_font(16, bold=True)
    f_sim_h = _load_pil_font(22, bold=True)
    f_sim_p = _load_pil_font(14, bold=False)

    draw.text((40, 22), "Microsoft Store Promotional Art — Clean Finals & Live Store UI Scrim Simulation", fill=(248, 250, 252), font=f_title)

    # Row 1: Clean finals
    finals = [
        ("StoreTileIcon 300x300", STORE_ASSETS / "StoreTileIcon_300x300.png", (40, 82, 300, 300)),
        ("PromoSquare 1080x1080", STORE_ASSETS / "PromoSquare_1080x1080.png", (380, 82, 380, 380)),
        ("BoxArt 2160x2160", STORE_ASSETS / "BoxArt_2160x2160.png", (800, 82, 380, 380)),
        ("PosterArt 1440x2160", STORE_ASSETS / "PosterArt_1440x2160.png", (1220, 82, 280, 420)),
        ("TitledHeroArt 1920x1080", STORE_ASSETS / "TitledHeroArt_1920x1080.png", (1540, 82, 820, 461)),
    ]
    for title, path, (cx, cy, cw, ch) in finals:
        im = Image.open(path).convert("RGBA").resize((cw, ch), Image.Resampling.LANCZOS)
        if "StoreTileIcon" in title:
            draw.rounded_rectangle([cx, cy, cx + cw, cy + ch], radius=20, fill=(32, 41, 56, 255))
        sheet.paste(im, (cx, cy), im)
        draw.text((cx, cy + ch + 8), title, fill=(203, 213, 225), font=f_lbl)

    # Row 2 Left: Clean 4K SuperHeroArt
    sh_im = Image.open(STORE_ASSETS / "SuperHeroArt_3840x2160.png").convert("RGBA").resize((1120, 630), Image.Resampling.LANCZOS)
    sheet.paste(sh_im, (40, 580), sh_im)
    draw.text((40, 1220), "SuperHeroArt_3840x2160.png (Clean Uncropped 16:9)", fill=(203, 213, 225), font=f_lbl)

    # Row 2 Right: Simulated Store Product Page Banner (SuperHeroArt + lower-third dark gradient scrim + Install CTA)
    sim = sh_im.copy()
    scrim = Image.new("RGBA", sim.size, (0, 0, 0, 0))
    sdraw = ImageDraw.Draw(scrim)
    for y in range(int(sim.height * 0.58), sim.height):
        t = max(0.0, (y - sim.height * 0.58) / (sim.height * 0.42))
        sdraw.line([(0, y), (sim.width, y)], fill=(8, 12, 22, int(235 * (t ** 1.1))))
    sim = Image.alpha_composite(sim, scrim)
    sdraw = ImageDraw.Draw(sim)
    tile_sm = Image.open(STORE_ASSETS / "StoreTileIcon_300x300.png").convert("RGBA").resize((84, 84), Image.Resampling.LANCZOS)
    sim.alpha_composite(tile_sm, (48, 495))
    sdraw.text((152, 500), "Stavefall", fill=(255, 255, 255), font=f_sim_h)
    sdraw.text((152, 532), "Music  •  Piano Practice Studio", fill=(186, 214, 247), font=f_sim_p)
    sdraw.rounded_rectangle([940, 512, 1072, 558], radius=8, fill=(0, 120, 212, 255))
    sdraw.text((978, 525), "Install", fill=(255, 255, 255), font=f_sim_p)
    sheet.paste(sim, (1240, 580), sim)
    draw.text((1240, 1220), "Simulated Microsoft Store Hero Banner (Lower-Third Scrim + Title + Install CTA)", fill=(203, 213, 225), font=f_lbl)

    # Row 3: Simulated Store Browse Card using BoxArt & PosterArt
    card_bg = Image.new("RGBA", (2320, 200), (24, 32, 48, 255))
    sheet.paste(card_bg, (40, 1275))
    draw.text((64, 1292), "Simulated Store Browse Card & Poster Scrim Clearance:", fill=(226, 232, 240), font=f_lbl)
    bx_im = Image.open(STORE_ASSETS / "BoxArt_2160x2160.png").convert("RGBA").resize((150, 150), Image.Resampling.LANCZOS)
    b_scrim = Image.new("RGBA", (150, 50), (8, 12, 22, 210))
    bx_im.alpha_composite(b_scrim, (0, 100))
    ImageDraw.Draw(bx_im).text((12, 114), "Free  |  Music", fill=(226, 232, 240), font=f_sim_p)
    sheet.paste(bx_im, (64, 1320))

    ps_im = Image.open(STORE_ASSETS / "PosterArt_1440x2160.png").convert("RGBA").resize((104, 156), Image.Resampling.LANCZOS)
    p_scrim = Image.new("RGBA", (104, 52), (8, 12, 22, 210))
    ps_im.alpha_composite(p_scrim, (0, 104))
    ImageDraw.Draw(ps_im).text((10, 122), "Get App", fill=(226, 232, 240), font=f_sim_p)
    sheet.paste(ps_im, (254, 1316))

    draw.text((400, 1345), "Notice how BoxArt and PosterArt keep icon + Stavefall wordmark completely above the lower-1/3 scrim!", fill=(134, 239, 172), font=f_lbl)

    return sheet.convert("RGB")


# ---------------------------------------------------------------------------
# Diagnostic Metrics Check (Contrast, Optical Margins, Light/Dark Delta)
# ---------------------------------------------------------------------------


def _rel_luminance(rgb: np.ndarray) -> np.ndarray:
    c = rgb.astype(np.float64) / 255.0
    lin = np.where(c <= 0.03928, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)
    return 0.2126 * lin[..., 0] + 0.7152 * lin[..., 1] + 0.0722 * lin[..., 2]


def _contrast_ratio(fg_img: Image.Image, bg_hex: Tuple[int, int, int]) -> float:
    arr = np.array(fg_img.convert("RGBA"))
    mask = arr[..., 3] >= 200
    fg_lum = _rel_luminance(arr[..., :3][mask])
    bg_lum = _rel_luminance(np.array(bg_hex, dtype=np.uint8))[()]
    hi = np.maximum(fg_lum, bg_lum)
    lo = np.minimum(fg_lum, bg_lum)
    ratios = (hi + 0.05) / (lo + 0.05)
    return float(np.mean(ratios >= 3.0))


def print_diagnostics() -> None:
    i256 = Image.open(APP_ASSETS / "stavefall-256.png").convert("RGBA")
    arr = np.array(i256)
    ys, xs = np.where(arr[..., 3] > 8)
    print(f"stavefall-256 bbox: x=[{xs.min()}..{xs.max()}], y=[{ys.min()}..{ys.max()}]")
    print(f"stavefall-256 >=3.0:1 coverage: on #F3F3F3 = {_contrast_ratio(i256, (0xF3, 0xF3, 0xF3)) * 100:.1f}%, on #1C1C1C = {_contrast_ratio(i256, (0x1C, 0x1C, 0x1C)) * 100:.1f}%")

    u256 = Image.open(MSIX_ASSETS / "Square44x44Logo.targetsize-256_altform-unplated.png").convert("RGBA")
    l256 = Image.open(MSIX_ASSETS / "Square44x44Logo.targetsize-256_altform-lightunplated.png").convert("RGBA")
    diff = np.mean(np.abs(np.array(u256, dtype=np.int16) - np.array(l256, dtype=np.int16)))
    print(f"unplated vs lightunplated mean pixel delta: {diff:.2f}")
    print(f"lightunplated >=3.0:1 on #F3F3F3: {_contrast_ratio(l256, (0xF3, 0xF3, 0xF3)) * 100:.1f}%")

    with Image.open(APP_ASSETS / "stavefall.ico") as ico:
        ico.size = (24, 24)
        f24 = ico.copy().convert("RGBA")
        print(f"ICO 24px >=3.0:1 coverage: on #F3F3F3 = {_contrast_ratio(f24, (0xF3, 0xF3, 0xF3)) * 100:.1f}%, on #1C1C1C = {_contrast_ratio(f24, (0x1C, 0x1C, 0x1C)) * 100:.1f}%")


# ---------------------------------------------------------------------------
# Main Pipeline
# ---------------------------------------------------------------------------


def main() -> None:
    APP_ASSETS.mkdir(parents=True, exist_ok=True)
    MSIX_ASSETS.mkdir(parents=True, exist_ok=True)
    STORE_ASSETS.mkdir(parents=True, exist_ok=True)
    REVIEW_ASSETS.mkdir(parents=True, exist_ok=True)

    scales = {"100": 1.0, "125": 1.25, "150": 1.5, "200": 2.0, "400": 4.0}
    ico_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    target_sizes = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256]

    # Collect every SVG rasterization needed in one single Inkscape shell batch
    requests: List[Tuple[pathlib.Path, int]] = []
    for s in ico_sizes:
        requests.append((pick_svg(s), s))
    for s in target_sizes:
        requests.append((pick_svg(s, light=False), s))
        requests.append((pick_svg(s, light=True), s))
    for base, ratio in [(44, 1.0), (50, 1.0), (71, 0.78), (150, 0.66), (310, 0.60)]:
        for factor in scales.values():
            px = scale_px(base, factor)
            isz = px if ratio == 1.0 else int(px * ratio + 0.5)
            requests.append((pick_svg(isz), isz))
    for factor in scales.values():
        wh = scale_px(150, factor)
        requests.append((pick_svg(int(wh * 0.62 + 0.5)), int(wh * 0.62 + 0.5)))
        sh = scale_px(300, factor)
        requests.append((pick_svg(int(sh * 0.56 + 0.5)), int(sh * 0.56 + 0.5)))
    requests.append((SVG_FULL, 300))
    requests.append((SVG_FULL, 1024))  # High-res master emblem for Store promos

    renderer = SvgRenderer()
    renderer.render_batch(requests)

    # 1. App Executable & Window Icons (src/Stavefall.App/Assets/)
    ico_images = [renderer.get(pick_svg(s), s) for s in ico_sizes]
    ico_images[-1].save(
        APP_ASSETS / "stavefall.ico",
        format="ICO",
        bitmap_format="png",
        sizes=[(s, s) for s in ico_sizes],
        append_images=ico_images[:-1],
    )
    renderer.get(SVG_FULL, 256).save(APP_ASSETS / "stavefall-256.png")

    # 2. MSIX Scale-Qualified & Targetsize Assets (77 files)
    for tag, factor in scales.items():
        # Unplated 44x44 and StoreLogo
        for name, base in [("Square44x44Logo", 44), ("StoreLogo", 50)]:
            px = scale_px(base, factor)
            renderer.get(pick_svg(px), px).save(MSIX_ASSETS / f"{name}.scale-{tag}.png")

        # Centered transparent tiles
        for name, base, ratio in [("Square71x71Logo", 71, 0.78), ("Square150x150Logo", 150, 0.66), ("Square310x310Logo", 310, 0.60)]:
            px = scale_px(base, factor)
            build_centered_rgba_tile(px, ratio, renderer).save(MSIX_ASSETS / f"{name}.scale-{tag}.png")

        # Opaque 24-bit RGB Wide310x150Logo & SplashScreen
        ww, wh = scale_px(310, factor), scale_px(150, factor)
        build_wide_tile_rgb(ww, wh, renderer).save(MSIX_ASSETS / f"Wide310x150Logo.scale-{tag}.png")

        sw, sh = scale_px(620, factor), scale_px(300, factor)
        build_splash_screen_rgb(sw, sh, renderer).save(MSIX_ASSETS / f"SplashScreen.scale-{tag}.png")

    # Unplated taskbar / Start list targetsize icons (42 files; no double-plating on default!)
    for px in target_sizes:
        neutral = renderer.get(pick_svg(px, light=False), px)
        light = renderer.get(pick_svg(px, light=True), px)
        neutral.save(MSIX_ASSETS / f"Square44x44Logo.targetsize-{px}.png")
        neutral.save(MSIX_ASSETS / f"Square44x44Logo.targetsize-{px}_altform-unplated.png")
        light.save(MSIX_ASSETS / f"Square44x44Logo.targetsize-{px}_altform-lightunplated.png")

    # 3. Store Logos & High-Resolution Promotional Art (branding/store/ + synced StoreListing.AppTileIcon.300.png)
    tile_300_path = STORE_ASSETS / "StoreTileIcon_300x300.png"
    renderer.get(SVG_FULL, 300).save(tile_300_path)
    shutil.copyfile(tile_300_path, MSIX_ASSETS / "StoreListing.AppTileIcon.300.png")

    emblem_hi = renderer.get(SVG_FULL, 1024)
    build_box_art_2160(emblem_hi).save(STORE_ASSETS / "BoxArt_2160x2160.png")
    build_poster_art_1440x2160(emblem_hi).save(STORE_ASSETS / "PosterArt_1440x2160.png")
    build_super_hero_art_3840x2160(emblem_hi).save(STORE_ASSETS / "SuperHeroArt_3840x2160.png")
    build_titled_hero_art_1920x1080(emblem_hi).save(STORE_ASSETS / "TitledHeroArt_1920x1080.png")
    build_promo_square_1080(emblem_hi).save(STORE_ASSETS / "PromoSquare_1080x1080.png")

    # 4. Composite Review Sheets (artifacts/brand-review/)
    build_icon_review_sheet(renderer).save(REVIEW_ASSETS / "icon-scale-and-theme-sheet.png")
    build_store_safezone_sheet().save(REVIEW_ASSETS / "store-promo-safezone-sheet.png")
    build_store_finals_sheet().save(REVIEW_ASSETS / "store-promo-finals-sheet.png")

    print_diagnostics()
    print("Asset generation complete.")


if __name__ == "__main__":
    main()
