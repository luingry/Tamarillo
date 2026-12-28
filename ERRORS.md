# Resolved errors

## 2026-12-28 — SwissTechKnife grew to 730 MB private (plus 860 MB of screenshots), 150 threads and 12,000 handles in two days

- Symptom: memory, threads and handles of the host only went up, in every module. Frameboise's screenshots were never released, and each of its `GC.WaitForPendingFinalizers` left one more blocked thread.
- Cause: `Capabilities.Detect` tried the HEIC encoder at every start. `msheif_store.dll` calls `IStream.Write` with a null `pcbWritten`; WPF's `StreamAsIStream.Write` throws `NullReferenceException` on that, and the codec returns without leaving its critical section. The thread that tried it then ends, so the lock is abandoned, and the finalizer thread waits for it forever when it releases the encoder. One finalizer thread serves the whole process: from then on nothing with a finalizer (bitmaps, handles, threads, COM objects) is released.
- Found with: `GetThreadWaitChain` (one thread on `CritSec: Abandoned`), then the native stack of that thread (`StackWalk64`): `msheif_store.dll` under `PresentationCore` under the finalizer.
- Solution: HEIC is never written through WPF, not even to try. Nothing is lost: the try always failed, so HEIC was never offered. Reading HEIC is not affected. The codec does write with a native stream (raw WIC), if HEIC output is wanted one day.
- Avoid: a test checks that finalizers still run after detection. Never hand a new third-party WIC encoder to `BitmapEncoder.Save` in the host's process without that check.

## 2026-10-19 — CI: `Tests failed.` although every test passed (exit code 0xC000000D)

- Cause: on the GitHub Windows Server runner the test process fails fast with STATUS_INVALID_PARAMETER while tearing down after `Main` returned 0 (WinRT / Media Foundation components used by the tests). `Environment.Exit` hangs there instead. Not reproducible on a desktop machine.
- Solution: `module-release.yml` builds with `-SkipTests` and runs the tests in their own step, judged by the `N passed, 0 failed` line. Locally `scripts/build.ps1` still uses the exit code.

## 2026-10-19 — Accented text turned into `Ã§`, `â•` after an edit

- Cause: Windows PowerShell 5 `Get-Content`/`Set-Content` read UTF-8 without BOM as ANSI and wrote it back.
- Solution: edit with the file tools, or `[IO.File]::ReadAllText/WriteAllText` with `New-Object Text.UTF8Encoding $false`. Scripts with non-ASCII text that Windows PowerShell runs (`pack.ps1`) are saved **with** a BOM.

## 2026-10-19 — Wheel crashed on hover: `InvalidOperationException` in `Animatable.BeginAnimation` (SetSlotState)

- Cause: `IconView` froze its `Pen`; freezing a pen freezes its brush, which was the slot's animated brush.
- Solution: freeze the pen only when its brush is already frozen.

## 2026-10-19 — Sub-ring blinked when it appeared

- Cause: the sub-ring items fade in with a staggered `BeginTime`. Before its `BeginTime` an animation does not apply its `From`, so each item rendered at its base opacity 1 for the delay, then jumped to 0 and faded back in.
- Solution: `HideUntilAnimated` sets the base opacity/scale to the animation's start values before animating (ring and sub-ring). Any staggered entrance needs this.

## 2026-10-19 — `CS0176 ResizeMode.NoResize` / `CS0104 ResizeMode is ambiguous`

- Cause: a module enum named `ResizeMode` shadowed `System.Windows.ResizeMode`.
- Solution: renamed to `ResizeKind`. Don't reuse WPF type names for module types.

## 2026-10-19 — Click-mode wheel closed by itself

- Cause: WPF raises `MouseLeave` on re-hit-tests even when the mouse never entered the window.
- Solution: only dismiss on `MouseLeave` after a real `MouseMove` over the wheel (`_hadMouse`).

## 2026-10-19 — Stale orange wedge in a new wheel

- Cause: highlight opacity animations (HoldEnd) survived between openings.
- Solution: `ResetState` clears both highlight animations and opacities.

## 2026-10-19 — Drag self-test: `DoDragDrop` returned at once / wheel never armed

- Causes: (1) the drag source was the module's own UI thread, whose OLE modal loop starves dispatcher work; (2) `DoDragDrop` ran before the injected button-down was processed; (3) the source window had no content, so `ContentRendered` never fired; (4) the second `Application` in the child process threw.
- Solution: the source is a child process (`--drag-source`) started before any `Application` exists, with content, waiting for `GetAsyncKeyState(VK_LBUTTON)` before `DoDragDrop`. The self-test moves the real cursor: don't run it while someone is using the mouse.

## 2026-10-19 — Snapshot PNGs off-centre

- Cause: `VisualBrush` maps the visual's content bounds, not its layout box.
- Solution: `Viewbox = new Rect(0, 0, width, height)`, `ViewboxUnits = Absolute`.

## 2026-10-19 — Settings ComboBox showed `Tamarillo.Operations.MenuSection` instead of the title

- Cause: the host's ComboBox template draws the selection box from `SelectionBoxItem` with no item template, so `DisplayMemberPath` only reaches the drop-down list.
- Solution: bind plain objects whose `ToString()` returns the display text (`MenuSection.ToString() => Title`), or give the items a `DataTemplate`.

## 2026-12-03 — Tests: `NotSupportedException: Prefixo URI não reconhecido` loading a module XAML dictionary

- Cause: `pack://application:,,,/…` (and relative `/Assembly;component/…` URIs) only resolve once an `Application` exists in the process; the test exe has none. Touching `PackUriHelper` alone is not enough.
- Solution: the test creates `new Application { ShutdownMode = OnExplicitShutdown }` before loading `Icons.xaml`.

## 2026-12-03 — Buttons inside a redrawn Canvas never raise `Click`

- Cause: the trim strip rebuilt every child on each `MouseMove`; removing the pressed button from the tree drops its mouse capture, so the click never completes.
- Solution: keep interactive children (`+`, ×, playhead) persistent and only redraw a non-hit-testable layer; ignore strip moves that originate inside a button.

## 2026-12-03 — `CS0108`-style clash naming a `Window` event `Left`

- Cause: `Window.Left` is the position property; a `Left` event on a Window subclass hides it (warnings are errors).
- Solution: named the ring's event `Gone`. Don't reuse `Window` member names (`Left`, `Top`, `Closed`…) for module events.

## 2026-12-03 — Trim editor stuck on "Carregando…", log: `O thread de chamada não pode acessar este objeto`

- Cause: `LoadAsync` was started from code with no `SynchronizationContext` (DevHost snapshots run before the dispatcher loop), so `ConfigureAwait(true)` resumed on the thread pool and touched WPF objects there.
- Solution: start async UI loading from `Dispatcher.BeginInvoke`, which guarantees a `DispatcherSynchronizationContext` whoever opens the window.

## 2026-12-03 — Trim preview shows phone portrait videos lying down

- Cause: WPF's `MediaElement` ignores the rotation phones store in the file (display matrix / `rotate` tag); ffmpeg (film strip, outputs) applies it.
- Solution: `MediaInfo.Rotation` (clockwise, from the banner: `rotate` tag is clockwise, `displaymatrix` is counter-clockwise) and a `LayoutTransform` on the preview, added only when the player's frames aren't already upright (`TrimWindow.PreviewRotation`).

## 2026-12-03 — Crop zoom jumps many pixels with SmoothMice (smooth scrolling)

- Cause: the wheel handler applied a full zoom step per `MouseWheel` event, assuming one event = one notch (±120). SmoothMice (and precision touchpads) split a notch into many small deltas every few ms, so each fraction zoomed a whole step.
- Solution: zoom by `step ^ (delta / 120)` (`CropWindow.WheelFactor`), so the total per notch is the same however it arrives. Never treat a wheel event as a notch: always scale by `Delta / 120`.

## 2026-12-03 — Local "install" into SwissTechKnife never reached the real host; the relaunched host showed old modules and pending updates

- Symptom: after swapping a build into `%LOCALAPPDATA%\SwissTechKnife\modules\tamarillo` and relaunching with `Start-Process`, the host listed old versions, offered several updates and missed modules (clicket, kiwindow, padtide); a repair even reinstalled Tamarillo 0.4.0.
- Cause: Claude desktop is MSIX-packaged, so the processes it starts see a virtualized `%LOCALAPPDATA%` (writes land in `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Local\SwissTechKnife`). Every agent "install" and backup went to that stale copy, and the host started with `Start-Process` ran inside it. The real host data was untouched (it still had Tamarillo 0.4.0).
- Evidence: a process started through WMI (`Win32_Process.Create`, outside the package) read the real `state.json`: all 8 modules at their latest versions.
- Solution: stop the sandboxed host, start the real one through WMI (`Invoke-CimMethod Win32_Process Create`); it updated Tamarillo to the released version from the catalog by itself. To test a local build in the real host, do the swap from a WMI-started process, never from the agent shell.

## 2026-12-03 — Trim preview: Play "does nothing" on phone videos (HEVC / 4K) after choosing a stretch

- Symptom: with a stretch selected, Play left the preview frozen at the stretch's start (seconds, or for good); jumping between stretches froze again. H.264 1080p clips were fine.
- Cause: Windows' player seeks HEVC/4K slowly (decodes from the last keyframe, often seconds away). Right after a seek `MediaElement.Position` still reports the old place, so the loop clock saw "outside the stretch" and seeked again on every 33 ms tick — each new seek restarting the slow one.
- Solution: (1) after a jump the clock ignores readings until the player arrives (or 700 ms pass); (2) for anything but H.264 ≤1080p (and ≤20 min), the preview plays a light copy made by ffmpeg in the background (≤540p H.264, keyframe every 15 frames, upright), with ffmpeg frames meanwhile; (3) paused seeks while dragging are coalesced to one per 45 ms.
- Check: `Tamarillo.DevHost.exe --trim-check [video]` drags with the real mouse, presses Play and prints where the player went.

## 2026-12-03 — Aliased test renders still came out anti-aliased (`RenderOptions.SetEdgeMode` ignored)

- Cause: `RenderTargetBitmap` ignores `EdgeMode.Aliased` set on a `DrawingVisual`; the option is only honoured on a `DrawingGroup` inside the drawing.
- Solution: draw into a `DrawingGroup`, call `RenderOptions.SetEdgeMode(group, EdgeMode.Aliased)` on it, then `dc.DrawDrawing(group)` (see `TraceBench`).

## 2026-12-03 — SVG tracing: arcs flipped into near-full circles, or spikes at small glyph corners

- Cause: after a corner was moved to the sides' intersection, the SVG arc's large-arc/sweep flags no longer described the fitted span; on thin strokes the corner reach crossed to the opposite edge.
- Solution: `Faithful` checks the emitted arc (centre per SVG F.6.5) against the samples and rejects flipped spans; `TryCorner` validates both sides and `Plausible` requires partial coverage halfway to the new corner; reach and trim are capped by the contour size. Use `Tamarillo.DevHost.exe --trace-bench <dir>` to see the worst spot per scene before changing the tracer.

## 2026-12-28 — TAR.GZ failed for items on a drive root, from different folders, or named with a leading `-` or `@`

- Cause: `-C "D:\"` (a backslash before the closing quote escapes it), names taken relative to the first item's folder only, and tar.exe reading `-…` as an option and `@…` as an archive.
- Solution: `ArchiveEngine.CreateArguments`: `-C "<folder>\."` before each group of items, `./` before those names. A `-T` list file was tried and is worse: tar.exe reads it in the ANSI code page.
- Known limit: Windows' tar.exe (bsdtar 3.8.9) itself crashes (0xC0000005) when creating an archive with names outside the ANSI code page (日本 on a Western Windows), whatever the arguments. ZIP handles them.

## 2026-12-28 — Cancelling a LibreOffice conversion left `soffice.bin` running

- Cause: `soffice.exe` only launches `soffice.bin`; and `Task.Delay(150, token)` threw before the code that killed the process was reached.
- Solution: every helper process goes into a kill-on-close job object (`ProcessTree`) held by a `using`, so any way out ends the whole tree. Its `Dispose` also waits, so temp files are free to delete.

## 2026-12-28 — `FileStream` refuses `file:Zone.Identifier` (`NotSupportedException`)

- Cause: .NET Framework rejects paths with a second colon, so alternate streams cannot be opened by name.
- Solution: open them with `CreateFile` and wrap the handle (`Core/ZoneIdentifier.cs`). Writing a stream changes the file's modified date unless `SetFileTime` with -1 is called on that handle first.

## 2026-12-28 — Checking write access would refuse almost every `C:\ffmpeg`

- Cause: a folder created at the root of the system drive inherits "Authenticated Users: Modify".
- Solution: `FileOwnership` checks who owns the file and its folders instead of who may write to them.
