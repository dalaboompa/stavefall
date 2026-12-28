#!/usr/bin/env python3
"""Deterministic Microsoft Partner Center Store listing import folder builder & validator.

Reads canonical localized Store listing copy from docs/STORE_LISTING.md and
docs/STORE_LISTING_LOCALIZED.md, updates a Partner Center listingData-*.csv template
while preserving its exact UTF-8 BOM, CRLF record endings, LF multiline cell newlines,
12-column header, and 454-row ID skeleton, copies promotional artwork and localized
1920x1080 showcase screenshots into the import folder, and validates every Partner
Center character limit, CSV invariant, file reference, and PNG dimension.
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
from dataclasses import dataclass
from pathlib import Path

try:
    from PIL import Image  # type: ignore[import-not-found]
except ImportError:
    Image = None


REPO_ROOT = Path(__file__).resolve().parent.parent

DEFAULT_TEMPLATE_CSV = (
    REPO_ROOT
    / "artifacts"
    / "stavefall-store-import"
    / "listingData-9N5LGZGV27B6-1152921505702660937.csv"
)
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
EXPECTED_CSV_TOTAL_ROWS = 454
EXPECTED_FEATURE_COUNT = 19
EXPECTED_SEARCH_TERM_COUNT = 7
EXPECTED_SCREENSHOT_COUNT = 8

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


def read_png_dimensions(path: Path) -> tuple[int, int]:
    """Read and verify PNG dimensions via stdlib IHDR and Pillow (when installed)."""
    header = path.read_bytes()[:24]
    if len(header) < 24 or header[:8] != PNG_SIGNATURE or header[12:16] != b"IHDR":
        raise ValueError(f"Invalid PNG header in '{path}'.")
    width, height = struct.unpack(">II", header[16:24])

    if Image is not None:
        with Image.open(path) as img:
            img.verify()
        with Image.open(path) as img:
            if img.size != (width, height):
                raise ValueError(
                    f"Pillow size {img.size} disagrees with PNG IHDR {(width, height)} in '{path}'."
                )
    return width, height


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


def load_template_csv_rows(template_csv: Path) -> list[list[str]]:
    """Read and structurally validate a Partner Center template CSV."""
    if not template_csv.is_file():
        raise FileNotFoundError(f"Template CSV not found: '{template_csv}'.")

    raw_bytes = template_csv.read_bytes()
    if not raw_bytes.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"Template CSV '{template_csv}' is missing UTF-8 BOM (EF BB BF).")

    text = raw_bytes.decode("utf-8-sig")
    rows = list(csv.reader(io.StringIO(text, newline="")))
    if not rows:
        raise ValueError(f"Template CSV '{template_csv}' is empty.")
    if rows[0] != EXPECTED_HEADER:
        raise ValueError(
            f"Unexpected CSV header in '{template_csv}': {rows[0]} != {EXPECTED_HEADER}"
        )
    if len(rows) != EXPECTED_CSV_TOTAL_ROWS:
        raise ValueError(
            f"Expected {EXPECTED_CSV_TOTAL_ROWS} rows in '{template_csv}', found {len(rows)}."
        )
    for idx, row in enumerate(rows, start=1):
        if len(row) != len(EXPECTED_HEADER):
            raise ValueError(
                f"CSV row {idx} in '{template_csv}' has {len(row)} columns (expected {len(EXPECTED_HEADER)})."
            )
    return rows


def build_updated_rows(
    template_rows: list[list[str]],
    listings: dict[str, LocaleListing],
    slides: list[str],
    path_prefix: str,
) -> list[list[str]]:
    """Return a deep copy of template_rows populated with the parsed 1.2.0 listing data."""
    rows = [list(row) for row in template_rows]
    field_to_row: dict[str, list[str]] = {}
    for row in rows[1:]:
        if row[0]:
            field_to_row[row[0]] = row

    def set_row(field_name: str, expected_id: str, values_by_locale: dict[str, str]) -> None:
        if field_name not in field_to_row:
            raise ValueError(f"Template CSV is missing required field '{field_name}'.")
        row = field_to_row[field_name]
        if row[1] != expected_id:
            raise ValueError(
                f"Template CSV field '{field_name}' has ID '{row[1]}' (expected '{expected_id}')."
            )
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

    for idx, slide_name in enumerate(slides, start=1):
        set_row(
            f"DesktopScreenshot{idx}",
            str(99 + idx),
            {loc: f"{path_prefix}/screenshots/{loc}/{slide_name}" for loc in LOCALE_COLUMNS},
        )
        set_row(
            f"DesktopScreenshotCaption{idx}",
            str(149 + idx),
            {loc: listings[loc].screenshot_captions[idx - 1] for loc in LOCALE_COLUMNS},
        )

    for field_name, field_id, promo_file, _size in PROMO_SPECS:
        promo_rel = f"{path_prefix}/promo/{promo_file}"
        set_row(field_name, field_id, {loc: promo_rel for loc in LOCALE_COLUMNS})
    set_row("OverrideLogosForWin10", "603", {loc: "False" for loc in LOCALE_COLUMNS})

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

    return rows


def write_partner_center_csv(output_csv: Path, rows: list[list[str]]) -> None:
    """Atomically write Partner Center CSV with UTF-8 BOM, CRLF record endings, and LF inside cells."""
    buffer = io.StringIO(newline="")
    writer = csv.writer(buffer, lineterminator="\r\n", quoting=csv.QUOTE_MINIMAL)
    writer.writerows(rows)
    payload = b"\xef\xbb\xbf" + buffer.getvalue().encode("utf-8")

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


def validate_output_folder(
    output_dir: Path,
    csv_path: Path,
    listings: dict[str, LocaleListing],
    slides: list[str],
    path_prefix: str,
) -> dict[str, int]:
    """Strictly validate the generated Partner Center import folder, CSV binary format, and PNG assets."""
    if not csv_path.is_file():
        raise FileNotFoundError(f"Output CSV not found: '{csv_path}'.")

    raw = csv_path.read_bytes()
    if not raw.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"Output CSV '{csv_path}' is missing UTF-8 BOM.")

    crlf_count = raw.count(b"\r\n")
    bare_cr_count = raw.count(b"\r") - crlf_count
    if bare_cr_count != 0:
        raise ValueError(f"Output CSV '{csv_path}' contains {bare_cr_count} bare CR byte(s).")
    if crlf_count != EXPECTED_CSV_TOTAL_ROWS:
        raise ValueError(
            f"Output CSV '{csv_path}' has {crlf_count} CRLF record endings "
            f"(expected exact {EXPECTED_CSV_TOTAL_ROWS})."
        )

    rows = load_template_csv_rows(csv_path)
    field_to_row = {row[0]: row for row in rows[1:] if row[0]}

    # Confirm default column stays empty across all rows.
    for idx, row in enumerate(rows[1:], start=2):
        if row[3] != "":
            raise ValueError(f"CSV row {idx} ({row[0]}) has non-empty 'default' column.")

    # Verify exact text field parity and character limits.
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
            (f"Feature{idx}", str(699 + idx), lambda loc, i=idx - 1: listings[loc].features[i], CHAR_LIMITS["Feature"])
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
    for idx in range(1, EXPECTED_SCREENSHOT_COUNT + 1):
        expected_text_rows.append(
            (
                f"DesktopScreenshotCaption{idx}",
                str(149 + idx),
                lambda loc, i=idx - 1: listings[loc].screenshot_captions[i],
                CHAR_LIMITS["DesktopScreenshotCaption"],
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
                raise ValueError(f"Output CSV limit violation on {field_name}[{loc}] (len={len(val)}/{max_len}).")

    # Verify every populated relative image path exists on disk with exact PNG dimensions.
    promo_expected_sizes = {file_name: size for _, _, file_name, size in PROMO_SPECS}
    verified_screenshots: set[Path] = set()
    verified_promos: set[Path] = set()

    for row in rows[1:]:
        if row[2] != "Relative path (or URL to file in Partner Center)":
            continue
        for col_offset, loc in enumerate(LOCALE_COLUMNS, start=4):
            cell = row[col_offset]
            if not cell:
                continue
            if "\\" in cell:
                raise ValueError(f"CSV path '{cell}' ({row[0]}[{loc}]) must use forward slashes.")
            prefix_slash = f"{path_prefix}/"
            if not cell.startswith(prefix_slash):
                raise ValueError(
                    f"CSV path '{cell}' ({row[0]}[{loc}]) must start with '{prefix_slash}'."
                )
            rel = cell[len(prefix_slash):]
            asset_path = output_dir / Path(rel)
            if not asset_path.is_file():
                raise FileNotFoundError(
                    f"CSV path '{cell}' ({row[0]}[{loc}]) points to missing file '{asset_path}'."
                )

            dims = read_png_dimensions(asset_path)
            if rel.startswith("screenshots/"):
                if dims != SCREENSHOT_EXPECTED_SIZE:
                    raise ValueError(
                        f"Screenshot '{asset_path}' is {dims[0]}x{dims[1]} "
                        f"(expected {SCREENSHOT_EXPECTED_SIZE[0]}x{SCREENSHOT_EXPECTED_SIZE[1]})."
                    )
                verified_screenshots.add(asset_path.resolve())
            elif rel.startswith("promo/"):
                expected_size = promo_expected_sizes.get(asset_path.name)
                if expected_size is not None and dims != expected_size:
                    raise ValueError(
                        f"Promo image '{asset_path}' is {dims[0]}x{dims[1]} "
                        f"(expected {expected_size[0]}x{expected_size[1]})."
                    )
                verified_promos.add(asset_path.resolve())

    expected_screenshot_total = len(LOCALE_COLUMNS) * len(slides)
    if len(verified_screenshots) != expected_screenshot_total:
        raise ValueError(
            f"Expected {expected_screenshot_total} unique verified screenshots, found {len(verified_screenshots)}."
        )
    if len(verified_promos) != len(PROMO_SPECS):
        raise ValueError(
            f"Expected {len(PROMO_SPECS)} unique verified promo assets, found {len(verified_promos)}."
        )

    populated_rows = sum(1 for row in rows[1:] if any(row[3:]))
    return {
        "total_rows": len(rows),
        "populated_rows": populated_rows,
        "screenshots": len(verified_screenshots),
        "promos": len(verified_promos),
    }


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    """Parse CLI arguments."""
    parser = argparse.ArgumentParser(
        description="Build and validate the Microsoft Partner Center Store listing import folder."
    )
    parser.add_argument(
        "--template-csv",
        type=Path,
        default=DEFAULT_TEMPLATE_CSV,
        help=f"Partner Center CSV template (default: {DEFAULT_TEMPLATE_CSV})",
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
    output_csv = output_dir / args.template_csv.name

    if not args.validate_only:
        template_rows = load_template_csv_rows(args.template_csv)
        updated_rows = build_updated_rows(template_rows, listings, slides, path_prefix)

        # Copy all 6 promo assets.
        promo_out_dir = output_dir / "promo"
        promo_out_dir.mkdir(parents=True, exist_ok=True)
        for _field, _fid, promo_file, _size in PROMO_SPECS:
            src = args.promo_dir / promo_file
            if not src.is_file():
                raise FileNotFoundError(f"Missing promo asset: '{src}'.")
            copy_file_if_distinct(src, promo_out_dir / promo_file)

        # Copy all 8 locales x 8 showcase slides (64 PNGs).
        for locale in LOCALE_COLUMNS:
            src_lang_dir = resolve_screenshot_source_dir(args.screenshots_dir, locale)
            dst_lang_dir = output_dir / "screenshots" / locale
            dst_lang_dir.mkdir(parents=True, exist_ok=True)
            for slide_name in slides:
                src_slide = src_lang_dir / slide_name
                if not src_slide.is_file():
                    raise FileNotFoundError(f"Missing showcase slide: '{src_slide}'.")
                copy_file_if_distinct(src_slide, dst_lang_dir / slide_name)

        write_partner_center_csv(output_csv, updated_rows)
        print(f"Built Partner Center import folder: {output_dir}")

    stats = validate_output_folder(output_dir, output_csv, listings, slides, path_prefix)
    pillow_note = "Pillow + IHDR" if Image is not None else "IHDR (Pillow not installed)"
    print(
        f"Validation PASSED: {stats['total_rows']} CSV rows "
        f"({stats['populated_rows']} populated), "
        f"{stats['screenshots']} screenshots (1920x1080), "
        f"{stats['promos']} promo images verified via {pillow_note}."
    )
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
