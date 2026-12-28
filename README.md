<p align="center">
  <img src="assets/brand/png/logo-256.png" alt="Tamarillo logo" width="112" height="112" />
</p>

<h1 align="center">Tamarillo</h1>

<p align="center">
  <strong>Drag a file, open the wheel, drop it on what you want done.</strong><br />
  Convert, resize, compress, crop, trim, recognize text and more, without opening a single program.
</p>

<p align="center">
  <a href="https://github.com/luingry/Tamarillo/releases/latest"><img src="https://img.shields.io/github/v/release/luingry/Tamarillo?style=flat-square&label=release&color=E65A70" alt="Latest release" /></a>
  <img src="https://img.shields.io/badge/SwissTechKnife-module-E8743C?style=flat-square" alt="SwissTechKnife module" />
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square&logo=windows&logoColor=white" alt="Windows 10 | 11" />
  <img src="https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?style=flat-square" alt=".NET Framework 4.8" />
  <img src="https://img.shields.io/badge/language-Portugu%C3%AAs-555?style=flat-square" alt="Interface in Portuguese" />
</p>

<p align="center">
  <a href="#getting-started"><b>⬇ Install</b></a>
  &nbsp;·&nbsp;
  <a href="#how-it-works">How it works</a>
  &nbsp;·&nbsp;
  <a href="#what-it-does">What it does</a>
  &nbsp;·&nbsp;
  <a href="#for-developers">For developers</a>
</p>

<p align="center">
  <img src="docs/images/wheel.png" alt="The Tamarillo wheel for an image: Converter is open and shows an outer ring of formats, with TIFF selected" width="560" />
</p>

## Why

Turning a HEIC into a JPG, shrinking a video for a chat, pulling the text out of a scan: each one is a ten-second job that takes a website, an upload and three pop-ups.

Tamarillo puts those jobs under the cursor. Hold a shortcut while you drag, and a wheel opens with what can be done to those files. Drop, and the result appears next to the original.

- **Only what works.** The wheel shows just the actions that work for every file you dragged, on your PC.
- **Your originals stay.** Every result is a new file; nothing is ever overwritten.
- **Out of the way.** Progress is a small ring you can move, minimize or cancel. When it's done, it shows the file and its folder, then leaves on its own.
- **Private.** Files are processed on your computer. Nothing is uploaded.
- **Light.** The module is about 240 KB and uses the engines Windows already has.

Inspired by [Tangerine for Mac](https://tangerineformac.com/).

## Getting started

1. Install [SwissTechKnife](https://github.com/luingry/SwissTechKnife/releases/latest), the app that brings small Windows tools together.
2. Open it and go to **Modules** → **Tamarillo** → **Install**.
3. Drag any file, hold **Ctrl + Alt + Shift**, and drop it on an action.

Tamarillo keeps working while SwissTechKnife is in the notification area.

**Recommended:** with [FFmpeg](https://ffmpeg.org/) installed (`winget install Gyan.FFmpeg`), the wheel gains more video, audio and image formats. Microsoft Office or LibreOffice, if you have one of them, adds document conversions. Tamarillo finds them on its own.

## How it works

| You want to… | Do this |
|---|---|
| Open the wheel | Hold **Ctrl + Alt + Shift** while dragging files, from Explorer, the desktop or any other app |
| Use it without dragging | Select files in Explorer, hold the same keys, point at an action and release |
| Choose an action | Drop the files on it |
| See more options | Point at an action with a dot: a second ring opens around it |
| Give up | Drop in the center of the wheel |
| Move or hide the progress | Drag the ring, or minimize it. The **×** cancels |
| Change the shortcut, or hide actions you never use | SwissTechKnife → **Tamarillo** → **Settings** |

The settings also choose where results go (next to the original, in a `Tamarillo` subfolder or in a folder of yours) and the JPG quality.

## What it does

The interface is in Portuguese, so the names below are the ones you see on the wheel.

| Files | On the wheel |
|---|---|
| **Images** | **Converter:** JPG, PNG, PDF, SVG (traced), TIFF, BMP, GIF, ICO, WebP\*, HEIC\*, AVIF\*; animated GIF to MP4\*<br />**Tamanho:** 50%, 25%, 4K, 1920, 1280 or 640 px<br />**Comprimir**, **Girar** (rotate, mirror), **Crop**, **Texto** (text recognition), **Metadados** (removes them without touching the picture)<br />Several images at once can become a single PDF |
| **Video** | **Converter:** MP4, WMV, MOV\*, MKV\*, WebM\*, AVI\*, GIF\*<br />**Trim**\*, **Crop**\*, **Girar**\*<br />**Áudio:** MP3, M4A, WAV, FLAC, Opus\*<br />**Comprimir:** best quality or smallest file, in the original size, 1080p, 720p or 480p |
| **Audio** | **Converter:** MP3, M4A, WAV, FLAC, WMA, OGG\*, Opus\*, AIFF\*<br />**Comprimir** to MP3 |
| **PDF** | **Imagens** (PNG or JPG, 300 DPI), **Word**\*, **Texto** |
| **Documents, sheets, slides** | **PDF**\* and **Converter**\* between DOCX, ODT, RTF, TXT and HTML; XLSX, ODS and CSV; PPTX and ODP<br />TXT and Markdown to DOCX, RTF, HTML or PDF need nothing else |
| **Subtitles and data** | SRT, VTT and TXT; CSV, TSV and JSON; JSON formatted or minified |
| **Archives** | **Extrair:** ZIP, TAR, GZ, 7Z and RAR |
| **Anything, folders included** | ZIP, TAR.GZ, copy path or name, show in Explorer, open a terminal here, share, SHA-256. Images can also be pinned on the screen or copied |

\* Appears when FFmpeg, Office, LibreOffice or the Windows codec it needs is installed.

<p align="center">
  <img src="docs/images/crop.png" alt="The Crop window: an image with a 16:9 selection, aspect ratio buttons above and the resulting size below" width="620" />
</p>

## Where your data lives

Files are processed on your PC and results stay where you chose. The settings are in `%LOCALAPPDATA%\SwissTechKnife\data\tamarillo`.

## Good to know

- An action you expected is missing? One of the files you dragged doesn't support it, or it needs one of the programs above.
- If something fails, the message stays on screen while the pointer is over it, so you have time to read it.
- Text recognition uses the languages installed in Windows.

## Requirements

Windows 10 or 11 (64-bit) and [SwissTechKnife](https://github.com/luingry/SwissTechKnife).

## For developers

```powershell
powershell -File scripts/build.ps1         # build + tests + module package and catalog entry
powershell -File scripts/render-brand.ps1  # after editing the logo
powershell -File scripts/update-sdk.ps1    # after the host's SDK changes
```

`Tamarillo.DevHost` runs the module without SwissTechKnife: `--snapshot <dir>` renders every screen to PNG and `--selftest-drag` drives a real drag from start to finish (it moves the cursor for about 2 seconds).

- [Architecture](docs/ARCHITECTURE.md) and [design system](docs/DESIGN_SYSTEM.md)
- Known problems and their fixes: [ERRORS.md](ERRORS.md)
