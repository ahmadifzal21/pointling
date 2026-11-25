using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>
/// How a dictation is typed in, through a fake platform: nothing here touches the real clipboard or sends a real key.
/// </summary>
public sealed class InputTextInsertionCoverageTests
{
    private static readonly IntPtr TargetWindow = 4242;
    private const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_INSERT = 0x2D, VK_RWIN = 0x5C;

    [Fact]
    public async Task WhenFocusMoved_TheTextIsOnlyCopied_PrivatelyAndWithoutKeys()
    {
        FakeTextInsertionPlatform platform = new() { Foreground = 9999 };

        Assert.Equal(TextInsertionResult.FocusMoved, await TextInsertion.InsertAsync(platform, TargetWindow, "hello"));

        Assert.Equal("hello", platform.ClipboardContent);
        Assert.Empty(platform.SentKeys);
        Assert.False(platform.TrustWasChecked); // Focus is checked first.
    }

    [Fact]
    public async Task AnElevatedWindow_GetsTheTextOnTheClipboardInstead_EvenWhenTheClipboardIsBusy()
    {
        FakeTextInsertionPlatform platform = new() { IsElevated = true, SetDataFailure = new COMException("clipboard busy") };

        Assert.Equal(TextInsertionResult.WindowIsElevated, await TextInsertion.InsertAsync(platform, TargetWindow, "hello"));

        Assert.Null(platform.ClipboardContent);
        Assert.Empty(platform.SentKeys);
    }

    [Fact]
    public async Task APaste_WaitsForTheShortcutToBeLetGo_PastesWithCtrlV_ThenPutsTheOldClipboardBack()
    {
        FakeTextInsertionPlatform platform = new() { ClipboardContent = "old text", ModifierHeldPolls = 3 };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal(new[] { 20, 20, 20, 300 }, platform.Delays);
        TextInsertion.KeyboardInput[] keys = Assert.Single(platform.SentKeys);
        Assert.Equal(TextInsertion.PasteKeys(TextInsertion.PasteKey.ControlV).Select(key => (key.VirtualKey, key.Flags)), keys.Select(key => (key.VirtualKey, key.Flags)));
        Assert.Equal("dictated", platform.ClipboardAtPaste);
        Assert.Equal("old text", platform.ClipboardContent);
    }

    [Fact]
    public async Task ATerminal_GetsShiftInsert_AndAnEmptyClipboardStaysAsThePaste()
    {
        FakeTextInsertionPlatform platform = new() { ClassName = "ConsoleWindowClass" };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dir"));

        Assert.Equal(VK_INSERT, Assert.Single(platform.SentKeys)[1].VirtualKey);
        Assert.Equal("dir", platform.ClipboardContent); // Nothing was there before, so nothing is put back.
        Assert.Equal(0, platform.RestoreCount);
    }

    [Fact]
    public async Task IfTheClipboardChangedDuringThePaste_ItIsNotOverwritten()
    {
        FakeTextInsertionPlatform platform = new() { ClipboardContent = "old text" };
        platform.OnDelay = milliseconds => { if (milliseconds == 300) platform.ClipboardContent = "copied by the user meanwhile"; };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal("copied by the user meanwhile", platform.ClipboardContent);
        Assert.Equal(0, platform.RestoreCount);
    }

    [Fact]
    public async Task IfTheClipboardWasClearedDuringThePaste_NothingIsPutBack()
    {
        FakeTextInsertionPlatform platform = new() { ClipboardContent = "old text" };
        platform.OnDelay = milliseconds => { if (milliseconds == 300) platform.ClipboardContent = null; };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Null(platform.ClipboardContent);
        Assert.Equal(0, platform.RestoreCount);
    }

    [Fact]
    public async Task ABusyClipboardWhenRestoring_StillCountsAsInserted()
    {
        FakeTextInsertionPlatform platform = new() { ClipboardContent = "old text" };
        platform.OnDelay = milliseconds => { if (milliseconds == 300) platform.ReadFailure = new ExternalException("clipboard busy"); };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));
        Assert.Equal("dictated", platform.ClipboardContent);
    }

    [Fact]
    public async Task WhenThePasteKeysAreRefused_ItFails_AndLeavesTheTextOnTheClipboard()
    {
        FakeTextInsertionPlatform platform = new() { ClipboardContent = "old text", KeysAccepted = false };

        Assert.Equal(TextInsertionResult.Failed, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Empty(platform.Delays);
        Assert.Equal("dictated", platform.ClipboardContent);
    }

    [Theory]
    [InlineData(true, "Inserted")]
    [InlineData(false, "Failed")]
    public async Task ALockedClipboard_TypesTheCharactersInstead(bool keysAccepted, string expectedResultName)
    {
        FakeTextInsertionPlatform platform = new() { ReadFailure = new COMException("clipboard locked"), KeysAccepted = keysAccepted };

        Assert.Equal(Enum.Parse<TextInsertionResult>(expectedResultName), await TextInsertion.InsertAsync(platform, TargetWindow, "hi\nyou"));

        TextInsertion.KeyboardInput[] typed = Assert.Single(platform.SentKeys);
        Assert.Equal(TextInsertion.TypingKeys("hi\nyou").Select(key => (key.VirtualKey, key.ScanCode, key.Flags)), typed.Select(key => (key.VirtualKey, key.ScanCode, key.Flags)));
        Assert.Null(platform.ClipboardContent);
    }

    [Fact]
    public async Task AClipboardThatCanNotBeWritten_AlsoFallsBackToTyping()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new ExternalException("clipboard locked") };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "ok"));
        Assert.Equal(4, Assert.Single(platform.SentKeys).Length); // Two characters, each down and up: no paste keys.
    }

    [Fact]
    public async Task AModifierThatIsNeverLetGo_IsWaitedOutForTwoSecondsAtMost()
    {
        FakeTextInsertionPlatform platform = new() { ModifierHeldPolls = int.MaxValue };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "x"));

        Assert.Equal(100, platform.Delays.Count(milliseconds => milliseconds == 20));
    }

    // Pins current behaviour: only clipboard (COM/External) errors are handled; anything else escapes to the caller.
    [Fact]
    public async Task AnUnexpectedClipboardError_IsNotSwallowed()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new InvalidOperationException("not a clipboard error") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => TextInsertion.InsertAsync(platform, TargetWindow, "x"));
        Assert.Throws<InvalidOperationException>(() => TextInsertion.CopyPrivately(platform, "x"));
    }

    [Fact]
    public void CopyPrivately_SkipsABusyClipboard()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new COMException("clipboard busy") };
        TextInsertion.CopyPrivately(platform, "x");
        Assert.Null(platform.ClipboardContent);

        FakeTextInsertionPlatform freePlatform = new();
        TextInsertion.CopyPrivately(freePlatform, "x");
        Assert.Equal("x", freePlatform.ClipboardContent);
    }

    [Fact]
    public void ThePrivateText_CarriesTheMarkersThatKeepItOutOfHistoryAndCloudSync()
    {
        DataObject data = TextInsertion.PrivateText("secret note");

        Assert.Equal("secret note", data.GetData(DataFormats.UnicodeText));
        Assert.Equal(new byte[4], ((MemoryStream)data.GetData("ExcludeClipboardContentFromMonitorProcessing")).ToArray());
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)data.GetData("CanIncludeInClipboardHistory")).ToArray());
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)data.GetData("CanUploadToCloudClipboard")).ToArray());
    }

    [Theory]
    [InlineData(false, VK_CONTROL, (ushort)0x56, 0u)] // V
    [InlineData(true, VK_SHIFT, VK_INSERT, 1u)]
    public void PasteKeys_PressTheModifierAroundTheKey(bool shiftInsert, ushort modifier, ushort key, uint extendedFlag)
    {
        TextInsertion.KeyboardInput[] keys = TextInsertion.PasteKeys(shiftInsert ? TextInsertion.PasteKey.ShiftInsert : TextInsertion.PasteKey.ControlV);

        Assert.Equal(new (ushort, uint)[] { (modifier, 0), (key, extendedFlag), (key, 2 | extendedFlag), (modifier, 2) },
            keys.Select(input => (input.VirtualKey, input.Flags)));
    }

    [Fact]
    public void AnyModifierHeld_LooksOnlyAtTheDownBitOfShiftCtrlAltAndWin()
    {
        Assert.True(TextInsertion.AnyModifierHeld(key => key == VK_RWIN ? unchecked((short)0x8000) : (short)0));
        Assert.False(TextInsertion.AnyModifierHeld(_ => 1)); // Only "pressed since last asked", not down now.
        Assert.False(TextInsertion.AnyModifierHeld(key => key == 'A' ? unchecked((short)0x8000) : (short)0));
    }

    [Theory]
    [InlineData(null, 0x2000, true)] // A window we can't even query.
    [InlineData(0x3000, 0x2000, true)] // An admin window.
    [InlineData(0x2000, 0x2000, false)]
    [InlineData(0x1000, 0x2000, false)]
    [InlineData(0x3000, null, false)]
    public void IsMoreTrusted_ComparesIntegrityLevels(int? theirs, int? ours, bool expected) =>
        Assert.Equal(expected, TextInsertion.IsMoreTrusted(theirs, ours));

    [Fact]
    public void IntegrityLevels_ReadOurOwnProcess_AndAreUnknownForWhatCanNotBeOpened()
    {
        Assert.InRange(TextInsertion.IntegrityLevelOf((uint)Environment.ProcessId) ?? -1, 0x1000, 0x4000); // Low to system.
        Assert.Null(TextInsertion.IntegrityLevelOf(0)); // The idle process can't be opened.
        Assert.Null(TextInsertion.IntegrityLevelOfProcess(IntPtr.Zero)); // No process: no token.
        Assert.Null(TextInsertion.IntegrityLevelOfToken(IntPtr.Zero)); // No token: no integrity label.
    }

    [Fact]
    public async Task TheWin32Platform_ReadsWindowsWithoutChangingAnything()
    {
        TextInsertion.Win32TextInsertionPlatform win32 = TextInsertion.Win32TextInsertionPlatform.Instance;

        Assert.Equal(TextInsertion.ForegroundWindow(), win32.ForegroundWindow());
        Assert.Equal("#32769", win32.WindowClassName(TextInsertionTestNative.GetDesktopWindow())); // The desktop window's class.
        Assert.Equal("", win32.WindowClassName(IntPtr.Zero));
        Assert.True(win32.IsMoreTrustedThanUs(IntPtr.Zero)); // No window, no process: treated as more trusted.
        Assert.Equal(TextInsertion.AnyModifierHeld(TextInsertionTestNative.GetAsyncKeyState), win32.AnyModifierHeld());
        await win32.Delay(1);

        StaTestThread.Run(() =>
        {
            Window ownWindow = new();
            try { Assert.False(win32.IsMoreTrustedThanUs(new WindowInteropHelper(ownWindow).EnsureHandle())); } // Same process.
            finally { ownWindow.Close(); }
        });
    }
}

file sealed class FakeTextInsertionPlatform : TextInsertion.ITextInsertionPlatform
{
    public IntPtr Foreground { get; init; } = 4242;
    public bool IsElevated { get; init; }
    public bool TrustWasChecked { get; private set; }
    public int ModifierHeldPolls { get; init; }
    public string ClassName { get; init; } = "Notepad";
    public string? ClipboardContent { get; set; }
    public string? ClipboardAtPaste { get; private set; }
    public Exception? ReadFailure { get; set; }
    public Exception? SetDataFailure { get; init; }
    public bool KeysAccepted { get; init; } = true;
    public int RestoreCount { get; private set; }
    public Action<int>? OnDelay { get; set; }
    public List<int> Delays { get; } = [];
    public List<TextInsertion.KeyboardInput[]> SentKeys { get; } = [];
    private int modifierPolls;

    public IntPtr ForegroundWindow() => Foreground;

    public bool IsMoreTrustedThanUs(IntPtr window)
    {
        TrustWasChecked = true;
        return IsElevated;
    }

    public bool AnyModifierHeld() => modifierPolls++ < ModifierHeldPolls;
    public string WindowClassName(IntPtr window) => ClassName;

    public bool ClipboardContainsText()
    {
        if (ReadFailure is not null) throw ReadFailure;
        return ClipboardContent is not null;
    }

    public string ClipboardText() => ClipboardContent!;

    public void SetClipboardData(DataObject data)
    {
        if (SetDataFailure is not null) throw SetDataFailure;
        ClipboardContent = (string)data.GetData(DataFormats.UnicodeText);
    }

    public void SetClipboardText(string text)
    {
        RestoreCount++;
        ClipboardContent = text;
    }

    public bool SendKeys(TextInsertion.KeyboardInput[] keys)
    {
        SentKeys.Add(keys);
        ClipboardAtPaste = ClipboardContent;
        return KeysAccepted;
    }

    public Task Delay(int milliseconds)
    {
        Delays.Add(milliseconds);
        OnDelay?.Invoke(milliseconds);
        return Task.CompletedTask;
    }
}

file static class TextInsertionTestNative
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int virtualKey);
}
