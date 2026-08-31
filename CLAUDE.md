# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

WeCapture — a WPF (.NET 10, `net10.0-windows`) Windows tray app that replicates the WeChat screenshot tool: global hotkey → freeze all screens → select region (with window/control hover snapping) → annotate → copy / save / pin / OCR. Single project, no solution file, no test project. UI strings and XML doc comments are Chinese; keep that convention when editing.

## Build & run

```bash
dotnet build D:/works/c++/capture/WeCapture.csproj
```

The exe lands at `bin/Debug/net10.0-windows/WeCapture.exe` (or `bin/Release/...`). Args:

- no args — resident tray icon only
- `--capture` — start a capture session immediately
- `--settings` — open the settings window

**A second process never runs.** `SingleInstance` (Mutex + named EventWaitHandles) makes instance #2 signal the resident instance (`--capture` → start a session) and exit. So after rebuilding, kill the old process first or you are testing stale code:

```bash
taskkill //F //IM WeCapture.exe
```

The csproj pins `RuntimeIdentifier=win-x64` with `AppendRuntimeIdentifierToOutputPath=false`. Do not remove it: `Microsoft.ML.OnnxRuntime` ships every platform's native library, and without the RID the output directory grows by ~250MB (Android `.aar`, Apple `.xcframework.zip`, Linux `.so`). Keeping the RID out of the output path is what lets the test scripts hardcode the exe path.

WinForms is referenced only for tray/screen APIs; `WeCapture.csproj` removes the implicit `System.Windows.Forms` / `System.Drawing` usings and `GlobalUsings.cs` pins `Application`/`MessageBox`/`Clipboard` to the WPF types. Fully qualify the WinForms/GDI+ counterparts.

## Testing (no unit tests — driven UI tests)

There is no test framework. Behavior is verified by PowerShell driver scripts in `tests/ui/` (see `tests/ui/README.md` for the table of what each covers). The pattern each script follows:

1. snapshot the line count of `%TEMP%\wec_log.txt` (written by `Core/TraceLog.cs` — the app has no console, so this file is the only runtime signal);
2. `Start-Process WeCapture.exe --capture` *from inside the script* (launching `--capture` before the script starts causes `OVERLAY_TIMEOUT`);
3. poll the log tail for `OverlayWindow shown`, then drive the UI with `SendInput`/`SetCursorPos` P/Invoke at fixed screen coordinates;
4. assert on new log lines (`Number placed idx=…`, `Selection expanded to …`, `SetTool …`) and on clipboard image dimensions.

```bash
powershell -NoProfile -ExecutionPolicy Bypass -File tests\ui\test_number.ps1
```

Because the log lines are the test contract, do not rename or reformat existing `TraceLog.Log` messages without updating the scripts that grep them.

Gotchas learned the hard way on this machine:

- Scripts must be **pure ASCII** — PowerShell 5.1 reads `.ps1` as ANSI; emit Chinese via `[char]` codes.
- Never call UIAutomation `FindAll` in a loop here; it hangs for minutes crawling unresponsive desktop windows. Use fixed coordinates + log polling. (`GetCursorInfo` + `LoadCursor` handle comparison *is* safe and is how cursor-shape assertions are done.)
- The toolbar is **right-anchored and content-sized**: adding/removing a button moves every button to its *left*. Do not hardcode button coordinates — `ToolbarControl.LogButtonRects` writes a `ToolbarRects Rectangle=x,y … TextSelect=x,y undo=x,y ocr=x,y …` line (physical px, deduplicated, re-emitted whenever the layout moves) and the scripts parse it. `test_number.ps1` / `test_textselect.ps1` show the pattern with a `BtnXY` helper. A blind misclick outside the toolbar expands the selection, so never guess.
- A human may be using this machine concurrently — drag endpoints jitter ±1px; allow ±2 on size assertions and retry on log lines rather than assuming a single attempt lands.

## Architecture

**One coordinate system is the truth: virtual-screen *physical* pixels**, expressed as `Core/RectI.cs` (`RectI`/`PointI`, origin may be negative). Every model, annotation and export coordinate is in that space. DIPs exist only at the WPF boundary — `OverlayWindow.ToGlobalPx`/`ToLocalDip` convert per monitor using that monitor's own DPI scale, and `AnnotationLayer` wraps itself in `ScaleTransform(1/dpiScale)` so all drawing code below it is in local physical pixels. The manifest declares PerMonitorV2.

**Session lifecycle** — `Session/CaptureSession.cs` is the singleton for one capture:
`MonitorSet.CaptureAll()` (per-monitor `CreateDC` + `BitBlt` with `CAPTUREBLT`; `MonitorShot.Bgra`, the full-screen BGRA buffer, is **lazy and only materialised for mosaic** — 31.6MB at 3840×2160, and the colour tip reads a single pixel instead, measured at 0.0038ms so it never needs the buffer) → one `OverlayWindow` per monitor, each placed with `PlaceExactly` + `CorrectPlacement` (WPF rounds; the correction pass re-reads `GetWindowRect` and nudges) → interaction → export → `ExitAll` closes every window.

`ExitAll` also schedules `Core/MemoryTrim.cs`: a frozen capture leaves several screen-sized buffers on the LOH (3840×2160 BGRA is 31.6MB each, plus WPF's own copy), and an idle tray app allocates so little that a gen2 GC may never run to reclaim them. So one compacting collect is forced 1.5s after a session ends (coalesced across rapid captures, skipped while a session is active). It takes ~10ms and runs when nothing else is happening.

**Model / view split** — `Session/SessionModel.cs` holds the whole state machine (`UIState`, `Tool`, `DragMode` in `Session/UIState.cs`) and *all* interaction logic; it owns no WPF window. `OverlayWindow` is pure routing: it converts mouse/keyboard events to global px, calls the model, then paints. All overlay windows share one model and subscribe to its `Changed` event, so a selection spanning two monitors stays consistent. The model raises `CopyConfirmed` / `ExitRequested` / `TextEditRequested`; `CaptureSession` wires those and every toolbar event.

Routing details worth knowing before changing input code: `OverlayWindow.IsChrome` walks the visual tree and lets clicks on the toolbar/popup/textbox through untouched; WPF reports `ClickCount == 1` on ButtonUp, so double-click detection borrows `_downClickCount` from the Down event; text edit is committed before any other click is routed.

**Selection semantics** live in `SelectionHitTester` (8 handles > inside > outside) and `SessionModel.OnLeftDown/OnLeftUp`. Clicking *outside* an existing selection is deliberately ambiguous: `DragMode.ExpandPending` defers, a release without movement extends the nearest edge(s) to the click point (keeping annotations and the active tool), while dragging >4px converts to a fresh `NewSelect` that clears annotations — matching WeChat. The Number tool overrides this: an outside click places a badge and unions the selection with the badge bounds.

**Annotations** (`Annotations/`) subclass `Annotation` with `BoundsPx` + `Render(DrawingContext, in RenderEnv)`. `RenderEnv(Selection, Mosaic, PixelsPerDip)` is the only context they get, which is why the *same* render call serves both the live overlay (`Overlay/AnnotationLayer.OnRender`, clipped to selection ∩ monitor, translated by `-monitor.origin`) and the final image (`Export/ImageExporter.Render`, translated by `-selection.origin`, rendered into a 96-dpi `RenderTargetBitmap` so output pixels == selection pixels exactly). Add a new tool by adding an `Annotation` subclass, a `Tool` enum member, a toolbar entry, and the `FinishStroke`/`BuildPreviewAnnotation` cases.

Mosaic is special: `MosaicAnnotation` just clips and draws a full-selection pre-blocked bitmap, produced by `MosaicImageFactory` (nearest-neighbor blocks over the frozen BGRA buffers). **Block size is per-annotation** (`MosaicAnnotation.BlockPx`, chosen from the toolbar's granularity dots via `SessionModel.MosaicBlockPx`), so `RenderEnv.Mosaic` is an `IMosaicSource` that hands out one pre-blocked bitmap *per block size* rather than a single bitmap — otherwise changing the granularity would retroactively re-render mosaics already drawn. `CaptureSession` and `ImageViewerWindow` implement it and cache per selection × block size; changing the selection drops the whole cache. This setting was a no-op for a long time (the value was stored and drove the toolbar highlight, but `MosaicImageFactory` hardcoded 16px and nothing ever read it) — `tests/ui/test_mosaic.ps1` now measures the block pitch in the exported image so it cannot silently regress.

**Hover snapping** (`Overlay/HoverDetector.cs`) — `EnumWindows` in Z order for the topmost visible window containing the point, then `RealChildWindowFromPoint` drill-down; UIA `FromPoint` is used only to *refine* (accepted only if contained in the Win32 rect), all exceptions silently degrade. Candidates must be stable 60 ms before committing; a 50 ms dispatcher timer keeps detection advancing while the mouse is still.

**UIA never runs on the UI thread here.** `AutomationElement.FromPoint` is cross-process COM and blocks for seconds against a hung target — enough to freeze the whole overlay, Esc included. `TakeUiaRefinement` therefore returns the *previous* background probe's result (only if it was taken within 2 px of the current point) and queues a new probe, one in flight at a time. A probe that never returns degrades to Win32-only detection instead of hanging the UI. The refinement lags one detection round (~40 ms), which the 60 ms debounce already absorbs.

**Overlay render path.** The overlay window keeps `AllowsTransparency="False"` (see the comment in `OverlayWindow.xaml`) — enabling it switches WPF to the layered-window/software path, and this is a full-screen surface repainted on every mouse move. The dim mask is drawn as four edge rectangles rather than `CombinedGeometry(Exclude)` for the same reason, and `Annotation.BrushOf`/`PenOf` cache their frozen brushes and pens because every annotation re-renders each frame during a drag.

**Keyboard shortcuts are user-rebindable.** `Core/ShortcutMap.cs` maps a `ShortcutAction` (17 of them — 8 tools plus undo/select-all/OCR/long-shot/pin/save/copy/confirm/exit) to a `ShortcutDef` (key + Ctrl/Alt/Shift, serialized as `"Ctrl+S"` / `"R"` in `AppSettings.Shortcuts`). `SessionModel.OnKey` resolves the pressed key through the map and dispatches via `Execute`; assigning a combination that is already taken clears the previous owner. Defaults: bare letters for tools (R/O/A/P/T/M/N, I for 取字), Ctrl combos for actions. Two deliberate carve-outs: Esc always falls through to the exit logic even if rebound (never trap the user in the overlay), and Esc cannot be *assigned* from the settings UI because it means "cancel recording" there. Toolbar tooltips are rewritten from the live map by `ToolbarControl.ApplyShortcuts`, so they never drift from the real binding.

**A Chinese IME eats bare-letter shortcuts.** With an IME active, WPF reports `Key.ImeProcessed` instead of the real key and every single-letter shortcut silently dies. `OverlayWindow` therefore disables the input method on the window (re-enabling it only on the text-annotation `TextEdit` box) *and* recovers the real key via `ImeProcessedKey` in `ResolveKey`. Keep both — the second is the safety net if the first is ever bypassed.

The overlay is shown with `ShowActivated=False`, so when the hotkey arrives from another foreground app Windows suppresses `SetForegroundWindow` and the overlay never gets keyboard focus — Esc and every shortcut would be dead until something is clicked. `OnPreviewLeftDown` calls `EnsureKeyboardFocus` to take it back on first press.

**The image viewer** (`Viewer/ImageViewerWindow`) is shared by both post-capture paths — "识别全部文字" ends the capture and opens it, and long-shot opens it with the stitched result. It zooms (fit-window is the default, plus fit-width / 1:1 / Ctrl+wheel anchored at the cursor), pans by left-dragging when no tool is active, resizes via edge hot-zones that hand off to `WM_SYSCOMMAND`+`SC_SIZE` (a borderless window has no native resize border), and carries the same annotation tools as the capture toolbar.

Two things matter when touching it:

- **`Image.Stretch` must stay `Uniform`.** With `Stretch="None"`, setting `Width`/`Height` only grows the layout slot — the bitmap keeps drawing at its natural size, so zoom silently does nothing.
- **Annotations are stored in image pixels**, never in view coordinates. `ViewerEditor` receives points already divided by the zoom, and `ViewerAnnotationLayer` re-applies a single `ScaleTransform(zoom)` when drawing, so scroll position and zoom never leak into the model. `Flatten()` burns them into the bitmap at export time.

OCR from the viewer has two scopes: `识别可见区域` crops `VisibleImageRect()` (derived from the scroll offsets and zoom) and `全文识别` runs the whole image; either way the result window docks beside the viewer via `PositionTextWindow` and follows it on move/resize. `ViewerRects` is logged like `ToolbarRects` so UI tests can find the buttons.

**Visual theme** — `Theme/Theme.xaml` is merged in `App.xaml` and holds the whole palette (dark surfaces + the `#1E90FF` accent already used by the selection border), typography and control styles. Settings, the OCR result window and the long-shot preview all draw their own title bar (`WindowStyle=None` + `AllowsTransparency`) because Win10 cannot round a native title bar and a light native bar over dark content looks broken. `AllowsTransparency` costs hardware acceleration, which is fine for these static dialogs but is exactly why the capture overlay should not use it.

**Toolbar** (`Toolbar/ToolbarControl.xaml.cs`) is built in code, not XAML: 7 tool toggles + undo, the 取字 toggle, OCR/pin/save/copy/exit, with a style sub-panel (color/thickness/font size/mosaic radius) rebuilt only when a state key changes. Exactly one overlay window shows it — the one containing the selection's bottom-right corner (`RefreshChrome`); `PlaceToolbar` flips it above the selection when it would fall off-screen.

**OCR** (`Ocr/`) — PP-OCRv6 **small** running on ONNX Runtime, **loaded on demand and unloaded after `OnnxModels.IdleUnload` (3 min) of inactivity** — the two sessions cost ~43MB resident and a tray app may go days between recognitions. Unloading must never touch a session mid-inference (recognition runs on background threads and can overlap), so every entry point in `OcrService` takes an `OnnxModels.Acquire()` lease; the idle timer only unloads when the lease count is zero. `CaptureSession` warms the models on session start **only when `AutoTextSelect` is on** — otherwise most captures would pay 43MB for an OCR that never runs. There is no Paddle runtime and no Windows.Media.Ocr fallback;  both were removed deliberately (see below — see git history if you need them back).

Pipeline: `OcrService.Recognize` → `TextDetector` (DB, input `[1,3,H,W]`, 32-aligned, scaled by **total pixels** — capping the long side instead squashes a long screenshot like 645×5671 down to 174×1536 and detects nothing — and short images upscaled) → `DbPostProcessor` (own implementation: flood-fill connected components → convex hull + rotating-caliper min-area rect → `d = area·ratio/perimeter` expansion, replacing PaddleOCR's Clipper offset) → `TextRecognizer` (crop each quad to height 48, width-sorted batches of 8, CTC greedy). Thresholds come from the model's own `inference.yml`: `thresh 0.2` / `box_thresh 0.45` / `unclip_ratio 1.4`.

Four things worth knowing before touching this code:

- **ONNX Runtime's CPU arena is deliberately off** (`opts.EnableCpuMemArena = false` in `OnnxModels.Create`). The BFC arena grows by doubling — 16/32/64/128/256/512MB chunks — and never returns any of it, so a tray app that OCRs on every capture climbs forever: measured 68MB → 1549MB over ten captures, and a real user session sat at 2.2GB. With it off the same run stays flat and settles at ~270MB idle; the only cost is ~5% on a typical detect. For the same reason inference outputs are read through `OrtValue.GetTensorDataAsSpan<float>()` rather than `ToArray()` — the rec logits are `batch × steps × 18710` floats, so one batch was copying up to 228MB onto the LOH. Both changes are bit-identical in output. `tests/ui/test_memory.ps1` fails if either is undone.

- **Do not change how lines are batched for recognition.** Every crop in a batch is padded to the widest one, and that padding is fed to the network, so regrouping flips the model's guess on same-shape glyphs (`l` vs `I`, and where a space lands). Capping a batch by total padded width instead of by count does halve the transient peak (798MB → 464MB on a full-screen capture), but it changes recognized text and buys nothing in *retained* memory — that is entirely the arena's doing, 90MB either way. Accuracy wins here; the peak is released either way.

- **The charset comes from the rec model's `character` metadata**, not the `.txt` (which is only a fallback). 18708 dict entries → 18710 output classes = `blank` + dict + `space`; index 0 is CTC blank and the last index is a space. A mismatch here decodes to garbage, so never hardcode the count.
- **`OcrLine.Chars` carries per-character x-ranges**, reverse-derived from CTC timesteps (timestep ↔ input width is linear). That is what makes on-image text selection possible; keep it populated when changing the decoder.

**On-image text selection** (`Tool.TextSelect`, the I-beam toggle between undo and OCR) is the WeChat-style path: entering the mode runs one OCR on the *un-annotated* selection in the background (`CaptureSession.OnTextLayerRequested`), then `Ocr/TextLayer.cs` flattens the result into a single sequence of selectable characters in global px. That flattening is the design pivot — a cross-line selection becomes one `[a, b)` range, so hit-testing, word/line expansion, highlight rectangles and copy all fall out of it. While the mode is active **the selection is frozen** (`OnLeftDown` returns before the hit-tester runs), which is what removes the ambiguity between "drag to move the selection" and "drag to select text"; leave the mode to resize again. Double-click = word, triple-click = line, Ctrl+A = all, Ctrl+C / the copy button = copy text and end the session. The layer is rebuilt if the selection changed since it was built (`_textLayerSource`).

`OcrService.RecognizeFixedRegion` is the rec-only path (no detection) and single-line-looking selections (`h ≤ 64 && w ≥ 4h`) take it automatically. Dark captures (avg luma < 110) are inverted first. Models live in `Models/` and are copied to the output; `OcrService.Warmup()` fires when a capture session starts so the first recognition doesn't pay model load.

**Settings** are JSON at `%AppData%\WeCapture\settings.json` (`Core/AppSettings.cs`: hotkey, autostart, last save dir, `AutoTextSelect`). **`AutoTextSelect` defaults to off**: with it on, every single capture runs a full detect+recognize pass (hundreds of MB peak) whether or not the user wants text — pressing `I` on demand costs one keystroke instead. Note the default only affects fresh installs; an existing settings.json keeps whatever it stored. the global hotkey is registered on an `HWND_MESSAGE` window in `Hotkey/HotkeyManager.cs` and re-registered live from the settings window.

**Long-shot / scrolling capture** (`LongShot/`) is app-driven, never user-driven — the old "follow the user's manual scroll" version was deleted because fast scrolling leaves consecutive frames with no overlap, which cannot be located and silently mis-stitches. Do not restore it.

`LongShotRunner` hides the overlays (the stitcher needs the *live* screen, not the frozen session capture), then loops: send N wheel notches → `CaptureStableAsync` polls until two consecutive captures are identical → `ScrollStitcher.AddFrame`. It never assumes a pixel step: it divides the measured delta by the notches sent to learn that app's pixels-per-notch (EMA) and re-aims each step at 45% of the viewport. `LowConfidence` rolls the wheel back, halves the step and retries; after 3 retries it fails with a message rather than emitting a wrong image.

`ScrollStitcher` locates each frame in two stages — row signatures (32 luma buckets per row) over candidate offsets, then a score combining absolute cost with peak sharpness so that a blank region, where every offset "matches", scores low. The match band shrinks adaptively with the offset; a fixed band caps the maximum detectable scroll and was the bug that made large steps fail. Rows that stay identical across frames at the top/bottom are treated as fixed header/footer and excluded.

Both halves are covered by probes in the scratchpad `ocrprobe` project: `stitch` replays synthetic scroll frames (asserting pixel-exact reconstruction) and `verify <png>` OCRs a real stitched image and checks line numbers for duplicates plus a linear line-number↔y fit, which is what actually distinguishes "OCR missed a row" from "the stitcher dropped a band".
