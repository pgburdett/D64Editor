#!/usr/bin/env python3
"""Load an archive-audit CSV report into the local d64_listings database.

The audit report is append-only at the database level: each run gets a new
archive_audit_run row and its per-archive results are loaded under that id.
"""

from __future__ import annotations

import csv
import os
import subprocess
import sys
import tempfile
from datetime import datetime, timedelta
from pathlib import Path

COLUMNS = [
    "source_path",
    "display_path",
    "chain",
    "kind",
    "depth",
    "status",
    "reason_category",
    "reason",
    "handler",
    "tool_exit_code",
    "size",
    "extracted_files",
    "duration_ms",
]

DEFAULT_DSN = "host=/run/postgresql user=cam dbname=d64_listings"


def psql(args: list[str], *, input_text: str | None = None, query: bool = False) -> str:
    env = os.environ.copy()
    env.setdefault("PGPASSWORD", "cam")
    command = [os.environ.get("PSQL", "psql"), os.environ.get("D64E_PG_DSN", DEFAULT_DSN)]
    command += ["-v", "ON_ERROR_STOP=1"]
    if query:
        command += ["-At"]
    command += args
    completed = subprocess.run(
        command,
        input=input_text,
        text=True,
        capture_output=True,
        env=env,
        check=False,
    )
    if completed.returncode != 0:
        raise RuntimeError(f"psql failed: {completed.stderr.strip() or completed.stdout.strip()}")
    return completed.stdout.strip()


def sql_string(value: object) -> str:
    return "'" + str(value).replace("'", "''") + "'"


def parse_summary(report: Path) -> tuple[str, int, int]:
    summary_path = Path(str(report) + ".summary.txt")
    values: dict[str, str] = {}
    if summary_path.exists():
        for line in summary_path.read_text(encoding="utf-8", errors="replace").splitlines():
            if ": " in line:
                key, value = line.split(": ", 1)
                values[key.strip()] = value.strip()

    source = values.get("source", "")
    try:
        max_depth = int(values.get("max-depth", "8"))
    except ValueError:
        max_depth = 8

    parts = values.get("elapsed", "00:00:00").split(":")
    try:
        seconds = int(parts[0]) * 3600 + int(parts[1]) * 60 + int(parts[2])
    except (ValueError, IndexError):
        seconds = 0

    return source, max_depth, seconds


def ensure_schema() -> None:
    psql(
        [
            "-c",
            """
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE TABLE IF NOT EXISTS archive_audit_run (
    run_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_root text NOT NULL,
    report_path text NOT NULL,
    max_depth integer NOT NULL,
    started_at timestamptz NOT NULL,
    finished_at timestamptz NOT NULL,
    archives_ok bigint NOT NULL DEFAULT 0,
    archives_failed bigint NOT NULL DEFAULT 0,
    depth_limit bigint NOT NULL DEFAULT 0,
    skipped_candidates bigint NOT NULL DEFAULT 0,
    directory_errors bigint NOT NULL DEFAULT 0,
    nested_archives bigint NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS archive_audit_item (
    item_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    run_id bigint NOT NULL REFERENCES archive_audit_run(run_id) ON DELETE CASCADE,
    source_path text NOT NULL,
    display_path text NOT NULL,
    chain text NOT NULL,
    kind text NOT NULL,
    depth integer NOT NULL,
    status text NOT NULL,
    reason_category text NOT NULL,
    reason text NOT NULL,
    handler text NOT NULL,
    tool_exit_code integer,
    size bigint,
    extracted_files integer,
    duration_ms bigint
);

CREATE INDEX IF NOT EXISTS archive_audit_item_run_status_idx
    ON archive_audit_item (run_id, status);
CREATE INDEX IF NOT EXISTS archive_audit_item_run_reason_idx
    ON archive_audit_item (run_id, reason_category) WHERE status <> 'ok';
CREATE INDEX IF NOT EXISTS archive_audit_item_run_chain_trgm_idx
    ON archive_audit_item USING gin (lower(display_path) gin_trgm_ops);
""",
        ]
    )


def insert_run(report: Path, source_root: str, max_depth: int, elapsed_seconds: int) -> int:
    finished = datetime.now().astimezone()
    started = finished - timedelta(seconds=elapsed_seconds)
    sql = (
        "INSERT INTO archive_audit_run "
        "(source_root, report_path, max_depth, started_at, finished_at) "
        f"VALUES ({sql_string(source_root)}, {sql_string(report)}, {max_depth}, "
        f"{sql_string(started.isoformat())}, {sql_string(finished.isoformat())}) "
        "RETURNING run_id"
    )
    output = psql(["-c", sql], query=True)
    return int(output.splitlines()[0])


def copy_items(report: Path, run_id: int) -> None:
    with tempfile.TemporaryDirectory(prefix="d64e-audit-load-") as tmp:
        load_csv = Path(tmp) / "items.csv"
        with report.open("r", encoding="utf-8", newline="") as src, load_csv.open(
            "w", encoding="utf-8", newline=""
        ) as dst:
            reader = csv.DictReader(src)
            if reader.fieldnames != COLUMNS:
                raise RuntimeError(
                    f"unexpected CSV columns: {reader.fieldnames!r}; expected {COLUMNS!r}"
                )
            dst.write("run_id," + ",".join(COLUMNS) + "\n")
            for row in reader:
                fields = [str(run_id)]
                for column in COLUMNS:
                    value = row.get(column, "")
                    if column in {"depth", "tool_exit_code", "size", "extracted_files", "duration_ms"}:
                        fields.append(str(value))
                    else:
                        fields.append('"' + str(value).replace('"', '""') + '"')
                dst.write(",".join(fields) + "\n")

        psql(
            [
                "-c",
                """
COPY archive_audit_item
    (run_id, source_path, display_path, chain, kind, depth, status,
     reason_category, reason, handler, tool_exit_code, size, extracted_files, duration_ms)
FROM STDIN WITH (FORMAT csv, HEADER true);
""",
            ],
            input_text=load_csv.read_text(encoding="utf-8"),
        )


def update_counts(run_id: int) -> None:
    psql(
        [
            "-c",
            f"""
UPDATE archive_audit_run SET
    archives_ok = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'ok'),
    archives_failed = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'failed'),
    depth_limit = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'depth-limit'),
    skipped_candidates = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'skipped'),
    directory_errors = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'error'),
    nested_archives = (SELECT count(*) FROM archive_audit_item WHERE run_id = {run_id} AND status = 'ok' AND depth > 0)
WHERE run_id = {run_id};
""",
        ]
    )


def main() -> int:
    if len(sys.argv) not in (2, 3):
        print("usage: load_archive_audit.py <report.csv> [source-root]", file=sys.stderr)
        return 2

    report = Path(sys.argv[1]).resolve()
    if not report.exists():
        print(f"report not found: {report}", file=sys.stderr)
        return 2

    summary_source, max_depth, elapsed_seconds = parse_summary(report)
    source_root = sys.argv[2] if len(sys.argv) == 3 else summary_source

    ensure_schema()
    run_id = insert_run(report, source_root, max_depth, elapsed_seconds)
    copy_items(report, run_id)
    update_counts(run_id)

    print(f"archive audit run_id: {run_id}")
    print(
        psql(
            [
                "-c",
                f"""
SELECT status || ': ' || count(*)
FROM archive_audit_item
WHERE run_id = {run_id}
GROUP BY status
ORDER BY status;
""",
            ],
            query=True,
        )
    )
    print(
        psql(
            [
                "-c",
                f"""
SELECT reason_category || ': ' || count(*)
FROM archive_audit_item
WHERE run_id = {run_id} AND status <> 'ok'
GROUP BY reason_category
ORDER BY count(*) DESC;
""",
            ],
            query=True,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
