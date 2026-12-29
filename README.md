# HlpToChm — WinHelp (.hlp) → HTML Help (.chm) converter

A single self-contained `HlpToChm.exe` (46 KB). Nothing to install: it runs on
the .NET Framework 4 that ships with Windows. It does **not** need HTML Help
Workshop or `hhc.exe` — it reads HLP and writes CHM on its own.

## Download

Grab `HlpToChm.exe` from the [latest release](../../releases/latest). It is a
single file — put it anywhere and run it.

If Windows marked the download as coming from the internet, right-click the
file → *Properties* → *Unblock*. The same applies to a `.chm` you receive from
someone else: a blocked CHM shows empty pages instead of its content.

## Usage

Double-click `HlpToChm.exe`, then:

1. drag `.hlp` files onto the window (or click *Add files…*; dropping a folder
   works too),
2. optionally pick an *Output folder…* (by default the `.chm` is written next
   to its source),
3. click *Convert*.

Delete removes the selected file from the list. When the run finishes the
program offers to open the result.

Command line (converts without a window, writing a log next to each output):

```bash
HlpToChm.exe file1.hlp file2.hlp
```

## What ends up in the CHM

- one HTML file per topic, encoded as UTF-8;
- **images** from the `|bmXX` internal files (MRB/SHG bitmaps), re-encoded as
  PNG, keeping left/right alignment and pixel dimensions;
- character formatting from the `|FONT` table: bold, italic, underline,
  strikeout, size, colour and typeface (emitted as CSS);
- internal links between topics (WinHelp hotspots, including hotspot images);
- a table of contents (`toc.hhc`) built from topic titles;
- a keyword index (`index.hhk`) from `|KWBTREE`, when the file has one;
- the help file's title and language id from `|SYSTEM`.

The character encoding is detected from the LCID (`|SYSTEM` record 9), falling
back to the charset byte (record 11) and finally to the system code page. On
the Polish test file (`KNP.HLP`, HC 3.1) this correctly yields windows-1250.

Topics that would render as a blank page are skipped entirely — they get
neither an HTML file nor a contents entry.

## What it does NOT carry over

- Tables — the cells become text, but without a `<table>` grid.
- WinHelp macros (`EF(...)`, `RR(...)`) and jumps into other help files — the
  hotspot text survives, but the link does not.
- Clickable regions inside SHG hypergraphics — the image is there, but without
  an image map.
- Paragraph indents, spacing and tab stops (the paragraph attribute fields are
  not decoded; see below).
- Full-text search (`$FIftiMain`) and the binary TOC — the CHM uses the text
  sitemap files, which `hh.exe` reads by itself.
- The hierarchy from a `.cnt` file; the contents list is flat. The reason: the
  hash function that ties `.cnt` context strings to the `|CONTEXT` table could
  not be reproduced (~7400 base-43 variants tried, none resolves `Player.cnt`).
  That code path is in `src/Converter.cs` and switches itself on once it can
  resolve ≥60% of the entries; today it always falls back to the flat list.

## Verification status

Tested on 9 real HLP files from this machine (Windows, printer drivers, games,
plug-ins; HC 3.1 and 4.0, with and without LZ77, both phrase-compression
schemes):

| file | topics | paragraphs | links | images | index |
|---|---|---|---|---|---|
| KNP.HLP (pl) | 137 | 274 | 133 | 4 | 74 |
| VISCAPE.HLP | 65 | 211 | 205 | 10 | 128 |
| CXVISCAP.HLP | 76 | 105 | 0 | 0 | 0 |
| Player.hlp | 63 | 145 | 6 | 11 | 54 |
| ActiveX.hlp | 33 | 282 | 49 | 1 | 68 |
| PSCRIPT.HLP | 40 | 45 | 0 | 1 | 0 |
| UNIDRV.HLP | 28 | 29 | 0 | 0 | 0 |
| TTFExt.hlp | 33 | 33 | 0 | 0 | 0 |
| nphwsn98.hlp | 19 | 68 | 12 | 9 | 21 |

The topic counts are lower than the number of records in the HLP file because
blank topics are dropped.

What was actually checked:

- **Phrase decompression: 177/177 records byte for byte** — the length of the
  expanded `LinkData2` equals the `DataLen2` field exactly (125/125 for the
  Hall scheme, 52/52 for the classic `|Phrases` one).
- **Bitmaps: 37/37 images expand to exactly the expected size** (row stride
  rounded up to 4 bytes × height), and the method that works matches the
  declared `pack` field in every single case.
- **Images inspected by eye** — dialog screenshots, toolbars, menus and icons
  render correctly: right orientation, right colours, legible text. Verified
  for 1, 4, 8 and 16 bits per pixel and for all four packing methods.
- **The bitmap numbers in the picture commands line up exactly with the range
  of `|bmXX` files** in every help file (e.g. Player: numbers 0–10 for 11
  bitmaps).
- **Phrase tables**: the sum of phrase lengths equals `phrimagesize` exactly.
- **The topic count** matches the number of `|CONTEXT` entries in every file.
- **All 9 generated CHMs can be unpacked with `hh.exe -decompile`**, the file
  counts match, and all 36 PNGs carry a valid signature. That proves the
  ITSF/ITSP/PMGL structure is acceptable to Microsoft's own parser.
- **Links**: hotspot text and target agree semantically (e.g. "Movement Bar"
  → the topic "To use the Movement Bar to move around a world").
- `#SYSTEM` records compared against a real CHM from `C:\Windows\Help`.
- **Opened in the help viewer and confirmed by the user**: the navigation pane
  is there, the contents work, Polish characters display correctly, images are
  visible and links lead to the right topics. A text `.hhc` is enough — no
  binary TOC is needed.

That last test found three defects, all since fixed:

1. **Blank topics in the contents** (e.g. "Topic 138"). Topics with no content
   at all are now skipped completely.
2. **Titles consisting of a single dash** instead of a word. A title derived
   from the body now takes the first run that contains a letter or digit, and
   when that run is long (a glossary topic with no title of its own) it is
   shortened to about 60 characters on a word boundary.
3. **Characters "‑" injected into text that were never in the file.** When the
   search for the start of the formatting stream returned several candidates,
   the program used the first. It turned out the ambiguity comes solely from
   the non-break space and hyphen commands, which consume no text segment and
   therefore do not affect the validation. An earlier start is always one that
   mistook paragraph-attribute bytes for commands. The program now takes the
   furthest start, which by construction cannot invent a character.

## Formatting quality

The position of the formatting-command stream inside `LinkData1` is found by a
self-validating search: the chosen offset is the one where the stream consumes
`LinkData1` exactly to the end **and** the number of segment-ending commands
matches the number of text segments. This is unambiguous for **1136 of 1193
paragraphs (95%)** in the sample. For the rest the program writes the plain
text with no formatting — the log calls these "paragraphs without reliable
formatting". Text is never lost.

The remainder is concentrated in a single file: `ActiveX.hlp` (41 of 57 cases)
uses a variant of the picture command that could not be identified
unambiguously. The other eight files have between 0 and 5 such paragraphs.

Why this approach: the paragraph attribute fields (after the `00 80` signature
and the bit mask) were never decoded. The paragraph header itself is certain,
though — the `(0x00, 0x80)` signature was confirmed in 268/268 paragraphs
across all 9 files, and `TopicLength` always equals `DataLen2`.

## Building from source

No SDK, no NuGet, no MSBuild — the C# compiler that ships with Windows is
enough:

```bash
build.cmd
```

That is just a wrapper around one command:

```bash
C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:HlpToChm.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll src\Hlp.cs src\Chm.cs src\Pics.cs src\Converter.cs src\Gui.cs
```

Source files:

- `src/Hlp.cs` — reading HLP: the B+tree directory, `|SYSTEM`, LZ77, both
  phrase-compression schemes, the `|TOPIC` address space, `TOPICLINK`, the
  formatting stream, `|FONT`, `|TTLBTREE`, `|CONTEXT`, `|KWBTREE`.
- `src/Pics.cs` — `|bmXX` bitmap decoder: the MRB/SHG container, RLE, LZ77,
  palette handling, DIB assembly and PNG re-encoding.
- `src/Chm.cs` — writing CHM: the ITSF v3 header, the ITSP directory, PMGL
  chunks, the uncompressed section and `#SYSTEM`.
- `src/Converter.cs` — HTML, CSS, contents and index generation.
- `src/Gui.cs` — the WinForms window and the command-line mode.

The format details that cost the most work are documented in comments next to
the code that uses them:

- `DecompressSize` is always `0x4000`, and the 12-byte block header counts as
  part of the `|TOPIC` address space;
- a hypertext jump **precedes** its hotspot, whose text is the segment
  terminated by `0x89`;
- the argument of jumps `0xE2/0xE3/0xE6/0xE7` is a `|CONTEXT` hash, not a
  `TopicOffset` (confirmed: 324/324 arguments found in the `|CONTEXT` table);
- the picture command `0x86/0x87/0x88` with type `0x22` is exactly 9 bytes
  long, and the bitmap number is a `u16` at offset 7;
- when several starts of the formatting stream validate, the correct one is
  the **furthest**; earlier ones mistake paragraph-attribute bytes for
  commands;
- in a `|bmXX` container the `bitsOffset` field is relative to the start of the
  picture, and the palette sits exactly between the header and the data —
  consistency verified to the byte against the file length.
