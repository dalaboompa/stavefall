"""Regenerates every Stavefall icon and MSIX image from the SVG sources in this folder.

Requires rsvg-convert (librsvg) and Pillow. Outputs are committed, so this only needs to run when the SVGs change:
    python branding/generate-assets.py
"""
import io
import pathlib
import subprocess

from PIL import Image

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent
FULL = HERE / "stavefall.svg"
SMALL = HERE / "stavefall-small.svg"
APP_ASSETS = ROOT / "src" / "Stavefall.App" / "Assets"
MSIX_ASSETS = ROOT / "packaging" / "msix" / "Images"
BACKGROUND = (0x0B, 0x14, 0x26, 255)


def render(svg: pathlib.Path, size: int) -> Image.Image:
    png = subprocess.run(["rsvg-convert", "-w", str(size), "-h", str(size), str(svg)], check=True, capture_output=True).stdout
    return Image.open(io.BytesIO(png)).convert("RGBA")


def mark(size: int) -> Image.Image:
    return render(SMALL if size <= 32 else FULL, size)


def on_canvas(width: int, height: int, mark_size: int) -> Image.Image:
    canvas = Image.new("RGBA", (width, height), BACKGROUND)
    m = mark(mark_size)
    canvas.alpha_composite(m, ((width - mark_size) // 2, (height - mark_size) // 2))
    return canvas


def main() -> None:
    APP_ASSETS.mkdir(parents=True, exist_ok=True)
    MSIX_ASSETS.mkdir(parents=True, exist_ok=True)

    # Windows .ico for the exe and the window: every size the shell asks for.
    ico_sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = [mark(s) for s in ico_sizes]
    images[-1].save(APP_ASSETS / "stavefall.ico", sizes=[(s, s) for s in ico_sizes], append_images=images[:-1])
    mark(256).save(APP_ASSETS / "stavefall-256.png")

    scales = {"100": 1.0, "125": 1.25, "150": 1.5, "200": 2.0, "400": 4.0}
    square = {"Square44x44Logo": 44, "Square71x71Logo": 71, "Square150x150Logo": 150, "Square310x310Logo": 310, "StoreLogo": 50}
    for name, base in square.items():
        for tag, factor in scales.items():
            px = round(base * factor)
            mark(px).save(MSIX_ASSETS / f"{name}.scale-{tag}.png")

    # Unscaled taskbar / Start list icons; unplated variants keep the tile because the dark plate is the brand.
    for px in [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256]:
        m = mark(px)
        for suffix in ["", "_altform-unplated", "_altform-lightunplated"]:
            m.save(MSIX_ASSETS / f"Square44x44Logo.targetsize-{px}{suffix}.png")

    for tag, factor in scales.items():
        w, h = round(310 * factor), round(150 * factor)
        on_canvas(w, h, round(h * 0.72)).save(MSIX_ASSETS / f"Wide310x150Logo.scale-{tag}.png")
        w, h = round(620 * factor), round(300 * factor)
        on_canvas(w, h, round(h * 0.6)).save(MSIX_ASSETS / f"SplashScreen.scale-{tag}.png")

    # 1:1 300 px tile and listing icon for Partner Center.
    mark(300).save(MSIX_ASSETS / "StoreListing.AppTileIcon.300.png")


if __name__ == "__main__":
    main()
