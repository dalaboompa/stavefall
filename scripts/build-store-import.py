#!/usr/bin/env python3
"""Deterministic Microsoft Partner Center Store listing import folder builder & validator.

Reads canonical localized Store listing copy from docs/STORE_LISTING.md and
docs/STORE_LISTING_LOCALIZED.md, patches a freshly exported Partner Center
listingData-*.csv template while preserving its exact filename, UTF-8 BOM,
CRLF record endings (including EOF newline style), LF multiline cell newlines,
12-column header, row ID skeleton, and already-hosted Partner Center asset URLs,
converts newly uploaded opaque 1920x1080 showcase screenshots to compact 24-bit
RGB PNGs (stripping unused alpha and sBIT chunks), removes stale/unreferenced
files from the import folder, and strictly validates every Partner Center
character limit, CSV invariant, asset reference, and PNG chunk/dimension.
"""

from __future__ import annotations

import argparse
import csv
import io
import os
import re
import shutil
import struct
import sys
import tempfile
import zlib
from dataclasses import dataclass
from pathlib import Path

try:
    from PIL import Image  # type: ignore[import-not-found]
except ImportError:
    Image = None


REPO_ROOT = Path(__file__).resolve().parent.parent

DEFAULT_SCREENSHOTS_DIR = REPO_ROOT / "artifacts" / "store-screenshots" / "store-showcase"
DEFAULT_PROMO_DIR = REPO_ROOT / "branding" / "store"
DEFAULT_OUTPUT_DIR = REPO_ROOT / "artifacts" / "stavefall-store-import"
DEFAULT_LISTING_EN = REPO_ROOT / "docs" / "STORE_LISTING.md"
DEFAULT_LISTING_LOCALIZED = REPO_ROOT / "docs" / "STORE_LISTING_LOCALIZED.md"

EXPECTED_HEADER = [
    "Field",
    "ID",
    "Type (Type)",
    "default",
    "en-us",
    "zh-cn",
    "ja-jp",
    "ko-kr",
    "es-es",
    "fr-fr",
    "de-de",
    "ar-sa",
]

LOCALE_COLUMNS = EXPECTED_HEADER[4:]

LOCALE_BCP47_CASE = {
    "en-us": "en-US",
    "zh-cn": "zh-CN",
    "ja-jp": "ja-JP",
    "ko-kr": "ko-KR",
    "es-es": "es-ES",
    "fr-fr": "fr-FR",
    "de-de": "de-DE",
    "ar-sa": "ar-SA",
}

EXPECTED_SLIDES = [
    "01-split-view-wait-mode.png",
    "02-falling-notes-built-in-audio.png",
    "03-sheet-music-live-feedback.png",
    "04-song-library-search-sort.png",
    "05-musicxml-fingerings.png",
    "06-smart-practice-drills.png",
    "07-progress-and-privacy.png",
    "08-auto-fingering.png",
]

PROMO_SPECS: list[tuple[str, str, str, tuple[int, int]]] = [
    ("StoreLogo720x1080", "600", "PosterArt_1440x2160.png", (1440, 2160)),
    ("StoreLogo1080x1080", "601", "BoxArt_2160x2160.png", (2160, 2160)),
    ("StoreLogo300x300", "602", "StoreTileIcon_300x300.png", (300, 300)),
    ("PromoImage1920x1080", "606", "SuperHeroArt_3840x2160.png", (3840, 2160)),
    ("XboxTitledHero1920x1080", "609", "TitledHeroArt_1920x1080.png", (1920, 1080)),
    ("XboxFeaturedPromo1080x1080", "610", "PromoSquare_1080x1080.png", (1080, 1080)),
]

SCREENSHOT_EXPECTED_SIZE = (1920, 1080)
EXPECTED_FEATURE_COUNT = 19
EXPECTED_SEARCH_TERM_COUNT = 7
EXPECTED_SCREENSHOT_COUNT = 8
PNG_COLOR_TYPE_RGB = 2

CHAR_LIMITS = {
    "Title": 200,
    "ShortDescription": 1000,
    "Description": 10000,
    "ReleaseNotes": 1500,
    "CopyrightTrademarkInformation": 200,
    "Feature": 200,
    "SearchTerm": 40,
    "DesktopScreenshotCaption": 200,
}

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


@dataclass(frozen=True)
class LocaleListing:
    """Parsed Microsoft Store listing copy for a single Partner Center locale."""

    locale: str
    title: str
    short_description: str
    description: str
    release_notes: str
    copyright_text: str
    features: list[str]
    search_terms: list[str]
    screenshot_captions: list[str]


def normalize_lf(text: str) -> str:
    """Normalize CRLF/CR line breaks inside a multiline text field to LF."""
    return text.replace("\r\n", "\n").replace("\r", "\n").strip()


def extract_fenced_text_block(section_body: str, context: str) -> str:
    """Extract the first ```text ... ``` fenced code block from a Markdown section."""
    match = re.search(r"```text\s*\r?\n(.*?)\r?\n```", section_body, re.DOTALL)
    if not match:
        raise ValueError(f"Missing ```text fenced block in {context}.")
    return normalize_lf(match.group(1))


def extract_numbered_items(section_body: str, expected_count: int, context: str) -> list[str]:
    """Extract a strict 1..N numbered Markdown list from a section."""
    items: list[tuple[int, str]] = []
    for line in section_body.splitlines():
        match = re.match(r"^\s*(\d+)\.\s+(.*\S)\s*$", line)
        if match:
            items.append((int(match.group(1)), match.group(2).strip()))

    if len(items) != expected_count:
        raise ValueError(
            f"Expected {expected_count} numbered items in {context}, found {len(items)}."
        )

    result: list[str] = []
    for expected_index, (actual_index, value) in enumerate(items, start=1):
        if actual_index != expected_index:
            raise ValueError(
                f"Expected item #{expected_index} in {context}, found #{actual_index}."
            )
        result.append(value)
    return result


def split_markdown_sections(markdown_text: str, level: int) -> dict[str, str]:
    """Split Markdown text into heading -> body sections at the requested heading level."""
    prefix = "#" * level
    pattern = re.compile(rf"^{re.escape(prefix)}\s+(.+?)\s*$", re.MULTILINE)
    matches = list(pattern.finditer(markdown_text))
    sections: dict[str, str] = {}
    for idx, match in enumerate(matches):
        heading = match.group(1).strip()
        start = match.end()
        end = matches[idx + 1].start() if idx + 1 < len(matches) else len(markdown_text)
        sections[heading] = markdown_text[start:end].strip()
    return sections


def find_section_by_prefix(sections: dict[str, str], prefix: str, context: str) -> str:
    """Locate a Markdown section whose heading starts with prefix (case-insensitive)."""
    prefix_lower = prefix.lower()
    for heading, body in sections.items():
        if heading.lower().startswith(prefix_lower):
            return body
    raise ValueError(f"Missing section starting with '{prefix}' in {context}.")


def parse_comma_terms(raw_line: str, expected_count: int, context: str) -> list[str]:
    """Parse a comma-separated line of Partner Center search terms."""
    cleaned = raw_line.strip()
    if cleaned.startswith("`") and cleaned.endswith("`"):
        cleaned = cleaned[1:-1].strip()
    terms = [part.strip() for part in cleaned.split(",") if part.strip()]
    if len(terms) != expected_count:
        raise ValueError(
            f"Expected {expected_count} comma-separated search terms in {context}, found {len(terms)}."
        )
    return terms


def parse_en_listing(path: Path) -> tuple[LocaleListing, list[str]]:
    """Parse en-us listing copy and canonical slide filenames from docs/STORE_LISTING.md."""
    text = path.read_text(encoding="utf-8")
    sections = split_markdown_sections(text, level=2)

    title_body = find_section_by_prefix(sections, "Product name", str(path))
    title = next((line.strip() for line in title_body.splitlines() if line.strip()), "")
    if not title:
        raise ValueError(f"Empty Product name in {path}.")

    short_description = extract_fenced_text_block(
        find_section_by_prefix(sections, "Short description", str(path)),
        f"{path} :: Short description",
    )
    description = extract_fenced_text_block(
        find_section_by_prefix(sections, "Description", str(path)),
        f"{path} :: Description",
    )
    release_notes = extract_fenced_text_block(
        find_section_by_prefix(sections, "What's new", str(path)),
        f"{path} :: What's new",
    )
    features = extract_numbered_items(
        find_section_by_prefix(sections, "Product features", str(path)),
        EXPECTED_FEATURE_COUNT,
        f"{path} :: Product features",
    )

    screenshots_body = find_section_by_prefix(sections, "Screenshots", str(path))
    slides: list[str] = []
    captions: list[str] = []
    for line in screenshots_body.splitlines():
        if not line.lstrip().startswith("|"):
            continue
        cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
        if len(cells) < 4:
            continue
        order_match = re.match(r"^(\d+)\b", cells[0])
        if not order_match:
            continue
        order_num = int(order_match.group(1))
        if order_num != len(slides) + 1:
            raise ValueError(
                f"Expected screenshot row #{len(slides) + 1} in {path}, found #{order_num}."
            )
        slide_cell = cells[1].strip("`").strip()
        slide_name = slide_cell.replace("\\", "/").split("/")[-1]
        caption = cells[3].strip()
        slides.append(slide_name)
        captions.append(caption)

    if slides != EXPECTED_SLIDES:
        raise ValueError(
            f"Screenshot slide list in {path} ({slides}) does not match expected slides ({EXPECTED_SLIDES})."
        )

    search_body = find_section_by_prefix(sections, "Search terms", str(path))
    search_line = next((line.strip() for line in search_body.splitlines() if line.strip()), "")
    search_terms = parse_comma_terms(search_line, EXPECTED_SEARCH_TERM_COUNT, f"{path} :: Search terms")

    copyright_body = find_section_by_prefix(sections, "Copyright", str(path))
    copyright_text = next((line.strip() for line in copyright_body.splitlines() if line.strip()), "")
    if not copyright_text:
        raise ValueError(f"Empty Copyright in {path}.")

    listing = LocaleListing(
        locale="en-us",
        title=title,
        short_description=short_description,
        description=description,
        release_notes=release_notes,
        copyright_text=copyright_text,
        features=features,
        search_terms=search_terms,
        screenshot_captions=captions,
    )
    return listing, slides


def parse_localized_listings(
    path: Path,
    default_title: str,
    default_copyright: str,
) -> dict[str, LocaleListing]:
    """Parse all 7 non-English locales from docs/STORE_LISTING_LOCALIZED.md."""
    text = path.read_text(encoding="utf-8")
    lang_sections = split_markdown_sections(text, level=2)

    parsed: dict[str, LocaleListing] = {}
    for heading, body in lang_sections.items():
        tag_match = re.search(r"\(`([a-z]{2}-[A-Z]{2})`\)", heading)
        if not tag_match:
            continue
        locale = tag_match.group(1).lower()
        sub = split_markdown_sections(body, level=3)

        short_description = extract_fenced_text_block(
            find_section_by_prefix(sub, "Short description", f"{path} :: {locale}"),
            f"{path} :: {locale} :: Short description",
        )
        description = extract_fenced_text_block(
            find_section_by_prefix(sub, "Description", f"{path} :: {locale}"),
            f"{path} :: {locale} :: Description",
        )
        release_notes = extract_fenced_text_block(
            find_section_by_prefix(sub, "What's new", f"{path} :: {locale}"),
            f"{path} :: {locale} :: What's new",
        )
        features = extract_numbered_items(
            find_section_by_prefix(sub, "Product features", f"{path} :: {locale}"),
            EXPECTED_FEATURE_COUNT,
            f"{path} :: {locale} :: Product features",
        )
        search_body = find_section_by_prefix(sub, "Search terms", f"{path} :: {locale}")
        search_line = next((line.strip() for line in search_body.splitlines() if line.strip()), "")
        search_terms = parse_comma_terms(
            search_line,
            EXPECTED_SEARCH_TERM_COUNT,
            f"{path} :: {locale} :: Search terms",
        )
        captions = extract_numbered_items(
            find_section_by_prefix(sub, "Screenshot captions", f"{path} :: {locale}"),
            EXPECTED_SCREENSHOT_COUNT,
            f"{path} :: {locale} :: Screenshot captions",
        )

        parsed[locale] = LocaleListing(
            locale=locale,
            title=default_title,
            short_description=short_description,
            description=description,
            release_notes=release_notes,
            copyright_text=default_copyright,
            features=features,
            search_terms=search_terms,
            screenshot_captions=captions,
        )

    expected_localized = [loc for loc in LOCALE_COLUMNS if loc != "en-us"]
    missing = [loc for loc in expected_localized if loc not in parsed]
    if missing:
        raise ValueError(f"Missing locales in {path}: {', '.join(missing)}")
    return parsed


def load_all_listings(listing_en: Path, listing_localized: Path) -> tuple[dict[str, LocaleListing], list[str]]:
    """Load and validate all 8 locales from docs/STORE_LISTING*.md."""
    en_listing, slides = parse_en_listing(listing_en)
    listings: dict[str, LocaleListing] = {"en-us": en_listing}
    listings.update(
        parse_localized_listings(
            listing_localized,
            default_title=en_listing.title,
            default_copyright=en_listing.copyright_text,
        )
    )
    return listings, slides


def validate_listing_limits(listings: dict[str, LocaleListing]) -> list[str]:
    """Validate Partner Center character limits across all 8 locales; return summary lines."""
    errors: list[str] = []
    summary: list[str] = []

    for locale in LOCALE_COLUMNS:
        if locale not in listings:
            errors.append(f"[{locale}] Missing locale listing.")
            continue
        item = listings[locale]

        checks = [
            ("Title", item.title, CHAR_LIMITS["Title"]),
            ("ShortDescription", item.short_description, CHAR_LIMITS["ShortDescription"]),
            ("Description", item.description, CHAR_LIMITS["Description"]),
            ("ReleaseNotes", item.release_notes, CHAR_LIMITS["ReleaseNotes"]),
            (
                "CopyrightTrademarkInformation",
                item.copyright_text,
                CHAR_LIMITS["CopyrightTrademarkInformation"],
            ),
        ]
        for field_name, value, limit in checks:
            if not value:
                errors.append(f"[{locale}] {field_name} is empty.")
            elif len(value) > limit:
                errors.append(f"[{locale}] {field_name} length {len(value)} exceeds {limit}.")

        if len(item.features) != EXPECTED_FEATURE_COUNT:
            errors.append(
                f"[{locale}] Expected {EXPECTED_FEATURE_COUNT} features, got {len(item.features)}."
            )
        max_feat = 0
        for idx, feat in enumerate(item.features, start=1):
            max_feat = max(max_feat, len(feat))
            if not feat:
                errors.append(f"[{locale}] Feature{idx} is empty.")
            elif len(feat) > CHAR_LIMITS["Feature"]:
                errors.append(
                    f"[{locale}] Feature{idx} length {len(feat)} exceeds {CHAR_LIMITS['Feature']}."
                )

        if len(item.search_terms) != EXPECTED_SEARCH_TERM_COUNT:
            errors.append(
                f"[{locale}] Expected {EXPECTED_SEARCH_TERM_COUNT} search terms, got {len(item.search_terms)}."
            )
        max_term = 0
        for idx, term in enumerate(item.search_terms, start=1):
            max_term = max(max_term, len(term))
            if not term:
                errors.append(f"[{locale}] SearchTerm{idx} is empty.")
            elif len(term) > CHAR_LIMITS["SearchTerm"]:
                errors.append(
                    f"[{locale}] SearchTerm{idx} length {len(term)} exceeds {CHAR_LIMITS['SearchTerm']}."
                )

        if len(item.screenshot_captions) != EXPECTED_SCREENSHOT_COUNT:
            errors.append(
                f"[{locale}] Expected {EXPECTED_SCREENSHOT_COUNT} captions, got {len(item.screenshot_captions)}."
            )
        max_cap = 0
        for idx, cap in enumerate(item.screenshot_captions, start=1):
            max_cap = max(max_cap, len(cap))
            if not cap:
                errors.append(f"[{locale}] DesktopScreenshotCaption{idx} is empty.")
            elif len(cap) > CHAR_LIMITS["DesktopScreenshotCaption"]:
                errors.append(
                    f"[{locale}] DesktopScreenshotCaption{idx} length {len(cap)} exceeds "
                    f"{CHAR_LIMITS['DesktopScreenshotCaption']}."
                )

        summary.append(
            f"{locale}: Short={len(item.short_description)}/1000, "
            f"Desc={len(item.description)}/10000, "
            f"Notes={len(item.release_notes)}/1500, "
            f"MaxFeat={max_feat}/200 ({len(item.features)}), "
            f"MaxCap={max_cap}/200 ({len(item.screenshot_captions)}), "
            f"MaxTerm={max_term}/40 ({len(item.search_terms)})"
        )

    if errors:
        raise ValueError("Listing validation failed:\n  - " + "\n  - ".join(errors))
    return summary


@dataclass(frozen=True)
class PngInfo:
    """Validated PNG IHDR, chunk, and CRC metadata."""

    width: int
    height: int
    bit_depth: int
    color_type: int
    interlace: int
    non_idat_chunks: tuple[str, ...]
    trailing_bytes: int


@dataclass(frozen=True)
class TemplateCsv:
    """Loaded Partner Center CSV rows together with raw EOF/trailing-row metadata."""

    rows: list[list[str]]
    ends_with_crlf: bool
    trailing_empty_rows: int


def is_hosted_partner_center_url(value: str) -> bool:
    """Return True when a CSV asset cell already points to a hosted Partner Center URL."""
    return value.startswith("https://") or value.startswith("http://")


def inspect_png(path: Path) -> PngInfo:
    """Verify PNG signature, IHDR, every chunk CRC32, trailing bytes, and Pillow load."""
    raw = path.read_bytes()
    if len(raw) < 33 or raw[:8] != PNG_SIGNATURE or raw[12:16] != b"IHDR":
        raise ValueError(f"Invalid PNG header in '{path}'.")

    width, height, bit_depth, color_type, _comp, _filt, interlace = struct.unpack(
        ">IIBBBBB", raw[16:29]
    )

    pos = 8
    non_idat_chunks: list[str] = []
    saw_iend = False
    while pos + 12 <= len(raw):
        length = struct.unpack(">I", raw[pos : pos + 4])[0]
        chunk_end = pos + 12 + length
        if chunk_end > len(raw):
            raise ValueError(f"Truncated PNG chunk at offset {pos} in '{path}'.")
        ctype_bytes = raw[pos + 4 : pos + 8]
        crc_actual = struct.unpack(">I", raw[pos + 8 + length : chunk_end])[0]
        crc_calc = zlib.crc32(raw[pos + 4 : pos + 8 + length]) & 0xFFFFFFFF
        if crc_actual != crc_calc:
            raise ValueError(
                f"Corrupt PNG CRC in chunk {ctype_bytes!r} at offset {pos} in '{path}'."
            )
        ctype = ctype_bytes.decode("ascii", errors="replace")
        if ctype != "IDAT":
            non_idat_chunks.append(ctype)
        pos = chunk_end
        if ctype_bytes == b"IEND":
            saw_iend = True
            break

    if not saw_iend:
        raise ValueError(f"PNG file '{path}' is missing an IEND chunk.")
    trailing_bytes = len(raw) - pos
    if trailing_bytes != 0:
        raise ValueError(f"PNG file '{path}' has {trailing_bytes} trailing byte(s) after IEND.")

    if Image is not None:
        with Image.open(path) as img:
            img.verify()
        with Image.open(path) as img:
            img.load()
            if img.size != (width, height):
                raise ValueError(
                    f"Pillow size {img.size} disagrees with PNG IHDR {(width, height)} in '{path}'."
                )

    return PngInfo(
        width=width,
        height=height,
        bit_depth=bit_depth,
        color_type=color_type,
        interlace=interlace,
        non_idat_chunks=tuple(non_idat_chunks),
        trailing_bytes=trailing_bytes,
    )


def read_png_dimensions(path: Path) -> tuple[int, int]:
    """Read and verify PNG dimensions via stdlib IHDR/CRC and Pillow (when installed)."""
    info = inspect_png(path)
    return info.width, info.height


def write_optimized_rgb_screenshot(src: Path, dst: Path) -> None:
    """Convert an opaque 1920x1080 screenshot PNG to a compact 24-bit RGB PNG without sBIT."""
    if Image is None:
        raise RuntimeError(
            "Pillow is required to convert opaque RGBA screenshots into compact 24-bit RGB PNGs."
        )

    src_info = inspect_png(src)
    if (src_info.width, src_info.height) != SCREENSHOT_EXPECTED_SIZE:
        raise ValueError(
            f"Source screenshot '{src}' is {src_info.width}x{src_info.height} "
            f"(expected {SCREENSHOT_EXPECTED_SIZE[0]}x{SCREENSHOT_EXPECTED_SIZE[1]})."
        )

    with Image.open(src) as img:
        img.load()
        if "A" in img.mode:
            alpha_min, _alpha_max = img.getchannel("A").getextrema()
            if alpha_min < 255:
                raise ValueError(
                    f"Screenshot '{src}' has non-opaque alpha pixels (min alpha={alpha_min}); "
                    "refusing to silently flatten transparency."
                )
        rgb = img.convert("RGB")
        expected_rgb_bytes = rgb.tobytes()

    dst.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=".shot-", suffix=".png", dir=str(dst.parent))
    os.close(fd)
    tmp_path = Path(tmp_name)
    try:
        rgb.save(tmp_path, format="PNG", optimize=True, compress_level=9)
        written_info = inspect_png(tmp_path)
        if (written_info.width, written_info.height) != SCREENSHOT_EXPECTED_SIZE:
            raise ValueError(f"Converted screenshot '{dst}' has unexpected dimensions.")
        if written_info.bit_depth != 8 or written_info.color_type != PNG_COLOR_TYPE_RGB:
            raise ValueError(
                f"Converted screenshot '{dst}' is not 8-bit RGB "
                f"(bit_depth={written_info.bit_depth}, color_type={written_info.color_type})."
            )
        if "sBIT" in written_info.non_idat_chunks:
            raise ValueError(f"Converted screenshot '{dst}' unexpectedly retained an sBIT chunk.")
        with Image.open(tmp_path) as written_img:
            written_img.load()
            if written_img.mode != "RGB" or written_img.tobytes() != expected_rgb_bytes:
                raise ValueError(f"Converted screenshot '{dst}' failed pixel-exact RGB verification.")
        os.replace(tmp_path, dst)
    except Exception:
        tmp_path.unlink(missing_ok=True)
        raise


def resolve_screenshot_source_dir(screenshots_dir: Path, locale: str) -> Path:
    """Resolve locale screenshot folder under screenshots_dir (BCP-47 mixed case or lowercase)."""
    candidates = [
        screenshots_dir / LOCALE_BCP47_CASE[locale],
        screenshots_dir / locale,
    ]
    for candidate in candidates:
        if candidate.is_dir():
            return candidate
    raise FileNotFoundError(
        f"Missing screenshots directory for '{locale}'. Checked: "
        + ", ".join(str(c) for c in candidates)
    )


def copy_file_if_distinct(src: Path, dst: Path) -> None:
    """Copy src to dst unless both paths already resolve to the exact same file."""
    dst.parent.mkdir(parents=True, exist_ok=True)
    if dst.exists() and src.resolve() == dst.resolve():
        return
    shutil.copy2(src, dst)


def resolve_template_csv_path(template_csv: Path | None, output_dir: Path) -> Path:
    """Resolve the Partner Center CSV template explicitly or by discovering the single CSV in output_dir."""
    if template_csv is not None:
        return template_csv
    if not output_dir.is_dir():
        raise FileNotFoundError(
            f"Output directory '{output_dir}' does not exist; pass --template-csv explicitly."
        )
    candidates = sorted(output_dir.glob("listingData-*.csv"))
    if len(candidates) == 1:
        return candidates[0]
    if not candidates:
        raise FileNotFoundError(
            f"No listingData-*.csv found in '{output_dir}'; pass --template-csv explicitly."
        )
    names = ", ".join(p.name for p in candidates)
    raise ValueError(
        f"Multiple listingData-*.csv files found in '{output_dir}' ({names}); "
        "pass --template-csv explicitly."
    )


def strip_trailing_empty_csv_rows(rows: list[list[str]]) -> tuple[list[list[str]], int]:
    """Remove trailing rows whose cells are all empty strings; return (trimmed_rows, removed_count)."""
    end = len(rows)
    while end > 1 and all(cell == "" for cell in rows[end - 1]):
        end -= 1
    return rows[:end], len(rows) - end


def load_template_csv(template_csv: Path) -> TemplateCsv:
    """Read and structurally validate a Partner Center template CSV."""
    if not template_csv.is_file():
        raise FileNotFoundError(f"Template CSV not found: '{template_csv}'.")

    raw_bytes = template_csv.read_bytes()
    if not raw_bytes.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"Template CSV '{template_csv}' is missing UTF-8 BOM (EF BB BF).")

    crlf_count = raw_bytes.count(b"\r\n")
    bare_cr_count = raw_bytes.count(b"\r") - crlf_count
    if bare_cr_count != 0:
        raise ValueError(f"Template CSV '{template_csv}' contains {bare_cr_count} bare CR byte(s).")

    ends_with_crlf = raw_bytes.endswith(b"\r\n")
    text = raw_bytes.decode("utf-8-sig")
    rows = list(csv.reader(io.StringIO(text, newline="")))
    if not rows:
        raise ValueError(f"Template CSV '{template_csv}' is empty.")
    if rows[0] != EXPECTED_HEADER:
        raise ValueError(
            f"Unexpected CSV header in '{template_csv}': {rows[0]} != {EXPECTED_HEADER}"
        )
    expected_crlfs = len(rows) if ends_with_crlf else len(rows) - 1
    if crlf_count != expected_crlfs:
        raise ValueError(
            f"Template CSV '{template_csv}' has {crlf_count} CRLF record endings "
            f"(expected exact {expected_crlfs} for {len(rows)} rows, ends_with_crlf={ends_with_crlf})."
        )
    for idx, row in enumerate(rows, start=1):
        if len(row) != len(EXPECTED_HEADER):
            raise ValueError(
                f"CSV row {idx} in '{template_csv}' has {len(row)} columns (expected {len(EXPECTED_HEADER)})."
            )

    _, trailing_empty = strip_trailing_empty_csv_rows(rows)
    return TemplateCsv(rows=rows, ends_with_crlf=ends_with_crlf, trailing_empty_rows=trailing_empty)


def load_template_csv_rows(template_csv: Path) -> list[list[str]]:
    """Read and structurally validate a Partner Center template CSV (rows-only convenience wrapper)."""
    return load_template_csv(template_csv).rows


def build_updated_rows(
    template_rows: list[list[str]],
    listings: dict[str, LocaleListing],
    slides: list[str],
    path_prefix: str,
    screenshots_mode: str = "new-only",
    promo_mode: str = "preserve-hosted",
    strip_trailing_empty: bool = False,
) -> tuple[list[list[str]], dict[str, list[str]], set[str]]:
    """Return updated CSV rows plus required local screenshots (by locale) and local promos."""
    rows = [list(row) for row in template_rows]
    if strip_trailing_empty:
        rows, _ = strip_trailing_empty_csv_rows(rows)

    field_to_row: dict[str, list[str]] = {}
    for row in rows[1:]:
        if row[0]:
            field_to_row[row[0]] = row

    def require_row(field_name: str, expected_id: str) -> list[str]:
        if field_name not in field_to_row:
            raise ValueError(f"Template CSV is missing required field '{field_name}'.")
        row = field_to_row[field_name]
        if row[1] != expected_id:
            raise ValueError(
                f"Template CSV field '{field_name}' has ID '{row[1]}' (expected '{expected_id}')."
            )
        return row

    def set_row(field_name: str, expected_id: str, values_by_locale: dict[str, str]) -> None:
        row = require_row(field_name, expected_id)
        row[3] = ""
        for col_offset, locale in enumerate(LOCALE_COLUMNS, start=4):
            row[col_offset] = values_by_locale[locale]

    set_row("Description", "2", {loc: listings[loc].description for loc in LOCALE_COLUMNS})
    set_row("ReleaseNotes", "3", {loc: listings[loc].release_notes for loc in LOCALE_COLUMNS})
    set_row("Title", "4", {loc: listings[loc].title for loc in LOCALE_COLUMNS})
    set_row("ShortDescription", "8", {loc: listings[loc].short_description for loc in LOCALE_COLUMNS})
    set_row(
        "CopyrightTrademarkInformation",
        "12",
        {loc: listings[loc].copyright_text for loc in LOCALE_COLUMNS},
    )

    local_screenshots: dict[str, list[str]] = {loc: [] for loc in LOCALE_COLUMNS}
    for idx, slide_name in enumerate(slides, start=1):
        shot_row = require_row(f"DesktopScreenshot{idx}", str(99 + idx))
        cap_row = require_row(f"DesktopScreenshotCaption{idx}", str(149 + idx))
        shot_row[3] = ""
        cap_row[3] = ""
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            existing_shot = shot_row[col_offset]
            existing_cap = cap_row[col_offset]
            if screenshots_mode == "new-only" and is_hosted_partner_center_url(existing_shot):
                # Preserve hosted URL AND its paired caption verbatim (Partner Center may export
                # existing screenshot slots in per-locale server order).
                if not existing_cap:
                    cap_row[col_offset] = listings[loc].screenshot_captions[idx - 1]
                continue
            shot_row[col_offset] = f"{path_prefix}/screenshots/{loc}/{slide_name}"
            cap_row[col_offset] = listings[loc].screenshot_captions[idx - 1]
            local_screenshots[loc].append(slide_name)

    local_promos: set[str] = set()
    for field_name, field_id, promo_file, _size in PROMO_SPECS:
        promo_row = require_row(field_name, field_id)
        promo_row[3] = ""
        promo_rel = f"{path_prefix}/promo/{promo_file}"
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            existing_val = promo_row[col_offset]
            if promo_mode == "preserve-hosted" and is_hosted_partner_center_url(existing_val):
                continue
            promo_row[col_offset] = promo_rel
            local_promos.add(promo_file)

    override_row = require_row("OverrideLogosForWin10", "603")
    override_row[3] = ""
    for col_offset in range(4, 4 + len(LOCALE_COLUMNS)):
        if override_row[col_offset] not in ("True", "False"):
            override_row[col_offset] = "False"

    for idx in range(1, EXPECTED_FEATURE_COUNT + 1):
        set_row(
            f"Feature{idx}",
            str(699 + idx),
            {loc: listings[loc].features[idx - 1] for loc in LOCALE_COLUMNS},
        )

    for idx in range(1, EXPECTED_SEARCH_TERM_COUNT + 1):
        set_row(
            f"SearchTerm{idx}",
            str(899 + idx),
            {loc: listings[loc].search_terms[idx - 1] for loc in LOCALE_COLUMNS},
        )

    return rows, local_screenshots, local_promos


def write_partner_center_csv(
    output_csv: Path,
    rows: list[list[str]],
    ends_with_crlf: bool = False,
) -> None:
    """Atomically write Partner Center CSV preserving UTF-8 BOM, CRLF records, LF-in-cells, and EOF style."""
    buffer = io.StringIO(newline="")
    writer = csv.writer(buffer, lineterminator="\r\n", quoting=csv.QUOTE_MINIMAL)
    writer.writerows(rows)
    encoded_text = buffer.getvalue()
    if not ends_with_crlf and encoded_text.endswith("\r\n"):
        encoded_text = encoded_text[:-2]
    payload = b"\xef\xbb\xbf" + encoded_text.encode("utf-8")

    output_csv.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=".listing-", suffix=".tmp", dir=str(output_csv.parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(payload)
        os.replace(tmp_path, output_csv)
    except Exception:
        tmp_path.unlink(missing_ok=True)
        raise


def clean_unreferenced_output_files(
    output_dir: Path,
    output_csv: Path,
    expected_asset_rels: set[str],
) -> list[str]:
    """Remove stale CSVs, unreferenced assets, and empty subdirectories from output_dir."""
    expected_resolved: set[Path] = {output_csv.resolve()}
    for rel in expected_asset_rels:
        expected_resolved.add((output_dir / Path(rel)).resolve())

    removed: list[str] = []
    for dirpath, dirnames, filenames in os.walk(output_dir, topdown=False):
        current_dir = Path(dirpath)
        for fn in filenames:
            candidate = current_dir / fn
            if candidate.resolve() not in expected_resolved:
                removed.append(candidate.relative_to(output_dir).as_posix())
                candidate.unlink()
        if current_dir.resolve() != output_dir.resolve():
            try:
                current_dir.rmdir()
            except OSError:
                pass
    return sorted(removed)


def validate_output_folder(
    output_dir: Path,
    csv_path: Path,
    listings: dict[str, LocaleListing],
    slides: list[str],
    path_prefix: str,
    require_rgb_screenshots: bool = True,
    expected_ends_with_crlf: bool | None = None,
) -> dict[str, int]:
    """Strictly validate the Partner Center import folder, CSV binary format, hosted URLs, and PNGs."""
    if not csv_path.is_file():
        raise FileNotFoundError(f"Output CSV not found: '{csv_path}'.")

    loaded = load_template_csv(csv_path)
    if expected_ends_with_crlf is not None and loaded.ends_with_crlf != expected_ends_with_crlf:
        raise ValueError(
            f"Output CSV '{csv_path}' EOF CRLF={loaded.ends_with_crlf} "
            f"(expected {expected_ends_with_crlf})."
        )

    rows = loaded.rows
    field_to_row = {row[0]: row for row in rows[1:] if row[0]}

    # Confirm default column stays empty across all rows.
    for idx, row in enumerate(rows[1:], start=2):
        if row[3] != "":
            raise ValueError(f"CSV row {idx} ({row[0]}) has non-empty 'default' column.")

    # Verify exact text field parity and character limits (non-caption fields).
    expected_text_rows = [
        ("Description", "2", lambda loc: listings[loc].description, CHAR_LIMITS["Description"]),
        ("ReleaseNotes", "3", lambda loc: listings[loc].release_notes, CHAR_LIMITS["ReleaseNotes"]),
        ("Title", "4", lambda loc: listings[loc].title, CHAR_LIMITS["Title"]),
        ("ShortDescription", "8", lambda loc: listings[loc].short_description, CHAR_LIMITS["ShortDescription"]),
        (
            "CopyrightTrademarkInformation",
            "12",
            lambda loc: listings[loc].copyright_text,
            CHAR_LIMITS["CopyrightTrademarkInformation"],
        ),
    ]
    for idx in range(1, EXPECTED_FEATURE_COUNT + 1):
        expected_text_rows.append(
            (
                f"Feature{idx}",
                str(699 + idx),
                lambda loc, i=idx - 1: listings[loc].features[i],
                CHAR_LIMITS["Feature"],
            )
        )
    for idx in range(1, EXPECTED_SEARCH_TERM_COUNT + 1):
        expected_text_rows.append(
            (
                f"SearchTerm{idx}",
                str(899 + idx),
                lambda loc, i=idx - 1: listings[loc].search_terms[i],
                CHAR_LIMITS["SearchTerm"],
            )
        )

    for field_name, field_id, getter, max_len in expected_text_rows:
        row = field_to_row.get(field_name)
        if row is None or row[1] != field_id:
            raise ValueError(f"Output CSV missing or mismatched row '{field_name}' (ID {field_id}).")
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            val = row[col_offset]
            expected_val = getter(loc)
            if val != expected_val:
                raise ValueError(f"Output CSV mismatch on {field_name}[{loc}].")
            if not val or len(val) > max_len:
                raise ValueError(
                    f"Output CSV limit violation on {field_name}[{loc}] (len={len(val)}/{max_len})."
                )

    # Build exact case-sensitive disk file inventory for output_dir.
    disk_files: dict[str, Path] = {}
    csv_files_on_disk: list[str] = []
    for dirpath, _dirnames, filenames in os.walk(output_dir):
        for fn in filenames:
            p = Path(dirpath) / fn
            rel_posix = p.relative_to(output_dir).as_posix()
            if fn.startswith(".") or fn.lower() in ("thumbs.db", "desktop.ini"):
                raise ValueError(f"Hidden/system file found in import folder: '{rel_posix}'.")
            disk_files[rel_posix] = p
            if fn.lower().endswith(".csv"):
                csv_files_on_disk.append(rel_posix)

    if csv_files_on_disk != [csv_path.name]:
        raise ValueError(
            f"Partner Center requires exactly one CSV in import folder; found {csv_files_on_disk}."
        )

    # Validate DesktopScreenshot1..8 and DesktopScreenshotCaption1..8 across all 8 locales.
    hosted_screenshot_cells = 0
    local_screenshot_cells = 0
    verified_screenshots: set[str] = set()

    for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
        canonical_captions = listings[loc].screenshot_captions
        seen_captions: list[str] = []
        for idx, slide_name in enumerate(slides, start=1):
            shot_row = field_to_row.get(f"DesktopScreenshot{idx}")
            cap_row = field_to_row.get(f"DesktopScreenshotCaption{idx}")
            if shot_row is None or shot_row[1] != str(99 + idx):
                raise ValueError(f"Missing or mismatched DesktopScreenshot{idx}.")
            if cap_row is None or cap_row[1] != str(149 + idx):
                raise ValueError(f"Missing or mismatched DesktopScreenshotCaption{idx}.")

            shot_val = shot_row[col_offset]
            cap_val = cap_row[col_offset]
            if not shot_val:
                raise ValueError(f"DesktopScreenshot{idx}[{loc}] is empty.")
            if not cap_val or len(cap_val) > CHAR_LIMITS["DesktopScreenshotCaption"]:
                raise ValueError(
                    f"DesktopScreenshotCaption{idx}[{loc}] invalid length "
                    f"({len(cap_val)}/{CHAR_LIMITS['DesktopScreenshotCaption']})."
                )
            seen_captions.append(cap_val)

            if is_hosted_partner_center_url(shot_val):
                if any(ch.isspace() for ch in shot_val) or "\\" in shot_val:
                    raise ValueError(f"Invalid hosted URL in DesktopScreenshot{idx}[{loc}]: {shot_val!r}")
                hosted_screenshot_cells += 1
            else:
                expected_cell = f"{path_prefix}/screenshots/{loc}/{slide_name}"
                if shot_val != expected_cell:
                    raise ValueError(
                        f"DesktopScreenshot{idx}[{loc}]={shot_val!r} != expected {expected_cell!r}."
                    )
                if cap_val != canonical_captions[idx - 1]:
                    raise ValueError(f"DesktopScreenshotCaption{idx}[{loc}] mismatch for local slide.")
                rel = shot_val[len(path_prefix) + 1 :]
                if rel not in disk_files:
                    raise FileNotFoundError(
                        f"CSV path '{shot_val}' (DesktopScreenshot{idx}[{loc}]) missing exact case-sensitive file '{rel}'."
                    )
                png_info = inspect_png(disk_files[rel])
                if (png_info.width, png_info.height) != SCREENSHOT_EXPECTED_SIZE:
                    raise ValueError(
                        f"Screenshot '{rel}' is {png_info.width}x{png_info.height} "
                        f"(expected {SCREENSHOT_EXPECTED_SIZE[0]}x{SCREENSHOT_EXPECTED_SIZE[1]})."
                    )
                if require_rgb_screenshots:
                    if png_info.bit_depth != 8 or png_info.color_type != PNG_COLOR_TYPE_RGB:
                        raise ValueError(
                            f"Screenshot '{rel}' must be 8-bit RGB "
                            f"(got bit_depth={png_info.bit_depth}, color_type={png_info.color_type})."
                        )
                    if "sBIT" in png_info.non_idat_chunks:
                        raise ValueError(f"Screenshot '{rel}' must not contain an sBIT chunk.")
                verified_screenshots.add(rel)
                local_screenshot_cells += 1

        if sorted(seen_captions) != sorted(canonical_captions):
            raise ValueError(
                f"Locale '{loc}' DesktopScreenshotCaption1..{len(slides)} is not an exact match/permutation "
                "of docs/STORE_LISTING*.md captions."
            )

    # Validate all 6 promo fields (either hosted URL or exact verified local file) and check all other asset rows.
    promo_expected_sizes = {file_name: size for _, _, file_name, size in PROMO_SPECS}
    hosted_promo_cells = 0
    local_promo_cells = 0
    verified_promos: set[str] = set()
    promo_field_names = {field_name for field_name, _, _, _ in PROMO_SPECS}

    for field_name, field_id, promo_file, expected_size in PROMO_SPECS:
        row = field_to_row.get(field_name)
        if row is None or row[1] != field_id:
            raise ValueError(f"Missing or mismatched promo row '{field_name}' (ID {field_id}).")
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            cell = row[col_offset]
            if not cell:
                raise ValueError(f"Promo field {field_name}[{loc}] is empty.")
            if is_hosted_partner_center_url(cell):
                if any(ch.isspace() for ch in cell) or "\\" in cell:
                    raise ValueError(f"Invalid hosted URL in {field_name}[{loc}]: {cell!r}")
                hosted_promo_cells += 1
            else:
                expected_cell = f"{path_prefix}/promo/{promo_file}"
                if cell != expected_cell:
                    raise ValueError(f"{field_name}[{loc}]={cell!r} != expected {expected_cell!r}.")
                rel = cell[len(path_prefix) + 1 :]
                if rel not in disk_files:
                    raise FileNotFoundError(
                        f"CSV path '{cell}' ({field_name}[{loc}]) missing exact case-sensitive file '{rel}'."
                    )
                png_info = inspect_png(disk_files[rel])
                if (png_info.width, png_info.height) != expected_size:
                    raise ValueError(
                        f"Promo image '{rel}' is {png_info.width}x{png_info.height} "
                        f"(expected {expected_size[0]}x{expected_size[1]})."
                    )
                verified_promos.add(rel)
                local_promo_cells += 1

    # Verify any remaining relative-path cells elsewhere in the CSV and enforce 0 unreferenced disk files.
    all_referenced_disk_files = {csv_path.name} | verified_screenshots | verified_promos
    prefix_slash = f"{path_prefix}/"
    for row in rows[1:]:
        if row[2] != "Relative path (or URL to file in Partner Center)":
            continue
        if row[0].startswith("DesktopScreenshot") or row[0] in promo_field_names:
            continue
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            cell = row[col_offset]
            if not cell or is_hosted_partner_center_url(cell):
                continue
            if "\\" in cell or not cell.startswith(prefix_slash):
                raise ValueError(f"Invalid relative path '{cell}' in {row[0]}[{loc}].")
            rel = cell[len(prefix_slash) :]
            if rel not in disk_files:
                raise FileNotFoundError(f"CSV path '{cell}' ({row[0]}[{loc}]) missing on disk.")
            expected_size = promo_expected_sizes.get(Path(rel).name)
            dims = read_png_dimensions(disk_files[rel])
            if expected_size is not None and dims != expected_size:
                raise ValueError(f"Asset '{rel}' has unexpected dimensions {dims}.")
            all_referenced_disk_files.add(rel)

    unreferenced = sorted(set(disk_files.keys()) - all_referenced_disk_files)
    if unreferenced:
        raise ValueError(
            f"Import folder '{output_dir}' contains {len(unreferenced)} unreferenced file(s): "
            + ", ".join(unreferenced[:10])
        )

    populated_rows = sum(1 for row in rows[1:] if any(row[3:]))
    total_bytes = sum(p.stat().st_size for p in disk_files.values())
    return {
        "total_rows": len(rows),
        "populated_rows": populated_rows,
        "trailing_empty_rows": loaded.trailing_empty_rows,
        "local_screenshots": len(verified_screenshots),
        "hosted_screenshot_cells": hosted_screenshot_cells,
        "local_screenshot_cells": local_screenshot_cells,
        "local_promos": len(verified_promos),
        "hosted_promo_cells": hosted_promo_cells,
        "local_promo_cells": local_promo_cells,
        "total_files": len(disk_files),
        "total_bytes": total_bytes,
    }


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    """Parse CLI arguments."""
    parser = argparse.ArgumentParser(
        description="Build and validate the Microsoft Partner Center Store listing import folder."
    )
    parser.add_argument(
        "--template-csv",
        type=Path,
        default=None,
        help="Partner Center exported CSV template (default: auto-discover single listingData-*.csv in --output-dir)",
    )
    parser.add_argument(
        "--screenshots-dir",
        type=Path,
        default=DEFAULT_SCREENSHOTS_DIR,
        help=f"Root directory containing localized showcase folders (default: {DEFAULT_SCREENSHOTS_DIR})",
    )
    parser.add_argument(
        "--promo-dir",
        type=Path,
        default=DEFAULT_PROMO_DIR,
        help=f"Directory containing Store promo artwork PNGs (default: {DEFAULT_PROMO_DIR})",
    )
    parser.add_argument(
        "--output-dir",
        type=Path,
        default=DEFAULT_OUTPUT_DIR,
        help=f"Destination Partner Center import folder (default: {DEFAULT_OUTPUT_DIR})",
    )
    parser.add_argument(
        "--listing-en",
        type=Path,
        default=DEFAULT_LISTING_EN,
        help=f"English listing Markdown source (default: {DEFAULT_LISTING_EN})",
    )
    parser.add_argument(
        "--listing-localized",
        type=Path,
        default=DEFAULT_LISTING_LOCALIZED,
        help=f"Localized listings Markdown source (default: {DEFAULT_LISTING_LOCALIZED})",
    )
    parser.add_argument(
        "--path-prefix",
        type=str,
        default="stavefall-store-import",
        help="Folder prefix used in CSV relative image paths (default: stavefall-store-import)",
    )
    parser.add_argument(
        "--screenshots-mode",
        choices=("new-only", "all"),
        default="new-only",
        help=(
            "new-only (default): preserve already-hosted Partner Center URLs & paired captions for "
            "existing screenshot slots and upload only empty/local slides; all: upload all 8 slides."
        ),
    )
    parser.add_argument(
        "--promo-mode",
        choices=("preserve-hosted", "all"),
        default="preserve-hosted",
        help=(
            "preserve-hosted (default): preserve already-hosted Partner Center URLs for promo art; "
            "all: re-upload all 6 promo PNGs."
        ),
    )
    parser.add_argument(
        "--strip-trailing-empty-rows",
        action="store_true",
        help=(
            "Strip trailing all-empty comma-only rows from the CSV (by default, preserves the "
            "template's native Partner Center row skeleton verbatim)."
        ),
    )
    parser.add_argument(
        "--validate-only",
        action="store_true",
        help="Validate docs, output CSV, and output folder assets without modifying files.",
    )
    parser.add_argument(
        "--check-docs",
        action="store_true",
        help="Parse and validate docs/STORE_LISTING*.md character limits only (no CSV or assets needed).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    """Entry point."""
    args = parse_args(argv)
    path_prefix = args.path_prefix.strip().strip("/\\")
    if not path_prefix:
        raise ValueError("--path-prefix must be non-empty.")

    listings, slides = load_all_listings(args.listing_en, args.listing_localized)
    summary_lines = validate_listing_limits(listings)
    print("Validated Store listing copy across all 8 locales:")
    for line in summary_lines:
        print(f"  {line}")

    if args.check_docs:
        print("Docs-only validation passed.")
        return 0

    output_dir: Path = args.output_dir
    template_csv = resolve_template_csv_path(args.template_csv, output_dir)
    output_csv = output_dir / template_csv.name
    expected_ends_with_crlf: bool | None = None

    if not args.validate_only:
        template = load_template_csv(template_csv)
        expected_ends_with_crlf = template.ends_with_crlf
        updated_rows, local_screenshots, local_promos = build_updated_rows(
            template.rows,
            listings,
            slides,
            path_prefix,
            screenshots_mode=args.screenshots_mode,
            promo_mode=args.promo_mode,
            strip_trailing_empty=args.strip_trailing_empty_rows,
        )

        expected_asset_rels: set[str] = set()

        # Copy required local promo assets only.
        if local_promos:
            promo_out_dir = output_dir / "promo"
            promo_out_dir.mkdir(parents=True, exist_ok=True)
            for _field, _fid, promo_file, _size in PROMO_SPECS:
                if promo_file not in local_promos:
                    continue
                src = args.promo_dir / promo_file
                if not src.is_file():
                    raise FileNotFoundError(f"Missing promo asset: '{src}'.")
                copy_file_if_distinct(src, promo_out_dir / promo_file)
                expected_asset_rels.add(f"promo/{promo_file}")

        # Convert and write required local screenshots as compact 24-bit RGB PNGs.
        for locale in LOCALE_COLUMNS:
            slide_names = local_screenshots[locale]
            if not slide_names:
                continue
            src_lang_dir = resolve_screenshot_source_dir(args.screenshots_dir, locale)
            dst_lang_dir = output_dir / "screenshots" / locale
            dst_lang_dir.mkdir(parents=True, exist_ok=True)
            for slide_name in slide_names:
                src_slide = src_lang_dir / slide_name
                if not src_slide.is_file():
                    raise FileNotFoundError(f"Missing showcase slide: '{src_slide}'.")
                write_optimized_rgb_screenshot(src_slide, dst_lang_dir / slide_name)
                expected_asset_rels.add(f"screenshots/{locale}/{slide_name}")

        write_partner_center_csv(output_csv, updated_rows, ends_with_crlf=template.ends_with_crlf)
        removed = clean_unreferenced_output_files(output_dir, output_csv, expected_asset_rels)
        print(f"Built Partner Center import folder: {output_dir} (removed {len(removed)} stale file(s))")

    stats = validate_output_folder(
        output_dir,
        output_csv,
        listings,
        slides,
        path_prefix,
        require_rgb_screenshots=True,
        expected_ends_with_crlf=expected_ends_with_crlf,
    )
    pillow_note = "Pillow + IHDR/CRC" if Image is not None else "IHDR/CRC (Pillow not installed)"
    print(
        f"Validation PASSED: {output_csv.name} — {stats['total_rows']} CSV rows "
        f"({stats['populated_rows']} populated, {stats['trailing_empty_rows']} native trailing blank), "
        f"{stats['local_screenshots']} local 24-bit RGB screenshots (+ {stats['hosted_screenshot_cells']} hosted URLs), "
        f"{stats['local_promos']} local promos (+ {stats['hosted_promo_cells']} hosted URLs), "
        f"{stats['total_files']} total files ({stats['total_bytes']:,} bytes / {stats['total_bytes'] / 1024 / 1024:.2f} MiB) "
        f"verified via {pillow_note}."
    )
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
