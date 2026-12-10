#!/usr/bin/env python3
"""Automated verification script for Stavefall branding, MSIX, and Store assets.

Validates all programmatic checks defined in the branding specification:
- File existence and non-zero size for SVGs, generator, app icons, 78 MSIX images,
  6 Store promo assets, and (unless --skip-review-sheets) 3 review sheets.
- Clean PNG decode, 8-bit/channel RGB/RGBA mode, exact round-half-up pixel dimensions,
  aspect ratios, and non-uniformity.
- Binary ICO ICONDIR/ICONDIRENTRY validation for all 9 embedded PNG-compressed RGBA frames.
- Optical margin bounding box, light/dark unplated variant distinction, and WCAG >= 3.0:1
  contrast checks against #F3F3F3 and #1C1C1C.
- SplashScreen background color alignment and workspace manifest/csproj/XAML/C# path resolution.
"""

from __future__ import annotations

import argparse
import io
import re
import struct
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np
from PIL import Image


PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
ICO_REQUIRED_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SCALES = [100, 125, 150, 200, 400]
TARGET_SIZES = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256]

LIGHT_BG = (243, 243, 243)  # #F3F3F3
DARK_BG = (28, 28, 28)      # #1C1C1C

MSIX_SCALE_SPECS: dict[str, tuple[int, int, str]] = {
    "Square44x44Logo": (44, 44, "RGBA"),
    "Square71x71Logo": (71, 71, "RGBA"),
    "Square150x150Logo": (150, 150, "RGBA"),
    "Square310x310Logo": (310, 310, "RGBA"),
    "Wide310x150Logo": (310, 150, "RGB"),
    "StoreLogo": (50, 50, "RGBA"),
    "SplashScreen": (620, 300, "RGB"),
}

STORE_ASSET_SPECS: dict[str, tuple[int, int, str]] = {
    "StoreTileIcon_300x300.png": (300, 300, "RGBA"),
    "BoxArt_2160x2160.png": (2160, 2160, "RGB"),
    "PosterArt_1440x2160.png": (1440, 2160, "RGB"),
    "SuperHeroArt_3840x2160.png": (3840, 2160, "RGB"),
    "TitledHeroArt_1920x1080.png": (1920, 1080, "RGB"),
    "PromoSquare_1080x1080.png": (1080, 1080, "RGB"),
}

REVIEW_SHEETS = [
    "icon-scale-and-theme-sheet.png",
    "store-promo-safezone-sheet.png",
    "store-promo-finals-sheet.png",
]

SVG_SOURCES = [
    "branding/stavefall.svg",
    "branding/stavefall-light.svg",
    "branding/stavefall-small.svg",
    "branding/stavefall-small-light.svg",
]


def round_half_up(value: float) -> int:
    return int(value + 0.5)


def parse_hex_color(hex_color: str) -> tuple[int, int, int]:
    cleaned = hex_color.strip().lstrip("#")
    if len(cleaned) != 6:
        raise ValueError(f"Expected 6-digit hex color, got '{hex_color}'.")
    return (
        int(cleaned[0:2], 16),
        int(cleaned[2:4], 16),
        int(cleaned[4:6], 16),
    )


def relative_luminance(rgb: np.ndarray) -> np.ndarray:
    """Compute WCAG 2.x relative luminance for uint8/float RGB array shaped (N, 3)."""
    c = rgb.astype(np.float64) / 255.0
    linear = np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)
    return 0.2126 * linear[:, 0] + 0.7152 * linear[:, 1] + 0.0722 * linear[:, 2]


def compute_contrast_pass_fraction(rgba: np.ndarray, bg_rgb: tuple[int, int, int]) -> float:
    """Return fraction of subject pixels (alpha >= 200) achieving >= 3.0:1 contrast over bg_rgb."""
    alpha = rgba[:, :, 3]
    mask = alpha >= 200
    subject_count = int(np.count_nonzero(mask))
    if subject_count == 0:
        return 0.0

    fg = rgba[mask].astype(np.float64)
    a = fg[:, 3:4] / 255.0
    bg = np.array(bg_rgb, dtype=np.float64)[None, :]
    composited_rgb = fg[:, :3] * a + bg * (1.0 - a)

    lum_fg = relative_luminance(composited_rgb)
    lum_bg = float(relative_luminance(bg)[0])
    lighter = np.maximum(lum_fg, lum_bg)
    darker = np.minimum(lum_fg, lum_bg)
    ratio = (lighter + 0.05) / (darker + 0.05)
    return float(np.count_nonzero(ratio >= 3.0)) / float(subject_count)


class Verifier:
    def __init__(self, repo_root: Path) -> None:
        self.repo_root = repo_root
        self.failures: list[str] = []
        self.checks_run = 0

    def fail(self, message: str) -> None:
        self.failures.append(message)

    def check(self, condition: bool, message: str) -> bool:
        self.checks_run += 1
        if not condition:
            self.fail(message)
        return condition

    def require_nonempty_file(self, rel_path: str) -> Path | None:
        path = self.repo_root / rel_path
        if not self.check(path.is_file(), f"Missing file: {rel_path}"):
            return None
        size = path.stat().st_size
        if not self.check(size > 0, f"Empty file (0 bytes): {rel_path}"):
            return None
        return path

    def decode_png(
        self,
        rel_path: str,
        expected_size: tuple[int, int] | None = None,
        expected_mode: str | None = None,
    ) -> np.ndarray | None:
        path = self.require_nonempty_file(rel_path)
        if path is None:
            return None

        try:
            with Image.open(path) as img:
                img.verify()
        except Exception as exc:
            self.fail(f"PNG verification failed for {rel_path}: {exc}")
            return None

        try:
            with Image.open(path) as img:
                img.load()
                self.checks_run += 1
                actual_format = img.format
                if not self.check(
                    actual_format == "PNG",
                    f"{rel_path}: expected PNG format, got {actual_format!r}",
                ):
                    return None

                if expected_mode is not None:
                    self.check(
                        img.mode == expected_mode,
                        f"{rel_path}: expected 8-bit/channel mode '{expected_mode}', got '{img.mode}'",
                    )
                else:
                    self.check(
                        img.mode in ("RGB", "RGBA"),
                        f"{rel_path}: expected 8-bit RGB/RGBA mode, got '{img.mode}'",
                    )

                w, h = img.size
                if expected_size is not None:
                    ew, eh = expected_size
                    self.check(
                        (w, h) == (ew, eh),
                        f"{rel_path}: expected dimensions {ew}x{eh}, got {w}x{h}",
                    )
                    expected_ratio = ew / eh
                    actual_ratio = w / h if h > 0 else 0.0
                    self.check(
                        abs(actual_ratio - expected_ratio) <= 0.01,
                        f"{rel_path}: aspect ratio {actual_ratio:.4f} does not match {expected_ratio:.4f}",
                    )

                arr = np.asarray(img)
                self.check(
                    arr.dtype == np.uint8,
                    f"{rel_path}: expected uint8 8-bit/channel pixel data, got {arr.dtype}",
                )
                self.check(
                    float(arr[:, :, :3].std()) > 1.0,
                    f"{rel_path}: image pixel content appears uniform/blank (std={arr[:, :, :3].std():.3f})",
                )
                return arr
        except Exception as exc:
            self.fail(f"PNG decode/load failed for {rel_path}: {exc}")
            return None

    def verify_unplated_rgba(
        self,
        rel_path: str,
        arr: np.ndarray,
        min_coverage: float = 0.15,
        max_coverage: float = 0.85,
    ) -> None:
        if not self.check(
            arr.ndim == 3 and arr.shape[2] == 4,
            f"{rel_path}: expected 4-channel RGBA array, got shape {arr.shape}",
        ):
            return

        h, w, _ = arr.shape
        corners = {
            "top-left": int(arr[0, 0, 3]),
            "top-right": int(arr[0, w - 1, 3]),
            "bottom-left": int(arr[h - 1, 0, 3]),
            "bottom-right": int(arr[h - 1, w - 1, 3]),
        }
        for corner_name, alpha_val in corners.items():
            self.check(
                alpha_val == 0,
                f"{rel_path}: outer {corner_name} corner must be transparent (alpha == 0), got alpha={alpha_val}",
            )

        coverage = float(np.count_nonzero(arr[:, :, 3] >= 200)) / float(w * h)
        self.check(
            min_coverage <= coverage <= max_coverage,
            f"{rel_path}: opaque subject coverage (alpha >= 200) is {coverage:.2%}, expected [{min_coverage:.0%}, {max_coverage:.0%}]",
        )

    def verify_optical_margin(
        self,
        rel_path: str,
        arr: np.ndarray,
        min_coord: int,
        max_coord: int,
    ) -> None:
        if arr.ndim != 3 or arr.shape[2] != 4:
            return
        ys, xs = np.nonzero(arr[:, :, 3] > 10)
        if not self.check(xs.size > 0, f"{rel_path}: no non-transparent pixels found (alpha > 10)"):
            return

        xmin = int(xs.min())
        ymin = int(ys.min())
        xmax_excl = int(xs.max()) + 1
        ymax_excl = int(ys.max()) + 1
        self.check(
            xmin >= min_coord and ymin >= min_coord and xmax_excl <= max_coord and ymax_excl <= max_coord,
            (
                f"{rel_path}: non-transparent bounding box [{xmin}, {ymin}, {xmax_excl}, {ymax_excl}] "
                f"exceeds optical margin bounds [{min_coord}, {max_coord}]"
            ),
        )

    def verify_contrast(
        self,
        label: str,
        arr: np.ndarray,
        bg_rgb: tuple[int, int, int],
        bg_name: str,
    ) -> None:
        pass_fraction = compute_contrast_pass_fraction(arr, bg_rgb)
        self.check(
            pass_fraction >= 0.50,
            f"{label}: contrast >= 3.0:1 against {bg_name} covers only {pass_fraction:.1%} of subject pixels (expected >= 50%)",
        )

    def verify_svgs_and_generator(self) -> None:
        self.require_nonempty_file("branding/generate-assets.py")
        for svg_rel in SVG_SOURCES:
            svg_path = self.require_nonempty_file(svg_rel)
            if svg_path is None:
                continue
            try:
                tree = ET.parse(svg_path)
                root = tree.getroot()
                local_name = root.tag.rsplit("}", 1)[-1]
                self.check(local_name == "svg", f"{svg_rel}: root XML element must be <svg>, got <{local_name}>")
                view_box = root.attrib.get("viewBox", "")
                self.check(
                    view_box.strip() == "0 0 256 256",
                    f"{svg_rel}: expected viewBox='0 0 256 256', got '{view_box}'",
                )
            except Exception as exc:
                self.fail(f"{svg_rel}: invalid SVG XML: {exc}")

    def verify_ico(self) -> dict[int, np.ndarray]:
        decoded_frames: dict[int, np.ndarray] = {}
        ico_rel = "src/Stavefall.App/Assets/stavefall.ico"
        ico_path = self.require_nonempty_file(ico_rel)
        if ico_path is None:
            return decoded_frames

        raw = ico_path.read_bytes()
        if not self.check(len(raw) >= 6, f"{ico_rel}: file too small for ICONDIR header"):
            return decoded_frames

        reserved, ico_type, count = struct.unpack_from("<HHH", raw, 0)
        self.check(reserved == 0, f"{ico_rel}: ICONDIR reserved must be 0, got {reserved}")
        self.check(ico_type == 1, f"{ico_rel}: ICONDIR type must be 1 (ICO), got {ico_type}")
        self.check(
            count == len(ICO_REQUIRED_SIZES),
            f"{ico_rel}: expected {len(ICO_REQUIRED_SIZES)} icon frames, got {count}",
        )

        header_end = 6 + count * 16
        if not self.check(len(raw) >= header_end, f"{ico_rel}: truncated ICONDIRENTRY table"):
            return decoded_frames

        seen_sizes: list[int] = []
        for idx in range(count):
            offset = 6 + idx * 16
            b_width, b_height, _colors, _reserved, _planes, _bpp, bytes_in_res, image_offset = struct.unpack_from(
                "<BBBBHHII", raw, offset
            )
            w = 256 if b_width == 0 else b_width
            h = 256 if b_height == 0 else b_height
            self.check(w == h, f"{ico_rel} entry {idx}: expected square frame, got {w}x{h}")
            seen_sizes.append(w)

            if not self.check(
                bytes_in_res > 0 and image_offset >= header_end and image_offset + bytes_in_res <= len(raw),
                f"{ico_rel} frame {w}px: invalid byte range offset={image_offset} size={bytes_in_res}",
            ):
                continue

            payload = raw[image_offset : image_offset + bytes_in_res]
            self.check(
                payload.startswith(PNG_SIGNATURE),
                f"{ico_rel} frame {w}px: expected PNG-compressed frame payload",
            )

            try:
                with Image.open(io.BytesIO(payload)) as img:
                    img.verify()
                with Image.open(io.BytesIO(payload)) as img:
                    img.load()
                    self.check(
                        img.mode == "RGBA",
                        f"{ico_rel} frame {w}px: expected RGBA mode, got '{img.mode}'",
                    )
                    self.check(
                        img.size == (w, h),
                        f"{ico_rel} frame {w}px: decoded size {img.size} != ({w}, {h})",
                    )
                    arr = np.asarray(img)
                    self.check(
                        arr.dtype == np.uint8,
                        f"{ico_rel} frame {w}px: expected uint8 pixel data, got {arr.dtype}",
                    )
                    self.check(
                        float(arr[:, :, :3].std()) > 1.0,
                        f"{ico_rel} frame {w}px: decoded pixels appear uniform/blank",
                    )
                    self.verify_unplated_rgba(f"{ico_rel}[{w}px]", arr, min_coverage=0.15, max_coverage=0.85)
                    decoded_frames[w] = arr
            except Exception as exc:
                self.fail(f"{ico_rel} frame {w}px: Pillow decode failed: {exc}")

        self.check(
            sorted(seen_sizes) == ICO_REQUIRED_SIZES,
            f"{ico_rel}: frame sizes {sorted(seen_sizes)} do not match required {ICO_REQUIRED_SIZES}",
        )

        if 256 in decoded_frames:
            self.verify_contrast(f"{ico_rel}[256px]", decoded_frames[256], LIGHT_BG, "#F3F3F3")
            self.verify_contrast(f"{ico_rel}[256px]", decoded_frames[256], DARK_BG, "#1C1C1C")
        if 24 in decoded_frames:
            self.verify_contrast(f"{ico_rel}[24px]", decoded_frames[24], LIGHT_BG, "#F3F3F3")
            self.verify_contrast(f"{ico_rel}[24px]", decoded_frames[24], DARK_BG, "#1C1C1C")

        return decoded_frames

    def verify_app_256_png(self) -> np.ndarray | None:
        rel_path = "src/Stavefall.App/Assets/stavefall-256.png"
        arr = self.decode_png(rel_path, expected_size=(256, 256), expected_mode="RGBA")
        if arr is not None:
            self.verify_unplated_rgba(rel_path, arr)
            self.verify_optical_margin(rel_path, arr, 12, 244)
            self.verify_contrast(rel_path, arr, LIGHT_BG, "#F3F3F3")
            self.verify_contrast(rel_path, arr, DARK_BG, "#1C1C1C")
        return arr

    def verify_msix_images(self, splash_bg_rgb: tuple[int, int, int]) -> None:
        images_dir = self.repo_root / "packaging" / "msix" / "Images"
        if not self.check(images_dir.is_dir(), "Missing directory: packaging/msix/Images"):
            return

        expected_files: set[str] = set()

        # 35 scale-qualified files
        for base_name, (base_w, base_h, mode) in MSIX_SCALE_SPECS.items():
            for scale in SCALES:
                factor = scale / 100.0
                ew = round_half_up(base_w * factor)
                eh = round_half_up(base_h * factor)
                fname = f"{base_name}.scale-{scale}.png"
                expected_files.add(fname)
                rel_path = f"packaging/msix/Images/{fname}"
                arr = self.decode_png(rel_path, expected_size=(ew, eh), expected_mode=mode)
                if arr is None:
                    continue

                if mode == "RGBA":
                    self.verify_unplated_rgba(rel_path, arr)
                elif base_name == "SplashScreen":
                    corners = [arr[0, 0], arr[0, ew - 1], arr[eh - 1, 0], arr[eh - 1, ew - 1]]
                    for corner in corners:
                        diff = np.abs(corner.astype(np.int32) - np.array(splash_bg_rgb, dtype=np.int32))
                        self.check(
                            bool(np.all(diff <= 2)),
                            f"{rel_path}: SplashScreen outer corner RGB {tuple(int(x) for x in corner)} does not match {splash_bg_rgb}",
                        )

        # 42 targetsize files
        target_256_unplated: np.ndarray | None = None
        target_256_light: np.ndarray | None = None
        for size in TARGET_SIZES:
            for suffix in ("", "_altform-unplated", "_altform-lightunplated"):
                fname = f"Square44x44Logo.targetsize-{size}{suffix}.png"
                expected_files.add(fname)
                rel_path = f"packaging/msix/Images/{fname}"
                arr = self.decode_png(rel_path, expected_size=(size, size), expected_mode="RGBA")
                if arr is None:
                    continue
                self.verify_unplated_rgba(rel_path, arr)
                if size == 256 and suffix == "_altform-unplated":
                    target_256_unplated = arr
                    self.verify_optical_margin(rel_path, arr, 12, 244)
                    self.verify_contrast(rel_path, arr, DARK_BG, "#1C1C1C")
                elif size == 256 and suffix == "_altform-lightunplated":
                    target_256_light = arr
                    self.verify_optical_margin(rel_path, arr, 12, 244)
                    self.verify_contrast(rel_path, arr, LIGHT_BG, "#F3F3F3")

        if target_256_unplated is not None and target_256_light is not None:
            mean_diff = float(
                np.mean(np.abs(target_256_light.astype(np.float32) - target_256_unplated.astype(np.float32)))
            )
            self.check(
                mean_diff > 0.5,
                (
                    "Square44x44Logo.targetsize-256_altform-lightunplated.png must differ measurably "
                    f"from _altform-unplated.png (mean abs diff={mean_diff:.4f})"
                ),
            )

        # 1 StoreListing tile icon
        store_listing_fname = "StoreListing.AppTileIcon.300.png"
        expected_files.add(store_listing_fname)
        store_listing_rel = f"packaging/msix/Images/{store_listing_fname}"
        store_listing_arr = self.decode_png(store_listing_rel, expected_size=(300, 300), expected_mode="RGBA")
        if store_listing_arr is not None:
            self.verify_unplated_rgba(store_listing_rel, store_listing_arr)

        actual_files = {p.name for p in images_dir.iterdir() if p.is_file()}
        self.check(
            len(expected_files) == 78,
            f"Internal spec assertion: expected 78 MSIX image specs, got {len(expected_files)}",
        )
        self.check(
            actual_files == expected_files,
            (
                f"packaging/msix/Images file inventory mismatch (expected {len(expected_files)}, found {len(actual_files)}): "
                f"missing={sorted(expected_files - actual_files)}, extra={sorted(actual_files - expected_files)}"
            ),
        )

    def verify_store_assets(self) -> None:
        store_tile_arr: np.ndarray | None = None
        for fname, (ew, eh, mode) in STORE_ASSET_SPECS.items():
            rel_path = f"branding/store/{fname}"
            arr = self.decode_png(rel_path, expected_size=(ew, eh), expected_mode=mode)
            if arr is None:
                continue
            if fname == "StoreTileIcon_300x300.png":
                store_tile_arr = arr
                self.verify_unplated_rgba(rel_path, arr)
                self.verify_optical_margin(rel_path, arr, 18, 282)

        store_tile_path = self.repo_root / "branding" / "store" / "StoreTileIcon_300x300.png"
        listing_tile_path = self.repo_root / "packaging" / "msix" / "Images" / "StoreListing.AppTileIcon.300.png"
        if store_tile_path.is_file() and listing_tile_path.is_file():
            same_bytes = store_tile_path.read_bytes() == listing_tile_path.read_bytes()
            if not same_bytes and store_tile_arr is not None:
                with Image.open(listing_tile_path) as img:
                    same_pixels = np.array_equal(store_tile_arr, np.asarray(img))
            else:
                same_pixels = same_bytes
            self.check(
                same_bytes or same_pixels,
                "packaging/msix/Images/StoreListing.AppTileIcon.300.png is not synced with branding/store/StoreTileIcon_300x300.png",
            )

    def verify_review_sheets(self) -> None:
        for fname in REVIEW_SHEETS:
            rel_path = f"artifacts/brand-review/{fname}"
            self.decode_png(rel_path)

    def verify_workspace_references(self) -> tuple[int, int, int]:
        splash_bg_rgb = (11, 20, 38)  # Default #0B1426

        # 1. AppxManifest.xml
        manifest_rel = "packaging/msix/AppxManifest.xml"
        manifest_path = self.require_nonempty_file(manifest_rel)
        if manifest_path is not None:
            tree = ET.parse(manifest_path)
            root = tree.getroot()
            ns = {
                "m": "http://schemas.microsoft.com/appx/manifest/foundation/windows10",
                "uap": "http://schemas.microsoft.com/appx/manifest/uap/windows10",
            }
            refs: list[str] = []
            logo_el = root.find("m:Properties/m:Logo", ns)
            if self.check(logo_el is not None and bool(logo_el.text), f"{manifest_rel}: missing Properties/Logo"):
                refs.append(logo_el.text.strip())  # type: ignore[union-attr]

            visual_el = root.find(".//uap:VisualElements", ns)
            if self.check(visual_el is not None, f"{manifest_rel}: missing uap:VisualElements"):
                for attr in ("Square150x150Logo", "Square44x44Logo"):
                    val = visual_el.attrib.get(attr, "")  # type: ignore[union-attr]
                    if self.check(bool(val), f"{manifest_rel}: missing {attr} on uap:VisualElements"):
                        refs.append(val)

            tile_el = root.find(".//uap:DefaultTile", ns)
            if self.check(tile_el is not None, f"{manifest_rel}: missing uap:DefaultTile"):
                for attr in ("Wide310x150Logo", "Square71x71Logo", "Square310x310Logo"):
                    val = tile_el.attrib.get(attr, "")  # type: ignore[union-attr]
                    if self.check(bool(val), f"{manifest_rel}: missing {attr} on uap:DefaultTile"):
                        refs.append(val)

            splash_el = root.find(".//uap:SplashScreen", ns)
            if self.check(splash_el is not None, f"{manifest_rel}: missing uap:SplashScreen"):
                splash_img = splash_el.attrib.get("Image", "")  # type: ignore[union-attr]
                if self.check(bool(splash_img), f"{manifest_rel}: missing Image on uap:SplashScreen"):
                    refs.append(splash_img)
                splash_bg = splash_el.attrib.get("BackgroundColor", "")  # type: ignore[union-attr]
                self.check(
                    splash_bg.upper() == "#0B1426",
                    f"{manifest_rel}: expected SplashScreen BackgroundColor='#0B1426', got '{splash_bg}'",
                )
                if splash_bg.startswith("#") and len(splash_bg) == 7:
                    splash_bg_rgb = parse_hex_color(splash_bg)

            self.check(len(refs) == 7, f"{manifest_rel}: expected 7 manifest image references, got {len(refs)}")
            for ref in refs:
                normalized = ref.replace("\\", "/")
                self.check(
                    normalized.startswith("Images/") and normalized.endswith(".png"),
                    f"{manifest_rel}: unexpected image reference '{ref}'",
                )
                stem = Path(normalized).stem
                for scale in SCALES:
                    scale_file = self.repo_root / "packaging" / "msix" / "Images" / f"{stem}.scale-{scale}.png"
                    self.check(
                        scale_file.is_file(),
                        f"{manifest_rel} reference '{ref}' missing scale variant '{scale_file.relative_to(self.repo_root)}'",
                    )

        # 2. Stavefall.App.csproj
        csproj_rel = "src/Stavefall.App/Stavefall.App.csproj"
        csproj_path = self.require_nonempty_file(csproj_rel)
        if csproj_path is not None:
            tree = ET.parse(csproj_path)
            app_icon_el = tree.getroot().find(".//ApplicationIcon")
            if self.check(
                app_icon_el is not None and bool(app_icon_el.text),
                f"{csproj_rel}: missing <ApplicationIcon>",
            ):
                icon_rel = app_icon_el.text.strip().replace("\\", "/")  # type: ignore[union-attr]
                target = self.repo_root / "src" / "Stavefall.App" / icon_rel
                self.check(
                    target.is_file(),
                    f"{csproj_rel}: <ApplicationIcon>{icon_rel}</ApplicationIcon> does not resolve to an existing file",
                )

        # 3. MainWindow.xaml
        xaml_rel = "src/Stavefall.App/MainWindow.xaml"
        xaml_path = self.require_nonempty_file(xaml_rel)
        if xaml_path is not None:
            xaml_text = xaml_path.read_text(encoding="utf-8")
            uris = re.findall(r"ms-appx:///([^\"'\s<>]+)", xaml_text)
            self.check(len(uris) >= 1, f"{xaml_rel}: expected at least one ms-appx:/// asset URI")
            for uri_rel in uris:
                target = self.repo_root / "src" / "Stavefall.App" / uri_rel
                self.check(
                    target.is_file(),
                    f"{xaml_rel}: URI 'ms-appx:///{uri_rel}' does not resolve to '{target.relative_to(self.repo_root)}'",
                )

        # 4. Win32WindowSubclass.cs
        subclass_rel = "src/Stavefall.App/Platform/Win32WindowSubclass.cs"
        subclass_path = self.require_nonempty_file(subclass_rel)
        if subclass_path is not None:
            cs_text = subclass_path.read_text(encoding="utf-8")
            has_ico_ref = '"Assets"' in cs_text and '"stavefall.ico"' in cs_text
            self.check(has_ico_ref, f"{subclass_rel}: expected Path.Combine(..., \"Assets\", \"stavefall.ico\") reference")
            ico_target = self.repo_root / "src" / "Stavefall.App" / "Assets" / "stavefall.ico"
            self.check(ico_target.is_file(), f"{subclass_rel}: referenced Assets/stavefall.ico is missing")

        return splash_bg_rgb

    def run(self, skip_review_sheets: bool) -> int:
        splash_bg_rgb = self.verify_workspace_references()
        self.verify_svgs_and_generator()
        self.verify_ico()
        self.verify_app_256_png()
        self.verify_msix_images(splash_bg_rgb)
        self.verify_store_assets()
        if not skip_review_sheets:
            self.verify_review_sheets()

        if self.failures:
            print(
                f"FAIL: {len(self.failures)} branding asset check(s) failed ({self.checks_run} assertions evaluated):",
                file=sys.stderr,
            )
            for idx, failure in enumerate(self.failures, start=1):
                print(f"  [{idx}] {failure}", file=sys.stderr)
            return 1

        sheet_note = "skipped review sheets" if skip_review_sheets else "including 3 review sheets"
        print(f"PASS: all {self.checks_run} branding asset assertions succeeded ({sheet_note}).")
        return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify Stavefall app icon, MSIX, and Store promotional assets.")
    parser.add_argument(
        "--skip-review-sheets",
        action="store_true",
        help="Skip checking git-ignored composite preview sheets in artifacts/brand-review/.",
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=Path(__file__).resolve().parent.parent,
        help="Path to repository root (defaults to parent of scripts/).",
    )
    args = parser.parse_args(argv)
    verifier = Verifier(args.repo_root.resolve())
    return verifier.run(skip_review_sheets=args.skip_review_sheets)


if __name__ == "__main__":
    sys.exit(main())
