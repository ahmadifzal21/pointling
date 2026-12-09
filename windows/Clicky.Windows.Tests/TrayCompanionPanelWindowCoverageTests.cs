using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Clicky.Windows.Agents;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>
/// The companion panel driven through its controls. The mouse hook, Escape hotkey and editor launches are faked, and the
/// panel stays off-screen (no monitor found, so it is never moved from -32000) except in the one placement test.
/// </summary>
[Collection("Tray process launches")]
public sealed class TrayCompanionPanelWindowCoverageTests
{
    private const int LeftButtonDown = 0x0201;
    private const int RightButtonDown = 0x0204;
    private const int MiddleButtonDown = 0x0207;
    private const int MouseMove = 0x0200;
    private const int HotKeyMessage = 0x0312;
    private const int EscapeHotKeyId = 0xC11C;

    [Fact]
    public void NewPanel_ShowsTheConfiguration() => RunWithPanel(rig =>
    {
        CompanionPanelWindow panel = rig.Panel;

        Assert.True(Segment(panel, "Answer", "Claude").IsChecked);
        Assert.False(Segment(panel, "Answer", "Codex").IsChecked);
        Assert.True(Segment(panel, "Claude", "Sonnet").IsChecked);
        Assert.Equal(Visibility.Visible, PickerRow(panel, "Claude").Visibility);
        Assert.Equal(Visibility.Collapsed, PickerRow(panel, "Codex").Visibility); // Only the answering backend's own row shows.
        Assert.Equal(Visibility.Collapsed, panel.ConfigurationErrorBanner.Visibility);
        Assert.Equal("Complex questions (why, explain, fix, plan…) go to Codex. Change it with jobRouting.complex in the config file.",
            RoutingNote(panel).Text);
        Assert.Equal(Visibility.Visible, RoutingNote(panel).Visibility);
        Assert.Equal("Ctrl + Alt", panel.PushToTalkShortcutRun.Text);
        Assert.Contains("AltGr", panel.ShortcutNoteTextBlock.Text);
        Assert.Equal(Visibility.Visible, panel.ShortcutNoteTextBlock.Visibility);
        Assert.True(panel.ShowClickyToggle.IsChecked);
        Assert.False(panel.StartWithWindowsToggle.IsChecked);
        Assert.Equal("The blue cursor stays on screen.", panel.ShowClickyDescriptionTextBlock.Text);
        Assert.Equal("Active", panel.StatusTextBlock.Text); // The cursor is always shown by default, and nothing is happening.
        Assert.Equal(Visibility.Collapsed, panel.JobsSection.Visibility);
    }, """{"jobRouting":{"complex":"codex-cli"}}""");

    [Fact]
    public void BrokenConfigFile_ShowsTheErrorBanner() => RunWithPanel(rig =>
    {
        Assert.Equal(Visibility.Visible, rig.Panel.ConfigurationErrorBanner.Visibility);
        Assert.StartsWith("clicky.config.json couldn't be read, so Pointling is using defaults", rig.Panel.ConfigurationErrorTextBlock.Text);
        Assert.Contains(rig.Store.ConfigurationLoadErrorMessage!, rig.Panel.ConfigurationErrorTextBlock.Text);
    }, configurationFileText: "{ not json");

    [Fact]
    public void AConfigFileThatCantBeSaved_ShowsTheBanner_UntilASaveWorks() => RunWithPanel(rig =>
    {
        File.SetAttributes(rig.Store.ConfigurationFilePath, FileAttributes.ReadOnly);
        try
        {
            rig.Panel.ShowClickyToggle.IsChecked = false; // A click handler: the failed save no longer escapes it.
            Assert.Equal(Visibility.Visible, rig.Panel.ConfigurationErrorBanner.Visibility);
            Assert.StartsWith("Pointling couldn't save clicky.config.json", rig.Panel.ConfigurationErrorTextBlock.Text);
        }
        finally { File.SetAttributes(rig.Store.ConfigurationFilePath, FileAttributes.Normal); }

        rig.Panel.ShowClickyToggle.IsChecked = true;
        Assert.Equal(Visibility.Collapsed, rig.Panel.ConfigurationErrorBanner.Visibility);
    });

    [Fact]
    public void ChoosingASegment_SavesIt_AndTheRowsFollow() => RunWithPanel(rig =>
    {
        CompanionPanelWindow panel = rig.Panel;

        Segment(panel, "Answer", "Codex").IsChecked = true;

        Assert.Equal(ChatBackendKind.CodexCli, rig.Store.CurrentConfiguration.JobRouting.Answer);
        Assert.Contains("\"answer\": \"codex-cli\"", File.ReadAllText(rig.Store.ConfigurationFilePath));
        Assert.False(Segment(panel, "Answer", "Claude").IsChecked);
        Assert.Equal(Visibility.Collapsed, PickerRow(panel, "Claude").Visibility);
        Assert.Equal(Visibility.Visible, PickerRow(panel, "Codex").Visibility);
        Assert.Equal(Visibility.Collapsed, RoutingNote(panel).Visibility); // Complex is Codex too, so there's no routing to mention.
        Assert.Equal("", RoutingNote(panel).Text);
    });

    [Fact]
    public void UncheckingTheChosenSegment_KeepsItChosen_AndSavesNothing() => RunWithPanel(rig =>
    {
        ToggleButton claudeSegment = Segment(rig.Panel, "Answer", "Claude");

        claudeSegment.IsChecked = false;

        Assert.True(claudeSegment.IsChecked);
        Assert.Equal(0, rig.ConfigurationChangeCount);
        Assert.Equal(ChatBackendKind.ClaudeCodeCli, rig.Store.CurrentConfiguration.JobRouting.Answer);
    });

    [Fact]
    public void ConfigChanges_UpdateTheShortcutAndToggles() => RunWithPanel(rig =>
    {
        rig.Store.UpdateAndSave(configuration =>
        {
            configuration.PushToTalkShortcut = "ctrl+shift+space";
            configuration.IsClickyCursorAlwaysVisible = false;
            configuration.StartWithWindows = true;
        });

        Assert.Equal("Ctrl + Shift + Space", rig.Panel.PushToTalkShortcutRun.Text);
        Assert.Equal(Visibility.Collapsed, rig.Panel.ShortcutNoteTextBlock.Visibility);
        Assert.Equal("", rig.Panel.ShortcutNoteTextBlock.Text);
        Assert.False(rig.Panel.ShowClickyToggle.IsChecked);
        Assert.True(rig.Panel.StartWithWindowsToggle.IsChecked);
        Assert.Equal("The cursor only appears while you talk to Pointling.", rig.Panel.ShowClickyDescriptionTextBlock.Text);
        Assert.Equal(1, rig.ConfigurationChangeCount); // Following the config moved the switches without saving again.
    });

    [Fact]
    public void FlippingTheSwitches_SavesTheSettings() => RunWithPanel(rig =>
    {
        rig.Panel.ShowClickyToggle.IsChecked = false;
        rig.Panel.StartWithWindowsToggle.IsChecked = true;

        Assert.False(rig.Store.CurrentConfiguration.IsClickyCursorAlwaysVisible);
        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows);
        Assert.Equal(2, rig.ConfigurationChangeCount);
        Assert.Equal("The cursor only appears while you talk to Pointling.", rig.Panel.ShowClickyDescriptionTextBlock.Text);
    });

    [Theory]
    [InlineData(false, CompanionVoiceState.Listening, "Ready", "DS.TextTertiary")]
    [InlineData(true, CompanionVoiceState.Idle, "Active", "DS.Success")]
    [InlineData(true, CompanionVoiceState.Processing, "Thinking", "DS.Blue400")]
    public void CompanionStatus_SetsTheTextAndDotColor(bool isCursorOverlayVisible, CompanionVoiceState voiceState, string statusText, string brushKey) =>
        RunWithPanel(rig =>
        {
            rig.Panel.SetCompanionStatus(isCursorOverlayVisible, voiceState);

            Color expectedColor = ((SolidColorBrush)rig.Panel.FindResource(brushKey)).Color;
            Assert.Equal(statusText, rig.Panel.StatusTextBlock.Text);
            Assert.Equal(expectedColor, ((SolidColorBrush)rig.Panel.StatusDot.Fill).Color);
            Assert.Equal(expectedColor, rig.Panel.StatusDotGlow.Color);
        });

    [Fact]
    public void VoiceNote_ShowsOnlyWhenThereIsOne() => RunWithPanel(rig =>
    {
        rig.Panel.SetVoiceNote("Heard: where is the export button");
        Assert.Equal(("Heard: where is the export button", Visibility.Visible), (rig.Panel.VoiceNoteTextBlock.Text, rig.Panel.VoiceNoteTextBlock.Visibility));

        rig.Panel.SetVoiceNote("");
        Assert.Equal(Visibility.Collapsed, rig.Panel.VoiceNoteTextBlock.Visibility);
    });

    [Fact]
    public void UpdateRow_ShowsOnceAnUpdateIsReady_RestartAsksTheApp_AndWaitingHidesTheButton() => RunWithPanel(rig =>
    {
        Assert.Equal(Visibility.Collapsed, rig.Panel.UpdateRow.Visibility);
        ClickButton(rig.Panel.RestartToUpdateButton); // Nobody listening yet: nothing happens.
        int restartRequests = 0;
        rig.Panel.RestartToUpdateRequested += () => restartRequests++;

        rig.Panel.ShowUpdateReady("1.2.3");
        Assert.Equal((Visibility.Visible, Visibility.Visible), (rig.Panel.UpdateRow.Visibility, rig.Panel.RestartToUpdateButton.Visibility));
        Assert.Equal("Pointling 1.2.3 is ready. Restart now?", rig.Panel.UpdateTextBlock.Text);
        ClickButton(rig.Panel.RestartToUpdateButton);
        Assert.Equal(1, restartRequests);

        rig.Panel.ShowUpdateWaiting("meeting notes are running");
        Assert.Equal("Pointling restarts to update once it's free (meeting notes are running).", rig.Panel.UpdateTextBlock.Text);
        Assert.Equal(Visibility.Collapsed, rig.Panel.RestartToUpdateButton.Visibility);
    });

    [Fact]
    public void Jobs_ShowTheNewestSixFirst_AndHideWhenThereAreNone() => RunWithPanel(rig =>
    {
        List<AgentJob> jobs = [.. Enumerable.Range(1, 8).Select(jobNumber => new AgentJob($"j{jobNumber}", $"Job {jobNumber}", "task", "folder"))];
        jobs[7].Status = AgentJobStatus.Done;

        rig.Panel.SetJobs(jobs);
        Assert.Equal(Visibility.Visible, rig.Panel.JobsSection.Visibility);
        Assert.Equal(["j8  Job 8 — Done", "j7  Job 7 — Working", "j6  Job 6 — Working", "j5  Job 5 — Working", "j4  Job 4 — Working", "j3  Job 3 — Working"],
            rig.Panel.JobsTextBlock.Text.Split('\n'));

        rig.Panel.SetJobs([]);
        Assert.Equal(Visibility.Collapsed, rig.Panel.JobsSection.Visibility);
    });

    [Fact]
    public void TrayClick_OpensThePanelWithTheHookAndEscape_AndASecondClickClosesIt() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        Assert.True(rig.Panel.IsVisible);
        Assert.Equal([14], rig.InstalledHookIds); // WH_MOUSE_LL
        Assert.Equal([(PanelHandle(rig.Panel), EscapeHotKeyId, 0x4000u, 0x1Bu)], rig.RegisteredHotKeys);
        Assert.True(WindowRect(rig.Panel).Left < -30000); // No monitor was found, so the panel was not moved on screen.

        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        Assert.False(rig.Panel.IsVisible);
        Assert.Equal([FakeMouseHookHandle], rig.RemovedHooks);
    });

    [Fact]
    public void ReopeningWhileStillHooked_KeepsTheOneHook() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        rig.Panel.Hide(); // Hidden without the panel's own hide, so the hook is still in place.
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        Assert.True(rig.Panel.IsVisible);
        Assert.Single(rig.InstalledHookIds);
        Assert.Equal(2, rig.RegisteredHotKeys.Count);
        rig.Panel.HidePanel();
    });

    [Fact]
    public void OutsideClick_HidesThePanel_AndTheTrayClickRightAfterItIsIgnored() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        NativeRect panelRect = WindowRect(rig.Panel);

        Assert.Equal(IntPtr.Zero, SendHookClick(rig, LeftButtonDown, panelRect.Left - 5, panelRect.Top + 5));
        StaTestThread.DrainDispatcher();
        Assert.False(rig.Panel.IsVisible);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100)); // The click that hid it lands on the icon: don't reopen.
        Assert.False(rig.Panel.IsVisible);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        Assert.True(rig.Panel.IsVisible);
        rig.Panel.HidePanel();
    });

    [Fact]
    public void AnyButtonOutsideThePanel_HidesIt() => RunWithPanel(rig =>
    {
        (int MouseMessage, int OffsetX, int OffsetY)[] outsideClicks =
        [
            (RightButtonDown, -5, 5), // Left of the panel.
            (MiddleButtonDown, 5, -5), // Above it.
            (LeftButtonDown, 1000, 5), // Right of it.
            (LeftButtonDown, 5, 2000) // Below it.
        ];

        foreach ((int mouseMessage, int offsetX, int offsetY) in outsideClicks)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
            NativeRect panelRect = WindowRect(rig.Panel);

            SendHookClick(rig, mouseMessage, panelRect.Left + offsetX, panelRect.Top + offsetY);
            StaTestThread.DrainDispatcher();

            Assert.False(rig.Panel.IsVisible, $"Message {mouseMessage} at ({offsetX}, {offsetY}) from the panel's corner didn't hide it.");
        }
    });

    [Fact]
    public void AHookCallThatThrows_IsTraced_AndStillPassedOn() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        using ThreadTraceCapture traceCapture = new();

        // No mouse data to read: reading it throws, as running out of memory would.
        IntPtr result = rig.HookCallback!(0, new IntPtr(LeftButtonDown), IntPtr.Zero);

        Assert.Equal(IntPtr.Zero, result); // CallNextHookEx's answer with no hook handle.
        Assert.Single(traceCapture.Messages, message => message.Contains("Panel mouse hook failed"));
        Assert.True(rig.Panel.IsVisible);
        rig.Panel.HidePanel();
    });

    [Fact]
    public void ClicksInsideThePanel_MovesAndSkippedHookCalls_KeepItOpen() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        NativeRect panelRect = WindowRect(rig.Panel);

        SendHookClick(rig, LeftButtonDown, panelRect.Left + 20, panelRect.Top + 20);
        SendHookClick(rig, MouseMove, panelRect.Left - 50, panelRect.Top - 50);
        SendHookClick(rig, LeftButtonDown, panelRect.Left - 50, panelRect.Top - 50, hookCode: -1); // Must be passed on untouched.
        StaTestThread.DrainDispatcher();

        Assert.True(rig.Panel.IsVisible);
        rig.Panel.HidePanel();
    });

    [Fact]
    public void ClickAfterThePanelClosed_DoesNothing() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        rig.Panel.Close();
        Assert.Equal([FakeMouseHookHandle], rig.RemovedHooks); // Closing unhooks.

        SendHookClick(rig, LeftButtonDown, -100000, -100000);
        StaTestThread.DrainDispatcher(); // Hiding a closed window would throw here.

        Assert.False(rig.Panel.IsVisible);
    }, closeAtEnd: false);

    [Fact]
    public void EscapeHotKey_HidesThePanel_OtherHotKeysDoNot() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        SendMessage(PanelHandle(rig.Panel), HotKeyMessage, new IntPtr(EscapeHotKeyId + 1), IntPtr.Zero);
        Assert.True(rig.Panel.IsVisible);

        SendMessage(PanelHandle(rig.Panel), HotKeyMessage, new IntPtr(EscapeHotKeyId), IntPtr.Zero);
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void CaptureExclusionFailure_IsTraced_AndThePanelStillOpens() => RunWithPanel(rig =>
    {
        List<(IntPtr Handle, uint Affinity)> exclusionCalls = [];
        rig.Panel.ExcludeFromCapture = (windowHandle, displayAffinity) =>
        {
            exclusionCalls.Add((windowHandle, displayAffinity));
            return false;
        };
        using RecordingTraceListener traceListener = new();

        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        Assert.True(rig.Panel.IsVisible);
        Assert.Equal([(PanelHandle(rig.Panel), 0x11u)], exclusionCalls); // WDA_EXCLUDEFROMCAPTURE
        Assert.Contains(traceListener.Messages, message => message.Contains("Could not exclude the Pointling panel from screen capture:"));
        rig.Panel.HidePanel();
    });

    [Fact]
    [Trait("Category", "RealDesktop")] // Needs a monitor taller than the panel: a CI runner's 1024x768 screen has 720 px for a 728 px panel.
    public void RealMonitor_PlacesThePanelInsideTheWorkArea_AndAgainWhenItGrows() => RunWithPanel(rig =>
    {
        rig.Panel.FindMonitor = rig.RealFindMonitor;
        System.Drawing.Rectangle monitorBounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        System.Drawing.Point trayClickPoint = new(monitorBounds.Right - 40, monitorBounds.Bottom - 10);

        rig.Panel.TogglePanel(trayClickPoint);
        NativeRect placedRect = WindowRect(rig.Panel);
        System.Drawing.Rectangle workArea = System.Windows.Forms.Screen.FromPoint(trayClickPoint).WorkingArea;
        Assert.True(placedRect.Left > -30000, "The panel was not moved onto the monitor.");
        AssertInside(workArea, placedRect);

        rig.Panel.Width = 360; // A width change alone doesn't move the panel.
        StaTestThread.DrainDispatcher();
        Assert.Equal(placedRect.Left, WindowRect(rig.Panel).Left);

        rig.Panel.SetVoiceNote(string.Join(" ", Enumerable.Repeat("A long transcript line that wraps.", 12)));
        StaTestThread.DrainDispatcher();
        NativeRect grownRect = WindowRect(rig.Panel);
        Assert.True(grownRect.Bottom - grownRect.Top > placedRect.Bottom - placedRect.Top);
        AssertInside(workArea, grownRect); // Placed again, so a bottom taskbar doesn't cover the grown panel.

        rig.Panel.HidePanel();
        rig.Panel.SetVoiceNote(""); // Shrinking while hidden doesn't place it.
        StaTestThread.DrainDispatcher();
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void DpiScale_ComesFromTheMonitorDpi_OrIsOneWhenThatFails()
    {
        Assert.Equal(1.5, CompanionPanelWindow.ToMonitorDpiScale(getDpiForMonitorResult: 0, monitorDpiX: 144));
        Assert.Equal(1.0, CompanionPanelWindow.ToMonitorDpiScale(getDpiForMonitorResult: unchecked((int)0x80070057), monitorDpiX: 144));
    }

    [Fact]
    public void CloseAndQuitButtons_HideThePanel_AndQuitAsksTheAppToQuit() => RunWithPanel(rig =>
    {
        int quitRequestCount = 0;
        rig.Panel.QuitRequested += () => quitRequestCount++;

        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        ClickButton(PanelButtons(rig.Panel).Single(button => button.ToolTip as string == "Close"));
        Assert.False(rig.Panel.IsVisible);
        Assert.Equal(0, quitRequestCount);

        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        using ConsoleCapture console = new();
        ClickButton(PanelButton(rig.Panel, "Quit Pointling"));
        Assert.False(rig.Panel.IsVisible);
        Assert.Equal(1, quitRequestCount);
        Assert.Contains("shutdown: panel", console.Text);
    });

    [Fact]
    public void OpenConfigFile_HidesThePanel_AndOpensTheFile_OrNotepadWithoutAnEditor() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        ClickButton(PanelButton(rig.Panel, "Open config file"));
        Assert.False(rig.Panel.IsVisible);
        Assert.Equal([(rig.Store.ConfigurationFilePath, "")], rig.StartedProcesses);

        rig.FailFirstProcessStart = true; // No app is associated with .json.
        ClickButton(PanelButton(rig.Panel, "Open config file"));
        Assert.Equal((BackendRoutingPickerRows.NotepadPath, $"\"{rig.Store.ConfigurationFilePath}\""), rig.StartedProcesses[^1]);
        Assert.EndsWith(@"\System32\notepad.exe", BackendRoutingPickerRows.NotepadPath, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public void SettingsButton_HidesThePanel_AndAsksForTheSettingsWindow() => RunWithPanel(rig =>
    {
        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));
        ClickButton(PanelButton(rig.Panel, "Settings")); // Nobody listening yet: nothing happens but the hide.
        Assert.False(rig.Panel.IsVisible);
        int settingsRequestCount = 0;
        rig.Panel.SettingsRequested += () => settingsRequestCount++;

        ClickButton(PanelButton(rig.Panel, "Settings"));

        Assert.Equal(1, settingsRequestCount);
        Assert.DoesNotContain(rig.Panel.BackendPickersSection.Children.OfType<Grid>(), row => row.Children.OfType<TextBlock>().First().Text == "Meetings"); // Tray only.
    });

    [Fact]
    public void OpenMemoryFile_CreatesItOnce_ThenOpensIt() => RunWithPanel(rig =>
    {
        string memoryFilePath = Path.Combine(rig.ConfigurationFolder, "memory.md");

        ClickButton(PanelButton(rig.Panel, "Open memory file"));
        Assert.StartsWith("# What Pointling remembers about you.", File.ReadAllText(memoryFilePath));
        Assert.Equal([(memoryFilePath, "")], rig.StartedProcesses);

        File.WriteAllText(memoryFilePath, "Likes dark mode.\n");
        ClickButton(PanelButton(rig.Panel, "Open memory file"));
        Assert.Equal("Likes dark mode.\n", File.ReadAllText(memoryFilePath)); // An existing file is never overwritten.
        Assert.Equal(2, rig.StartedProcesses.Count);
    });

    [Fact]
    public void JobButtons_OpenTheJobsFolder_AndAskToStopJobs() => RunWithPanel(rig =>
    {
        int stopRequestCount = 0;
        rig.Panel.StopJobsRequested += () => stopRequestCount++;

        ClickButton(PanelButton(rig.Panel, "Open jobs folder"));
        Assert.Empty(rig.StartedProcesses); // No jobs folder yet.

        string jobsFolder = Path.Combine(rig.ConfigurationFolder, "jobs");
        rig.Panel.JobsFolder = jobsFolder;
        ClickButton(PanelButton(rig.Panel, "Open jobs folder"));
        Assert.True(Directory.Exists(jobsFolder));
        Assert.Equal([(jobsFolder, "")], rig.StartedProcesses);
        Assert.True(rig.LastStartedProcess!.IsDisposed); // Explorer keeps running; the handle to it isn't kept.

        rig.ReturnNoProcess = true; // Shell starts that reuse a running Explorer return no process.
        ClickButton(PanelButton(rig.Panel, "Open jobs folder"));
        Assert.Equal(2, rig.StartedProcesses.Count);

        ClickButton(PanelButton(rig.Panel, "Stop running jobs"));
        Assert.Equal(1, stopRequestCount);
    });

    [Fact]
    public void AJobsFolderThatCantBeOpened_IsLogged_InsteadOfClosingPointling() => RunWithPanel(rig =>
    {
        string fileInTheWay = Path.Combine(rig.ConfigurationFolder, "jobs");
        File.WriteAllText(fileInTheWay, "");
        rig.Panel.JobsFolder = fileInTheWay;
        ClickButton(PanelButton(rig.Panel, "Open jobs folder")); // IOException: a file where the folder should be.
        Assert.Empty(rig.StartedProcesses);

        rig.Panel.JobsFolder = Path.Combine(rig.ConfigurationFolder, "jobs2");
        rig.FailFirstProcessStart = true; // Win32Exception: no shell to open it.
        ClickButton(PanelButton(rig.Panel, "Open jobs folder"));
        Assert.Empty(rig.StartedProcesses);
    });

    [Fact]
    public void AnEscapeHotKeyThatAnotherAppHolds_StillOpensThePanel() => RunWithPanel(rig =>
    {
        rig.EscapeHotKeyTaken = true;

        rig.Panel.TogglePanel(new System.Drawing.Point(100, 100));

        Assert.True(rig.Panel.IsVisible);
        Assert.Single(rig.RegisteredHotKeys);
    });

    [Fact]
    public void StopJobsWithoutAListener_DoesNothing() => RunWithPanel(rig =>
    {
        ClickButton(PanelButton(rig.Panel, "Stop running jobs"));
        ClickButton(PanelButton(rig.Panel, "Quit Pointling"));
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void ClosedPanel_StopsFollowingTheConfig() => RunWithPanel(rig =>
    {
        rig.Panel.Close(); // Never shown, so there is no window hook to remove.

        rig.Store.UpdateAndSave(configuration => configuration.JobRouting.Answer = ChatBackendKind.CodexCli);

        Assert.True(Segment(rig.Panel, "Answer", "Claude").IsChecked);
        Assert.Empty(rig.RemovedHooks);
    }, closeAtEnd: false);

    [Fact]
    public void InitializeComponent_RunsOnce() => RunWithPanel(rig =>
    {
        StackPanel pickersSection = rig.Panel.BackendPickersSection;
        int pickerChildCount = pickersSection.Children.Count;

        rig.Panel.InitializeComponent();

        Assert.Same(pickersSection, rig.Panel.BackendPickersSection);
        Assert.Equal(pickerChildCount, pickersSection.Children.Count);
    });

    // ---- helpers ----

    private static readonly IntPtr FakeMouseHookHandle = new(0x5150);

    private static void RunWithPanel(Action<PanelRig> testAction, string? configurationFileText = null, bool closeAtEnd = true) => StaTestThread.Run(() =>
    {
        DesignSystemApplication.EnsureStarted();
        using PanelRig rig = new(configurationFileText);
        try
        {
            testAction(rig);
        }
        finally
        {
            if (closeAtEnd) rig.Panel.Close();
        }
    });

    private static ToggleButton Segment(CompanionPanelWindow panel, string rowTitle, string optionLabel) =>
        PickerRow(panel, rowTitle).Children.OfType<Border>().Single().Child is UniformGrid segments
            ? segments.Children.OfType<ToggleButton>().Single(segment => (string)segment.Content == optionLabel)
            : throw new InvalidOperationException("No segments");

    private static Grid PickerRow(CompanionPanelWindow panel, string rowTitle) =>
        panel.BackendPickersSection.Children.OfType<Grid>().Single(row => row.Children.OfType<TextBlock>().Single().Text == rowTitle);

    private static TextBlock RoutingNote(CompanionPanelWindow panel) => panel.BackendPickersSection.Children.OfType<TextBlock>().Single();

    private static IEnumerable<Button> PanelButtons(CompanionPanelWindow panel) => FindDescendants<Button>(panel.PanelCard);

    private static Button PanelButton(CompanionPanelWindow panel, string text) =>
        PanelButtons(panel).Single(button => button.Content is TextBlock label && label.Text == text);

    private static IEnumerable<T> FindDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is not DependencyObject childObject) continue;
            if (childObject is T match) yield return match;
            foreach (T descendant in FindDescendants<T>(childObject)) yield return descendant;
        }
    }

    private static void ClickButton(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static IntPtr PanelHandle(CompanionPanelWindow panel) => new WindowInteropHelper(panel).Handle;

    private static NativeRect WindowRect(CompanionPanelWindow panel)
    {
        Assert.True(GetWindowRect(PanelHandle(panel), out NativeRect windowRect));
        return windowRect;
    }

    private static void AssertInside(System.Drawing.Rectangle workArea, NativeRect windowRect)
    {
        // The window includes a transparent shadow margin that may overlap the taskbar by a few pixels.
        const int ShadowAllowance = 40;
        Assert.True(windowRect.Left >= workArea.Left - ShadowAllowance && windowRect.Right <= workArea.Right + ShadowAllowance
            && windowRect.Top >= workArea.Top - ShadowAllowance && windowRect.Bottom <= workArea.Bottom + ShadowAllowance,
            $"Panel ({windowRect.Left},{windowRect.Top},{windowRect.Right},{windowRect.Bottom}) is outside the work area {workArea}.");
    }

    private static IntPtr SendHookClick(PanelRig rig, int mouseMessage, int pointX, int pointY, int hookCode = 0)
    {
        IntPtr mouseDataPointer = Marshal.AllocHGlobal(Marshal.SizeOf<FakeMouseHookData>());
        try
        {
            Marshal.StructureToPtr(new FakeMouseHookData { X = pointX, Y = pointY }, mouseDataPointer, fDeleteOld: false);
            return rig.HookCallback!(hookCode, new IntPtr(mouseMessage), mouseDataPointer);
        }
        finally
        {
            Marshal.FreeHGlobal(mouseDataPointer);
        }
    }

    private sealed class PanelRig : IDisposable
    {
        public readonly string ConfigurationFolder = Path.Combine(Path.GetTempPath(), "clicky-panel-test-" + Guid.NewGuid().ToString("N"));
        public readonly ClickyConfigurationStore Store;
        public readonly CompanionPanelWindow Panel;
        public readonly ManualClock Clock = new();
        public readonly Func<CompanionPanelWindow.NativePoint, uint, IntPtr> RealFindMonitor;
        public readonly List<int> InstalledHookIds = [];
        public readonly List<IntPtr> RemovedHooks = [];
        public readonly List<(IntPtr Handle, int Id, uint Modifiers, uint VirtualKey)> RegisteredHotKeys = [];
        public readonly List<(string FileName, string Arguments)> StartedProcesses = [];
        public CompanionPanelWindow.LowLevelMouseProc? HookCallback;
        public bool FailFirstProcessStart;
        public bool EscapeHotKeyTaken;
        public int ConfigurationChangeCount;
        private readonly Func<ProcessStartInfo, Process?> originalStartProcess = BackendRoutingPickerRows.StartProcess;

        public PanelRig(string? configurationFileText)
        {
            Directory.CreateDirectory(ConfigurationFolder);
            string configurationFilePath = Path.Combine(ConfigurationFolder, ClickyConfigurationStore.ConfigurationFileName);
            if (configurationFileText is not null) File.WriteAllText(configurationFilePath, configurationFileText);
            Store = ClickyConfigurationStore.LoadOrCreate(configurationFilePath);
            BackendRoutingPickerRows.StartProcess = RecordProcessStart;

            Panel = new CompanionPanelWindow(Store);
            Store.ConfigurationChanged += _ => ConfigurationChangeCount++;
            RealFindMonitor = Panel.FindMonitor;
            Panel.FindMonitor = (_, _) => IntPtr.Zero; // Keeps the panel off-screen.
            Panel.TimeProvider = Clock;
            Panel.InstallMouseHook = (hookId, callback, _, _) =>
            {
                InstalledHookIds.Add(hookId);
                HookCallback = callback;
                return FakeMouseHookHandle;
            };
            Panel.RemoveMouseHook = hookHandle =>
            {
                RemovedHooks.Add(hookHandle);
                return true;
            };
            Panel.RegisterEscapeHotKey = (windowHandle, hotKeyId, modifiers, virtualKey) =>
            {
                RegisteredHotKeys.Add((windowHandle, hotKeyId, modifiers, virtualKey));
                return !EscapeHotKeyTaken;
            };
        }

        private Process? RecordProcessStart(ProcessStartInfo processStartInfo)
        {
            if (FailFirstProcessStart)
            {
                FailFirstProcessStart = false;
                throw new System.ComponentModel.Win32Exception("No application is associated with the specified file.");
            }

            StartedProcesses.Add((processStartInfo.FileName, processStartInfo.Arguments));
            return ReturnNoProcess ? null : LastStartedProcess = new RecordingProcess(); // Never started; only its disposal is checked.
        }

        public RecordingProcess? LastStartedProcess;
        public bool ReturnNoProcess;

        public void Dispose()
        {
            BackendRoutingPickerRows.StartProcess = originalStartProcess;
            Store.Dispose();
            Directory.Delete(ConfigurationFolder, recursive: true);
        }
    }

    private sealed class RecordingProcess : Process
    {
        public bool IsDisposed;

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset utcNow = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan elapsed) => utcNow += elapsed;
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class RecordingTraceListener : TraceListener
    {
        public readonly List<string> Messages = [];
        public RecordingTraceListener() => Trace.Listeners.Add(this);
        public override void Write(string? message) { lock (Messages) Messages.Add(message ?? ""); }
        public override void WriteLine(string? message) => Write(message);
        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FakeMouseHookData
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect windowRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// The panel uses the app-wide design system (App.xaml), so the tests need an Application holding it. There can be one
    /// per process, so it lives on its own background thread, with every brush frozen and style sealed for use from the
    /// tests' threads.
    /// </summary>
    internal static class DesignSystemApplication
    {
        private static readonly Lazy<Exception?> StartFailure = new(StartApplicationThread);

        public static void EnsureStarted()
        {
            if (StartFailure.Value is { } startException) throw new InvalidOperationException("The test Application failed to start.", startException);
        }

        private static Exception? StartApplicationThread()
        {
            if (Application.Current is { } existingApplication)
            {
                return existingApplication.Resources.Contains("DS.Background")
                    ? null
                    : new InvalidOperationException("Another test created an Application without Pointling's design system.");
            }

            Exception? startException = null;
            using ManualResetEventSlim applicationReady = new();
            Thread applicationThread = new(() =>
            {
                try
                {
                    Application application = new() { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    ResourceDictionary designSystem = new() { Source = new Uri("pack://application:,,,/Pointling;component/Tray/ClickyDesignSystem.xaml") };
                    foreach (object resource in designSystem.Values)
                    {
                        if (resource is Freezable freezable && freezable.CanFreeze) freezable.Freeze();
                        else if (resource is Style style) style.Seal();
                    }
                    application.Resources = designSystem;
                }
                catch (Exception exception)
                {
                    startException = exception;
                }

                applicationReady.Set();
                Dispatcher.Run();
            })
            { IsBackground = true, Name = "Tray test Application" };
            applicationThread.SetApartmentState(ApartmentState.STA);
            applicationThread.Start();
            applicationReady.Wait();
            return startException;
        }
    }
}
