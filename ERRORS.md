# Resolved errors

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

## 2026-12-03 — Restoring the host after a local module swap reinstalled an old version (0.4.0)

- Cause: removing the swapped module folder makes SwissTechKnife repair it from the catalog, but at startup it reads the cached catalog (`%LOCALAPPDATA%\SwissTechKnife\cache\catalog.json`) unless an update check is due, and that cache still named 0.4.0.
- Solution: with the host closed, set `lastUpdateCheckUtc` in its `settings.json` to an old date so the next start loads the live catalog, then remove the module's folder; the repair installs the released version (package URL from GitHub in `state.json`). Back up `settings.json`/`state.json` first.
