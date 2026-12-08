# Part D: screen sharing during the first tour (Tasks D1–D4)

Part of `docs/superpowers/plans/2026-12-08-first-run-setup.md`; its Global Constraints apply. Spec Part 4. Line numbers
below are from main before Parts B and C; find code by the quoted text. The real-app check for this part is Phase 6
step 2.

**What the code does today.** Seven places set the capture setting, with three different calls:
`CaptureExclusion.Exclude` from `GuideCardWindow.xaml.cs:363`, `MeetingPanelWindow.cs:505`,
`DictationNotepadWindow.cs:388`, `HistoryPeekWindow.xaml.cs:179` and `ResultCardWindow.cs:104`;
`CursorOverlayWindow.cs:119` through its own seam (it refuses to show if the call fails); `CompanionPanelWindow.xaml.cs:354`
through its seam `ExcludeFromCapture` (logs a warning). Every Pointling window, the guide and Pointling's own captures
run on the app's one UI thread; the hook threads and the UI Automation reader own no windows. Pointling's own captures:
`CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync` (screen questions `TypedScreenQuestionRunner.cs:99`, Save
debug screenshots `DebugScreenshotWriter.cs:19`, the warm-up `StartupWarmUp.cs:22`) and the synchronous
`GdiScreenSampler.Sample` (the walkthrough and `ScreenSettleWaiter`). `MeetingWindowCapture` captures only the meeting
app's window and needs nothing.

### Task D1: CaptureExclusion becomes the one owner of the setting

**Files:** Modify `windows/Clicky.Windows/Overlay/CaptureExclusion.cs`. Test
`windows/Clicky.Windows.Tests/OverlayCaptureExclusionTests.cs` (after line 30). `AGENTS.md`: a Key Files row after line
95.

**Interfaces:** Produces
```csharp
internal static void Register(Window window, string windowName, Func<IntPtr, uint, bool>? setDisplayAffinity = null)
internal static void SetFirstTourShowing(bool isShowing)
internal static IDisposable? HideDuringOwnCapture()
```
`Exclude(IntPtr, string)` and the static seam `SetDisplayAffinity` stay. Test helpers, `internal static` in the test
class: `Window OffScreenWindow()` (10×10 at (-30000,-30000), `WindowStyle.None`, `ShowInTaskbar=false`,
`ShowActivated=false`, shown) and `uint ReadAffinity(Window)` / `uint ReadAffinity(IntPtr)` (a private
`GetWindowDisplayAffinity` DllImport, as `CursorOverlayWindowTests.cs:447-449`).

- [ ] **Step 1: Write the failing tests.** All three run in `StaTestThread.Run` and end with `SetFirstTourShowing(false)`
  and closing their windows in `finally`. `Record(name, works: true)` returns a seam that adds `(name, affinity)` to
  `calls` and returns `works`.
```csharp
// RegisteredWindows_ShowInScreenSharesOnlyWhileTheFirstTourShows
SetFirstTourShowing(false);                                       // unchanged, nothing registered: no calls
Register(first, "first", Record("first"));
Register(refused, "refused", Record("refused", works: false));    // logged, never switched again
Register(flaky, "flaky", (_, affinity) => affinity == 0x11);      // can hide, can't show
Register(real, "real window");                                    // the real Win32 call
SetFirstTourShowing(true);
Register(late, "late", Record("late"));                           // opened during the tour: starts visible
Assert.Equal(0u, ReadAffinity(real));
late.Close(); SetFirstTourShowing(true); SetFirstTourShowing(false);
Assert.Equal([("first", 0x11u), ("refused", 0x11u), ("first", 0u), ("late", 0u), ("first", 0x11u)], calls);
Assert.Equal(0x11u, ReadAffinity(real));
// warnings contain "Could not exclude the refused from screen capture" and "Could not show the flaky in screen shares."

// APointlingCapture_HidesThemFirst_ThenShowsThemAgain_EvenAfterAThrow
Register(card, "card", (_, affinity) => { events.Add($"set {affinity:x}"); return true; });
Assert.Null(HideDuringOwnCapture());                              // outside the tour: hidden already
SetFirstTourShowing(true); events.Clear();
using (HideDuringOwnCapture()) events.Add("capture");
Assert.Throws<InvalidOperationException>(() => { using (HideDuringOwnCapture()) throw new InvalidOperationException(); });
var outer = HideDuringOwnCapture(); HideDuringOwnCapture()!.Dispose(); outer!.Dispose();     // nested
var midTour = HideDuringOwnCapture(); SetFirstTourShowing(false); midTour!.Dispose();        // the tour ends mid-capture
Assert.Equal(["set 11", "capture", "set 0", "set 11", "set 0", "set 11", "set 11", "set 11", "set 0", "set 11", "set 11", "set 11"], events);

// TheMeetingWindow_StaysHiddenThroughTheFirstTourAndPointlingsCaptures (Part B's four-parameter constructor)
MeetingPanelWindow meetingWindow = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, _ => true, _ => { }), _ => true, _ => { }, (_, _) => { });
IntPtr handle = new WindowInteropHelper(meetingWindow).EnsureHandle();   // OnSourceInitialized calls Exclude
SetFirstTourShowing(true); using (HideDuringOwnCapture()) { }
Assert.Equal(0x11u, ReadAffinity(handle));
```
- [ ] **Step 2: Run it and see it fail.** `cd windows; dotnet test Clicky.Windows.Tests --filter "FullyQualifiedName~OverlayCaptureExclusionTests"`.
  Expected: CS0117 (`Register`, `SetFirstTourShowing`, `HideDuringOwnCapture` don't exist).
- [ ] **Step 3: Implement** in `CaptureExclusion.cs`:
  - `[ThreadStatic]` state: `List<RegisteredWindow>? registeredWindows` (read through `WindowsOfThisThread => registeredWindows ??= []`),
    `bool isFirstTourShowing`, `int ownCapturesInProgress`. One comment: a window's setting changes only on its own
    thread; all of Pointling's windows, the guide and its captures run on its one UI thread; each test thread gets its
    own state.
  - `private sealed record RegisteredWindow(IntPtr Handle, string Name, Func<IntPtr, uint, bool>? OwnSetDisplayAffinity)`.
  - The rule: `CurrentDisplayAffinity() => isFirstTourShowing && ownCapturesInProgress == 0 ? 0x0u : 0x11u`.
  - `Apply(RegisteredWindow, uint)` calls `OwnSetDisplayAffinity ?? SetDisplayAffinity`; on failure it logs the
    existing exclude warning for 0x11, or `$"Could not show the {Name} in screen shares."` for 0.
  - `Register`: the handle from `new WindowInteropHelper(window).Handle`; if `Apply(entry, CurrentDisplayAffinity())`
    fails it returns without adding; otherwise it adds the entry and `window.Closed += (_, _) => list.Remove(entry)`.
  - `SetFirstTourShowing`: returns if the value is unchanged; otherwise sets it and applies the current value to every
    registered window.
  - `HideDuringOwnCapture`: `null` outside the tour; otherwise adds one to `ownCapturesInProgress`, applies to all,
    calls `WaitForTwoDesktopFrames()`, and returns a private `ShownAgainWhenDisposed` whose `Dispose` subtracts one and
    applies to all again. Comment: `// shortcut: a capture already running when the first tour opens isn't hidden (only the start-up warm-up can be, and it throws its picture away); count every capture if a real one ever can.`
  - `[ExcludeFromCodeCoverage] private static void WaitForTwoDesktopFrames() => Task.Run([ExcludeFromCodeCoverage] static () => { DwmFlush(); DwmFlush(); }).Wait(TimeSpan.FromMilliseconds(200));`
    with `[DllImport("dwmapi.dll")] private static extern int DwmFlush();`. Two flushes because the frame being drawn
    when the setting changed may not include it; the cap because this runs on the UI thread and `DwmFlush` has no
    timeout.
  - The `Exclude` summary: hidden for good, the first tour included (the meeting window).
  - AGENTS.md row: `Overlay/CaptureExclusion.cs | ~90 | owner of the capture setting (per UI thread): Register, SetFirstTourShowing, HideDuringOwnCapture (two DwmFlush frames, 200 ms cap); Exclude = always hidden (meeting window)`.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Overlay/CaptureExclusion.cs windows/Clicky.Windows.Tests/OverlayCaptureExclusionTests.cs AGENTS.md`,
  message "Give the capture setting one owner that can show Pointling's windows during the first tour".

### Task D2: Pointling's windows register with the owner

**Files:** Modify (under `windows/Clicky.Windows/`) `Guide/GuideCardWindow.xaml.cs` (the `Exclude` call),
`Overlay/DictationNotepadWindow.cs`, `Overlay/HistoryPeekWindow.xaml.cs`, `Overlay/ResultCardWindow.cs`,
`Overlay/CursorOverlayWindow.cs` (after the refusal at 118-120), `Tray/CompanionPanelWindow.xaml.cs` (353-357). Test
`OverlayCaptureExclusionTests.cs`; modify `TrayCompanionPanelWindowCoverageTests.cs:340`. `MeetingPanelWindow` keeps
`Exclude`.

**Interfaces:** Consumes `Register` (D1).

- [ ] **Step 1: Write the failing test** `WindowsOpenedDuringTheFirstTour_StartVisible_AndHideWhenItEnds` (STA):
```csharp
SetFirstTourShowing(true);
ResultCardWindow card = ResultCardWindow.Show("A command", "dir /s", null, null, _ => true);
PixelRect offScreen = new(-20000, -20000, -19800, -19850);
CursorOverlayWindow overlay = new(new DisplayMonitor("TESTDISPLAY", offScreen, offScreen, 96, 96, false), () => { });
overlay.Show();
Assert.Equal((0u, 0u), (ReadAffinity(card), ReadAffinity(overlay)));
SetFirstTourShowing(false);
Assert.Equal((0x11u, 0x11u), (ReadAffinity(card), ReadAffinity(overlay)));
```
- [ ] **Step 2: Run it and see it fail.** The D1 filter. Expected: `(17, 17)` where `(0, 0)` was expected.
- [ ] **Step 3: Implement**
  - The four windows: replace `Exclude(...)` with `CaptureExclusion.Register(this, "<the same name>")` (the guide card
    keeps its `Overlay.` prefix).
  - The overlay keeps its refusal at 118-120, then
    `CaptureExclusion.Register(this, "cursor overlay", nativeWindowCalls.SetWindowDisplayAffinity);` with the comment
    `// The owner switches it from here on (shown in screen shares while the first tour is open).`
  - The panel: 353-357 become `Overlay.CaptureExclusion.Register(this, "Pointling panel", ExcludeFromCapture);`. The seam
    (line 45), the constant (488) and the DllImport (532-534) stay as the seam's default.
  - Test line 340 expects `"Could not exclude the Pointling panel from screen capture:"`.
- [ ] **Step 4: Run it and see it pass.** `--filter "FullyQualifiedName~OverlayCaptureExclusionTests|FullyQualifiedName~TrayCompanionPanelWindowCoverageTests|FullyQualifiedName~OverlayCursorCoverageTests|FullyQualifiedName~CursorOverlayWindowTests"`
  (the overlay's `"affinity"` failure case stays green), then the full gate.
- [ ] **Step 5: Commit.** `git add` the six app files and the two test files; message "Register Pointling's windows with
  the capture owner; the meeting window stays hidden for good".

### Task D3: Pointling's own captures hide its windows first

**Files:** Modify `windows/Clicky.Windows/ScreenCapture/CompanionScreenCaptureUtility.cs` (doc 15-16, body 20-23) and
`windows/Clicky.Windows/ScreenCapture/ScreenSettleWaiter.cs` (doc 93-94, `Sample` 98-104). Test
`ScreenCaptureCoverageTests.cs` and `CompanionScreenCaptureTests.cs`. `AGENTS.md:64`.

**Interfaces:** Consumes `HideDuringOwnCapture` (D1) and `OverlayCaptureExclusionTests.OffScreenWindow()`.

- [ ] **Step 1: Write the failing tests**
```csharp
// ScreenCaptureCoverageTests (STA): DuringTheFirstTour_TheSettleSampleAndTheScreenCapture_HidePointlingFirst
Register(OverlayCaptureExclusionTests.OffScreenWindow(), "card", (_, affinity) => { affinities.Add(affinity); return true; });
SetFirstTourShowing(true); affinities.Clear();
Assert.NotNull(new GdiScreenSampler().Sample(new PixelRect(0, 0, 384, 96)));
var noMonitors = CompanionScreenCaptureUtility.CaptureAllScreensAsJpegAsync([], CancellationToken.None);
Assert.Throws<InvalidOperationException>(() => StaTestThread.WaitFor(noMonitors));
Assert.Equal([0x11u, 0u, 0x11u, 0u], affinities);

// CompanionScreenCaptureTests, [Trait("Category", "RealDesktop")], StaTestThread.Run + SetThreadDpiAwarenessContext(-4):
// DuringTheFirstTour_AnotherProgramSeesTheOverlay_ButPointlingsOwnCaptureNever
//   a magenta CursorOverlayWindow on Monitors[0] (as the test at line 148); SetFirstTourShowing(true); Show();
//   up to 10 tries { WaitForComposition(); seen = MagentaFraction(PlainGdiScreenshot(monitor)); }  Assert.True(seen > 0.9);
//   10 times { var own = CaptureAllScreensAsJpegAsync([monitor], CancellationToken.None); StaTestThread.WaitFor(own);
//              Assert.True(MagentaFraction(own.Result[0].JpegImageBytes) < 0.01); }
//   SetFirstTourShowing(false); WaitForComposition(); Assert.True(MagentaFraction(PlainGdiScreenshot(monitor)) < 0.01);
```
  `PlainGdiScreenshot` is a new private helper standing in for another program's screenshot: inside `Task.Run` it sets
  the DPI context, then calls `CaptureMonitorBitmapWithGdi` (a plain `CopyFromScreen`), `ComputeScreenshotSize` and
  `EncodeDownscaledJpegAsync`.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~ScreenCaptureCoverageTests|FullyQualifiedName~CompanionScreenCaptureTests"`.
  Expected: the affinities list is empty; the real-desktop test finds magenta in Pointling's own capture.
- [ ] **Step 3: Implement.** `using IDisposable? pointlingWindowsShownAgainAfterCapture = CaptureExclusion.HideDuringOwnCapture();`
  as the first statement of `CaptureAllScreensAsJpegAsync` (so the no-monitor error also restores), and in `Sample`
  after the empty-area check, just before `return CaptureGreyPixels(...)`. No `ConfigureAwait(false)`: the restore must
  run back on the UI thread. Doc lines: during the first tour each capture hides Pointling's windows first.
  AGENTS.md:64: replace "Pointling's overlays and panel set `WDA_EXCLUDEFROMCAPTURE`…" with one sentence: the
  registered windows and their per-UI-thread owner; hidden except while the first tour is open; every own capture (the
  screen capture and the settle sample) hides them, waits two `DwmFlush` frames (200 ms cap), captures, then shows them
  again; the meeting window only ever calls `Exclude`; `MeetingWindowCapture` captures one window and needs nothing.
- [ ] **Step 4: Run it and see it pass.** The filter (the real-desktop test passes on the owner's PC), then the full gate.
  If the real-desktop test ever finds Pointling's windows in its own capture, or every capture hits the 200 ms cap,
  stop and report instead of tuning; the fallback is waiting on the compositor's frame count
  (`DwmGetCompositionTimingInfo`).
- [ ] **Step 5: Commit.** `git add` both ScreenCapture files, both test files and `AGENTS.md`; message "Hide Pointling
  from its own screenshots while the first tour shows it".

### Task D4: The first tour turns screen sharing on, and any end turns it off for good

**Files:** Modify `windows/Clicky.Windows/Guide/ClickyGuide.cs` (the constructor, `OfferFirstRun`, `ShowMeAround`, as Part
C leaves them). Test `GuidePresenterTests.cs`. Docs `docs/windows-guide.md` (the privacy paragraph, line 389 on main) and
`AGENTS.md:65`.

**Interfaces:** Consumes `SetFirstTourShowing` (D1), `GuideRunner.Closed`, `GuideTrigger.FirstRun` and `GuideTrigger.Tray`.

- [ ] **Step 1: Write the failing test** `TheFirstTour_ShowsPointlingInScreenShares_UntilItEnds_AndATrayTourNever` (STA):
  two guides built like the test at lines 370-375, on stores in separate subfolders, an empty `ConversationLog`, and a
  recorder window registered first.
```csharp
first.OfferFirstRun(history);  first.Runner.Close();       // "Later" on the very first card
first.ShowMeAround();          first.Runner.Close();       // reopened from the tray: stays hidden
second.OfferFirstRun(history); second.ShowMeAround();      // a tray restart ends it
Assert.True(second.Runner.IsOpen); second.Runner.Close();
Assert.Equal([0x11u, 0u, 0x11u, 0u, 0x11u], testWindowAffinities);
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuidePresenterTests"`. Expected: the list is
  `[17]` only.
- [ ] **Step 3: Implement**
  - Constructor, after `Progress.Track(...)`: `Runner.Closed += (_, _) => Overlay.CaptureExclusion.SetFirstTourShowing(false);`
    (×, Later, Done or Skip on the last card).
  - `OfferFirstRun`: return early unless `ShouldOfferFirstRun`; then `SetFirstTourShowing(true)` before
    `Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun)`, so the card opens already visible. Comment: only the
    very first tour shows Pointling in screen shares.
  - `ShowMeAround`: `SetFirstTourShowing(false)` before `Runner.Start` (Start doesn't raise `Closed` for a tour already
    open). Pointling exiting needs no code; diverts call neither method.
  - windows-guide.md privacy paragraph: "Pointling's cursor, drawings, cards and panel are left out of screenshots and
    screen sharing, except during the very first tour after installing: while it's open they show when you share your
    whole screen, so someone helping you can follow. Once it ends (finished, skipped or closed) they're hidden for
    good, also in Show me around. The meeting notes window never shows, and Pointling's own screenshots never include
    its windows."
  - AGENTS.md:65: "excluded from capture" becomes "excluded from capture outside the first-run tour (see Screen capture)".
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate at 100%. The real-app check is Phase 6 step 2.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Guide/ClickyGuide.cs windows/Clicky.Windows.Tests/GuidePresenterTests.cs docs/windows-guide.md AGENTS.md`,
  message "Show Pointling in screen shares during the very first tour only".

Notes: a Pointling capture started off the UI thread during the tour wouldn't hide anything; none exists, and the class
comment says so. If someone quits Pointling without touching the very first card, the next launch offers the tour again
(as today) and that tour shows too, matching the spec ("saved as soon as the user acts on or closes the first card").
During the tour a walkthrough samples every 150 ms, so viewers of the share see Pointling's windows blink; the spec
accepts that.
