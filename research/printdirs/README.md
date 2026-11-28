# `printdirs` research runner

Small standalone .NET 10 console program that writes a LOAD`"$"`-style directory listing for every
supported disk image in a folder tree. It uses `D64Editor.Core` directly and is **not** part of
`D64Editor.sln`, the application build, or the product CLI. It is saved here only so the workflow
can be promoted into the product later.

## Run it

From the repository root:

```bash
dotnet run --project research/printdirs/printdirs.csproj -- \
  /path/to/image/folder /path/to/output.txt
```

For the C64Sharp media collection:

```bash
dotnet run --project research/printdirs/printdirs.csproj -- \
  ../C64CSharp/serve-remote-file ~/Desktop/directories.txt
```

The output path's parent directory is created if missing. The runner prints a short summary to
stdout and writes one line to stderr for each image it could not parse.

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
- `DirectoryFormatter.FormatFileBlock()`, `HeaderLine()`, and `EntryLine()` — keeps the Core
  dashed wrapper, disk header, and LOAD`"$"` line shape.
- G64/NIB images are decoded to a temporary D64 first, reusing the same Core pipeline as
  `ImageDirectory.Lookup()`.

## Why this exists instead of calling `DiskBatch.PrintDirectories()` directly

`DiskBatch.PrintDirectories(folder)` in `D64Editor.Core/DiskBatch.cs` is the product implementation
of the plain directory listing. Its search patterns are lower-case glob strings such as `*.d64` and
`Directory.EnumerateFiles` is case-sensitive on Linux. Real collections contain many uppercase
names (`*.D64`, `*.G64`, `*.NIB`, `*.D71`), so calling that method directly silently omits them.

This runner keeps the Core directory-parsing and formatting helpers but enumerates all files once
and filters extensions with `StringComparer.OrdinalIgnoreCase`. It also walks subdirectories
recursively; the product method currently scans `SearchOption.TopDirectoryOnly`.

## Behavior and limitations

- Supported extensions: `.d64`, `.d71`, `.d81`, `.d80`, `.d82`, `.dnp`, `.g64`, `.nib`
  (case-insensitive).
- G64/NIB images are decoded to a temporary D64 and then listed; protected tracks that do not
  decode cleanly are simply absent from the directory, as in the product listing.
- Images whose directory cannot be decoded are skipped and reported on stderr; they do not abort
  the run.
- Unreadable file chains produce `n/a` rather than aborting the image.
- Output is UTF-8 text. No image file is modified.

## Promotion path

If this becomes a product feature, the cleanest changes are:

1. Make `DiskBatch.DiskSearcherEumerable()` case-insensitive and optionally recursive.
2. Add a CLI verb such as `--print-dirs <folder> <out.txt> [--recursive] [--details]` implemented
   through `DiskBatch.PrintDirectories()` and the existing Core address helpers.
3. Optionally expose recursive and extended-details checkboxes in `BatchWindow.axaml` next to
   **Print Directories**.
4. Add Core regression tests with uppercase-extension fixture names and a known PRG to catch the
   Linux glob regression and verify the address range.

Until then, this folder is intentionally just a saved research tool; do not add it to the solution
or treat its output as product behavior.
