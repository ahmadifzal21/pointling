# Part B: meeting notes window (Tasks B1–B5)

Part of `docs/superpowers/plans/2026-12-08-first-run-setup.md`; its Global Constraints apply. Spec Part 5.

What the tasks build on (checked in the code):
- The window is built in code, no XAML. Its colours are its own frozen brushes (`MeetingPanelWindow.cs:65-67`, `:126`,
  `:191`); `DS.HoverOverlay`'s value is `#14FFFFFF`.
- `MeetingController` is `[ExcludeFromCodeCoverage]` (`MeetingController.cs:17`), so panel behaviour is tested on a real
  STA window through `MeetingPanelWindowTests.Rig` (`:12-49`), with Win32 seams passed to the internal constructor
  (`:110`).
- The guide finds Stop & save by its visible text (`GuideMeetingPanel.cs:52-54`) and locates it in
  `GuideTargetResolver.ResolveOwnElement` (`:94-105`).
- The real-app checks for this part are in Phase 6 (owner present). If that check fails, stop and ask the owner; the
  spec's fallback (the pill above the clock) is not built without the owner's answer.
- Ruling after B1's review (commit 9ddc1ce): the source line ("Local (Whisper base.en) ▾") has its own row directly
  under the header, because the header's DockPanel gave Stop & save only what was left (0 DIPs with ✕). The header
  holds the title and elapsed time on the left, Stop & save and – (and B2's ✕) on the right.
  `MeetingPanelWindowTests.TheHeader_KeepsStopAndSaveAndItsButtonsWhole_WithTheLongestSourceAndElapsedTime` must stay
  green as buttons are added: extend it to check every header button. B2's confirm row goes directly under the header,
  above the source row. B2 also gives the header `Background = Brushes.Transparent`, so its empty middle drags the
  window like the title does (the moved source line widened that gap).

### Task B1: Taskbar button and – (Minimize)

**Files:** Modify `windows/Clicky.Windows/Meeting/MeetingPanelWindow.cs` (`:65-67` brushes, `:120`
`ShowInTaskbar = false`, `:127-134` header, `:504` extended styles, `:532-534` constants). Test
`windows/Clicky.Windows.Tests/MeetingPanelWindowTests.cs`: a `Named` helper on the Rig (`:12-49`), the new test, the
user32 imports `GetWindowLongW`, `IsIconic`, `ShowWindow`, `GetForegroundWindow` and `GetActiveWindow` (as
`CursorOverlayWindowTests.cs:428-441` does), usings `System.Windows.Interop`, `System.Windows.Media`,
`System.Runtime.InteropServices`. Modify `docs/windows-guide.md` (a new subsection after `:182`) and `AGENTS.md:60`.

**Interfaces:** Produces `private static Button HeaderGlyphButton(string glyph, string name, Brush hoverForeground, Action onClick)`
(B2 reuses it) and a button whose screen reader name is "Minimize meeting notes".

- [ ] **Step 1: Write the failing test**
```csharp
public Button Named(string name) => Descendants<Button>(Panel).Single(button => AutomationProperties.GetName(button) == name); // Rig
private static Color HoverForeground(Button button) => ((SolidColorBrush)button.Template.Triggers.OfType<Trigger>()
    .Single(trigger => trigger.Property == UIElement.IsMouseOverProperty).Setters.OfType<Setter>()
    .Single(setter => setter.Property == Control.ForegroundProperty).Value).Color;

[Fact] public void Minimize_SendsTheWindowToItsTaskbarButton_WithoutTakingFocus_AndItComesBackWhereItWas() => StaTestThread.Run(() =>
{
    Rig rig = new();
    IntPtr handle = new WindowInteropHelper(rig.Panel).Handle;
    Assert.True(rig.Panel.ShowInTaskbar);
    Assert.Equal("Pointling meeting notes", rig.Panel.Title);
    Assert.Equal(0x08000000 | 0x00040000, GetWindowLong(handle, -20) & (0x08000000 | 0x00040000 | 0x80)); // NOACTIVATE+APPWINDOW, no TOOLWINDOW
    Button minimize = rig.Named("Minimize meeting notes");
    Assert.Equal("\uE921", minimize.Content);
    Assert.Equal("Minimize meeting notes", minimize.ToolTip);
    Assert.Equal(Color.FromRgb(0xEC, 0xEE, 0xED), HoverForeground(minimize));
    (double left, double top) = (rig.Panel.Left, rig.Panel.Top);
    IntPtr activeBefore = GetActiveWindow();
    Click(minimize);
    Assert.True(IsIconic(handle));
    Assert.Equal(WindowState.Minimized, rig.Panel.WindowState);
    Assert.Equal(activeBefore, GetActiveWindow());
    Assert.NotEqual(handle, GetForegroundWindow());
    Assert.Empty(rig.Calls); // The notes keep running.
    ShowWindow(handle, 4); // SW_SHOWNOACTIVATE: the taskbar's restore, without activation.
    Assert.Equal(WindowState.Normal, rig.Panel.WindowState);
    Assert.Equal((left, top), (rig.Panel.Left, rig.Panel.Top));
    rig.Panel.Close();
});
```
- [ ] **Step 2: Run it and see it fail.** `cd windows; dotnet test Clicky.Windows.Tests --filter "FullyQualifiedName~MeetingPanelWindowTests"`.
  Expected: `Sequence contains no matching element`.
- [ ] **Step 3: Implement**
  - `:120`: `ShowInTaskbar = true;` with the comment: its taskbar button is how – brings it back.
  - `:504`: replace `WS_EX_TOOLWINDOW` with `WS_EX_APPWINDOW = 0x00040000` (the new constant replaces the one at `:534`).
    Win32 gives a `WS_EX_NOACTIVATE` window a taskbar button only with `WS_EX_APPWINDOW`, and `WS_EX_TOOLWINDOW` takes
    it away. Leave `:505` (`Overlay.CaptureExclusion.Exclude(handle, "meeting panel")`) exactly as it is.
  - A static frozen `HoverWash` brush, `#14FFFFFF`.
  - `HeaderGlyphButton`: Content = glyph; FontFamily `Segoe Fluent Icons, Segoe MDL2 Assets` (as
    `GuideCardWindow.xaml:139`), FontSize 10; Width 28, Margin (4,0,0,0); Foreground `QuietText`, Background
    transparent, Cursor Hand; `Focusable = false` (as `DictationNotepadWindow.cs:346`); ToolTip and
    `AutomationProperties.Name` both `name`. A ControlTemplate built in code: a Border bound to Background, corner
    radius 6, a centred ContentPresenter; triggers IsMouseOver → Background `HoverWash`, Foreground `hoverForeground`;
    IsEnabled false → Opacity 0.4.
  - The – button: `HeaderGlyphButton("\uE921", "Minimize meeting notes", TextBrush, () => WindowState = WindowState.Minimized)`,
    docked `Dock.Right`, added before `stopButton` (`:132`), so the header ends Stop & save, then –.
  - Pointling's icon needs no code: a WPF window without `Icon` uses the exe's icon (`ApplicationIcon`,
    `Clicky.Windows.csproj:32`).
  - `docs/windows-guide.md` after `:182`:
    > ### The meeting notes window
    > Right-click the tray icon > **Start meeting notes** opens a small window at the top right. It never takes the
    > keyboard from your call and never shows in a screen share. **Stop & save** ends the meeting and writes the notes;
    > **Open notes** then opens them. **–** sends the window to the taskbar (its button is **Pointling meeting notes**)
    > while the notes keep running; click that button to bring it back where it was.
  - `AGENTS.md:60`, after "(to the folder Settings names then).": "The panel has a taskbar button, "Pointling meeting
    notes" (`ShowInTaskbar`, `WS_EX_APPWINDOW` instead of `WS_EX_TOOLWINDOW`, still `WS_EX_NOACTIVATE`); its header's –
    minimizes it there while the notes run."
- [ ] **Step 4: Run it and see it pass.** Same command; all tests pass. (The real-app focus and taskbar check is Phase
  6, step 3.)
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Meeting/MeetingPanelWindow.cs windows/Clicky.Windows.Tests/MeetingPanelWindowTests.cs docs/windows-guide.md AGENTS.md`,
  message "Meeting notes window: minimize to its own taskbar button so it can get off the call's buttons".

### Task B2: ✕ asks before a running meeting closes, and is off while saving

**Files:** Modify `MeetingPanelWindow.cs` (`:126` the title's inline red becomes a static `RecordingRed` brush;
`:178-185` a new row after the header; `:470-498` `StopOrOpenNotes`, `ShowSaved`, `ShowSaveFailed`). Modify
`windows/Clicky.Windows/Meeting/MeetingController.cs:57-61` (`Toggle`). Test `MeetingPanelWindowTests.cs` (add
`using Clicky.Windows.Guide;`). Docs: the windows-guide subsection and `AGENTS.md:60`.

**Interfaces:** Produces `public void ShowSaving()` (used by `MeetingController.Toggle`), `internal string? CloseQuestion`
(the row's question while it shows, else null) and a button whose screen reader name is "Close meeting notes".
Consumes `HeaderGlyphButton` (B1), `GuideMeetingPanel.Watch` and `StopId` (unchanged here).

- [ ] **Step 1: Write the failing test**
```csharp
[Fact] public void Close_WhileRunning_AsksInARow_ItsStopAndSaveIsTodays_ThenClosesOnceSaved() => StaTestThread.Run(() =>
{
    Rig rig = new();
    GuideMeetingPanel.Watch(rig.Panel, _ => { }); // As at meeting start. (Task C10 drops the second argument.)
    Button close = rig.Named("Close meeting notes");
    Assert.Equal("\uE8BB", close.Content);
    Assert.Equal("Close meeting notes", close.ToolTip);
    Assert.Equal(Color.FromRgb(0xF2, 0x6D, 0x6D), HoverForeground(close)); // ✕ turns red.
    Click(close);
    Assert.Equal("Stop and save your notes?", rig.Panel.CloseQuestion);
    Assert.Single(Descendants<Button>(rig.Panel), button => AutomationProperties.GetAutomationId(button) == GuideMeetingPanel.StopId); // The tour's target stays the header's.
    Click(rig.Button("Keep running"));
    Assert.Null(rig.Panel.CloseQuestion);
    Assert.Empty(rig.Calls);
    Click(close);
    Click(Descendants<Button>(rig.Panel).Last(button => button.Content as string == "Stop & save"));
    Assert.Equal(["stop"], rig.Calls);
    Assert.Equal("Saving the transcript and writing the notes…", rig.Panel.Status);
    Assert.Null(rig.Panel.CloseQuestion);
    Assert.False(close.IsEnabled);
    rig.Panel.ShowSaved(@"D:\meetings\notes.md");
    Assert.True(rig.Panel.IsVisible); // Stays until ✕ or Open notes.
    Click(close);
    Assert.False(rig.Panel.IsVisible);
    Assert.Empty(rig.Opened);
});

[Fact] public void Close_IsOffWhileSaving_FromTheTrayToo_AndAfterAFailedSaveAsksFirst() => StaTestThread.Run(() =>
{
    Rig rig = new();
    Button close = rig.Named("Close meeting notes");
    rig.Panel.ShowSaving(); // The tray's Stop meeting notes.
    Assert.False(close.IsEnabled);
    Assert.False(rig.Button("Stop & save").IsEnabled);
    rig.Panel.ShowSaveFailed("disk full");
    Assert.True(close.IsEnabled);
    Click(close);
    Assert.Equal("Your notes aren't saved. Close anyway?", rig.Panel.CloseQuestion);
    Click(rig.Button("Keep open"));
    Assert.Null(rig.Panel.CloseQuestion);
    Click(close);
    Click(rig.Button("Close anyway"));
    Assert.False(rig.Panel.IsVisible);
    Assert.Empty(rig.Calls);
});
```
- [ ] **Step 2: Run it and see it fail.** Same filter. Expected: build fails with CS1061 (no `ShowSaving` or
  `CloseQuestion`).
- [ ] **Step 3: Implement**
  - The ✕ is a field: `closeButton = HeaderGlyphButton("\uE8BB", "Close meeting notes", RecordingRed, CloseOrAsk)`,
    `Dock.Right`, added before the – so it is the rightmost button.
  - The row: a collapsed `WrapPanel`, Margin (0,8,0,0), right after `header` (`:179`), holding `closeQuestionText`
    (TextBrush, size 12), a confirm button `PanelButton("", …)` (`:207`) doing `if (saveFailed) Close(); else StopOrOpenNotes();`,
    and a dismiss button `PanelButton("", …)` that collapses the row. The two row buttons get their labels only when ✕
    asks: `GuideMeetingPanel.Watch` matches `Content: "Stop & save"` at meeting start, so it never tags the row's Stop &
    save.
  - `private void CloseOrAsk()`: if `savedNotesPath` is set, `Close()` without opening them; otherwise fill and show the
    row: after a failed save ("Your notes aren't saved. Close anyway?", "Close anyway", "Keep open"); while running
    ("Stop and save your notes?", "Stop & save", "Keep running").
  - `private bool saveFailed`: set in `ShowSaveFailed`, never reset (after a failure the window can only be saving,
    failed again or saved, and saved is checked first).
  - `public void ShowSaving()`: takes over the two lines at `:479-480`, sets `closeButton.IsEnabled = false` and
    collapses the row; `StopOrOpenNotes` calls it, then `actions.Stop()`.
  - `ShowSaved` (`:490`) and `ShowSaveFailed` (`:497`) set `closeButton.IsEnabled = true`.
  - `MeetingController.cs:59`: `if (run is { } running) { running.Panel?.ShowSaving(); _ = StopAsync(running); }`
    (otherwise a stop from the tray leaves ✕ live during the save; the tray item itself doesn't change).
  - Docs, appended to the subsection: "**✕** asks first while the meeting runs: **Stop & save**, or **Keep running**.
    It's greyed out while the notes save; if saving failed it asks again (**Close anyway** or **Keep open**); once
    they're saved it just closes the window. The tray's **Stop meeting notes** still stops and saves at once."
    `AGENTS.md:60`, appended: "✕ asks in a row while the meeting runs (Stop & save / Keep running), is off while the
    notes save (`ShowSaving`, from the panel or the tray's Stop), asks Close anyway / Keep open after a failed save, and
    closes at once once they're saved."
- [ ] **Step 4: Run it and see it pass.** Same filter; all pass, including the existing `Stop_SavesOnce_…`.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Meeting/MeetingPanelWindow.cs windows/Clicky.Windows/Meeting/MeetingController.cs windows/Clicky.Windows.Tests/MeetingPanelWindowTests.cs docs/windows-guide.md AGENTS.md`,
  message "Meeting notes window: ✕ asks before a running meeting closes and waits out a save".

### Task B3: The taskbar's Close window does what ✕ does

Not in the spec, but needed by its anti-goal ("no meeting lost to a stray click"): the taskbar button from B1 brings a
thumbnail ✕, a "Close window" menu item and Alt+F4, any of which would close the window mid-meeting with no way to
reopen it.

**Files:** Modify `MeetingPanelWindow.cs` (`:518-524` `OnWindowMessage`, constants `:61-62`). Test
`MeetingPanelWindowTests.cs`. Docs: the windows-guide subsection and `AGENTS.md:60`.

**Interfaces:** Consumes `CloseOrAsk` and `closeButton` (B2).

- [ ] **Step 1: Write the failing test**
```csharp
[Fact] public void TheTaskbarsCloseWindow_DoesWhatCloseDoes() => StaTestThread.Run(() =>
{
    Rig rig = new();
    bool handled = false;
    rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled); // WM_SYSCOMMAND, SC_CLOSE
    Assert.True(handled);
    Assert.Equal("Stop and save your notes?", rig.Panel.CloseQuestion);
    handled = false;
    rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF020), IntPtr.Zero, ref handled); // SC_MINIMIZE stays Windows'.
    Assert.False(handled);
    rig.Panel.ShowSaving();
    rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled);
    Assert.True(handled);
    Assert.Null(rig.Panel.CloseQuestion); // Off while saving, like ✕.
    rig.Panel.ShowSaved(@"D:\meetings\notes.md");
    rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled);
    Assert.False(rig.Panel.IsVisible);
});
```
- [ ] **Step 2: Run it and see it fail.** Same filter. Expected: the first `Assert.True(handled)` fails.
- [ ] **Step 3: Implement.** First line of `OnWindowMessage`:
  `if (message == WmSysCommand && (wParam.ToInt32() & 0xFFF0) == ScClose) { handled = true; if (closeButton.IsEnabled) CloseOrAsk(); return IntPtr.Zero; }`,
  constants `WmSysCommand = 0x0112`, `ScClose = 0xF060`. Intercept SC_CLOSE, not WM_CLOSE: `Window.Close()` sends
  WM_CLOSE itself, so the window's own closes stay untouched. Docs: append "The taskbar button's **Close window** does
  what ✕ does."; `AGENTS.md:60` append "The taskbar's Close window and Alt+F4 (`SC_CLOSE`) do what ✕ does."
- [ ] **Step 4: Run it and see it pass.** The filter passes. (Phase 6 checks the real taskbar's Close window.)
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Meeting/MeetingPanelWindow.cs windows/Clicky.Windows.Tests/MeetingPanelWindowTests.cs docs/windows-guide.md AGENTS.md`,
  message "Meeting notes window: the taskbar's Close window asks like ✕".

### Task B4: A suggestion ready while minimized flashes the taskbar button

**Files:** Modify `MeetingPanelWindow.cs` (`:105-114` constructors, `:419-425` `ShowSuggestion`, a new `OnStateChanged`
override, `:526-539` the wrapper and the `FlashWindowEx` import). Tests: `MeetingPanelWindowTests.cs` Rig `:26-42`,
`windows/Clicky.Windows.Tests/MeetingPanelDevicesTests.cs:14-15`,
`windows/Clicky.Windows.Tests/GuideDictateAndMeetingsTests.cs:111-112`. Docs and `AGENTS.md:60` and `:157`.

**Interfaces:** Produces the internal constructor
`MeetingPanelWindow(MeetingPanelActions actions, Func<IntPtr, bool> registerHotkey, Action<IntPtr> unregisterHotkey, Action<IntPtr, bool> setTaskbarButtonFlashing)`.

- [ ] **Step 1: Write the failing test.** The Rig gets `public List<(IntPtr Handle, bool IsFlashing)> Flashes { get; } = [];`
  and passes `setTaskbarButtonFlashing: (handle, isFlashing) => Flashes.Add((handle, isFlashing))`; the other two
  callers pass `(_, _) => { }`.
```csharp
[Fact] public void AnAnswerReadyWhileMinimized_FlashesTheTaskbarButton_UntilTheWindowIsBack() => StaTestThread.Run(() =>
{
    Rig rig = new();
    IntPtr handle = new WindowInteropHelper(rig.Panel).Handle;
    MeetingSuggestion ready = new(1, MeetingSuggestionKind.Automatic, Line("Speaker 1", "What's the budget?")) { Text = "About 40k.", State = MeetingSuggestionState.Done };
    rig.Panel.ShowSuggestion(ready); // On screen: nothing to flash.
    Click(rig.Named("Minimize meeting notes"));
    rig.Panel.ShowSuggestion(new(2, MeetingSuggestionKind.Automatic, Line("Speaker 1", "Anything else?"))); // Thinking: may still pass.
    Assert.Empty(rig.Flashes);
    rig.Panel.ShowSuggestion(ready);
    Assert.Equal([(handle, true)], rig.Flashes);
    ShowWindow(handle, 4);
    Assert.Equal([(handle, true), (handle, false)], rig.Flashes);
    rig.Panel.Close();
});
```
- [ ] **Step 2: Run it and see it fail.** Same filter. Expected: CS1739 (no parameter named `setTaskbarButtonFlashing`).
- [ ] **Step 3: Implement**
  - Store the fourth parameter like the hotkey seams; the public constructor (`:105`) passes `SetTaskbarButtonFlashing`.
  - `ShowSuggestion`: `if (suggestion.State == MeetingSuggestionState.Done && WindowState == WindowState.Minimized) setTaskbarButtonFlashing(handle, true);`
    (only Done: Thinking and Streaming can still end as Passed).
  - `protected override void OnStateChanged(EventArgs eventArgs)`: base, then
    `if (WindowState != WindowState.Minimized) setTaskbarButtonFlashing(handle, false);`.
  - `[ExcludeFromCodeCoverage(Justification = "Flashes the real taskbar button; tests pass a fake.")] private static void SetTaskbarButtonFlashing(IntPtr windowHandle, bool isFlashing)`:
    `FlashWindowEx` with `FLASHW_TRAY | FLASHW_TIMER` (0x2 | 0x4) and count 0 to start, `FLASHW_STOP` (0) to stop.
    Stop explicitly on restore: `FLASHW_TIMERNOFG` waits for the window to come to the foreground, and this window never
    does.
  - Docs: the subsection's last clause becomes "click that button (it flashes when a suggested answer is ready) to bring
    it back where it was." `AGENTS.md:60` append "A suggestion that's ready while it's minimized flashes the taskbar
    button (`FlashWindowEx`) until it's restored." `:157`: change `~440` to the file's real line count.
- [ ] **Step 4: Run it and see it pass.** `cd windows; dotnet test Clicky.Windows.Tests --filter "FullyQualifiedName~MeetingPanel|FullyQualifiedName~GuideDictateAndMeetingsTests"`;
  all pass.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Meeting/MeetingPanelWindow.cs windows/Clicky.Windows.Tests/MeetingPanelWindowTests.cs windows/Clicky.Windows.Tests/MeetingPanelDevicesTests.cs windows/Clicky.Windows.Tests/GuideDictateAndMeetingsTests.cs docs/windows-guide.md AGENTS.md`,
  message "Meeting notes window: flash the taskbar button when an answer is ready while minimized".

### Task B5: Guide: an element in a minimized window counts as not found

**Files:** Modify `windows/Clicky.Windows/Guide/GuideTargetResolver.cs:98`. Test `GuideDictateAndMeetingsTests.cs` (the
existing `ShowPanel` `:109-115` and `Everywhere` `:22`). Modify `AGENTS.md:181`.

**Interfaces:** Produces: `Resolve` returns null for any element in a `WindowState.Minimized` window, so the guide's
target check (`ClickyGuide.cs:25`) and `RequiresTarget` steps treat a minimized meeting window as absent. Consumes the –
button (B1).

- [ ] **Step 1: Write the failing test**
```csharp
[Fact] public void StopAndSave_InAMinimizedPanel_IsNotFound() => StaTestThread.Run(() =>
{
    MeetingPanelWindow panel = ShowPanel([]);
    GuideMeetingPanel.Watch(panel, _ => { }); // (Task C10 drops the second argument.)
    GuideTargetResolver resolver = new(() => [panel], () => [Everywhere]);
    GuideTarget stop = GuideTarget.Element(GuideMeetingPanel.StopId);
    Assert.NotNull(resolver.Resolve(stop));
    Descendants<Button>(panel).Single(button => AutomationProperties.GetName(button) == "Minimize meeting notes").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    Assert.Null(resolver.Resolve(stop));
    panel.Close();
});
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideDictateAndMeetingsTests"`. Expected:
  `Assert.Null` fails (WPF keeps a minimized window `IsVisible`, and Windows parks it near (-32000, -32000), inside this
  test's Everywhere monitor). If it already passes, keep the test, skip Step 3's code change and say so in the commit.
- [ ] **Step 3: Implement.** At `:98` add `|| window.WindowState == WindowState.Minimized` before `FindElement`, with the
  comment "minimized: on the taskbar, not on screen". `AGENTS.md:181`: "Pointling's own elements by AutomationId/Name"
  becomes "Pointling's own elements by AutomationId/Name, never in a minimized window".
- [ ] **Step 4: Run it and see it pass.** The filter passes, then the full gate at 100%.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Guide/GuideTargetResolver.cs windows/Clicky.Windows.Tests/GuideDictateAndMeetingsTests.cs AGENTS.md`,
  message "Guide: an element in a minimized window isn't on screen".

Notes for later parts: "Close anyway" lets the meeting go (ruling after B2's review, commit fd1d11f): the controller
releases a meeting whose last save failed when its window closes (`MeetingStop.LastSaveFailed`), so the tray offers
Start meeting notes again; Keep open is the way to retry. Dropping `WS_EX_TOOLWINDOW` puts the window in Alt+Tab and
Task View; Phase 6 checks their thumbnails don't show the notes.
