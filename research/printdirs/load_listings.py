#!/usr/bin/env python3
"""Stream printdirs text reports into PostgreSQL.

Usage:
  PGPASSWORD=cam python3 research/printdirs/load_listings.py [report.txt ...]

With no arguments it loads the two current Desktop reports:
  ~/Desktop/directories.txt_old
  ~/Desktop/directories-COMMODORE.txt

Pass the full cached Commodore report explicitly when loading the full scan.

Connection defaults can be overridden with D64E_PG_DSN (default:
"host=/run/postgresql user=cam dbname=d64_listings") and PSQL.
"""

from __future__ import annotations

import csv
import os
import re
import subprocess
import sys
import tempfile
from collections import deque
from datetime import datetime
from pathlib import Path

REPORTS = [
    Path.home() / "Desktop" / "directories.txt_old",
    Path.home() / "Desktop" / "directories-COMMODORE.txt",
]

DSN = os.environ.get("D64E_PG_DSN", "host=/run/postgresql user=cam dbname=d64_listings")
PSQL = os.environ.get("PSQL", "psql")

CONTROL_RE = re.compile(r"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]")

FOLDER_RE = re.compile(r"^-- (?P<path>.*) --$")
HEADER_RE = re.compile(r'^0 "(?P<name>.*)"\s*(?P<id>.*)$')
FOOTER_RE = re.compile(r"^(?P<free>\d+) BLOCKS FREE\.$")
ENTRY_RE = re.compile(
    r'^(?P<blocks>\d+)\s+"(?P<name>.*)"\s*(?P<type>\*?[A-Za-z]{3}<?)\s+'
    r'(?P<tail>T\d+/S\d+.*?)?\s*$'
)
TS_RE = re.compile(r"T(?P<track>\d+)/S(?P<sector>\d+)")
ADDR_RE = re.compile(
    r"\$?(?P<hs>[0-9A-F]{4})-\$?(?P<he>[0-9A-F]{4})\s+"
    r"(?P<ds>\d+)-(?P<de>\d+)"
)

SUMMARY_PATTERNS = {
    "direct_images": re.compile(r"^direct disk images: (\d+)$"),
    "images_in_archives": re.compile(r"^disk images in archives: (\d+)$"),
    "skipped_images": re.compile(r"^skipped disk images: (\d+)$"),
    "failed_archives": re.compile(r"^failed archives: (\d+)$"),
    "directory_errors": re.compile(r"^directory errors: (\d+)$"),
    "archives_processed": re.compile(r"^archives processed: (\d+) \((\d+) nested\)$"),
    "direct_image_limit": re.compile(r"^direct image limit: (\d+)$"),
    "archive_limit": re.compile(r"^archive limit: (\d+) \((\d+) skipped by limit\)$"),
}

SCHEMA = """
CREATE TABLE IF NOT EXISTS listing_run (
    run_id              bigserial PRIMARY KEY,
    name                text NOT NULL UNIQUE,
    source_root         text NOT NULL,
    report_path         text NOT NULL,
    report_bytes        bigint NOT NULL,
    generated_at        timestamptz NOT NULL,
    max_archives        integer,
    max_direct_images   integer,
    direct_images       integer NOT NULL DEFAULT 0,
    images_in_archives  integer NOT NULL DEFAULT 0,
    archives_processed  integer NOT NULL DEFAULT 0,
    nested_archives     integer NOT NULL DEFAULT 0,
    skipped_images      integer NOT NULL DEFAULT 0,
    failed_archives     integer NOT NULL DEFAULT 0,
    archive_limit_skipped integer NOT NULL DEFAULT 0,
    directory_errors    integer NOT NULL DEFAULT 0
);
ALTER TABLE listing_run ADD COLUMN IF NOT EXISTS directory_errors integer NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS disk_listing (
    listing_id     bigserial PRIMARY KEY,
    run_id         bigint NOT NULL REFERENCES listing_run(run_id) ON DELETE CASCADE,
    display_path   text NOT NULL,
    source_folder  text NOT NULL,
    archive_chain  text NOT NULL DEFAULT '',
    image_path     text NOT NULL,
    disk_name      text NOT NULL,
    disk_id        text NOT NULL,
    blocks_free    integer NOT NULL,
    entry_count    integer NOT NULL DEFAULT 0,
    UNIQUE (run_id, display_path)
);

CREATE TABLE IF NOT EXISTS disk_entry (
    entry_id        bigserial PRIMARY KEY,
    listing_id      bigint NOT NULL REFERENCES disk_listing(listing_id) ON DELETE CASCADE,
    ordinal         integer NOT NULL,
    blocks          integer NOT NULL,
    file_name       text NOT NULL,
    file_type       text NOT NULL,
    is_scratched    boolean NOT NULL,
    is_closed       boolean NOT NULL,
    is_locked       boolean NOT NULL,
    start_track     integer,
    start_sector    integer,
    start_addr_hex  text,
    end_addr_hex    text,
    start_addr      integer,
    end_addr        integer,
    raw_line        text NOT NULL,
    UNIQUE (listing_id, ordinal)
);

CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE INDEX IF NOT EXISTS idx_disk_listing_run ON disk_listing(run_id);
CREATE INDEX IF NOT EXISTS idx_disk_listing_path ON disk_listing(display_path);
CREATE INDEX IF NOT EXISTS idx_disk_listing_archive_chain ON disk_listing(archive_chain);
CREATE INDEX IF NOT EXISTS idx_disk_entry_listing ON disk_entry(listing_id);
CREATE INDEX IF NOT EXISTS idx_disk_entry_name ON disk_entry(file_name);
CREATE INDEX IF NOT EXISTS idx_disk_entry_type ON disk_entry(file_type);
CREATE INDEX IF NOT EXISTS idx_disk_entry_file_name_trgm ON disk_entry USING gin (lower(file_name) gin_trgm_ops);
CREATE INDEX IF NOT EXISTS idx_disk_listing_disk_name_trgm ON disk_listing USING gin (lower(disk_name) gin_trgm_ops);
CREATE INDEX IF NOT EXISTS idx_disk_listing_display_path_trgm ON disk_listing USING gin (lower(display_path) gin_trgm_ops);

CREATE OR REPLACE VIEW v_disk_entries AS
SELECT r.name AS run_name,
       l.display_path,
       l.archive_chain,
       l.image_path,
       l.disk_name,
       l.disk_id,
       e.ordinal,
       e.blocks,
       e.file_name,
       e.file_type,
       e.is_scratched,
       e.is_closed,
       e.is_locked,
       e.start_track,
       e.start_sector,
       e.start_addr_hex,
       e.end_addr_hex,
       e.start_addr,
       e.end_addr,
       l.listing_id
FROM disk_entry e
JOIN disk_listing l ON l.listing_id = e.listing_id
JOIN listing_run r ON r.run_id = l.run_id;
"""


def sql_literal(value: str) -> str:
    return "'" + value.replace("'", "''") + "'"


def clean_text(value):
    # PostgreSQL text fields cannot contain NUL bytes; some damaged disk IDs do.
    return CONTROL_RE.sub("", value) if isinstance(value, str) else value


def clean_row(row: list) -> list:
    return [clean_text(value) for value in row]


def parse_entry(line: str) -> dict | None:
    m = ENTRY_RE.match(line)
    if not m:
        return None

    type_token = m.group("type")
    base_type = type_token.strip("*<").upper()
    tail = m.group("tail") or ""
    ts = TS_RE.search(tail)
    addr = ADDR_RE.search(tail)

    return {
        "blocks": int(m.group("blocks")),
        "file_name": m.group("name"),
        "file_type": base_type,
        "is_scratched": base_type == "DEL",
        "is_closed": not type_token.startswith("*"),
        "is_locked": type_token.endswith("<"),
        "start_track": int(ts.group("track")) if ts else None,
        "start_sector": int(ts.group("sector")) if ts else None,
        "start_addr_hex": addr.group("hs") if addr else None,
        "end_addr_hex": addr.group("he") if addr else None,
        "start_addr": int(addr.group("ds")) if addr else None,
        "end_addr": int(addr.group("de")) if addr else None,
        "raw_line": line,
    }


def split_display_path(display: str) -> tuple[str, str]:
    if "!/" in display:
        parts = display.split("!/")
        return "!/".join(parts[:-1]), parts[-1]
    return "", display


def new_run(report: Path) -> dict:
    return {
        "name": report.stem,
        "source_root": "",
        "report_path": str(report.resolve()),
        "report_bytes": report.stat().st_size,
        "generated_at": datetime.fromtimestamp(report.stat().st_mtime).isoformat(),
        "max_archives": None,
        "max_direct_images": None,
        "direct_images": 0,
        "images_in_archives": 0,
        "archives_processed": 0,
        "nested_archives": 0,
        "skipped_images": 0,
        "failed_archives": 0,
        "archive_limit_skipped": 0,
        "directory_errors": 0,
        "disks": 0,
        "entries": 0,
        "direct_disks": 0,
        "archive_disks": 0,
    }


def parse_report(report: Path, run_id: int, listing_writer, entry_writer,
                 next_listing_id: int) -> tuple[dict, int]:
    """Parse one report line-by-line, writing disk_listing/disk_entry CSV as it goes."""
    run = new_run(report)
    previous = deque(maxlen=2)
    current_folder = ""
    current_listing: dict | None = None

    with report.open("r", encoding="utf-8", errors="replace", newline="") as f:
        for raw in f:
            line = raw.rstrip("\r\n")

            if current_listing is not None:
                footer = FOOTER_RE.match(line)
                if footer:
                    current_listing["blocks_free"] = int(footer.group("free"))
                    listing_id = next_listing_id
                    next_listing_id += 1
                    run["disks"] += 1
                    run["entries"] += len(current_listing["entries"])
                    if current_listing["archive_chain"]:
                        run["archive_disks"] += 1
                    else:
                        run["direct_disks"] += 1

                    listing_writer.writerow(clean_row([
                        listing_id, run_id, current_listing["display_path"],
                        current_listing["source_folder"],
                        current_listing["archive_chain"],
                        current_listing["image_path"],
                        current_listing["disk_name"],
                        current_listing["disk_id"],
                        current_listing["blocks_free"],
                        len(current_listing["entries"]),
                    ]))
                    for ordinal, entry in enumerate(current_listing["entries"], start=1):
                        entry_writer.writerow(clean_row([
                            listing_id, ordinal, entry["blocks"], entry["file_name"],
                            entry["file_type"], entry["is_scratched"],
                            entry["is_closed"], entry["is_locked"],
                            entry["start_track"], entry["start_sector"],
                            entry["start_addr_hex"], entry["end_addr_hex"],
                            entry["start_addr"], entry["end_addr"], entry["raw_line"],
                        ]))
                    current_listing = None
                else:
                    entry = parse_entry(line)
                    if entry:
                        current_listing["entries"].append(entry)
                previous.append(line)
                continue

            folder_match = FOLDER_RE.match(line)
            if folder_match and "DIRECTORY EXPORT SUMMARY" not in line:
                current_folder = folder_match.group("path")
                previous.append(line)
                continue

            header_match = HEADER_RE.match(line)
            if header_match and len(previous) == 2:
                display = previous[0].strip().strip("-").strip()
                archive_chain, image_path = split_display_path(display)
                if not run["source_root"]:
                    run["source_root"] = current_folder

                current_listing = {
                    "display_path": display,
                    "source_folder": current_folder,
                    "archive_chain": archive_chain,
                    "image_path": image_path,
                    "disk_name": header_match.group("name"),
                    "disk_id": header_match.group("id").strip(),
                    "blocks_free": 0,
                    "entries": [],
                }
                previous.append(line)
                continue

            for key, pattern in SUMMARY_PATTERNS.items():
                summary = pattern.match(line)
                if not summary:
                    continue
                if key == "archives_processed":
                    run["archives_processed"] = int(summary.group(1))
                    run["nested_archives"] = int(summary.group(2))
                elif key == "archive_limit":
                    run["max_archives"] = int(summary.group(1))
                    run["archive_limit_skipped"] = int(summary.group(2))
                else:
                    run[key] = int(summary.group(1))
                break

            previous.append(line)

    # An unterminated final block is still worth keeping.
    if current_listing is not None:
        listing_id = next_listing_id
        next_listing_id += 1
        run["disks"] += 1
        run["entries"] += len(current_listing["entries"])
        if current_listing["archive_chain"]:
            run["archive_disks"] += 1
        else:
            run["direct_disks"] += 1
        listing_writer.writerow(clean_row([
            listing_id, run_id, current_listing["display_path"],
            current_listing["source_folder"], current_listing["archive_chain"],
            current_listing["image_path"], current_listing["disk_name"],
            current_listing["disk_id"], current_listing["blocks_free"],
            len(current_listing["entries"]),
        ]))
        for ordinal, entry in enumerate(current_listing["entries"], start=1):
            entry_writer.writerow(clean_row([
                listing_id, ordinal, entry["blocks"], entry["file_name"],
                entry["file_type"], entry["is_scratched"], entry["is_closed"],
                entry["is_locked"], entry["start_track"], entry["start_sector"],
                entry["start_addr_hex"], entry["end_addr_hex"], entry["start_addr"],
                entry["end_addr"], entry["raw_line"],
            ]))

    # Older/truncated reports may not have the summary block. Derive the image split from rows.
    if run["disks"] and not run["direct_images"] and not run["images_in_archives"]:
        run["direct_images"] = run["direct_disks"]
        run["images_in_archives"] = run["archive_disks"]

    return run, next_listing_id


def main() -> int:
    reports = [Path(p).expanduser().resolve() for p in (sys.argv[1:] or REPORTS)]
    missing = [p for p in reports if not p.is_file()]
    if missing:
        print("missing report(s): " + ", ".join(str(p) for p in missing), file=sys.stderr)
        return 2

    with tempfile.TemporaryDirectory(prefix="d64e-pg-", dir="/home/pat/.cache") as tmp:
        tmpdir = Path(tmp)
        run_csv = tmpdir / "listing_run.csv"
        listing_csv = tmpdir / "disk_listing.csv"
        entry_csv = tmpdir / "disk_entry.csv"

        with (listing_csv.open("w", newline="", encoding="utf-8") as lf,
              entry_csv.open("w", newline="", encoding="utf-8") as ef):
            listing_writer = csv.writer(lf)
            entry_writer = csv.writer(ef)
            listing_writer.writerow([
                "listing_id", "run_id", "display_path", "source_folder",
                "archive_chain", "image_path", "disk_name", "disk_id",
                "blocks_free", "entry_count",
            ])
            entry_writer.writerow([
                "listing_id", "ordinal", "blocks", "file_name", "file_type",
                "is_scratched", "is_closed", "is_locked", "start_track",
                "start_sector", "start_addr_hex", "end_addr_hex", "start_addr",
                "end_addr", "raw_line",
            ])

            runs = []
            next_listing_id = 1
            for run_id, report in enumerate(reports, start=1):
                run, next_listing_id = parse_report(
                    report, run_id, listing_writer, entry_writer, next_listing_id)
                runs.append(run)

        with run_csv.open("w", newline="", encoding="utf-8") as rf:
            run_writer = csv.writer(rf)
            run_writer.writerow([
                "run_id", "name", "source_root", "report_path", "report_bytes",
                "generated_at", "max_archives", "max_direct_images",
                "direct_images", "images_in_archives", "archives_processed",
                "nested_archives", "skipped_images", "failed_archives",
                "archive_limit_skipped", "directory_errors",
            ])
            for run_id, run in enumerate(runs, start=1):
                run_writer.writerow(clean_row([
                    run_id, run["name"], run["source_root"], run["report_path"],
                    run["report_bytes"], run["generated_at"], run["max_archives"],
                    run["max_direct_images"], run["direct_images"],
                    run["images_in_archives"], run["archives_processed"],
                    run["nested_archives"], run["skipped_images"],
                    run["failed_archives"], run["archive_limit_skipped"],
                    run["directory_errors"],
                ]))

        sql_file = tmpdir / "load.sql"
        sql_parts = [
            SCHEMA,
            "TRUNCATE listing_run CASCADE;",
            f"\\copy listing_run (run_id, name, source_root, report_path, report_bytes, generated_at, "
            f"max_archives, max_direct_images, direct_images, images_in_archives, archives_processed, "
            f"nested_archives, skipped_images, failed_archives, archive_limit_skipped, "
            f"directory_errors) "
            f"FROM {sql_literal(str(run_csv))} WITH (FORMAT csv, HEADER true)",
            f"\\copy disk_listing (listing_id, run_id, display_path, source_folder, archive_chain, "
            f"image_path, disk_name, disk_id, blocks_free, entry_count) "
            f"FROM {sql_literal(str(listing_csv))} WITH (FORMAT csv, HEADER true, "
            f"FORCE_NOT_NULL (archive_chain, disk_id))",
            f"\\copy disk_entry (listing_id, ordinal, blocks, file_name, file_type, is_scratched, "
            f"is_closed, is_locked, start_track, start_sector, start_addr_hex, end_addr_hex, "
            f"start_addr, end_addr, raw_line) "
            f"FROM {sql_literal(str(entry_csv))} WITH (FORMAT csv, HEADER true)",
            "SELECT setval(pg_get_serial_sequence('listing_run','run_id'), "
            "(SELECT COALESCE(MAX(run_id),1) FROM listing_run));",
            "SELECT setval(pg_get_serial_sequence('disk_listing','listing_id'), "
            "(SELECT COALESCE(MAX(listing_id),1) FROM disk_listing));",
            "SELECT setval(pg_get_serial_sequence('disk_entry','entry_id'), "
            "(SELECT COALESCE(MAX(entry_id),1) FROM disk_entry));",
        ]
        sql_file.write_text("\n".join(sql_parts) + "\n", encoding="utf-8")

        subprocess.run([PSQL, "-X", "-v", "ON_ERROR_STOP=1", "-d", DSN, "-f", str(sql_file)], check=True)

    print(f"loaded {len(runs)} report(s)")
    for run in runs:
        print(f"  {run['name']}: {run['disks']} disks, {run['entries']} entries")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
