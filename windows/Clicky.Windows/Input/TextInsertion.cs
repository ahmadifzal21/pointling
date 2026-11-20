using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace Clicky.Windows.Input;

internal enum TextInsertionResult
{
    Inserted,
    /// <summary>Another window is in front now; the text was left on the clipboard instead.</summary>
    FocusMoved,
    /// <summary>The window runs as administrator, and Windows silently drops typing from a normal app (UIPI).</summary>
    WindowIsElevated,
    /// <summary>The keys couldn't be sent (with the clipboard locked by another app, typing the characters failed too).</summary>
    Failed,
}

/// <summary>
/// Types dictated text into the window the user was in, the way Wispr Flow, Handy and OpenWhispr do: put it on the clipboard,
/// send the paste keys, put the old clipboard text back. The dictation is marked to stay out of Win+V history and cloud sync.
/// If another app has the clipboard locked, the characters are typed instead.
/// Runs on the UI (STA) thread.
/// </summary>
internal static class TextInsertion
{
    public static async Task<TextInsertionResult> InsertAsync(IntPtr targetWindow, string text)
    {
        if (GetForegroundWindow() != targetWindow) return CopyOnly(text, TextInsertionResult.FocusMoved);
        if (IsMoreTrustedThanUs(targetWindow)) return CopyOnly(text, TextInsertionResult.WindowIsElevated);

        // The shortcut's ctrl+alt may still be down; pasting then would send ctrl+alt+V.
        for (int waited = 0; waited < 2000 && AnyModifierHeld(); waited += 20) await Task.Delay(20);

        string? previousText = null;
        try
        {
            // shortcut: only the old clipboard's text comes back; an image or files copied before dictating are lost. Save every
            // format if users miss them.
            if (Clipboard.ContainsText()) previousText = Clipboard.GetText();
            Clipboard.SetDataObject(PrivateText(text), copy: true);
        }
        catch (Exception exception) when (exception is COMException or ExternalException)
        {
            // Another app has the clipboard open: type the characters instead, which never touches the clipboard.
            return TypeText(text) ? TextInsertionResult.Inserted : TextInsertionResult.Failed;
        }

        if (!SendPasteKeys(PasteKeyFor(WindowClassName(targetWindow)))) return TextInsertionResult.Failed;

        await Task.Delay(300); // The app reads the clipboard after the keys arrive; restoring sooner can paste the old text.
        try
        {
            if (previousText is not null && Clipboard.ContainsText() && Clipboard.GetText() == text) Clipboard.SetText(previousText);
        }
        catch (Exception exception) when (exception is COMException or ExternalException)
        {
        }
        return TextInsertionResult.Inserted;
    }

    /// <summary>The window the user is typing in now: where a dictation started is where its note goes.</summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>Consoles and Windows Terminal paste with Shift+Insert (Ctrl+V is a control character in some shells).</summary>
    internal static PasteKey PasteKeyFor(string windowClassName) =>
        windowClassName is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS" or "PseudoConsoleWindow" ? PasteKey.ShiftInsert : PasteKey.ControlV;

    internal enum PasteKey { ControlV, ShiftInsert }

    private static TextInsertionResult CopyOnly(string text, TextInsertionResult result)
    {
        CopyPrivately(text);
        return result;
    }

    /// <summary>Puts the text on the clipboard, kept out of clipboard history and cloud sync (a busy clipboard is skipped).</summary>
    public static void CopyPrivately(string text)
    {
        try { Clipboard.SetDataObject(PrivateText(text), copy: true); }
        catch (Exception exception) when (exception is COMException or ExternalException) { }
    }

    /// <summary>The text plus Windows' documented markers that keep it out of clipboard history and cloud clipboard sync.</summary>
    private static DataObject PrivateText(string text)
    {
        DataObject data = new();
        data.SetText(text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        return data;
    }

    private static bool AnyModifierHeld() =>
        new[] { VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN }.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0);

    private static bool SendPasteKeys(PasteKey pasteKey)
    {
        (ushort modifier, ushort key) = pasteKey == PasteKey.ShiftInsert ? (VK_SHIFT, VK_INSERT) : (VK_CONTROL, (ushort)'V');
        Input[] inputs =
        [
            KeyInput(modifier, 0),
            KeyInput(key, pasteKey == PasteKey.ShiftInsert ? KEYEVENTF_EXTENDEDKEY : 0),
            KeyInput(key, KEYEVENTF_KEYUP | (pasteKey == PasteKey.ShiftInsert ? KEYEVENTF_EXTENDEDKEY : 0)),
            KeyInput(modifier, KEYEVENTF_KEYUP),
        ];
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    private static Input KeyInput(ushort virtualKey, uint flags) =>
        new() { Type = INPUT_KEYBOARD, Keyboard = new KeyboardInput { VirtualKey = virtualKey, Flags = flags } };

    // shortcut: slower than a paste for long notes, and unchecked with an IME on or in apps that read raw scan codes; only used when
    // the clipboard is locked.
    private static bool TypeText(string text)
    {
        Input[] inputs = TypingKeys(text).Select(key => new Input { Type = INPUT_KEYBOARD, Keyboard = key }).ToArray();
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    /// <summary>
    /// The key events that type the text one UTF-16 unit at a time (an emoji is two units, each pressed and released). A line break
    /// is Shift+Enter: a plain Enter would send the message in a chat app, where a pasted line break doesn't.
    /// </summary>
    internal static KeyboardInput[] TypingKeys(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').SelectMany(character => character == '\n'
            ? new[]
            {
                new KeyboardInput { VirtualKey = VK_SHIFT }, new KeyboardInput { VirtualKey = VK_RETURN },
                new KeyboardInput { VirtualKey = VK_RETURN, Flags = KEYEVENTF_KEYUP }, new KeyboardInput { VirtualKey = VK_SHIFT, Flags = KEYEVENTF_KEYUP },
            }
            : new[]
            {
                new KeyboardInput { ScanCode = character, Flags = KEYEVENTF_UNICODE },
                new KeyboardInput { ScanCode = character, Flags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP },
            }).ToArray();

    private static string WindowClassName(IntPtr window)
    {
        StringBuilder className = new(256);
        return GetClassName(window, className, className.Capacity) > 0 ? className.ToString() : "";
    }

    /// <summary>
    /// Whether the window's process has a higher integrity level than Clicky (an admin window). A process we can't even query is
    /// treated as more trusted: typing into it would vanish without an error.
    /// </summary>
    private static bool IsMoreTrustedThanUs(IntPtr window)
    {
        GetWindowThreadProcessId(window, out uint processId);
        int? theirs = IntegrityLevelOf(processId);
        int? ours = IntegrityLevelOf((uint)Environment.ProcessId);
        return theirs is null || (ours is not null && theirs > ours);
    }

    private static int? IntegrityLevelOf(uint processId)
    {
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out IntPtr token)) return null;
            try
            {
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int size);
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return null;
                    IntPtr sid = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                    int subAuthorityCount = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(subAuthorityCount - 1)));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput { public ushort VirtualKey; public ushort ScanCode; public uint Flags; public uint Time; public IntPtr ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputPadding { public int X, Y; public uint Data, Flags, Time; public IntPtr ExtraInfo; } // Sizes the union.

    [StructLayout(LayoutKind.Explicit)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
        [FieldOffset(8)] public MouseInputPadding Mouse;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    internal const uint KEYEVENTF_UNICODE = 0x0004;
    internal const ushort VK_RETURN = 0x0D;
    private const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_INSERT = 0x2D;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
