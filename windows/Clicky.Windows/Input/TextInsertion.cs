using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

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
    /// <summary>Ctrl, Alt, Shift or Win was still down after the 2 s wait, so pasting would have sent another shortcut; copied instead.</summary>
    ModifiersHeld,
    /// <summary>The focus is in a password box, where the text would be hidden; copied instead.</summary>
    PasswordField,
}

/// <summary>One clipboard format as raw bytes, as it is read back and written again.</summary>
internal sealed record ClipboardFormatData(uint Format, byte[] Bytes);

/// <summary>
/// Types dictated text into the window the user was in, the way Wispr Flow, Handy and OpenWhispr do: put it on the clipboard,
/// send the paste keys, put the old clipboard back (every format that renders, up to 32 MB). The dictation and the restored
/// clipboard are marked to stay out of Win+V history, clipboard monitors and cloud sync.
/// If another app has the clipboard locked, the characters are typed instead.
/// Runs on the UI (STA) thread.
/// </summary>
internal static class TextInsertion
{
    [ExcludeFromCodeCoverage(Justification = "Pastes into the user's real window through the real clipboard; tests use the overload below.")]
    public static Task<TextInsertionResult> InsertAsync(IntPtr targetWindow, string text) =>
        InsertAsync(Win32TextInsertionPlatform.Instance, targetWindow, text);

    /// <summary>Tests pass a fake platform, so nothing reaches the real clipboard or keyboard.</summary>
    internal static async Task<TextInsertionResult> InsertAsync(ITextInsertionPlatform platform, IntPtr targetWindow, string text)
    {
        if (platform.ForegroundWindow() != targetWindow) return CopyOnly(platform, text, TextInsertionResult.FocusMoved);
        if (platform.IsMoreTrustedThanUs(targetWindow)) return CopyOnly(platform, text, TextInsertionResult.WindowIsElevated);

        // The shortcut's ctrl+alt may still be down; pasting then would send ctrl+alt+V.
        for (int waited = 0; waited < 2000 && platform.AnyModifierHeld(); waited += 20) await platform.Delay(20);
        if (platform.AnyModifierHeld()) return CopyOnly(platform, text, TextInsertionResult.ModifiersHeld);
        if (platform.ForegroundWindow() != targetWindow) return CopyOnly(platform, text, TextInsertionResult.FocusMoved);
        if (await FocusIsPasswordAsync(platform)) return CopyOnly(platform, text, TextInsertionResult.PasswordField);

        PasteKey pasteKey = PasteKeyFor(platform.WindowClassName(targetWindow));
        // In a terminal each pasted line runs as a command: the text goes in as one line, for the user to press Enter.
        if (pasteKey == PasteKey.ShiftInsert) text = text.ReplaceLineEndings(" ");

        IReadOnlyList<ClipboardFormatData> previousClipboard;
        uint dictationSequenceNumber;
        try
        {
            previousClipboard = platform.ClipboardFormats();
            platform.SetClipboardData(PrivateText(text));
            dictationSequenceNumber = platform.ClipboardSequenceNumber();
        }
        catch (Exception exception) when (exception is COMException or ExternalException)
        {
            // Another app has the clipboard open: type the characters instead, which never touches the clipboard.
            if (platform.ForegroundWindow() != targetWindow) return CopyOnly(platform, text, TextInsertionResult.FocusMoved);
            TextInsertionResult typingResult = platform.SendKeys(TypingKeys(text)) ? TextInsertionResult.Inserted : TextInsertionResult.Failed;
            platform.Log($"Text insertion: {typingResult}, typed (clipboard busy), restore not needed.");
            return typingResult;
        }

        // The password check and the clipboard took time: the keys go only to the window the text was meant for. The text stays
        // on the clipboard, as when focus moved earlier.
        if (platform.ForegroundWindow() != targetWindow) return CopyOnly(platform, text, TextInsertionResult.FocusMoved);
        if (!platform.SendKeys(PasteKeys(pasteKey)))
        {
            LogInsertion(platform, TextInsertionResult.Failed, pasteKey, RestoreClipboard(platform, previousClipboard, dictationSequenceNumber));
            return TextInsertionResult.Failed;
        }

        await platform.Delay(300); // The app reads the clipboard after the keys arrive; restoring sooner can paste the old text.
        LogInsertion(platform, TextInsertionResult.Inserted, pasteKey, RestoreClipboard(platform, previousClipboard, dictationSequenceNumber));
        return TextInsertionResult.Inserted;
    }

    internal static readonly TimeSpan PasswordCheckBudget = TimeSpan.FromMilliseconds(500);

    // shortcut: a focus UI Automation can't read in time is treated as not a password box, so a slow app still gets its paste.
    // Fail closed if a dictation ever lands in a password box this way.
    /// <summary>Asks UI Automation off the UI thread (it can wait on a busy app), within <see cref="PasswordCheckBudget"/>.</summary>
    private static async Task<bool> FocusIsPasswordAsync(ITextInsertionPlatform platform)
    {
        try
        {
            return await Task.Run(platform.FocusIsPassword).WaitAsync(PasswordCheckBudget);
        }
        catch (Exception exception)
        {
            platform.Log($"Text insertion: couldn't tell whether the focus is a password box ({exception.GetType().Name}); pasting.");
            return false;
        }
    }

    private static void LogInsertion(ITextInsertionPlatform platform, TextInsertionResult result, PasteKey pasteKey, string restoreOutcome) =>
        platform.Log($"Text insertion: {result}, paste key {pasteKey}, restore {restoreOutcome}.");

    // shortcut: the sequence number can't see an app that reads the clipboard after the 300 ms; such an app pastes the old
    // clipboard. Upgrade (N20 step B) if the log shows it.
    /// <summary>
    /// Puts the clipboard from before the dictation back, unless something else was copied meanwhile (the sequence number moved,
    /// even for the same text). Returns the outcome for the log line; never the clipboard's content.
    /// </summary>
    private static string RestoreClipboard(ITextInsertionPlatform platform, IReadOnlyList<ClipboardFormatData> previousClipboard, uint dictationSequenceNumber)
    {
        if (previousClipboard.Count == 0) return "skipped-no-old-content";
        try
        {
            if (platform.ClipboardSequenceNumber() != dictationSequenceNumber) return "skipped-changed";
            platform.SetClipboardFormats(WithPrivacyMarkers(previousClipboard));
            return $"restored ({previousClipboard.Count} formats)";
        }
        catch (Exception exception) when (exception is COMException or ExternalException)
        {
            return $"failed ({exception.GetType().Name})";
        }
    }

    private static readonly string[] PrivacyMarkerFormatNames = ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    /// <summary>
    /// The old formats plus the markers, so the restore isn't a new Win+V entry or a new copy for clipboard monitors. Markers the
    /// old clipboard had are replaced by ours, which only ever say "keep out".
    /// </summary>
    internal static IReadOnlyList<ClipboardFormatData> WithPrivacyMarkers(IReadOnlyList<ClipboardFormatData> formats)
    {
        uint[] markerFormats = PrivacyMarkerFormatNames.Select(name => (uint)DataFormats.GetDataFormat(name).Id).ToArray();
        return
        [
            .. formats.Where(format => !markerFormats.Contains(format.Format)),
            new ClipboardFormatData(markerFormats[0], new byte[4]),
            new ClipboardFormatData(markerFormats[1], BitConverter.GetBytes(0)),
            new ClipboardFormatData(markerFormats[2], BitConverter.GetBytes(0)),
        ];
    }

    internal const long ClipboardSnapshotCapBytes = 32L * 1024 * 1024;

    /// <summary>
    /// Keeps the formats that live in a block of memory, read up to <see cref="ClipboardSnapshotCapBytes"/> in all. A format that
    /// doesn't render, or doesn't fit in what is left, is skipped; the rest still come back.
    /// </summary>
    /// <param name="readFormat">Reads one format given the bytes still allowed; null when it didn't render or doesn't fit.</param>
    internal static IReadOnlyList<ClipboardFormatData> KeepMemoryBlockFormats(IEnumerable<uint> formats, Func<uint, long, byte[]?> readFormat)
    {
        List<ClipboardFormatData> kept = [];
        long bytesLeft = ClipboardSnapshotCapBytes;
        foreach (uint format in formats.Where(IsMemoryBlockFormat))
        {
            byte[]? bytes = readFormat(format, bytesLeft);
            if (bytes is null) continue;
            kept.Add(new ClipboardFormatData(format, bytes));
            bytesLeft -= bytes.Length;
        }
        return kept;
    }

    // shortcut: formats held as GDI handles (bitmap, metafiles, palette) and private formats are skipped. Windows makes the bitmap
    // again from the DIB; a copy offered only as a metafile is lost. Copy the handles if someone misses one.
    /// <summary>Standard formats whose data is a plain memory block, and every registered format (HTML, RTF, PNG, ...).</summary>
    internal static bool IsMemoryBlockFormat(uint format) =>
        format is >= 0xC000 and <= 0xFFFF
            or 1 /* CF_TEXT */ or 4 /* CF_SYLK */ or 5 /* CF_DIF */ or 6 /* CF_TIFF */ or 7 /* CF_OEMTEXT */ or 8 /* CF_DIB */
            or 10 /* CF_PENDATA */ or 11 /* CF_RIFF */ or 12 /* CF_WAVE */ or 13 /* CF_UNICODETEXT */ or 15 /* CF_HDROP */
            or 16 /* CF_LOCALE */ or 17 /* CF_DIBV5 */ or 0x81 /* CF_DSPTEXT */;

    /// <summary>The window the user is typing in now: where a dictation started is where its note goes.</summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>The foreground window, or zero when there is none or it is Clicky's own (the panel): never a paste target.</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the user's real foreground window; tests pass their own.")]
    public static IntPtr ForegroundWindowOfAnotherApp()
    {
        IntPtr window = GetForegroundWindow();
        int processId = Companion.ForegroundAppInfo.ProcessIdOf(window);
        return processId != 0 && processId != Environment.ProcessId ? window : IntPtr.Zero;
    }

    /// <summary>Consoles and Windows Terminal paste with Shift+Insert (Ctrl+V is a control character in some shells).</summary>
    internal static PasteKey PasteKeyFor(string windowClassName) =>
        windowClassName is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS" or "PseudoConsoleWindow" ? PasteKey.ShiftInsert : PasteKey.ControlV;

    internal enum PasteKey { ControlV, ShiftInsert }

    /// <summary>A console or terminal window, where a pasted line can run as a command.</summary>
    public static bool IsTerminalWindow(IntPtr window) => PasteKeyFor(WindowClassName(window)) == PasteKey.ShiftInsert;

    private static TextInsertionResult CopyOnly(ITextInsertionPlatform platform, string text, TextInsertionResult result)
    {
        CopyPrivately(platform, text);
        platform.Log($"Text insertion: {result}, copied only, restore not needed.");
        return result;
    }

    /// <summary>Puts the text on the clipboard, kept out of clipboard history and cloud sync (a busy clipboard is skipped).</summary>
    [ExcludeFromCodeCoverage(Justification = "Writes the user's real clipboard; tests use the overload below.")]
    public static void CopyPrivately(string text) => CopyPrivately(Win32TextInsertionPlatform.Instance, text);

    internal static void CopyPrivately(ITextInsertionPlatform platform, string text)
    {
        try { platform.SetClipboardData(PrivateText(text)); }
        catch (Exception exception) when (exception is COMException or ExternalException) { }
    }

    /// <summary>The text plus Windows' documented markers that keep it out of clipboard history and cloud clipboard sync.</summary>
    internal static DataObject PrivateText(string text)
    {
        DataObject data = new();
        data.SetText(text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        return data;
    }

    internal static bool AnyModifierHeld(Func<int, short> getAsyncKeyState) =>
        new[] { VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN }.Any(key => (getAsyncKeyState(key) & 0x8000) != 0);

    internal static KeyboardInput[] PasteKeys(PasteKey pasteKey)
    {
        (ushort modifier, ushort key) = pasteKey == PasteKey.ShiftInsert ? (VK_SHIFT, VK_INSERT) : (VK_CONTROL, (ushort)'V');
        return
        [
            KeyInput(modifier, 0),
            KeyInput(key, pasteKey == PasteKey.ShiftInsert ? KEYEVENTF_EXTENDEDKEY : 0),
            KeyInput(key, KEYEVENTF_KEYUP | (pasteKey == PasteKey.ShiftInsert ? KEYEVENTF_EXTENDEDKEY : 0)),
            KeyInput(modifier, KEYEVENTF_KEYUP),
        ];
    }

    private static KeyboardInput KeyInput(ushort virtualKey, uint flags) => new() { VirtualKey = virtualKey, Flags = flags };

    // shortcut: typing (the clipboard-locked fallback) is slower than a paste for long notes, and unchecked with an IME on or in
    // apps that read raw scan codes; only used when the clipboard is locked.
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
        return IsMoreTrusted(theirs, ours);
    }

    internal static bool IsMoreTrusted(int? theirs, int? ours) => theirs is null || (ours is not null && theirs > ours);

    internal static int? IntegrityLevelOf(uint processId)
    {
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == IntPtr.Zero) return null;
        try { return IntegrityLevelOfProcess(process); }
        finally { CloseHandle(process); }
    }

    internal static int? IntegrityLevelOfProcess(IntPtr process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out IntPtr token)) return null;
        try { return IntegrityLevelOfToken(token); }
        finally { CloseHandle(token); }
    }

    internal static int? IntegrityLevelOfToken(IntPtr token)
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

    /// <summary>What <see cref="InsertAsync(ITextInsertionPlatform, IntPtr, string)"/> does to the machine; tests pass a fake.</summary>
    internal interface ITextInsertionPlatform
    {
        IntPtr ForegroundWindow();
        bool IsMoreTrustedThanUs(IntPtr window);
        bool AnyModifierHeld();
        /// <summary>Whether the control with the keyboard focus is a password box (UI Automation's IsPassword).</summary>
        bool FocusIsPassword();
        string WindowClassName(IntPtr window);
        /// <summary>The clipboard's formats as bytes (see <see cref="KeepMemoryBlockFormats"/>); throws when another app has it open.</summary>
        IReadOnlyList<ClipboardFormatData> ClipboardFormats();
        void SetClipboardData(DataObject data);
        /// <summary>Empties the clipboard and puts these formats on it; throws when another app has it open.</summary>
        void SetClipboardFormats(IReadOnlyList<ClipboardFormatData> formats);
        /// <summary>Windows' count of clipboard changes: it moves on every copy, even of the same text.</summary>
        uint ClipboardSequenceNumber();
        /// <summary>Sends the key events; false when Windows didn't take them all.</summary>
        bool SendKeys(KeyboardInput[] keys);
        Task Delay(int milliseconds);
        /// <summary>One line in the log; callers never pass clipboard or dictated text.</summary>
        void Log(string line);
    }

    internal sealed class Win32TextInsertionPlatform : ITextInsertionPlatform
    {
        public static Win32TextInsertionPlatform Instance { get; } = new();

        public IntPtr ForegroundWindow() => GetForegroundWindow();
        public bool IsMoreTrustedThanUs(IntPtr window) => TextInsertion.IsMoreTrustedThanUs(window);
        public bool AnyModifierHeld() => TextInsertion.AnyModifierHeld(GetAsyncKeyState);
        public string WindowClassName(IntPtr window) => TextInsertion.WindowClassName(window);
        public Task Delay(int milliseconds) => Task.Delay(milliseconds);
        public uint ClipboardSequenceNumber() => GetClipboardSequenceNumber();

        [ExcludeFromCodeCoverage(Justification = "Asks real UI Automation about the user's focused control; tests pass a fake.")]
        public bool FocusIsPassword() => System.Windows.Automation.AutomationElement.FocusedElement.Current.IsPassword;
        public void Log(string line) => Console.WriteLine(line);

        [ExcludeFromCodeCoverage(Justification = "Reads the user's real clipboard; which formats are kept is tested through KeepMemoryBlockFormats.")]
        public IReadOnlyList<ClipboardFormatData> ClipboardFormats()
        {
            OpenClipboardOrThrow(IntPtr.Zero);
            try
            {
                List<uint> formats = [];
                for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format)) formats.Add(format);
                return KeepMemoryBlockFormats(formats, ReadClipboardFormat);
            }
            finally { CloseClipboard(); }
        }

        [ExcludeFromCodeCoverage(Justification = "Reads the user's real clipboard; tests must not touch it.")]
        private static byte[]? ReadClipboardFormat(uint format, long bytesLeft)
        {
            IntPtr memory = GetClipboardData(format); // Asks the owning app to render a delayed format.
            if (memory == IntPtr.Zero) return null;
            long size = (long)GlobalSize(memory);
            if (size == 0 || size > bytesLeft) return null;
            IntPtr pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                byte[] bytes = new byte[size];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { GlobalUnlock(memory); }
        }

        [ExcludeFromCodeCoverage(Justification = "Overwrites the user's real clipboard; tests must not touch it.")]
        public void SetClipboardData(DataObject data) => Clipboard.SetDataObject(data, copy: true);

        [ExcludeFromCodeCoverage(Justification = "Overwrites the user's real clipboard; what is written is tested through WithPrivacyMarkers.")]
        public void SetClipboardFormats(IReadOnlyList<ClipboardFormatData> formats)
        {
            // EmptyClipboard needs an owner window: opened with none, Windows refuses every SetClipboardData after it.
            clipboardOwnerWindow ??= new HwndSource(new HwndSourceParameters("Pointling clipboard restore")
            {
                Width = 0,
                Height = 0,
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP, without WS_VISIBLE
                ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
            OpenClipboardOrThrow(clipboardOwnerWindow.Handle);
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception();
                foreach (ClipboardFormatData format in formats)
                {
                    IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)format.Bytes.Length);
                    if (memory == IntPtr.Zero) throw new Win32Exception();
                    Marshal.Copy(format.Bytes, 0, GlobalLock(memory), format.Bytes.Length);
                    GlobalUnlock(memory);
                    if (SetNativeClipboardData(format.Format, memory) != IntPtr.Zero) continue;
                    GlobalFree(memory); // Windows owns the memory only once SetClipboardData succeeds.
                    throw new Win32Exception();
                }
            }
            finally { CloseClipboard(); }
        }

        private HwndSource? clipboardOwnerWindow;

        /// <summary>Another app may hold the clipboard for a moment, as WPF's own Clipboard class allows for.</summary>
        [ExcludeFromCodeCoverage(Justification = "Opens the user's real clipboard; tests must not touch it.")]
        private static void OpenClipboardOrThrow(IntPtr ownerWindow)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(ownerWindow)) return;
                Thread.Sleep(10);
            }
            throw new Win32Exception(); // An ExternalException: the caller treats it as a busy clipboard.
        }

        [ExcludeFromCodeCoverage(Justification = "Injects real keystrokes into whatever window is in front; tests must never do that.")]
        public bool SendKeys(KeyboardInput[] keys)
        {
            Input[] inputs = keys.Select(key => new Input { Type = INPUT_KEYBOARD, Keyboard = key }).ToArray();
            return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
        }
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
    private const uint GMEM_MOVEABLE = 0x0002;
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr ownerWindow);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", EntryPoint = "SetClipboardData", SetLastError = true)] private static extern IntPtr SetNativeClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
