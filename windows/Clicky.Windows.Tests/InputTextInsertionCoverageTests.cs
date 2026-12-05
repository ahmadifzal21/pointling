using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    private const uint CF_DIB = 8;

    private static ClipboardFormatData Text(string text) => FakeTextInsertionPlatform.Text(text);

    private static void AssertMarkedOutOfHistory(IEnumerable<ClipboardFormatData> formats)
    {
        Dictionary<uint, byte[]> byFormat = formats.ToDictionary(format => format.Format, format => format.Bytes);
        Assert.Equal(new byte[4], byFormat[(uint)DataFormats.GetDataFormat("ExcludeClipboardContentFromMonitorProcessing").Id]);
        Assert.Equal(BitConverter.GetBytes(0), byFormat[(uint)DataFormats.GetDataFormat("CanIncludeInClipboardHistory").Id]);
        Assert.Equal(BitConverter.GetBytes(0), byFormat[(uint)DataFormats.GetDataFormat("CanUploadToCloudClipboard").Id]);
    }

    [Fact]
    public async Task WhenFocusMoved_TheTextIsOnlyCopied_PrivatelyAndWithoutKeys()
    {
        FakeTextInsertionPlatform platform = new() { Foreground = 9999 };

        Assert.Equal(TextInsertionResult.FocusMoved, await TextInsertion.InsertAsync(platform, TargetWindow, "hello"));

        Assert.Equal("hello", platform.ClipboardText);
        Assert.Empty(platform.SentKeys);
        Assert.False(platform.TrustWasChecked); // Focus is checked first.
        Assert.Equal("Text insertion: FocusMoved, copied only, restore not needed.", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task WhenFocusMovesDuringTheModifierWait_TheTextIsOnlyCopied()
    {
        FakeTextInsertionPlatform platform = new() { ModifierHeldPolls = 1 };
        platform.OnDelay = _ => platform.Foreground = 9999;

        Assert.Equal(TextInsertionResult.FocusMoved, await TextInsertion.InsertAsync(platform, TargetWindow, "hello"));

        Assert.Equal("hello", platform.ClipboardText);
        Assert.Empty(platform.SentKeys);
    }

    [Fact]
    public async Task APasswordBox_GetsNoKeys_AndTheTextIsOnlyCopied_Privately()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")], FocusIsInPasswordBox = true };

        Assert.Equal(TextInsertionResult.PasswordField, await TextInsertion.InsertAsync(platform, TargetWindow, "my secret"));

        Assert.Empty(platform.SentKeys);
        Assert.Equal("my secret", platform.ClipboardText);
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)platform.LastCopied!.GetData("CanIncludeInClipboardHistory")!).ToArray());
        Assert.Equal("Text insertion: PasswordField, copied only, restore not needed.", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task AFocusUiAutomationCanNotRead_StillGetsThePaste()
    {
        FakeTextInsertionPlatform platform = new() { PasswordCheckFailure = new TimeoutException() };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Single(platform.SentKeys);
        Assert.Equal("Text insertion: couldn't tell whether the focus is a password box (TimeoutException); pasting.", platform.LogLines[0]);
    }

    [Fact]
    public async Task AnElevatedWindow_GetsTheTextOnTheClipboardInstead_EvenWhenTheClipboardIsBusy()
    {
        FakeTextInsertionPlatform platform = new() { IsElevated = true, SetDataFailure = new COMException("clipboard busy") };

        Assert.Equal(TextInsertionResult.WindowIsElevated, await TextInsertion.InsertAsync(platform, TargetWindow, "hello"));

        Assert.Empty(platform.Clipboard);
        Assert.Empty(platform.SentKeys);
    }

    [Fact]
    public async Task APaste_WaitsForTheShortcutToBeLetGo_PastesWithCtrlV_ThenPutsTheOldClipboardBack_OutOfHistory()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")], ModifierHeldPolls = 3 };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal(new[] { 20, 20, 20, 300 }, platform.Delays);
        TextInsertion.KeyboardInput[] keys = Assert.Single(platform.SentKeys);
        Assert.Equal(TextInsertion.PasteKeys(TextInsertion.PasteKey.ControlV).Select(key => (key.VirtualKey, key.Flags)), keys.Select(key => (key.VirtualKey, key.Flags)));
        Assert.Equal("dictated", platform.ClipboardTextAtPaste);
        Assert.Equal("old text", platform.ClipboardText);
        AssertMarkedOutOfHistory(Assert.Single(platform.Restores));
        Assert.Equal("Text insertion: Inserted, paste key ControlV, restore restored (1 formats).", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task AnImageAndTextCopiedBefore_BothComeBack()
    {
        ClipboardFormatData bitmap = new(CF_DIB, [1, 2, 3]);
        ClipboardFormatData png = new((uint)DataFormats.GetDataFormat("PNG").Id, [4, 5]);
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("caption"), bitmap, png] };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal("caption", platform.ClipboardText);
        Assert.Contains(bitmap, platform.Clipboard);
        Assert.Contains(png, platform.Clipboard);
    }

    [Fact]
    public async Task AnOldClipboardWithMarkers_KeepsThem_AndNeverGetsLetIntoHistory()
    {
        uint historyMarker = (uint)DataFormats.GetDataFormat("CanIncludeInClipboardHistory").Id;
        uint monitorMarker = (uint)DataFormats.GetDataFormat("ExcludeClipboardContentFromMonitorProcessing").Id;
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("password"), new(monitorMarker, [9]), new(historyMarker, BitConverter.GetBytes(1))] };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal("password", platform.ClipboardText);
        AssertMarkedOutOfHistory(platform.Clipboard);
        Assert.Equal(1, platform.Clipboard.Count(format => format.Format == historyMarker)); // Ours replaced theirs.
    }

    [Fact]
    public async Task ATerminal_GetsShiftInsert_AndAnEmptyClipboardStaysAsThePaste()
    {
        FakeTextInsertionPlatform platform = new() { ClassName = "ConsoleWindowClass" };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dir"));

        Assert.Equal(VK_INSERT, Assert.Single(platform.SentKeys)[1].VirtualKey);
        Assert.Equal("dir", platform.ClipboardText); // Nothing was there before, so nothing is put back.
        Assert.Empty(platform.Restores);
        Assert.Equal("Text insertion: Inserted, paste key ShiftInsert, restore skipped-no-old-content.", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task ATerminal_GetsTheTextAsOneLine_SoNoLineRunsAsACommand()
    {
        FakeTextInsertionPlatform platform = new() { ClassName = "CASCADIA_HOSTING_WINDOW_CLASS" };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "cd temp\r\ndel *.*\nnew note"));

        Assert.Equal("cd temp del *.* new note", platform.ClipboardTextAtPaste);
    }

    [Fact]
    public async Task WhenFocusMovesDuringThePasswordCheck_NoKeysAreSent_AndTheTextIsOnlyCopied()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")], ForegroundAfterPasswordCheck = 9999 };

        Assert.Equal(TextInsertionResult.FocusMoved, await TextInsertion.InsertAsync(platform, TargetWindow, "private note"));

        Assert.Empty(platform.SentKeys);
        Assert.Equal("private note", platform.ClipboardText);
    }

    [Fact]
    public async Task WhenFocusMovesAndTheClipboardIsBusy_NothingIsTyped()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new COMException("busy"), ForegroundAfterPasswordCheck = 9999 };

        Assert.Equal(TextInsertionResult.FocusMoved, await TextInsertion.InsertAsync(platform, TargetWindow, "private note"));

        Assert.Empty(platform.SentKeys);
    }

    [Theory]
    [InlineData("copied by the user meanwhile")]
    [InlineData("dictated")] // The same text copied again is still a new copy: a text comparison would miss it.
    [InlineData(null)] // The clipboard was cleared.
    public async Task IfTheClipboardChangedDuringThePaste_ItIsNotOverwritten(string? copiedMeanwhile)
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")] };
        platform.OnDelay = milliseconds => { if (milliseconds == 300) platform.Copy(copiedMeanwhile is null ? [] : [Text(copiedMeanwhile)]); };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal(copiedMeanwhile, platform.ClipboardText);
        Assert.Empty(platform.Restores);
        Assert.EndsWith("restore skipped-changed.", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task ABusyClipboardWhenRestoring_StillCountsAsInserted_AndIsLogged()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")] };
        platform.OnDelay = milliseconds => { if (milliseconds == 300) platform.RestoreFailure = new ExternalException("clipboard busy"); };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Equal("dictated", platform.ClipboardText);
        Assert.Equal("Text insertion: Inserted, paste key ControlV, restore failed (ExternalException).", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task WhenThePasteKeysAreRefused_ItFails_AndPutsTheOldClipboardBackAtOnce()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")], KeysAccepted = false };

        Assert.Equal(TextInsertionResult.Failed, await TextInsertion.InsertAsync(platform, TargetWindow, "dictated"));

        Assert.Empty(platform.Delays);
        Assert.Equal("old text", platform.ClipboardText);
        Assert.Equal("Text insertion: Failed, paste key ControlV, restore restored (1 formats).", Assert.Single(platform.LogLines));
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
        Assert.Empty(platform.Clipboard);
        Assert.Equal($"Text insertion: {expectedResultName}, typed (clipboard busy), restore not needed.", Assert.Single(platform.LogLines));
    }

    [Fact]
    public async Task AClipboardThatCanNotBeWritten_AlsoFallsBackToTyping()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new ExternalException("clipboard locked") };

        Assert.Equal(TextInsertionResult.Inserted, await TextInsertion.InsertAsync(platform, TargetWindow, "ok"));
        Assert.Equal(4, Assert.Single(platform.SentKeys).Length); // Two characters, each down and up: no paste keys.
    }

    [Fact]
    public async Task AModifierThatIsNeverLetGo_IsWaitedOutForTwoSeconds_ThenTheTextIsOnlyCopied()
    {
        FakeTextInsertionPlatform platform = new() { Clipboard = [Text("old text")], ModifierHeldPolls = int.MaxValue };

        Assert.Equal(TextInsertionResult.ModifiersHeld, await TextInsertion.InsertAsync(platform, TargetWindow, "x"));

        Assert.Equal(100, platform.Delays.Count(milliseconds => milliseconds == 20));
        Assert.Empty(platform.SentKeys); // Ctrl+Alt+V never goes out.
        Assert.Equal("x", platform.ClipboardText);
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)platform.LastCopied!.GetData("CanIncludeInClipboardHistory")!).ToArray());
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
    public void TheSnapshot_KeepsMemoryFormatsThatRender_UpToTheCap()
    {
        const uint CF_BITMAP = 2, CF_UNICODETEXT = 13;
        List<(uint Format, long BytesLeft)> reads = [];
        IReadOnlyList<ClipboardFormatData> kept = TextInsertion.KeepMemoryBlockFormats([CF_UNICODETEXT, CF_BITMAP, CF_DIB, 0xC100], (format, bytesLeft) =>
        {
            reads.Add((format, bytesLeft));
            return format == CF_DIB ? null : new byte[format == CF_UNICODETEXT ? 10 : 3]; // The DIB didn't render or didn't fit.
        });

        Assert.Equal(new uint[] { CF_UNICODETEXT, 0xC100 }, kept.Select(format => format.Format));
        long cap = TextInsertion.ClipboardSnapshotCapBytes;
        Assert.Equal(new (uint, long)[] { (CF_UNICODETEXT, cap), (CF_DIB, cap - 10), (0xC100, cap - 10) }, reads); // The bitmap handle is never read.
    }

    [Theory]
    [InlineData(13u, true)] // CF_UNICODETEXT
    [InlineData(8u, true)] // CF_DIB
    [InlineData(15u, true)] // CF_HDROP
    [InlineData(0xC123u, true)] // A registered format: HTML, RTF, PNG...
    [InlineData(2u, false)] // CF_BITMAP: a GDI handle, made again from the DIB
    [InlineData(14u, false)] // CF_ENHMETAFILE
    [InlineData(0x200u, false)] // A private format
    [InlineData(0x10000u, false)]
    public void OnlyMemoryBlockFormats_AreCopied(uint format, bool copied) =>
        Assert.Equal(copied, TextInsertion.IsMemoryBlockFormat(format));

    [Fact]
    public void CopyPrivately_SkipsABusyClipboard()
    {
        FakeTextInsertionPlatform platform = new() { SetDataFailure = new COMException("clipboard busy") };
        TextInsertion.CopyPrivately(platform, "x");
        Assert.Empty(platform.Clipboard);

        FakeTextInsertionPlatform freePlatform = new();
        TextInsertion.CopyPrivately(freePlatform, "x");
        Assert.Equal("x", freePlatform.ClipboardText);
    }

    [Fact]
    public void ThePrivateText_CarriesTheMarkersThatKeepItOutOfHistoryAndCloudSync()
    {
        DataObject data = TextInsertion.PrivateText("secret note");

        Assert.Equal("secret note", data.GetData(DataFormats.UnicodeText));
        Assert.Equal(new byte[4], ((MemoryStream)data.GetData("ExcludeClipboardContentFromMonitorProcessing")!).ToArray());
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)data.GetData("CanIncludeInClipboardHistory")!).ToArray());
        Assert.Equal(BitConverter.GetBytes(0), ((MemoryStream)data.GetData("CanUploadToCloudClipboard")!).ToArray());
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
        Assert.Equal(TextInsertionTestNative.GetClipboardSequenceNumber(), win32.ClipboardSequenceNumber());
        win32.Log("Text insertion test line.");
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
    private const uint CF_UNICODETEXT = 13;

    public IntPtr Foreground { get; set; } = 4242;
    public bool IsElevated { get; init; }
    public bool TrustWasChecked { get; private set; }
    public int ModifierHeldPolls { get; init; }
    public string ClassName { get; init; } = "Notepad";
    public List<ClipboardFormatData> Clipboard { get; set; } = [];
    public uint SequenceNumber { get; private set; } = 7;
    public string? ClipboardTextAtPaste { get; private set; }
    public DataObject? LastCopied { get; private set; }
    public Exception? ReadFailure { get; init; }
    public Exception? SetDataFailure { get; init; }
    public Exception? RestoreFailure { get; set; }
    public bool KeysAccepted { get; init; } = true;
    public List<IReadOnlyList<ClipboardFormatData>> Restores { get; } = [];
    public Action<int>? OnDelay { get; set; }
    public List<int> Delays { get; } = [];
    public List<TextInsertion.KeyboardInput[]> SentKeys { get; } = [];
    public List<string> LogLines { get; } = [];
    private int modifierPolls;

    public static ClipboardFormatData Text(string text) => new(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));

    public string? ClipboardText =>
        Clipboard.FirstOrDefault(format => format.Format == CF_UNICODETEXT) is { } text ? Encoding.Unicode.GetString(text.Bytes).TrimEnd('\0') : null;

    /// <summary>Another app copies something: the sequence number moves, as it does in Windows.</summary>
    public void Copy(List<ClipboardFormatData> formats)
    {
        Clipboard = formats;
        SequenceNumber++;
    }

    public IntPtr ForegroundWindow() => Foreground;

    public bool IsMoreTrustedThanUs(IntPtr window)
    {
        TrustWasChecked = true;
        return IsElevated;
    }

    public bool AnyModifierHeld() => modifierPolls++ < ModifierHeldPolls;
    public bool FocusIsInPasswordBox { get; init; }
    public Exception? PasswordCheckFailure { get; init; }

    /// <summary>Another window comes to the front while the password box is checked (that check can take up to 500 ms).</summary>
    public IntPtr? ForegroundAfterPasswordCheck { get; init; }

    public bool FocusIsPassword()
    {
        if (ForegroundAfterPasswordCheck is { } movedTo) Foreground = movedTo;
        return PasswordCheckFailure is null ? FocusIsInPasswordBox : throw PasswordCheckFailure;
    }
    public string WindowClassName(IntPtr window) => ClassName;

    public IReadOnlyList<ClipboardFormatData> ClipboardFormats()
    {
        if (ReadFailure is not null) throw ReadFailure;
        return [.. Clipboard];
    }

    public void SetClipboardData(DataObject data)
    {
        if (SetDataFailure is not null) throw SetDataFailure;
        LastCopied = data;
        Copy([Text((string)data.GetData(DataFormats.UnicodeText)!)]);
    }

    public void SetClipboardFormats(IReadOnlyList<ClipboardFormatData> formats)
    {
        if (RestoreFailure is not null) throw RestoreFailure;
        Restores.Add(formats);
        Copy([.. formats]);
    }

    public uint ClipboardSequenceNumber() => SequenceNumber;

    public bool SendKeys(TextInsertion.KeyboardInput[] keys)
    {
        SentKeys.Add(keys);
        ClipboardTextAtPaste = ClipboardText;
        return KeysAccepted;
    }

    public Task Delay(int milliseconds)
    {
        Delays.Add(milliseconds);
        OnDelay?.Invoke(milliseconds);
        return Task.CompletedTask;
    }

    public void Log(string line) => LogLines.Add(line);
}

file static class TextInsertionTestNative
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();
}
