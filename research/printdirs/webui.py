#!/usr/bin/env python3
"""Read-only web UI for the d64_listings PostgreSQL database.

Usage:
  python3 research/printdirs/webui.py
  HOST=0.0.0.0 PORT=8765 python3 research/printdirs/webui.py

Connection settings:
  D64E_PG_DSN       libpq connection string (default connects as cam/cam)
  PSQL              psql executable (default: psql)
  VICE_C64          C64 emulator executable (default: x64sc)
  VICE_C128         C128 emulator executable (default: x128)
  VICE_EXTRA_ARGS   extra emulator arguments, shell-split
  HOST / PORT       bind address and port (default 127.0.0.1:8765)

Database queries are SELECT/COPY TO STDOUT only; filters are passed to psql as
variables, never interpolated into SQL text. Saved searches are kept in a small
local JSON file, and VICE launch extraction uses a temporary cache directory.
"""

from __future__ import annotations

import csv
import gzip
import html
import io
import json
import os
import re
import shlex
import shutil
import subprocess
import tarfile
import threading
import time
import uuid
import zipfile
from datetime import datetime
from pathlib import Path, PurePosixPath
from urllib.parse import parse_qs, urlencode

from fastapi import FastAPI, Request
from fastapi.responses import HTMLResponse, JSONResponse, RedirectResponse, Response

DSN = os.environ.get(
    "D64E_PG_DSN",
    "host=/run/postgresql user=cam password=cam dbname=d64_listings",
)
PSQL = os.environ.get("PSQL", "psql")

DATA_DIR = Path(__file__).with_name(".webui-data")
SAVED_SEARCHES_FILE = DATA_DIR / "saved_searches.json"
LAUNCH_TEMP_ROOT = Path(
    os.environ.get("D64E_LAUNCH_TEMP", str(Path.home() / ".cache" / "d64-listings" / "launch"))
)
VICE_C64 = os.environ.get("VICE_C64", "x64sc")
VICE_C128 = os.environ.get("VICE_C128", "x128")
VICE_EXTRA_ARGS = shlex.split(os.environ.get("VICE_EXTRA_ARGS", ""))
C128_IMAGE_EXTS = {".d81", ".d80", ".d82", ".dnp"}
CHART_CACHE: dict[str, object] = {"at": 0.0, "mix": [], "sources": []}
CHART_TTL_SECONDS = 300

app = FastAPI(title="D64 directory listing explorer", docs_url=None, redoc_url=None)

ENTRY_SORTS = {
    "run_name", "display_path", "ordinal", "file_name", "file_type",
    "blocks", "start_addr", "end_addr", "start_track", "start_sector",
}
DISK_SORTS = {
    "run_name", "display_path", "disk_name", "disk_id", "entry_count", "blocks_free",
}

ENTRY_FILTER_KEYS = [
    "run_name", "file_name", "disk_name", "display_path", "file_type",
    "start_addr_min", "start_addr_max", "end_addr_min", "end_addr_max",
    "has_address", "has_ts", "scratched", "closed", "locked",
]
DISK_FILTER_KEYS = [
    "run_name", "disk_name", "display_path", "archive_chain",
    "min_entries", "max_entries", "in_archives",
]

ENTRY_COLUMNS = [
    "run_name", "display_path", "ordinal", "blocks", "file_name", "file_type",
    "is_scratched", "is_closed", "is_locked", "start_track", "start_sector",
    "start_addr_hex", "end_addr_hex", "start_addr", "end_addr", "listing_id",
]

DISK_COLUMNS = [
    "listing_id", "run_name", "display_path", "source_folder", "archive_chain",
    "image_path", "disk_name", "disk_id", "blocks_free", "entry_count",
]

STYLE = """
<style>
  :root { color-scheme: dark; --bg:#12161c; --panel:#1b222c; --line:#354153;
          --text:#e8edf5; --muted:#a7b4c6; --accent:#66d9ef; --warn:#ffb86c; }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--text);
         font:14px/1.45 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace; }
  header { padding:14px 20px; background:#0d1117; border-bottom:1px solid var(--line); }
  header a { color:var(--accent); text-decoration:none; margin-right:18px; }
  header a:hover { text-decoration:underline; }
  main { padding:20px; max-width:1500px; margin:auto; }
  h1 { font-size:22px; margin:0 0 14px; }
  h2 { font-size:17px; margin:22px 0 10px; }
  .panel { background:var(--panel); border:1px solid var(--line); border-radius:8px;
           padding:14px; margin-bottom:18px; }
  form { display:flex; flex-wrap:wrap; gap:10px; align-items:flex-end; }
  label { display:flex; flex-direction:column; gap:4px; color:var(--muted); font-size:12px; }
  input,select { background:#0f141b; color:var(--text); border:1px solid var(--line);
                 border-radius:5px; padding:7px 9px; min-width:130px; font:inherit; }
  input:focus,select:focus { outline:1px solid var(--accent); }
  button { background:var(--accent); color:#06202a; border:0; border-radius:5px;
           padding:8px 14px; font:inherit; font-weight:700; cursor:pointer; }
  button:hover { filter:brightness(1.1); }
  table { border-collapse:collapse; width:100%; background:var(--panel); }
  th,td { border:1px solid var(--line); padding:6px 8px; text-align:left;
          vertical-align:top; white-space:nowrap; }
  th { background:#0f141b; color:var(--muted); position:sticky; top:0; }
  tr:nth-child(even) td { background:#1a2029; }
  td.wrap { white-space:normal; min-width:260px; }
  .muted { color:var(--muted); }
  .warn { color:var(--warn); }
  .pager { display:flex; gap:10px; align-items:center; margin:14px 0; flex-wrap:wrap; }
  .pager a { color:var(--accent); text-decoration:none; border:1px solid var(--line);
             padding:5px 10px; border-radius:5px; }
  .pager a:hover { background:#24303e; }
  .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(210px,1fr)); gap:12px; }
  .card { background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:14px; }
  .card b { display:block; font-size:20px; color:var(--accent); margin-top:4px; }
  code { background:#0d1117; padding:1px 4px; border-radius:3px; }
  .bar-row { display:grid; grid-template-columns:220px 1fr 90px; gap:10px; align-items:center;
             margin:5px 0; }
  .bar-label { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; color:var(--muted); }
  .bar-track { background:#0d1117; border:1px solid var(--line); border-radius:4px;
               height:17px; display:flex; overflow:hidden; }
  .bar-fill { background:var(--accent); height:100%; }
  .bar-value { text-align:right; }
  .legend { display:flex; gap:14px; flex-wrap:wrap; margin:8px 0 16px; color:var(--muted); }
  .swatch { display:inline-block; width:11px; height:11px; border-radius:2px; margin-right:5px; }
  .saved-save { border-top:1px solid var(--line); margin-top:12px; padding-top:12px; }
  .danger { color:#ff7b72; }
</style>
<script>
document.addEventListener('DOMContentLoaded', () => {
  document.querySelectorAll('input[data-ac]').forEach(inp => {
    let timer = null;
    const list = document.getElementById(inp.getAttribute('list'));
    if (!list) return;
    inp.addEventListener('input', () => {
      if (timer) clearTimeout(timer);
      timer = setTimeout(async () => {
        const q = inp.value.trim();
        if (q.length < 2) { list.replaceChildren(); return; }
        try {
          const url = inp.dataset.ac + '?q=' + encodeURIComponent(q) + '&limit=12';
          const response = await fetch(url);
          const data = await response.json();
          list.replaceChildren(...(data.values || []).map(value => {
            const option = document.createElement('option');
            option.value = value;
            return option;
          }));
        } catch (e) { list.replaceChildren(); }
      }, 180);
    });
  });
});
</script>
"""


def esc(value: object) -> str:
    return html.escape("" if value is None else str(value), quote=True)


def is_true(value: object) -> bool:
    # PostgreSQL COPY CSV writes booleans as t/f, not true/false.
    return str(value).lower() in {"t", "true", "1"}


def run_query(sql: str, params: dict[str, object] | None = None) -> list[dict[str, str]]:
    cmd = [PSQL, "-X", "-q", "-v", "ON_ERROR_STOP=1", "-d", DSN]
    for key, value in (params or {}).items():
        cmd.extend(["-v", f"{key}={'' if value is None else value}"])
    result = subprocess.run(
        cmd, input=sql, text=True, capture_output=True, check=False, timeout=120
    )
    if result.returncode != 0:
        detail = result.stderr.strip()[-600:]
        raise RuntimeError(f"psql failed: {detail}")
    return list(csv.DictReader(io.StringIO(result.stdout)))


def scalar(query: str, params: dict[str, object] | None = None) -> int:
    rows = run_query(query, params or {})
    if not rows:
        return 0
    return int(rows[0].get("n") or 0)


def normalize(params: dict[str, str], keys: list[str]) -> dict[str, str]:
    return {key: str(params.get(key, "") or "").strip() for key in keys}


def entry_where(f: dict[str, str]) -> str:
    parts: list[str] = []
    if f["run_name"]:
        parts.append("run_name = :'run_name'")
    if f["file_name"]:
        parts.append("file_name ILIKE '%' || :'file_name' || '%'")
    if f["disk_name"]:
        parts.append("disk_name ILIKE '%' || :'disk_name' || '%'")
    if f["display_path"]:
        parts.append("display_path ILIKE '%' || :'display_path' || '%'")
    if f["file_type"]:
        parts.append("upper(file_type) = upper(:'file_type')")
    if f["start_addr_min"]:
        parts.append("start_addr >= :start_addr_min::int")
    if f["start_addr_max"]:
        parts.append("start_addr <= :start_addr_max::int")
    if f["end_addr_min"]:
        parts.append("end_addr >= :end_addr_min::int")
    if f["end_addr_max"]:
        parts.append("end_addr <= :end_addr_max::int")
    if f["has_address"]:
        parts.append("(start_addr IS NOT NULL) = :has_address::boolean")
    if f["has_ts"]:
        parts.append("(start_track IS NOT NULL) = :has_ts::boolean")
    if f["scratched"]:
        parts.append("is_scratched = :scratched::boolean")
    if f["closed"]:
        parts.append("is_closed = :closed::boolean")
    if f["locked"]:
        parts.append("is_locked = :locked::boolean")
    return " AND ".join(parts) if parts else "TRUE"


def disk_where(f: dict[str, str]) -> str:
    parts: list[str] = []
    if f["run_name"]:
        parts.append("r.name = :'run_name'")
    if f["disk_name"]:
        parts.append("l.disk_name ILIKE '%' || :'disk_name' || '%'")
    if f["display_path"]:
        parts.append("l.display_path ILIKE '%' || :'display_path' || '%'")
    if f["archive_chain"]:
        parts.append("l.archive_chain ILIKE '%' || :'archive_chain' || '%'")
    if f["min_entries"]:
        parts.append("l.entry_count >= :min_entries::int")
    if f["max_entries"]:
        parts.append("l.entry_count <= :max_entries::int")
    if f["in_archives"]:
        parts.append("(l.archive_chain <> '') = :in_archives::boolean")
    return " AND ".join(parts) if parts else "TRUE"


def sort_clause(value: str, allowed: set[str], default: str, direction: str = "") -> str:
    column = value if value in allowed else default
    direction = "DESC" if direction.lower() == "desc" else "ASC"
    return f"{column} {direction}"


def fetch_entries(f: dict[str, str], sort: str, direction: str,
                  limit: int, offset: int) -> list[dict[str, str]]:
    where = entry_where(f)
    order = sort_clause(sort, ENTRY_SORTS, "run_name", direction)
    sql = f"""
COPY (
  SELECT {', '.join(ENTRY_COLUMNS)}
  FROM v_disk_entries
  WHERE {where}
  ORDER BY {order}, display_path, ordinal
  LIMIT :limit::int OFFSET :offset::int
) TO STDOUT WITH CSV HEADER
"""
    return run_query(sql, {**f, "limit": limit, "offset": offset})


def count_entries(f: dict[str, str]) -> int:
    sql = f"""
COPY (
  SELECT count(*) AS n FROM v_disk_entries WHERE {entry_where(f)}
) TO STDOUT WITH CSV HEADER
"""
    return scalar(sql, f)


def fetch_disks(f: dict[str, str], sort: str, direction: str,
                limit: int, offset: int) -> list[dict[str, str]]:
    where = disk_where(f)
    order = sort_clause(sort, DISK_SORTS, "run_name", direction)
    sql = f"""
COPY (
  SELECT l.listing_id, r.name AS run_name, l.display_path, l.source_folder,
         l.archive_chain, l.image_path, l.disk_name, l.disk_id,
         l.blocks_free, l.entry_count
  FROM disk_listing l JOIN listing_run r USING (run_id)
  WHERE {where}
  ORDER BY {order}, l.display_path
  LIMIT :limit::int OFFSET :offset::int
) TO STDOUT WITH CSV HEADER
"""
    return run_query(sql, {**f, "limit": limit, "offset": offset})


def count_disks(f: dict[str, str]) -> int:
    sql = f"""
COPY (
  SELECT count(*) AS n
  FROM disk_listing l JOIN listing_run r USING (run_id)
  WHERE {disk_where(f)}
) TO STDOUT WITH CSV HEADER
"""
    return scalar(sql, f)


def stats() -> list[dict[str, str]]:
    return run_query("""
COPY (
  SELECT name, direct_images, images_in_archives, archives_processed,
         nested_archives, skipped_images, failed_archives, directory_errors
  FROM listing_run ORDER BY run_id
) TO STDOUT WITH CSV HEADER
""")


def totals() -> dict[str, str]:
    rows = run_query("""
COPY (
  SELECT (SELECT count(*) FROM disk_listing) AS disks,
         (SELECT count(*) FROM disk_entry) AS entries,
         (SELECT count(*) FROM disk_listing WHERE archive_chain <> '') AS archive_disks,
         (SELECT count(*) FROM listing_run) AS runs
) TO STDOUT WITH CSV HEADER
""")
    return rows[0] if rows else {"disks": "0", "entries": "0", "archive_disks": "0", "runs": "0"}


def page(title: str, body: str) -> HTMLResponse:
    nav = (
        '<header><a href="/">Dashboard</a><a href="/entries">File search</a>'
        '<a href="/disks">Disk browser</a><a href="/charts">Charts</a>'
        '<a href="/saved-searches">Saved searches</a>'
        '<a href="/api/stats">JSON stats</a></header>'
    )
    return HTMLResponse(f"<!doctype html><html><head><meta charset='utf-8'>"
                        f"<title>{esc(title)}</title>{STYLE}</head><body>{nav}"
                        f"<main>{body}</main></body></html>")


def hidden_inputs(params: dict[str, str], exclude: set[str] | None = None) -> str:
    exclude = exclude or set()
    return "".join(
        f"<input type='hidden' name='{esc(k)}' value='{esc(v)}'>"
        for k, v in params.items() if k not in exclude and v != ""
    )


def load_saved_searches() -> list[dict]:
    if not SAVED_SEARCHES_FILE.exists():
        return []
    try:
        data = json.loads(SAVED_SEARCHES_FILE.read_text(encoding="utf-8"))
        return data if isinstance(data, list) else []
    except (OSError, json.JSONDecodeError):
        return []


def write_saved_searches(items: list[dict]) -> None:
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    tmp = SAVED_SEARCHES_FILE.with_suffix(".tmp")
    tmp.write_text(json.dumps(items, indent=2), encoding="utf-8")
    tmp.replace(SAVED_SEARCHES_FILE)


def saved_search_url(item: dict) -> str:
    path = "/entries" if item.get("kind") == "entries" else "/disks"
    params = dict(item.get("filters", {}))
    for key in ("sort", "dir", "page_size"):
        if item.get(key):
            params[key] = str(item[key])
    return path + "?" + urlencode(params)


def save_search_form(kind: str, filters: dict[str, str], sort: str,
                     direction: str, page_size: int) -> str:
    extras = {"sort": sort, "dir": direction, "page_size": str(page_size)}
    return (
        "<div class='panel saved-save'><form action='/saved-searches' method='post'>"
        f"<input type='hidden' name='kind' value='{esc(kind)}'>"
        + hidden_inputs(filters)
        + hidden_inputs(extras)
        + text_input("name", "Save current search as", "", 220)
        + "<button type='submit'>Save search</button>"
        "<a href='/saved-searches'>Saved searches</a></form></div>"
    )


CHART_COLORS = ["#66d9ef", "#a6e22e", "#f92672", "#fd971f", "#ae81ff",
                "#e6db74", "#75715e", "#ffb86c"]


def bar_rows(data: list[tuple[str, int]], color: str = "#66d9ef") -> str:
    if not data:
        return "<p class='muted'>No data.</p>"
    maximum = max(count for _, count in data) or 1
    total = sum(count for _, count in data) or 1
    rows = []
    for label, count in data:
        width = count * 100.0 / maximum
        rows.append(
            f"<div class='bar-row'><div class='bar-label' title='{esc(label)}'>{esc(label)}</div>"
            f"<div class='bar-track'><div class='bar-fill' style='width:{width:.2f}%;"
            f"background:{color}'></div></div>"
            f"<div class='bar-value'>{count:,}</div></div>"
            f"<div class='bar-row'><div></div><div class='muted'>{count * 100.0 / total:.1f}%</div><div></div></div>"
        )
    return "".join(rows)


def stacked_rows(groups: list[tuple[str, dict[str, int]]],
                 keys: list[str]) -> str:
    if not groups or not keys:
        return "<p class='muted'>No data.</p>"
    legend = "".join(
        f"<span><i class='swatch' style='background:{CHART_COLORS[i % len(CHART_COLORS)]}'></i>"
        f"{esc(key)}</span>"
        for i, key in enumerate(keys)
    )
    rows = []
    for label, values in groups:
        total = sum(values.get(key, 0) for key in keys) or 1
        segments = []
        for i, key in enumerate(keys):
            count = values.get(key, 0)
            if not count:
                continue
            width = count * 100.0 / total
            segments.append(
                f"<div class='bar-fill' style='width:{width:.2f}%;"
                f"background:{CHART_COLORS[i % len(CHART_COLORS)]}' "
                f"title='{esc(key)}: {count:,}'></div>"
            )
        rows.append(
            f"<div class='bar-row'><div class='bar-label' title='{esc(label)}'>{esc(label)}</div>"
            f"<div class='bar-track'>{''.join(segments)}</div>"
            f"<div class='bar-value'>{total:,}</div></div>"
        )
    return f"<div class='legend'>{legend}</div>" + "".join(rows)


def chart_data() -> tuple[list[dict[str, str]], list[dict[str, str]]]:
    now = time.time()
    if (float(CHART_CACHE["at"]) + CHART_TTL_SECONDS > now
            and CHART_CACHE["mix"] and CHART_CACHE["sources"]):
        return CHART_CACHE["mix"], CHART_CACHE["sources"]  # type: ignore[return-value]

    mix = run_query("""
COPY (
  SELECT r.name AS run_name, e.file_type, count(*)::bigint AS n
  FROM disk_entry e
  JOIN disk_listing l ON l.listing_id = e.listing_id
  JOIN listing_run r ON r.run_id = l.run_id
  GROUP BY r.run_id, r.name, e.file_type
  ORDER BY r.run_id, n DESC
) TO STDOUT WITH CSV HEADER
""")
    sources = run_query("""
COPY (
  SELECT r.name AS run_name,
         CASE WHEN l.archive_chain = '' THEN 'direct' ELSE 'archive' END AS source,
         count(*)::bigint AS n
  FROM disk_listing l
  JOIN listing_run r ON r.run_id = l.run_id
  GROUP BY r.run_id, r.name, source
  ORDER BY r.run_id, source
) TO STDOUT WITH CSV HEADER
""")
    CHART_CACHE.update({"at": now, "mix": mix, "sources": sources})
    return mix, sources


LAUNCH_LOCKS: dict[str, threading.Lock] = {}
LAUNCH_LOCK_GUARD = threading.Lock()
LAUNCH_LOG = DATA_DIR / "launches.log"


def launch_lock(listing_id: str) -> threading.Lock:
    with LAUNCH_LOCK_GUARD:
        return LAUNCH_LOCKS.setdefault(listing_id, threading.Lock())


def safe_rel(value: object, label: str) -> PurePosixPath:
    text = str(value or "").strip().replace("\\", "/")
    if not text or re.match(r"^[A-Za-z]:", text):
        raise ValueError(f"invalid {label}")
    parts = PurePosixPath(text).parts
    if any(part in {"", ".", ".."} for part in parts):
        raise ValueError(f"invalid {label}")
    return PurePosixPath(*parts)


def bounded_path(base: Path, rel: PurePosixPath) -> Path:
    root = base.resolve()
    candidate = base.joinpath(*rel.parts).resolve()
    if candidate != root and root not in candidate.parents:
        raise ValueError("path escapes its base directory")
    return candidate


def run_external(argv: list[str], cwd: Path | None = None, timeout: int = 900) -> None:
    try:
        result = subprocess.run(
            argv, cwd=str(cwd) if cwd else None, text=True,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout,
        )
    except FileNotFoundError:
        raise RuntimeError(f"{argv[0]} is not installed")
    if result.returncode != 0:
        detail = (result.stderr or result.stdout).strip()[-600:]
        raise RuntimeError(f"{argv[0]} failed: {detail}")


def is_plain_gzip(path: Path) -> bool:
    name = path.name.lower()
    return name.endswith(".gz") and not name.endswith((".tar.gz", ".tgz"))


def extract_tar_bytes(data: bytes, out_dir: Path) -> None:
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:*") as archive:
        for member in archive.getmembers():
            rel = safe_rel(member.name, "archive entry")
            target = bounded_path(out_dir, rel)
            if member.isdir():
                target.mkdir(parents=True, exist_ok=True)
            elif member.isfile():
                source = archive.extractfile(member)
                if source is None:
                    continue
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(source.read())


def extract_archive_member(archive: Path, member: PurePosixPath, out_dir: Path,
                           final_name: str | None = None) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    member_text = str(member)

    if is_plain_gzip(archive):
        with gzip.open(archive, "rb") as handle:
            data = handle.read()
        if len(data) >= 262 and data[257:262] == b"ustar":
            extract_tar_bytes(data, out_dir)
        else:
            name = PurePosixPath(final_name or archive.stem).name
            (out_dir / name).write_bytes(data)
        return

    try:
        run_external(["7z", "x", "-y", f"-o{out_dir}", str(archive), "--", member_text])
        return
    except RuntimeError as primary_error:
        suffix = archive.suffix.lower()
        try:
            if suffix == ".zip":
                with zipfile.ZipFile(archive) as handle:
                    names = [n for n in handle.namelist()
                             if str(safe_rel(n, "archive entry")) == member_text]
                    if not names:
                        raise RuntimeError(f"member not found: {member_text}")
                    target = bounded_path(out_dir, safe_rel(names[0], "archive entry"))
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(handle.read(names[0]))
            elif suffix in {".tar", ".tgz"} or archive.name.lower().endswith(".tar.gz"):
                with tarfile.open(archive, mode="r:*") as handle:
                    names = [m.name for m in handle.getmembers()
                             if str(safe_rel(m.name, "archive entry")) == member_text]
                    if not names:
                        raise RuntimeError(f"member not found: {member_text}")
                    source = handle.extractfile(names[0])
                    if source is None:
                        raise RuntimeError(f"member is not a file: {member_text}")
                    target = bounded_path(out_dir, safe_rel(names[0], "archive entry"))
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(source.read())
            elif suffix in {".lha", ".lzh"} and shutil.which("lha"):
                run_external(["lha", "x", str(archive), member_text], cwd=out_dir)
            elif suffix == ".arj" and shutil.which("arj"):
                run_external(["arj", "x", "-y", str(archive), member_text], cwd=out_dir)
            else:
                raise primary_error
        except RuntimeError as fallback_error:
            raise RuntimeError(f"{primary_error}; fallback: {fallback_error}")


def find_image(base: Path, image_path: str) -> Path:
    rel = safe_rel(image_path, "image path")
    direct = bounded_path(base, rel)
    if direct.is_file():
        return direct
    name = rel.name
    matches = sorted(path for path in base.rglob(name) if path.is_file())
    if not matches:
        lowered = name.lower()
        matches = sorted(path for path in base.rglob("*")
                         if path.is_file() and path.name.lower() == lowered)
    if not matches:
        raise RuntimeError(f"extracted image not found: {image_path}")
    return matches[0]


def disk_fingerprint(row: dict[str, str]) -> dict[str, str]:
    return {
        "listing_id": row["listing_id"],
        "source_folder": row["source_folder"],
        "archive_chain": row["archive_chain"],
        "image_path": row["image_path"],
    }


def prepare_launch_image(row: dict[str, str]) -> Path:
    listing_id = row["listing_id"]
    root = LAUNCH_TEMP_ROOT / listing_id
    ext = PurePosixPath(row["image_path"]).suffix.lower() or ".d64"
    image_name = "disk" + ext
    disk_path = root / image_name
    manifest = root / "manifest.json"
    fingerprint = disk_fingerprint(row)
    keep = {image_name, "manifest.json"}

    with launch_lock(listing_id):
        try:
            cached = json.loads(manifest.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            cached = None
        if cached == fingerprint and disk_path.is_file():
            return disk_path

        if root.exists():
            shutil.rmtree(root)
        root.mkdir(parents=True, exist_ok=True)

        temp_path = root / (image_name + ".tmp")
        try:
            if not row["archive_chain"]:
                source = bounded_path(Path(row["source_folder"]),
                                      safe_rel(row["image_path"], "image path"))
            else:
                current = Path(row["source_folder"])
                segments = row["archive_chain"].split("!/")
                for index, segment in enumerate(segments):
                    archive = bounded_path(current, safe_rel(segment, "archive chain entry"))
                    last = index == len(segments) - 1
                    member = row["image_path"] if last else segments[index + 1]
                    out_dir = root / f"step{index}"
                    extract_archive_member(
                        archive, safe_rel(member, "archive member"), out_dir,
                        member if last else None,
                    )
                    current = out_dir
                source = find_image(current, row["image_path"])
            if not source.is_file():
                raise RuntimeError(f"source image is missing: {source}")
            shutil.copy2(source, temp_path)
            temp_path.replace(disk_path)
            manifest.write_text(json.dumps(fingerprint, indent=2), encoding="utf-8")
            return disk_path
        finally:
            for child in root.iterdir():
                if child.name not in keep:
                    if child.is_dir():
                        shutil.rmtree(child, ignore_errors=True)
                    else:
                        child.unlink(missing_ok=True)


def fetch_disk_row(listing_id: str) -> dict[str, str] | None:
    if not listing_id.isdigit():
        return None
    rows = run_query("""
COPY (
  SELECT l.listing_id, r.name AS run_name, l.display_path, l.source_folder,
         l.archive_chain, l.image_path, l.disk_name, l.disk_id,
         l.blocks_free, l.entry_count
  FROM disk_listing l JOIN listing_run r USING (run_id)
  WHERE l.listing_id = :listing_id::bigint
) TO STDOUT WITH CSV HEADER
""", {"listing_id": listing_id})
    return rows[0] if rows else None


def emulator_command(row: dict[str, str], image: Path) -> list[str]:
    ext = image.suffix.lower()
    if ext == ".t64":
        argv = [VICE_C64, "-tape", str(image)]
    else:
        executable = VICE_C128 if ext in C128_IMAGE_EXTS else VICE_C64
        argv = [executable, "-8", str(image)]
    return argv + VICE_EXTRA_ARGS


def log_launch(command: list[str]) -> None:
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    with LAUNCH_LOG.open("a", encoding="utf-8") as handle:
        handle.write(f"{datetime.now().isoformat(timespec='seconds')} {shlex.join(command)}\n")


def text_input(name: str, label: str, value: str, width: int = 180,
               autocomplete: str | None = None) -> str:
    list_id = f"ac-{name}"
    ac_attr = (f" list='{list_id}' data-ac='{esc(autocomplete)}'" if autocomplete else "")
    datalist = f"<datalist id='{list_id}'></datalist>" if autocomplete else ""
    return (f"<label>{esc(label)}<input name='{name}' value='{esc(value)}' "
            f"style='min-width:{width}px'{ac_attr}>{datalist}</label>")


def select_input(name: str, label: str, options: list[tuple[str, str]], value: str) -> str:
    opts = "".join(
        f"<option value='{esc(v)}'{' selected' if v == value else ''}>{esc(label_text)}</option>"
        for v, label_text in options
    )
    return f"<label>{esc(label)}<select name='{name}'>{opts}</select></label>"


def pager(path: str, params: dict[str, str], page_no: int, page_size: int,
          total: int) -> str:
    pages = max(1, (total + page_size - 1) // page_size)
    def link(n: int, text: str) -> str:
        q = {**params, "page": str(n), "page_size": str(page_size)}
        return f"<a href='{path}?{urlencode(q)}'>{esc(text)}</a>"
    parts = [f"<span class='muted'>Page {page_no} of {pages} ({total:,} rows)</span>"]
    if page_no > 1:
        parts.append(link(page_no - 1, "← previous"))
    if page_no < pages:
        parts.append(link(page_no + 1, "next →"))
    return "<div class='pager'>" + "".join(parts) + "</div>"


def run_options() -> list[tuple[str, str]]:
    rows = run_query("""
COPY (SELECT name FROM listing_run ORDER BY run_id) TO STDOUT WITH CSV HEADER
""")
    return [("", "all runs")] + [(r["name"], r["name"]) for r in rows]


def checkbox(label: str, name: str, current: str) -> str:
    opts = [("", "any"), ("true", "yes"), ("false", "no")]
    return select_input(name, label, opts, current)


@app.get("/", response_class=HTMLResponse)
def index() -> HTMLResponse:
    t = totals()
    s = stats()
    cards = (
        f"<div class='card'>Runs<b>{esc(t['runs'])}</b></div>"
        f"<div class='card'>Disk images<b>{esc(t['disks'])}</b></div>"
        f"<div class='card'>Images inside archives<b>{esc(t['archive_disks'])}</b></div>"
        f"<div class='card'>Directory entries<b>{esc(t['entries'])}</b></div>"
    )
    rows = "".join(
        "<tr>" + "".join(f"<td>{esc(r[k])}</td>" for k in [
            "name", "direct_images", "images_in_archives", "archives_processed",
            "nested_archives", "skipped_images", "failed_archives", "directory_errors",
        ]) + "</tr>"
        for r in s
    )
    body = f"""
<h1>D64 directory listing explorer</h1>
<div class='cards'>{cards}</div>
<h2>Imports</h2>
<table><tr><th>Run</th><th>Direct</th><th>In archives</th><th>Archives</th>
<th>Nested</th><th>Skipped images</th><th>Failed archives</th><th>Path errors</th></tr>
{rows}</table>
<h2>Quick file search</h2>
<div class='panel'><form action='/entries' method='get'>
{text_input('file_name', 'Filename contains', '', autocomplete='/api/autocomplete/files')}
{select_input('run_name', 'Run', run_options(), '')}
<button type='submit'>Search</button>
</form></div>
<p class='muted'>Start with <a href='/entries'>File search</a> or
<a href='/disks'>Disk browser</a>. All queries are read-only.</p>
"""
    return page("D64 listings", body)


@app.get("/entries", response_class=HTMLResponse)
def entries_page(request: Request) -> HTMLResponse:
    raw = dict(request.query_params)
    f = normalize(raw, ENTRY_FILTER_KEYS)
    try:
        page_no = max(1, int(raw.get("page", "1")))
        page_size = min(500, max(10, int(raw.get("page_size", "100"))))
    except ValueError:
        page_no, page_size = 1, 100
    sort = raw.get("sort", "run_name")
    direction = raw.get("dir", "asc")
    total = count_entries(f)
    rows = fetch_entries(f, sort, direction, page_size, (page_no - 1) * page_size)

    form = f"""
<div class='panel'><form action='/entries' method='get'>
{select_input('run_name', 'Run', run_options(), f['run_name'])}
{text_input('file_name', 'Filename contains', f['file_name'], autocomplete='/api/autocomplete/files')}
{text_input('disk_name', 'Disk name contains', f['disk_name'], autocomplete='/api/autocomplete/disks')}
{text_input('display_path', 'Disk/archive path contains', f['display_path'], 260)}
{text_input('file_type', 'Type (PRG/SEQ/DEL)', f['file_type'], 110)}
{text_input('start_addr_min', 'Start ≥', f['start_addr_min'], 90)}
{text_input('start_addr_max', 'Start ≤', f['start_addr_max'], 90)}
{text_input('end_addr_min', 'End ≥', f['end_addr_min'], 90)}
{text_input('end_addr_max', 'End ≤', f['end_addr_max'], 90)}
{checkbox('Has load address', 'has_address', f['has_address'])}
{checkbox('Has T/S', 'has_ts', f['has_ts'])}
{checkbox('Scratched', 'scratched', f['scratched'])}
{checkbox('Closed', 'closed', f['closed'])}
{checkbox('Locked', 'locked', f['locked'])}
{select_input('sort', 'Sort', [(s, s) for s in sorted(ENTRY_SORTS)], sort)}
{select_input('dir', 'Direction', [('asc', 'ascending'), ('desc', 'descending')], direction)}
{select_input('page_size', 'Rows/page', [(str(n), str(n)) for n in (25, 50, 100, 250, 500)], str(page_size))}
<button type='submit'>Search</button>
<a href='/export.csv?{urlencode(f)}'>Export CSV</a>
</form></div>
"""
    body_rows = "".join(
        "<tr>"
        f"<td>{esc(r['run_name'])}</td>"
        f"<td class='wrap'><a href='/disk/{esc(r['listing_id'])}'>{esc(r['display_path'])}</a></td>"
        f"<td>{esc(r['ordinal'])}</td><td>{esc(r['blocks'])}</td>"
        f"<td>{esc(r['file_name'])}</td><td>{esc(r['file_type'])}</td>"
        f"<td>T{esc(r['start_track'])}/S{esc(r['start_sector'])}</td>"
        f"<td>${esc(r['start_addr_hex'])}-${esc(r['end_addr_hex'])}</td>"
        f"<td>{'DEL ' if is_true(r['is_scratched']) else ''}"
        f"{'*' if not is_true(r['is_closed']) else ''}"
        f"{'<' if is_true(r['is_locked']) else ''}</td>"
        "</tr>"
        for r in rows
    )
    body = (
        f"<h1>File search</h1>{form}"
        + save_search_form("entries", f, sort, direction, page_size)
        + f"<table><tr><th>Run</th><th>Disk / archive path</th><th>#</th><th>Blocks</th>"
        f"<th>Name</th><th>Type</th><th>T/S</th><th>Start-End</th><th>Flags</th></tr>"
        f"{body_rows}</table>"
        + pager("/entries", {**raw, **f}, page_no, page_size, total)
    )
    return page("File search", body)


@app.get("/disks", response_class=HTMLResponse)
def disks_page(request: Request) -> HTMLResponse:
    raw = dict(request.query_params)
    f = normalize(raw, DISK_FILTER_KEYS)
    try:
        page_no = max(1, int(raw.get("page", "1")))
        page_size = min(500, max(10, int(raw.get("page_size", "100"))))
    except ValueError:
        page_no, page_size = 1, 100
    sort = raw.get("sort", "run_name")
    direction = raw.get("dir", "asc")
    total = count_disks(f)
    rows = fetch_disks(f, sort, direction, page_size, (page_no - 1) * page_size)

    form = f"""
<div class='panel'><form action='/disks' method='get'>
{select_input('run_name', 'Run', run_options(), f['run_name'])}
{text_input('disk_name', 'Disk name contains', f['disk_name'], autocomplete='/api/autocomplete/disks')}
{text_input('display_path', 'Path contains', f['display_path'], 260)}
{text_input('archive_chain', 'Archive chain contains', f['archive_chain'], 220)}
{text_input('min_entries', 'Min entries', f['min_entries'], 90)}
{text_input('max_entries', 'Max entries', f['max_entries'], 90)}
{checkbox('Inside an archive', 'in_archives', f['in_archives'])}
{select_input('sort', 'Sort', [(s, s) for s in sorted(DISK_SORTS)], sort)}
{select_input('dir', 'Direction', [('asc', 'ascending'), ('desc', 'descending')], direction)}
{select_input('page_size', 'Rows/page', [(str(n), str(n)) for n in (25, 50, 100, 250, 500)], str(page_size))}
<button type='submit'>Search</button>
</form></div>
"""
    body_rows = "".join(
        "<tr>"
        f"<td>{esc(r['run_name'])}</td>"
        f"<td class='wrap'><a href='/disk/{esc(r['listing_id'])}'>{esc(r['display_path'])}</a></td>"
        f"<td>{esc(r['disk_name'])}</td><td>{esc(r['disk_id'])}</td>"
        f"<td>{esc(r['blocks_free'])}</td><td>{esc(r['entry_count'])}</td>"
        "</tr>"
        for r in rows
    )
    body = (
        f"<h1>Disk browser</h1>{form}"
        + save_search_form("disks", f, sort, direction, page_size)
        + f"<table><tr><th>Run</th><th>Disk / archive path</th><th>Disk name</th>"
        f"<th>ID</th><th>Free</th><th>Entries</th></tr>{body_rows}</table>"
        + pager("/disks", {**raw, **f}, page_no, page_size, total)
    )
    return page("Disk browser", body)


@app.get("/disk/{listing_id}", response_class=HTMLResponse)
def disk_detail(listing_id: str) -> HTMLResponse:
    d = fetch_disk_row(listing_id)
    if not d:
        return page("Disk not found", "<h1>Disk not found</h1>")
    entries = run_query("""
COPY (
  SELECT ordinal, blocks, file_name, file_type, is_scratched, is_closed, is_locked,
         start_track, start_sector, start_addr_hex, end_addr_hex, start_addr, end_addr
  FROM disk_entry WHERE listing_id = :listing_id::bigint ORDER BY ordinal
) TO STDOUT WITH CSV HEADER
""", {"listing_id": listing_id})

    meta = "".join(
        f"<div class='card'>{esc(label)}<b>{esc(d[key])}</b></div>"
        for label, key in [
            ("Run", "run_name"), ("Disk name", "disk_name"), ("Disk ID", "disk_id"),
            ("Blocks free", "blocks_free"), ("Entries", "entry_count"),
            ("Archive chain", "archive_chain"), ("Image path", "image_path"),
        ]
    )
    rows = "".join(
        "<tr>"
        f"<td>{esc(e['ordinal'])}</td><td>{esc(e['blocks'])}</td>"
        f"<td>{esc(e['file_name'])}</td><td>{esc(e['file_type'])}</td>"
        f"<td>T{esc(e['start_track'])}/S{esc(e['start_sector'])}</td>"
        f"<td>${esc(e['start_addr_hex'])}-${esc(e['end_addr_hex'])}</td>"
        f"<td>{esc(e['start_addr'])}-{esc(e['end_addr'])}</td>"
        f"<td>{'DEL ' if is_true(e['is_scratched']) else ''}"
        f"{'*' if not is_true(e['is_closed']) else ''}"
        f"{'<' if is_true(e['is_locked']) else ''}</td>"
        "</tr>"
        for e in entries
    )
    body = (
        f"<h1>{esc(d['display_path'])} "
        f"<a href='/launch/{esc(listing_id)}'>Launch in VICE</a></h1>"
        f"<div class='cards'>{meta}</div>"
        "<table><tr><th>#</th><th>Blocks</th><th>Name</th><th>Type</th>"
        "<th>T/S</th><th>Hex</th><th>Decimal</th><th>Flags</th></tr>"
        f"{rows}</table>"
    )
    return page("Disk detail", body)


@app.get("/saved-searches", response_class=HTMLResponse)
def saved_searches_page() -> HTMLResponse:
    items = load_saved_searches()
    rows = "".join(
        "<tr>"
        f"<td>{esc(item.get('name', ''))}</td>"
        f"<td>{esc(item.get('kind', ''))}</td>"
        f"<td class='wrap'>{esc(', '.join(f'{k}={v}' for k, v in item.get('filters', {}).items()))}</td>"
        f"<td><a href='{esc(saved_search_url(item))}'>Open</a></td>"
        f"<td><form action='/saved-searches/{esc(item.get('id', ''))}/delete' method='post'>"
        "<button type='submit' class='danger'>Delete</button></form></td>"
        "</tr>"
        for item in items
    )
    body = (
        "<h1>Saved searches</h1>"
        "<div class='panel'>Saved searches live in "
        f"<code>{esc(SAVED_SEARCHES_FILE)}</code> and survive UI restarts.</div>"
        "<table><tr><th>Name</th><th>Kind</th><th>Filters</th><th></th><th></th></tr>"
        f"{rows}</table>"
    )
    return page("Saved searches", body)


@app.post("/saved-searches")
async def save_search(request: Request) -> RedirectResponse:
    body = (await request.body()).decode("utf-8", errors="replace")
    form = parse_qs(body, keep_blank_values=True)

    def field(key: str) -> str:
        return form.get(key, [""])[0]

    kind = field("kind") or "entries"
    if kind not in {"entries", "disks"}:
        kind = "entries"
    keys = ENTRY_FILTER_KEYS if kind == "entries" else DISK_FILTER_KEYS
    name = field("name").strip() or datetime.now().strftime("search %Y-%m-%d %H:%M")
    filters = {}
    for key in keys:
        value = field(key).strip()
        if value:
            filters[key] = value
    extras = {
        key: field(key).strip()
        for key in ("sort", "dir", "page_size") if field(key).strip()
    }

    items = load_saved_searches()
    previous = next(
        (item for item in items
         if item.get("name") == name and item.get("kind") == kind),
        None,
    )
    item = {
        "id": str(previous.get("id") if previous else uuid.uuid4()),
        "name": name,
        "kind": kind,
        "filters": filters,
        **extras,
        "created": str(previous.get("created") if previous else datetime.now().isoformat()),
    }
    items = [entry for entry in items
             if not (entry.get("name") == name and entry.get("kind") == kind)]
    items.append(item)
    write_saved_searches(items)
    return RedirectResponse("/saved-searches", status_code=303)


@app.post("/saved-searches/{item_id}/delete")
def delete_saved_search(item_id: str) -> RedirectResponse:
    write_saved_searches([item for item in load_saved_searches()
                          if str(item.get("id")) != item_id])
    return RedirectResponse("/saved-searches", status_code=303)


@app.get("/charts", response_class=HTMLResponse)
def charts_page() -> HTMLResponse:
    mix, sources = chart_data()
    type_totals: dict[str, int] = {}
    type_groups: dict[str, dict[str, int]] = {}
    for row in mix:
        run = row["run_name"]
        file_type = row["file_type"] or "(none)"
        count = int(row["n"])
        type_totals[file_type] = type_totals.get(file_type, 0) + count
        type_groups.setdefault(run, {})[file_type] = count
    top_types = sorted(type_totals, key=lambda key: (-type_totals[key], key))[:12]
    type_rows = [
        (run, {key: values.get(key, 0) for key in top_types})
        for run, values in type_groups.items()
    ]

    source_groups: dict[str, dict[str, int]] = {}
    for row in sources:
        source_groups.setdefault(row["run_name"], {})[row["source"]] = int(row["n"])
    source_rows = [(run, values) for run, values in source_groups.items()]

    run_rows = [(row["name"], int(row["archives_processed"])) for row in stats()]
    body = (
        "<h1>Charts</h1>"
        "<div class='panel'>Counts are cached for five minutes per web UI process; the first "
        "chart request can take a few seconds over the full database.</div>"
        "<h2>File types by run</h2>"
        f"<div class='panel'>{stacked_rows(type_rows, top_types)}</div>"
        "<h2>Direct images vs images from archives</h2>"
        f"<div class='panel'>{stacked_rows(source_rows, ['direct', 'archive'])}</div>"
        "<h2>Archives processed by run</h2>"
        f"<div class='panel'>{bar_rows(run_rows)}</div>"
    )
    return page("Charts", body)


@app.get("/launch/{listing_id}", response_class=HTMLResponse)
def launch_page(listing_id: str) -> HTMLResponse:
    d = fetch_disk_row(listing_id)
    if not d:
        return page("Disk not found", "<h1>Disk not found</h1>")
    ext = PurePosixPath(d["image_path"]).suffix.lower()
    executable = VICE_C128 if ext in C128_IMAGE_EXTS else VICE_C64
    target = "<extracted image>"
    preview = [executable, "-tape" if ext == ".t64" else "-8", target] + VICE_EXTRA_ARGS
    available = shutil.which(executable)
    availability = (f"Found <code>{esc(available)}</code>." if available else
                    f"<span class='warn'>{esc(executable)} was not found on PATH.</span>")
    body = (
        f"<h1>Launch {esc(d['display_path'])}</h1>"
        "<div class='panel'>"
        f"<p>{availability}</p>"
        f"<p>Image extension: <code>{esc(ext or '(none)')}</code></p>"
        f"<p>Archive chain: <code>{esc(d['archive_chain'] or '(direct image)')}</code></p>"
        f"<p>Command: <code>{esc(shlex.join(preview))}</code></p>"
        "<p>The image is extracted only into a local cache directory. Source media is never "
        "written.</p>"
        f"<form action='/launch/{esc(listing_id)}/start' method='post'>"
        "<button type='submit'>Launch in VICE</button> "
        f"<a href='/disk/{esc(listing_id)}'>Back to disk</a></form>"
        "</div>"
    )
    return page("Launch in VICE", body)


@app.post("/launch/{listing_id}/start")
def launch_start(listing_id: str) -> HTMLResponse:
    d = fetch_disk_row(listing_id)
    if not d:
        return page("Disk not found", "<h1>Disk not found</h1>")
    try:
        image = prepare_launch_image(d)
        command = emulator_command(d, image)
        if not shutil.which(command[0]):
            raise RuntimeError(f"{command[0]} was not found on PATH")
        DATA_DIR.mkdir(parents=True, exist_ok=True)
        log_handle = (DATA_DIR / "vice.log").open("ab", buffering=0)
        try:
            process = subprocess.Popen(
                command, stdout=log_handle, stderr=subprocess.STDOUT,
                start_new_session=True,
            )
        finally:
            log_handle.close()
        log_launch(command)
    except (OSError, RuntimeError, ValueError) as error:
        return page("Launch failed",
                    f"<h1>Launch failed</h1><div class='panel warn'>{esc(error)}</div>")
    body = (
        "<h1>VICE launched</h1>"
        f"<div class='panel'><p>PID <b>{process.pid}</b></p>"
        f"<p><code>{esc(shlex.join(command))}</code></p>"
        f"<p>Output is appended to <code>{esc(DATA_DIR / 'vice.log')}</code>.</p>"
        f"<a href='/disk/{esc(listing_id)}'>Back to disk</a></div>"
    )
    return page("VICE launched", body)


def autocomplete_values(kind: str, query: str, limit: int) -> list[str]:
    query = query.strip()
    if len(query) < 2:
        return []
    if kind == "files":
        rows = run_query("""
COPY (
  SELECT DISTINCT file_name AS value
  FROM disk_entry
  WHERE lower(file_name) LIKE '%' || lower(:'q') || '%'
  ORDER BY file_name
  LIMIT :limit::int
) TO STDOUT WITH CSV HEADER
""", {"q": query, "limit": limit})
    else:
        rows = run_query("""
COPY (
  SELECT DISTINCT disk_name AS value
  FROM disk_listing
  WHERE lower(disk_name) LIKE '%' || lower(:'q') || '%'
  ORDER BY disk_name
  LIMIT :limit::int
) TO STDOUT WITH CSV HEADER
""", {"q": query, "limit": limit})
    return [row["value"] for row in rows if row.get("value")]


@app.get("/api/autocomplete/files")
def autocomplete_files(request: Request) -> JSONResponse:
    raw = dict(request.query_params)
    try:
        limit = min(50, max(5, int(raw.get("limit", "12"))))
    except ValueError:
        limit = 12
    return JSONResponse({"values": autocomplete_values("files", raw.get("q", ""), limit)})


@app.get("/api/autocomplete/disks")
def autocomplete_disks(request: Request) -> JSONResponse:
    raw = dict(request.query_params)
    try:
        limit = min(50, max(5, int(raw.get("limit", "12"))))
    except ValueError:
        limit = 12
    return JSONResponse({"values": autocomplete_values("disks", raw.get("q", ""), limit)})


@app.get("/api/charts")
def api_charts() -> JSONResponse:
    mix, sources = chart_data()
    return JSONResponse({"types": mix, "sources": sources})


@app.get("/export.csv")
def export_csv(request: Request) -> Response:
    f = normalize(dict(request.query_params), ENTRY_FILTER_KEYS)
    rows = fetch_entries(f, "run_name", "asc", 100_000, 0)
    out = io.StringIO()
    writer = csv.DictWriter(out, fieldnames=ENTRY_COLUMNS)
    writer.writeheader()
    writer.writerows(rows)
    return Response(
        content=out.getvalue(),
        media_type="text/csv; charset=utf-8",
        headers={"Content-Disposition": 'attachment; filename="d64-entries.csv"'},
    )


@app.get("/api/stats")
def api_stats() -> JSONResponse:
    return JSONResponse({"totals": totals(), "runs": stats()})


@app.get("/api/entries")
def api_entries(request: Request) -> JSONResponse:
    raw = dict(request.query_params)
    f = normalize(raw, ENTRY_FILTER_KEYS)
    try:
        limit = min(1000, max(1, int(raw.get("limit", "100"))))
        offset = max(0, int(raw.get("offset", "0")))
    except ValueError:
        limit, offset = 100, 0
    return JSONResponse({
        "total": count_entries(f),
        "limit": limit,
        "offset": offset,
        "rows": fetch_entries(f, raw.get("sort", "run_name"),
                              raw.get("dir", "asc"), limit, offset),
    })


@app.get("/api/disks")
def api_disks(request: Request) -> JSONResponse:
    raw = dict(request.query_params)
    f = normalize(raw, DISK_FILTER_KEYS)
    try:
        limit = min(1000, max(1, int(raw.get("limit", "100"))))
        offset = max(0, int(raw.get("offset", "0")))
    except ValueError:
        limit, offset = 100, 0
    return JSONResponse({
        "total": count_disks(f),
        "limit": limit,
        "offset": offset,
        "rows": fetch_disks(f, raw.get("sort", "run_name"),
                            raw.get("dir", "asc"), limit, offset),
    })


@app.get("/health")
def health() -> JSONResponse:
    return JSONResponse({"ok": bool(totals())})


if __name__ == "__main__":
    import uvicorn

    uvicorn.run(
        app,
        host=os.environ.get("HOST", "127.0.0.1"),
        port=int(os.environ.get("PORT", "8765")),
        log_level="info",
    )
