# Clearleaf

A fast, quiet PDF viewer and editor for Windows, modelled on macOS Preview.

## What it does

- **Reads fast.** PDFium (Chrome's PDF engine) renders on its own thread. Only pages near the
  viewport exist; zoom is instant (the last bitmap stretches) and a pixel-exact render replaces it
  a moment later. At high zoom only the visible region is re-rendered at full resolution.
- **Scrolls smoothly.** Wheel notches glide, precision-touchpad scrolling and pinch-zoom are 1:1,
  Space+drag or middle-drag pans.
- **Sidebar:** thumbnails, table of contents, highlights and notes, search results.
  Contact sheet view (Ctrl+Alt+6).
- **Markup:** highlight / underline / strikethrough selected text, freehand drawing, rectangles,
  ovals, lines, arrows, text boxes, sticky notes, saved signatures (mouse, touchpad, pen or touch),
  and true redaction. Shift constrains lines and shapes. Everything is movable, resizable,
  recolourable and undoable.
- **Pages:** drag thumbnails to reorder; drop PDFs or images onto the sidebar to insert them; drag
  pages out to Explorer or another Clearleaf window; rotate, delete, insert blank pages, crop.
- **Forms:** fill in fillable PDF forms.
- **Saving:** markups are written as standard PDF annotations with appearance streams, so Acrobat,
  Edge, Chrome and macOS Preview show them identically. Clearleaf also stores its own editable copy
  in each annotation, so reopening the file in Clearleaf keeps every markup editable.
- Print, export a page as PNG/JPEG, export selected pages as a new PDF, document info,
  New from Clipboard (Ctrl+N), password-protected PDFs, light and dark mode with Mica.

## Building

Requirements: Windows 10/11, .NET 10 SDK. Inno Setup 6 for the installer.

| Script | What it does |
| --- | --- |
| `run_dev.bat [file.pdf]` | Run from source |
| `run_tests.bat` | Debug build + self-test |
| `build.bat` | Self-contained release into `dist\Clearleaf\`, then runs the self-test and stamps `VERSION.txt` |
| `make_installer.bat` | Always rebuilds, checks the version stamp, then builds `dist\Clearleaf-Setup-<version>.exe` |

The version lives in one place: `<Version>` in `src\Clearleaf\Clearleaf.csproj`.

`Clearleaf.exe --selftest result.txt` exercises the PDF engine (render, text, search, every markup
kind through save and reopen, page operations, redaction) and builds the main window, writing
`RESULT PASS` and the version to the file. A GUI exe has no console, so the build scripts read the
file and the exit code (`start /wait`), never stdout.

## Layout

```
src/Clearleaf/
  Interop/Pdfium.cs        P/Invoke for PDFium (bblanchon.PDFium.Win32)
  Engine/PdfWorker.cs      single PDFium thread with priorities and cancellation
  Engine/PdfDoc.cs         document: render, text, search, forms, page ops, save
  Engine/AnnotWriter.cs    markups -> standard PDF annotations
  Model/                   annotations, the open-document session (undo, page sync)
  Views/DocumentView*.cs   the page canvas, tools and input
  Views/PageListBox.cs     thumbnails and contact sheet with drag and drop
  Services/                settings, dialogs, signatures, printing
tools/make_icon.py         regenerates assets/Clearleaf.ico and logo.png
```
