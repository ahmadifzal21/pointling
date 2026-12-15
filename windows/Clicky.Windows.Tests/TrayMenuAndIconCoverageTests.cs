using System.Diagnostics;
using System.IO;
using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>The tray icon and its right-click menu. Editor launches are recorded and the icon is never added to the real taskbar.</summary>
[Collection("Tray process launches")]
public sealed class TrayMenuAndIconCoverageTests
{
    [Fact]
    public void MenuOptions_SaveTheirChoice_AndTheChecksAndSubmenusFollow() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripMenuItem answerSubmenu = Item(rig.Menu, "Answer with");
        System.Windows.Forms.ToolStripMenuItem codexOption = SubItem(answerSubmenu, "Codex");
        Assert.True(SubItem(answerSubmenu, "Claude").Checked);
        Assert.True(Item(rig.Menu, "Claude model").Available);
        Assert.False(Item(rig.Menu, "Codex model").Available);

        codexOption.PerformClick();

        Assert.Equal(ChatBackendKind.CodexCli, rig.Store.CurrentConfiguration.JobRouting.Answer);
        Assert.True(codexOption.Checked);
        Assert.False(SubItem(answerSubmenu, "Claude").Checked);
        Assert.False(Item(rig.Menu, "Claude model").Available);
        Assert.True(Item(rig.Menu, "Codex model").Available);
        Assert.DoesNotContain(rig.Menu.ContextMenuStrip.Items.Cast<System.Windows.Forms.ToolStripItem>(), item => item.Text!.StartsWith("Config file has errors"));
    });

    [Fact]
    public void StartWithWindowsAndInstantListening_FlipTheirSetting() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripMenuItem startWithWindowsItem = Item(rig.Menu, "Start with Windows");
        System.Windows.Forms.ToolStripMenuItem instantListeningItem = Item(rig.Menu, "Instant listening (keeps the microphone on)");
        bool instantListeningBefore = rig.Store.CurrentConfiguration.Voice.InstantListening;

        startWithWindowsItem.PerformClick();
        instantListeningItem.PerformClick();

        Assert.True(rig.Store.CurrentConfiguration.StartWithWindows);
        Assert.True(startWithWindowsItem.Checked);
        Assert.Equal(!instantListeningBefore, rig.Store.CurrentConfiguration.Voice.InstantListening);
        Assert.Equal(!instantListeningBefore, instantListeningItem.Checked);
    });

    [Fact]
    public void ActionItems_CallTheirActions_AndQuitSaysWhereItCameFrom() => RunWithMenu(rig =>
    {
        using ConsoleCapture console = new();
        foreach (string itemText in new[] { "Ask about my screen…", "Test pointing", "Speak test line", "Save debug screenshots", "Quit Pointling" })
            Item(rig.Menu, itemText).PerformClick();

        Assert.Equal(["ask", "pointing", "speak", "screenshots", "quit"], rig.RequestedActions);
        Assert.Contains("shutdown: tray", console.Text);
    });

    [Fact]
    public void AboutPointling_ShowsTheNotAffiliatedLinesReadOnly() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripMenuItem aboutItem = Item(rig.Menu, "About Pointling");

        Assert.Equal(TrayContextMenu.AboutLines, aboutItem.DropDownItems.Cast<System.Windows.Forms.ToolStripItem>().Select(item => item.Text));
        Assert.All(aboutItem.DropDownItems.Cast<System.Windows.Forms.ToolStripItem>(), item => Assert.False(item.Enabled));
        Assert.Contains("not made by, affiliated with or endorsed by Humansongs, Inc. or HeyClicky", TrayContextMenu.AboutLines[1]);
        Assert.Equal("Licence: MIT. Models keep their own licences (see CREDITS.md).", TrayContextMenu.AboutLines[2]);
    });

    [Fact]
    public void TheMenuAndItsSubmenus_OpenHiddenFromScreenShares() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ContextMenuStrip menu = rig.Menu.ContextMenuStrip;
        System.Windows.Forms.ToolStripMenuItem aboutItem = Item(rig.Menu, "About Pointling");
        try
        {
            menu.Show(new System.Drawing.Point(0, 0));
            aboutItem.ShowDropDown();

            Assert.Equal(0x11u, OverlayCaptureExclusionTests.ReadAffinity(menu.Handle));
            Assert.Equal(0x11u, OverlayCaptureExclusionTests.ReadAffinity(aboutItem.DropDown.Handle));
        }
        finally
        {
            menu.Close();
        }
    });

    [Fact]
    public void OpenConfigFile_OpensItInTheEditor_OrNotepadWithoutOne() => RunWithMenu(rig =>
    {
        Item(rig.Menu, "Open config file").PerformClick();
        rig.FailNextProcessStart = true;
        Item(rig.Menu, "Open config file").PerformClick();

        Assert.Equal([(rig.Store.ConfigurationFilePath, "", true), (BackendRoutingPickerRows.NotepadPath, $"\"{rig.Store.ConfigurationFilePath}\"", true)], rig.StartedProcesses);
    });

    [Fact]
    public void BrokenConfigFile_AddsADisabledErrorLine() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripItem errorItem = Item(rig.Menu, "Config file has errors — using defaults");
        Assert.False(errorItem.Enabled);
    }, configurationFileText: "{ not json");

    [Fact]
    public void DisposedMenu_StopsFollowingTheConfig() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripMenuItem startWithWindowsItem = Item(rig.Menu, "Start with Windows");
        rig.Menu.Dispose();

        rig.Store.UpdateAndSave(configuration => configuration.StartWithWindows = true);

        Assert.False(startWithWindowsItem.Checked);
    });

    [Fact]
    public void TrayIcon_IsTheBlueCursorWithTheMenu_AndOnlyLeftClicksAreReported() => StaTestThread.Run(() =>
    {
        bool wasShownInTray = TrayIconManager.IsShownInTray;
        TrayIconManager.IsShownInTray = false;
        try
        {
            using System.Windows.Forms.ContextMenuStrip contextMenu = new();
            TrayIconManager trayIconManager = new(contextMenu);
            List<System.Drawing.Point> leftClickPoints = [];
            trayIconManager.TrayIconLeftClicked += leftClickPoints.Add;

            Assert.Equal("Pointling", trayIconManager.notifyIcon.Text);
            Assert.Same(contextMenu, trayIconManager.notifyIcon.ContextMenuStrip);
            Assert.False(trayIconManager.notifyIcon.Visible);

            trayIconManager.HandleNotifyIconMouseClick(null, new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Right, 1, 0, 0, 0));
            Assert.Empty(leftClickPoints); // Right-click is the menu's.
            trayIconManager.HandleNotifyIconMouseClick(null, new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 0, 0, 0));
            System.Drawing.Point leftClickPoint = Assert.Single(leftClickPoints);
            Assert.True(System.Windows.Forms.SystemInformation.VirtualScreen.Contains(leftClickPoint)); // The cursor position, not the event's.

            trayIconManager.Dispose();
            Assert.False(trayIconManager.notifyIcon.Visible);

            // An installed copy names its version; the update notification needs no visible icon to be asked for.
            using TrayIconManager installedTrayIcon = new(contextMenu, "Pointling 1.2.3");
            Assert.Equal("Pointling 1.2.3", installedTrayIcon.notifyIcon.Text);
            installedTrayIcon.ShowNotification("Pointling 1.2.3 is ready", "It installs the next time Pointling starts.");
        }
        finally
        {
            TrayIconManager.IsShownInTray = wasShownInTray;
        }
    });

    [Fact]
    public void LeftClickWithoutAListener_DoesNothing() => StaTestThread.Run(() =>
    {
        bool wasShownInTray = TrayIconManager.IsShownInTray;
        TrayIconManager.IsShownInTray = false;
        try
        {
            using System.Windows.Forms.ContextMenuStrip contextMenu = new();
            using TrayIconManager trayIconManager = new(contextMenu);
            trayIconManager.HandleNotifyIconMouseClick(null, new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, 0, 0, 0));
        }
        finally
        {
            TrayIconManager.IsShownInTray = wasShownInTray;
        }
    });

    [Fact]
    public void TrayIconImage_IsABlueCursorOnATransparentSquare()
    {
        (System.Drawing.Icon trayIcon, IntPtr trayIconHandle) = TrayIconManager.CreateClickyTrayIcon(32);
        try
        {
            using System.Drawing.Bitmap iconBitmap = trayIcon.ToBitmap();
            Assert.Equal((32, 32), (iconBitmap.Width, iconBitmap.Height));
            Assert.Equal(0, iconBitmap.GetPixel(31, 0).A); // Top-right corner is outside the arrow.
            System.Drawing.Color insideArrow = iconBitmap.GetPixel(14, 14);
            Assert.Equal((0x33, 0x80, 0xFF), (insideArrow.R, insideArrow.G, insideArrow.B));
        }
        finally
        {
            trayIcon.Dispose();
            DestroyIcon(trayIconHandle);
        }
    }

    // ---- helpers ----

    private static void RunWithMenu(Action<MenuRig> testAction, string? configurationFileText = null) => StaTestThread.Run(() =>
    {
        using MenuRig rig = new(configurationFileText);
        testAction(rig);
    });

    [Fact]
    public void TheMeetingItem_StartsAMeetingOrShowsTheRunningOne_AndOnlyShowsWhenWired()
    {
        using MenuRig rig = new(null);
        Assert.DoesNotContain(rig.Menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>(), item => item.Text!.Contains("meeting notes"));
        int requests = 0;
        using TrayContextMenu menu = new(rig.Store, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { },
            meetingRequested: () => requests++);

        Item(menu, "Start meeting notes").PerformClick();
        menu.SetMeetingRunning(true);
        Assert.Equal("Show meeting notes", menu.MeetingMenuText); // Their window has no taskbar button; it stops on its own Stop & save.
        Item(menu, "Show meeting notes").PerformClick();
        menu.SetMeetingRunning(false);

        Assert.Equal("Start meeting notes", menu.MeetingMenuText);
        Assert.Equal(2, requests);
        Assert.Equal("Ctrl+Alt+M", Item(menu, "Start meeting notes").ShortcutKeyDisplayString); // The default shortcut.
        rig.Store.UpdateAndSave(configuration => configuration.Meeting.Shortcut = " ");
        Assert.Null(Item(menu, "Start meeting notes").ShortcutKeyDisplayString); // Off: no key shown.
    }

    [Fact]
    public void RestartToUpdate_IsFirst_HiddenUntilAnUpdateIsReady_AndOnlyThereWhenWired()
    {
        using MenuRig rig = new(null);
        Assert.DoesNotContain(rig.Menu.RestartToUpdateMenuItem, rig.Menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripItem>());
        int restarts = 0;
        using TrayContextMenu menu = new(rig.Store, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { },
            restartToUpdateRequested: () => restarts++);

        Assert.Same(menu.RestartToUpdateMenuItem, menu.ContextMenuStrip.Items[0]);
        Assert.False(menu.RestartToUpdateMenuItem.Available);
        menu.ShowUpdateReady("1.2.3");
        Assert.Equal(("Restart to update to 1.2.3", true), (menu.RestartToUpdateMenuItem.Text, menu.RestartToUpdateMenuItem.Available));
        menu.RestartToUpdateMenuItem.PerformClick();

        Assert.Equal(1, restarts);
    }

    [Fact]
    public void ShowMeAround_OpensTheGuide_AndOnlyShowsWhenWired()
    {
        using MenuRig rig = new(null);
        Assert.DoesNotContain(rig.Menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>(), item => item.Text == "Show me around…");
        int guideRequests = 0;
        using TrayContextMenu menu = new(rig.Store, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { },
            settingsRequested: _ => { }, guideRequested: () => guideRequests++);

        Item(menu, "Show me around…").PerformClick();

        Assert.Equal(1, guideRequests);
        List<string?> itemTexts = menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripItem>().Select(item => item.Text).ToList();
        Assert.Equal(itemTexts.IndexOf("Settings…") + 1, itemTexts.IndexOf("Show me around…"));
    }

    [Fact]
    public void MeetingServices_SwitchWhenTheyHaveAKey_AndAskForOneWhenTheyDont()
    {
        using MenuRig rig = new(null);
        List<string> keyRequests = [];
        List<string?> settingsRequests = [];
        using TrayContextMenu menu = new(rig.Store, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { },
            settingsRequested: settingsRequests.Add, meetingServiceKeyRequested: keyRequests.Add);
        System.Windows.Forms.ToolStripMenuItem meetingSubmenu = Item(menu, "Meeting transcription");
        Assert.True(SubItem(meetingSubmenu, "Local (free)").Checked);

        SubItem(meetingSubmenu, "Deepgram").PerformClick(); // No key yet: asks for one and stays on local.
        Assert.Equal(["deepgram"], keyRequests);
        Assert.Equal("local", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);

        rig.Store.UpdateAndSave(configuration => configuration.Meeting.Transcription.AssemblyAi.ApiKey = UserSecret.ProtectKey("test-key"));
        SubItem(meetingSubmenu, "AssemblyAI").PerformClick();
        Assert.Equal("assemblyai", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
        Assert.True(SubItem(meetingSubmenu, "AssemblyAI").Checked);
        SubItem(meetingSubmenu, "Local (free)").PerformClick();
        Assert.Equal("local", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
        SubItem(Item(menu, "Answer with"), "Codex").PerformClick(); // Other rows never ask for a key.
        Assert.Equal(["deepgram"], keyRequests);

        SubItem(meetingSubmenu, "Keys and models…").PerformClick();
        Item(menu, "Settings…").PerformClick();
        Assert.Equal(["Meetings", null], settingsRequests);
    }

    [Fact]
    public void WithoutTheSettingsWiring_ServicesSwitchDirectly_AndTheSettingsItemsAreLeftOut() => RunWithMenu(rig =>
    {
        System.Windows.Forms.ToolStripMenuItem meetingSubmenu = Item(rig.Menu, "Meeting transcription");

        SubItem(meetingSubmenu, "Deepgram").PerformClick();

        Assert.Equal("deepgram", rig.Store.CurrentConfiguration.Meeting.Transcription.Provider);
        Assert.DoesNotContain(meetingSubmenu.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>(), item => item.Text == "Keys and models…");
        Assert.DoesNotContain(rig.Menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>(), item => item.Text == "Settings…");
    });

    private static System.Windows.Forms.ToolStripMenuItem Item(TrayContextMenu menu, string text) =>
        menu.ContextMenuStrip.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(item => item.Text == text);

    private static System.Windows.Forms.ToolStripMenuItem SubItem(System.Windows.Forms.ToolStripMenuItem submenu, string text) =>
        submenu.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(item => item.Text == text);

    private sealed class MenuRig : IDisposable
    {
        private readonly string configurationFolder = Path.Combine(Path.GetTempPath(), "clicky-tray-menu-test-" + Guid.NewGuid().ToString("N"));
        private readonly Func<ProcessStartInfo, Process?> originalStartProcess = BackendRoutingPickerRows.StartProcess;
        public readonly ClickyConfigurationStore Store;
        public readonly TrayContextMenu Menu;
        public readonly List<string> RequestedActions = [];
        public readonly List<(string FileName, string Arguments, bool UseShellExecute)> StartedProcesses = [];
        public bool FailNextProcessStart;

        public MenuRig(string? configurationFileText)
        {
            Directory.CreateDirectory(configurationFolder);
            string configurationFilePath = Path.Combine(configurationFolder, ClickyConfigurationStore.ConfigurationFileName);
            if (configurationFileText is not null) File.WriteAllText(configurationFilePath, configurationFileText);
            Store = ClickyConfigurationStore.LoadOrCreate(configurationFilePath);
            BackendRoutingPickerRows.StartProcess = processStartInfo =>
            {
                if (FailNextProcessStart)
                {
                    FailNextProcessStart = false;
                    throw new System.ComponentModel.Win32Exception("No application is associated with the specified file.");
                }

                StartedProcesses.Add((processStartInfo.FileName, processStartInfo.Arguments, processStartInfo.UseShellExecute));
                return null;
            };
            Menu = new TrayContextMenu(Store, () => RequestedActions.Add("ask"), () => RequestedActions.Add("pointing"),
                () => RequestedActions.Add("speak"), () => RequestedActions.Add("screenshots"), () => RequestedActions.Add("quit"),
                () => RequestedActions.Add("show"), () => RequestedActions.Add("clear"));
        }

        public void Dispose()
        {
            Menu.Dispose();
            BackendRoutingPickerRows.StartProcess = originalStartProcess;
            Store.Dispose();
            Directory.Delete(configurationFolder, recursive: true);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}
