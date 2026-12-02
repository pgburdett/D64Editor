# `printdirs` research runner

Small standalone .NET 11 console program that writes a LOAD`"$"`-style directory listing for every
supported disk image in a folder tree, including disk images found inside archives. It uses
`D64Editor.Core` directly and is **not** part of `D64Editor.sln`, the application build, or the
product CLI. It is saved here only so the workflow can be promoted into the product later.

## Run it

From the repository root:

```bash
dotnet run --project research/printdirs/printdirs.csproj -- \
  /path/to/image/folder /path/to/output.txt [max-archives] [max-direct-images]
```

Both optional limits default to `-1` (unlimited). They are intended for sampling very large
collections. For example, `100 200` processes at most 100 archives and 200 direct images; `0 -1`
lists direct images only. Archives skipped by the limit are not counted as failures.

For the C64Sharp media collection:

```bash
dotnet run --project research/printdirs/printdirs.csproj -- \
  ../C64CSharp/serve-remote-file ~/Desktop/directories.txt
```

For a quick sample of a very large mounted collection:

```bash
dotnet run --project research/printdirs/printdirs.csproj -- \
  /run/media/pat/store/bk/_emu/_COMMODORE/ ~/Desktop/directories-COMMODORE-sample.txt 100 200
```

For the full mounted collection, keep the intermediate report in the cache instead of on the
Desktop; `load_listings.py` streams it into PostgreSQL and the text file can then be removed:

```bash
mkdir -p ~/.cache/d64-listings
dotnet run --project research/printdirs/printdirs.csproj -- \
  /run/media/pat/store/bk/_emu/_COMMODORE/ \
  ~/.cache/d64-listings/commodore-full.txt
```

The runner is streaming: it writes one directory block at a time and deletes each archive's
extraction directory as soon as that archive has been scanned. Progress lines go to stderr every
1,000 archives or 5,000 images so long runs can be monitored without reading the output file.

The output path's parent directory is created if missing. The runner prints counts to stdout:
direct images, images inside archives, archives processed/nested/failed, and skipped images. It
writes one line to stderr per failed archive or unreadable image.

## What it produces

The file is a concatenation of Batch-window-style directory blocks, with the classic LOAD`"$"`
columns followed by the file's starting track/sector and both hex and decimal `START-END` address
ranges:

```text
------------------------------------------------------------------------------
-- /path/to/folder --
------------------------- disk-name.d64 --------------------------
------------------------------------------------------------------------------
0 "DISK NAME    " 00
1 "BOOT         " PRG    T17/S00  $0801-$08D5 02049-02261
2 "README       " SEQ    T17/S01                       n/a
664 BLOCKS FREE.

```

For an image inside an archive, the centered disk line shows the archive chain with `!/` as the
boundary:

```text
------------------------------------------------------------------------------
-- /path/to/folder --
--------- games.zip!/disks/side1.d64 --------------------------
------------------------------------------------------------------------------
0 "SIDE 1        " 00
1 "LOADER        " PRG    T17/S00  $0801-$08D5 02049-02261
664 BLOCKS FREE.

```

Nested archives keep their full chain, for example `dump.zip!/set.lha!/game.d64`.

A final summary block is appended:

```text
------------------------------------------------------------------------------
-- DIRECTORY EXPORT SUMMARY --
------------------------------------------------------------------------------
direct disk images: 2967
disk images in archives: 486
archives processed: 296 (1 nested)
skipped disk images: 1
failed archives: 0
```

`Txx/Syy` comes straight from the 32-byte directory entry and is the first track/sector of the
file's block chain. Sector numbering follows the image format (D64/D71 use 1541/1571 zones;
D81/D80/D82/DNP use their own geometries).

Each address is read from the first two bytes of the actual file data:

- `START` is the PRG load address.
- `END` is one past the last loaded byte (`start + payload length`), matching D64Editor's existing
  START/END directory columns.
- Hex uses `$XXXX-$XXXX`; decimal uses five-digit, zero-padded `DDDDD-DDDDD` values, matching
  D64Editor's decimal address display.
- `n/a` is printed for empty, deleted, damaged, or unreadable file chains.
- PETSCII names are converted to printable ASCII by `DirectoryFormatter.EntryLine()`.

The runner calls:

- `D64Image.Load()` / `CbmCatalog.Open()` — reads the directory across D64/D71/D81/D80/D82/DNP.
- `D64Image.GetAddressRange()` / `CbmImage.AddressRange()` equivalent — reads each file's first
  bytes for the load range.
- `ArchiveExtract.Extract()` / `LegacyArchives.ExtractLha()` / `LegacyArchives.ExtractArj()` —
  extracts supported archives from Core.
- `DirectoryFormatter.FormatFileBlock()`, `HeaderLine()`, and `EntryLine()` — keeps the Core
  dashed wrapper, disk header, and LOAD`"$"` line shape.
- G64/NIB images are decoded to a temporary D64 first, reusing the same Core pipeline as
  `ImageDirectory.Lookup()`.

## Archive handling

Archives are extracted into a unique temporary directory, scanned recursively, and deleted at the
end of the run. Source files are never modified.

Supported archive inputs:

| Input | Handler |
| --- | --- |
| `.zip`, `.tar`, `.tar.gz`, `.tgz` | Core `ArchiveExtract` |
| `.lha`, `.lzh` | Core `LegacyArchives` (`lha` or `7z` on PATH) |
| `.arj` | Core `LegacyArchives` (`arj` on PATH) |
| Plain `.gz` (e.g. `game.d64-abc123.gz`) | Built-in `GZipStream`; only files with real gzip magic are treated as archives; inner extension guessed from name/magic |
| `.7z`, `.rar` | External `7z` |
| `.arc` | External `unar`, falling back to `7z` |
| `.prg` that contains an embedded LHA archive | Core C64 SFX PRG detection, then `ExtractLha()` |

Recursion rules:

- Subdirectories in the source tree are walked recursively.
- Subdirectories inside archives are walked recursively.
- Archives inside archives are extracted and walked recursively, up to 8 levels deep.
- Only disk-image files listed under **Behavior and limitations** produce directory blocks.
  Tape images (`.t64`, `.tap`), plain programs, ROMs, CRT files, and other non-disk files are
  ignored unless they are LHA SFX PRGs.

Archives are treated as local trusted input. They are extracted with the existing Core/external
tools; malformed, encrypted, or unsupported-compression archives are counted as failures and do not
stop the run. Each extraction directory is deleted in a `finally` block, including after a failed
extraction, so partial output cannot accumulate and fill `/tmp`. The first 500 archive problems are
logged in detail and in the report summary; further failures are counted only. Malformed extracted
directory names (for example an archive entry whose name contains invalid UTF-8) are skipped and
counted as `directory errors` instead of aborting the run.

## Recursive archive audit

`archive-audit/` is a separate read-only console tool for testing every archive in a tree, including
archives nested inside other archives. It mirrors `printdirs` archive detection and extraction, but
records a row for every attempt instead of logging only the first 500 failures. Unlike `printdirs`,
the auditor deliberately uses one dedicated external command-line tool per format, with no
substitution: `tar` for `.tar`/`.tar.gz`/`.tgz`, `gzip -dc` for plain `.gz`, `unzip` for `.zip`
(because .NET `ZipArchive` rejects valid older methods such as Implode), `7z` for `.7z`/`.rar`,
`unar` for `.arc`, `lha` for `.lha`/`.lzh` and C64 SFX PRGs, and `arj` for `.arj`.
`run-archive-audit.sh` checks that all of these tools are on PATH before starting.

```bash
dotnet run --project research/printdirs/archive-audit/ArchiveAudit.csproj -c Release -- \
  /run/media/pat/store/bk/_emu/_COMMODORE ~/.cache/d64-listings/archive-audit.csv
```

`run-archive-audit.sh` passes `--failed-dir ~/.cache/d64-listings/failed-archives`, so every archive
whose status is `failed` or `depth-limit` is copied there at the moment it fails. Nested failures are
saved from the temporary extraction before it is deleted; filenames are sanitized from the full
archive chain with a short SHA-256 suffix, and `manifest.csv` maps each saved copy back to its
chain, reason, and temporary source path. Subdirectories are `failed/` and `depth-limit/`.

The CSV has one row per archive attempt with the full `outer.zip!/inner/path/image.d64` chain,
archive kind, nesting depth, status, categorized reason, raw tool/Core error text, handler, exit code,
size, extracted-file count, and duration. `*.summary.txt` next to the CSV contains counts by reason
and handler. Archives deeper than 8 levels are recorded as `depth-limit`, and `.gz` files without
gzip magic are recorded as `skipped` candidates rather than failures. Every extraction directory is
deleted in a `finally` block, including after a failure, so the source tree is never written and
partial extractions cannot accumulate in `/tmp`.

`load_archive_audit.py` appends the report to the same local PostgreSQL database:

```bash
PGPASSWORD=cam python3 research/printdirs/load_archive_audit.py \
  ~/.cache/d64-listings/archive-audit.csv
```

It creates `archive_audit_run` and `archive_audit_item` without touching the disk-listing tables.
Each invocation gets a new `run_id`, so old audits remain queryable:

```sql
SELECT reason_category, count(*)
FROM archive_audit_item
WHERE run_id = (SELECT max(run_id) FROM archive_audit_run)
  AND status = 'failed'
GROUP BY 1
ORDER BY 2 DESC;

SELECT reason, count(*)
FROM archive_audit_item
WHERE run_id = (SELECT max(run_id) FROM archive_audit_run)
  AND reason_category = 'corrupt-or-truncated'
GROUP BY 1
ORDER BY 2 DESC
LIMIT 20;
```

There is deliberately no systemd service. Run `run-archive-audit.sh` as an ordinary background
process instead. It builds the auditor, sets `TMPDIR` to
`~/.cache/d64-listings/audit-tmp` so large extractions do not fill `/tmp`, writes the CSV to
`~/.cache/d64-listings/`, and loads it into PostgreSQL when the scan finishes:

```bash
nohup setsid research/printdirs/run-archive-audit.sh \
  /run/media/pat/store/bk/_emu/_COMMODORE \
  </dev/null >~/.cache/d64-listings/archive-audit.out 2>&1 &

tail -f ~/.cache/d64-listings/archive-audit.out
```

## PostgreSQL storage

For large collections the text report is only an interchange format. The normalized results live in
the local `d64_listings` database owned by user `cam` (password `cam`):

```bash
PGPASSWORD=cam psql -h /run/postgresql -U cam -d d64_listings
```

`load_listings.py` creates the tables/indexes/view on first use and then reloads the supplied
reports:

```bash
PGPASSWORD=cam python3 research/printdirs/load_listings.py \
  ~/Desktop/directories.txt_old \
  ~/.cache/d64-listings/commodore-full.txt
```

It parses and writes CSV incrementally; the full report is never held in memory. It then uses
PostgreSQL `COPY` to load:

| Object | Contents |
| --- | --- |
| `listing_run` | One row per report: source root, counters, limits, size, mtime |
| `disk_listing` | One row per disk image, including `archive_chain` and `image_path` |
| `disk_entry` | One row per directory entry, with start track/sector and hex/decimal addresses |
| `v_disk_entries` | Convenience join across all three tables |

Connection defaults are `host=/run/postgresql user=cam dbname=d64_listings`; override with
`D64E_PG_DSN` (and optionally `PSQL`) if needed. The loader truncates and repopulates the tables, so
rerunning it replaces all runs with the reports passed on the command line. With no arguments it
loads `~/Desktop/directories.txt_old` and `~/Desktop/directories-COMMODORE.txt`.

Useful queries:

```sql
-- Per-report counts.
SELECT name, direct_images, images_in_archives, archives_processed,
       nested_archives, skipped_images, failed_archives
FROM listing_run ORDER BY run_id;

-- Disks found inside an archive chain.
SELECT display_path, disk_name, disk_id, entry_count
FROM disk_listing
WHERE archive_chain <> ''
ORDER BY display_path
LIMIT 50;

-- Find a file by name, including its source image/archive.
SELECT run_name, display_path, blocks, file_name, file_type,
       start_addr_hex, end_addr_hex
FROM v_disk_entries
WHERE file_name ILIKE '%wump%'
ORDER BY run_name, display_path, ordinal;
```

The full Commodore report is intentionally cached outside the Desktop and can be deleted after it
is loaded; PostgreSQL is the durable copy.

## Web query UI

`webui.py` is a small read-only FastAPI app for browsing the loaded database. It uses `psql` for
queries with bound variables, so no Python PostgreSQL driver is needed. FastAPI and uvicorn are
already available on this machine; `requirements-webui.txt` records the versions needed elsewhere.
The loader creates `pg_trgm` indexes on lowercased filenames, disk names, and display paths so the
wildcard search and autocomplete stay usable over the full 20M-entry database.

Run it from the repository root:

```bash
python3 research/printdirs/webui.py
```

Then open <http://127.0.0.1:8765/>. To expose it on the LAN, set `HOST=0.0.0.0`, and set `PORT`
to change the port. The default connection string is the same `cam`/`cam` local socket used by the
loader; override it with `D64E_PG_DSN`.

Pages and endpoints:

| Path | Purpose |
| --- | --- |
| `/` | Dashboard, per-run counters, quick filename search |
| `/entries` | Search directory entries with filters, sorting, pagination, CSV export |
| `/disks` | Browse disk images, including archive chains |
| `/disk/{listing_id}` | One disk's header, complete directory, and VICE launch link |
| `/charts` | File-type mix, direct/archive split, and archives per run |
| `/saved-searches` | List, open, and delete saved searches |
| `/launch/{listing_id}` | Prepare an image and launch it in VICE |
| `/api/stats` | Run counters as JSON |
| `/api/entries` | Entry search as JSON (`limit`/`offset`) |
| `/api/disks` | Disk search as JSON (`limit`/`offset`) |
| `/api/autocomplete/files` | Filename autocomplete values (`q`, `limit`) |
| `/api/autocomplete/disks` | Disk-name autocomplete values (`q`, `limit`) |
| `/api/charts` | Raw chart groups as JSON |
| `/export.csv` | Filtered entry export, capped at 100,000 rows |
| `/health` | Simple readiness check |

Entry filters include filename, disk name, disk/archive path, file type, start/end address ranges,
presence of an address or track/sector, and scratched/closed/locked flags. Disk filters include disk
name, path, archive chain, entry count range, and whether the image came from an archive. Filename
and disk-name inputs have debounced autocomplete from the trigram indexes. Both search pages have a
“Save current search” form; saved searches are stored in `research/printdirs/.webui-data/` and are
ignored by git.

The `/launch/{listing_id}` page extracts only the selected member through each archive in the
chain (using `7z`, with Python/native fallbacks), caches the resulting disk image under
`~/.cache/d64-listings/launch/<listing_id>/`, and launches `x64sc` or `x128` with the image attached
to drive 8 (or `-tape` for T64). It never writes to the source media. Set `VICE_C64`, `VICE_C128`,
or `VICE_EXTRA_ARGS` to change the emulator command; `D64E_LAUNCH_TEMP` changes the extraction cache.

Database access is `SELECT`/`COPY ... TO STDOUT` only. The app is intentionally a research tool, not
part of `D64Editor.sln` or the product UI.

## Why this exists instead of calling `DiskBatch.PrintDirectories()` directly

`DiskBatch.PrintDirectories(folder)` in `D64Editor.Core/DiskBatch.cs` is the product implementation
of the plain directory listing. Its search patterns are lower-case glob strings such as `*.d64` and
`Directory.EnumerateFiles` is case-sensitive on Linux. Real collections contain many uppercase
names (`*.D64`, `*.G64`, `*.NIB`, `*.D71`), so calling that method directly silently omits them.

This runner keeps the Core directory-parsing and formatting helpers but enumerates all files once
and filters extensions with `StringComparer.OrdinalIgnoreCase`. It also walks subdirectories
recursively and descends into archives; the product method currently scans
`SearchOption.TopDirectoryOnly` and does not look inside archives.

## Behavior and limitations

- Disk image extensions: `.d64`, `.d71`, `.d81`, `.d80`, `.d82`, `.dnp`, `.g64`, `.nib`
  (case-insensitive).
- Archive extensions: `.zip`, `.tar`, `.tar.gz`, `.tgz`, `.gz`, `.lha`, `.lzh`, `.arj`, `.7z`,
  `.rar`, `.arc`, plus LHA SFX `.prg` detected by content.
- G64/NIB images are decoded to a temporary D64 and then listed; protected tracks that do not
  decode cleanly are simply absent from the directory, as in the product listing.
- Images whose directory cannot be decoded are skipped and reported on stderr; they do not abort
  the run.
- Unreadable file chains produce `n/a` rather than aborting the image.
- External archive tools must already be on `PATH`; a missing tool is reported as a failed archive.
- Files named `.gz` without the gzip magic bytes are ignored, not counted as archive failures.
- Output is UTF-8 text. No image file is modified.

## Promotion path

If this becomes a product feature, the cleanest changes are:

1. Make `DiskBatch.DiskSearcherEumerable()` case-insensitive and optionally recursive.
2. Add a CLI verb such as `--print-dirs <folder> <out.txt> [--recursive] [--details] [--archives]`
   implemented through `DiskBatch.PrintDirectories()` and the existing Core archive/address
   helpers.
3. Optionally expose recursive, archive, and extended-details checkboxes in `BatchWindow.axaml`
   next to **Print Directories**.
4. Add Core regression tests with uppercase-extension fixture names, a known PRG, and a small ZIP
   fixture to catch the Linux glob regression and verify address/archive handling.

Until then, this folder is intentionally just a saved research tool; do not add it to the solution
or treat its output as product behavior.
