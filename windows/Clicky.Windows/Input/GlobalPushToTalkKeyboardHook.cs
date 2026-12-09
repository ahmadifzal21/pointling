using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Clicky.Windows.Input;

/// <summary>One key going down or up anywhere in the session, as seen by the low-level hook.</summary>
/// <param name="VirtualKeyCode">Left/right-specific virtual key (e.g. VK_LCONTROL 0xA2, VK_RMENU 0xA5).</param>
/// <param name="IsKeyDown">True for WM_KEYDOWN / WM_SYSKEYDOWN (auto-repeat included), false for key-up.</param>
/// <param name="TimeMilliseconds">KBDLLHOOKSTRUCT.time: Windows gives AltGr's two key-downs the same one.</param>
public readonly record struct LowLevelKeyboardEvent(uint VirtualKeyCode, bool IsKeyDown, uint TimeMilliseconds = 0);

/// <summary>
/// System-wide keyboard watcher, the Windows counterpart of the Mac's listen-only
/// CGEvent tap in GlobalPushToTalkShortcutMonitor. A WH_KEYBOARD_LL hook is called on the thread
/// that installed it, and only while that thread pumps messages, so the hook gets its own
/// background thread with a GetMessage loop: a busy WPF dispatcher can then never delay every
/// keystroke on the machine (Windows silently drops hooks slower than LowLevelHooksTimeout).
/// The shortcut state machine and the foreground-change reset both run on that thread, so the
/// state machine needs no locking.
/// </summary>
public sealed class GlobalPushToTalkKeyboardHook : IDisposable
{
    private Thread? hookThread;
    private uint hookThreadId;
    private IntPtr keyboardHookHandle;
    private LowLevelKeyboardProc? keyboardHookCallback; // kept in a field so the GC can't collect it while hooked
    private IntPtr foregroundEventHook;
    private IntPtr desktopSwitchEventHook;
    private WinEventCallback? foregroundEventCallback; // same GC reason
    private PushToTalkShortcutStateMachine shortcutStateMachine; // only touched on the hook thread once started
    private volatile PushToTalkShortcut? pendingShortcut;
    private readonly SwallowedShortcut dictation;
    private readonly SwallowedShortcut meeting;

    /// <summary>
    /// Windows (7+) silently unhooks a low-level hook that exceeds LowLevelHooksTimeout, with no
    /// notification and no reliable way to detect it, so the hook is simply reinstalled this often.
    /// </summary>
    private static readonly TimeSpan DefaultKeyboardHookReinstallInterval = TimeSpan.FromSeconds(10);

    private readonly TimeSpan keyboardHookReinstallInterval;
    private readonly IKeyboardHookNativeMethods nativeMethods;

    public GlobalPushToTalkKeyboardHook(PushToTalkShortcut shortcut)
        : this(shortcut, DefaultKeyboardHookReinstallInterval)
    {
    }

    /// <summary>Tests pass a short interval to exercise the reinstall without waiting.</summary>
    internal GlobalPushToTalkKeyboardHook(PushToTalkShortcut shortcut, TimeSpan keyboardHookReinstallInterval)
        : this(shortcut, keyboardHookReinstallInterval, new Win32KeyboardHookNativeMethods())
    {
    }

    /// <summary>Tests also pass fake hook calls, so no real system-wide hook is installed.</summary>
    internal GlobalPushToTalkKeyboardHook(PushToTalkShortcut shortcut, TimeSpan keyboardHookReinstallInterval, IKeyboardHookNativeMethods nativeMethods)
    {
        shortcutStateMachine = new PushToTalkShortcutStateMachine(shortcut);
        dictation = new SwallowedShortcut("Dictation", WM_APP_CHANGE_DICTATION_SHORTCUT, transition => DictationShortcutTransitioned?.Invoke(transition));
        meeting = new SwallowedShortcut("Meeting", WM_APP_CHANGE_MEETING_SHORTCUT, transition => MeetingShortcutTransitioned?.Invoke(transition));
        this.keyboardHookReinstallInterval = keyboardHookReinstallInterval;
        this.nativeMethods = nativeMethods;
    }

    /// <summary>How many times the periodic reinstall has replaced the hook (for tests).</summary>
    internal int KeyboardHookReinstallCount { get; private set; }

    /// <summary>
    /// Raised on the hook thread for every key down/up. Handlers must return quickly and marshal
    /// any real work elsewhere; the keystroke is held up until they return.
    /// </summary>
    public event Action<LowLevelKeyboardEvent>? KeyboardEventObserved;

    /// <summary>Raised on the hook thread when the shortcut is pressed or released; same rules as above.</summary>
    public event Action<PushToTalkShortcutTransition>? ShortcutTransitioned;

    /// <summary>
    /// Raised on the hook thread when the dictation notepad shortcut (E12) is pressed or released. Its trigger key is swallowed
    /// (the app never sees the space of ctrl+alt+space); its modifiers pass through like every other key.
    /// </summary>
    public event Action<PushToTalkShortcutTransition>? DictationShortcutTransitioned;

    /// <summary>Raised on the hook thread when the meeting notes shortcut is pressed or released; its trigger key is swallowed the same way.</summary>
    public event Action<PushToTalkShortcutTransition>? MeetingShortcutTransitioned;

    public bool IsInstalled => keyboardHookHandle != IntPtr.Zero;

    /// <summary>Starts the hook thread and waits until the hook is installed. Returns whether it was.</summary>
    public bool Start()
    {
        if (hookThread != null)
        {
            return IsInstalled;
        }

        using var hookInstallAttempted = new ManualResetEventSlim();
        hookThread = new Thread(() => RunHookMessageLoop(hookInstallAttempted))
        {
            IsBackground = true, // never keeps the process alive on exit
            Name = "Pointling push-to-talk keyboard hook",
        };
        hookThread.Start();
        hookInstallAttempted.Wait();
        return IsInstalled;
    }

    private void RunHookMessageLoop(ManualResetEventSlim hookInstallAttempted)
    {
        hookThreadId = GetCurrentThreadId();
        keyboardHookCallback = HandleLowLevelKeyboardEvent;
        keyboardHookHandle = nativeMethods.InstallKeyboardHook(keyboardHookCallback);
        // Forces this thread's message queue to exist before Start returns, so Dispose's WM_QUIT can't be lost.
        PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);
        hookInstallAttempted.Set();
        if (keyboardHookHandle == IntPtr.Zero)
        {
            return;
        }

        // Out-of-context WinEvents are delivered through this thread's message loop.
        foregroundEventCallback = HandleForegroundChanged;
        foregroundEventHook = nativeMethods.InstallWinEventHook(EVENT_SYSTEM_FOREGROUND, foregroundEventCallback);
        // Ctrl+Alt+Del, Win+L and UAC switch to the secure desktop without a foreground change here,
        // and the key-ups happen there, so a desktop switch resets too.
        desktopSwitchEventHook = nativeMethods.InstallWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH, foregroundEventCallback);

        // A thread timer (no window) posts WM_TIMER to this loop.
        UIntPtr reinstallTimerId = SetTimer(IntPtr.Zero, UIntPtr.Zero, (uint)keyboardHookReinstallInterval.TotalMilliseconds, IntPtr.Zero);

        // GetMessage returns 0 on WM_QUIT (posted by Dispose) and -1 on error; stop on either.
        while (GetMessage(out NativeMessage message, IntPtr.Zero, 0, 0) > 0)
        {
            if (message.Message == WM_TIMER && message.WParam == (IntPtr)(nuint)reinstallTimerId)
            {
                ReinstallKeyboardHook();
                continue;
            }

            if (message.Message == WM_APP_CHANGE_SHORTCUT)
            {
                ApplyPendingShortcut();
                continue;
            }

            if (message.Message == WM_APP_CHANGE_DICTATION_SHORTCUT || message.Message == WM_APP_CHANGE_MEETING_SHORTCUT)
            {
                ApplyPendingSwallowedShortcut(message.Message == WM_APP_CHANGE_DICTATION_SHORTCUT ? dictation : meeting);
                continue;
            }

            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        KillTimer(IntPtr.Zero, reinstallTimerId);

        if (foregroundEventHook != IntPtr.Zero)
        {
            nativeMethods.RemoveWinEventHook(foregroundEventHook);
            foregroundEventHook = IntPtr.Zero;
        }

        if (desktopSwitchEventHook != IntPtr.Zero)
        {
            nativeMethods.RemoveWinEventHook(desktopSwitchEventHook);
            desktopSwitchEventHook = IntPtr.Zero;
        }

        nativeMethods.RemoveKeyboardHook(keyboardHookHandle);
        keyboardHookHandle = IntPtr.Zero;
    }

    /// <summary>
    /// Switches to a new shortcut (the config changed). Safe from any thread: the swap is posted to
    /// the hook thread so the state machine is never touched concurrently. A press in progress is
    /// released first, so changing the shortcut mid-press can't leave Clicky listening.
    /// </summary>
    public void ChangeShortcut(PushToTalkShortcut shortcut)
    {
        if (hookThread == null)
        {
            shortcutStateMachine = new PushToTalkShortcutStateMachine(shortcut);
            return;
        }

        pendingShortcut = shortcut;
        PostThreadMessage(hookThreadId, WM_APP_CHANGE_SHORTCUT, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// Sets the dictation notepad shortcut, or turns it off (null). It needs a trigger key: only that key is swallowed, so a
    /// modifier-only shortcut would leave nothing to swallow and would collide with push-to-talk. Safe from any thread.
    /// </summary>
    public void ChangeDictationShortcut(PushToTalkShortcut? shortcut) => ChangeSwallowedShortcut(dictation, shortcut);

    /// <summary>Sets the meeting notes shortcut, or turns it off (null); same rules as the dictation shortcut.</summary>
    public void ChangeMeetingShortcut(PushToTalkShortcut? shortcut) => ChangeSwallowedShortcut(meeting, shortcut);

    private void ChangeSwallowedShortcut(SwallowedShortcut swallowed, PushToTalkShortcut? shortcut)
    {
        if (shortcut is { TriggerVirtualKeyCode: null }) throw new ArgumentException($"The {swallowed.Name.ToLowerInvariant()} shortcut needs a non-modifier key.", nameof(shortcut));
        swallowed.Pending = shortcut ?? SwallowedShortcutOff;
        if (hookThread == null) ApplyPendingSwallowedShortcut(swallowed);
        else PostThreadMessage(hookThreadId, swallowed.ChangeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Stands for "no shortcut" in the volatile field (null means "no change pending").</summary>
    private static readonly PushToTalkShortcut SwallowedShortcutOff = new(PushToTalkModifierKeys.None, 0);

    private static void ApplyPendingSwallowedShortcut(SwallowedShortcut swallowed)
    {
        if (swallowed.Pending is not { } shortcut) return;
        swallowed.Pending = null;
        swallowed.Release();
        swallowed.StateMachine = shortcut == SwallowedShortcutOff ? null : new PushToTalkShortcutStateMachine(shortcut);
    }

    /// <summary>
    /// A shortcut with a trigger key that the hook swallows from its press to its key-up (the dictation notepad's, the meeting
    /// notes'). Its state is touched on the hook thread only, except <see cref="Pending"/>.
    /// </summary>
    private sealed class SwallowedShortcut(string name, uint changeMessage, Action<PushToTalkShortcutTransition> raise)
    {
        public string Name => name;
        public uint ChangeMessage => changeMessage;
        public PushToTalkShortcutStateMachine? StateMachine;
        public volatile PushToTalkShortcut? Pending;
        private bool isSwallowingTriggerKey;

        /// <summary>Feeds the key to the shortcut; true when the key must be swallowed.</summary>
        public bool Handle(LowLevelKeyboardEvent keyboardEvent)
        {
            if (StateMachine is not { } stateMachine) return false;
            PushToTalkShortcutTransition transition = stateMachine.HandleKeyboardEvent(keyboardEvent);
            Raise(transition);
            if (keyboardEvent.VirtualKeyCode != stateMachine.Shortcut.TriggerVirtualKeyCode) return false;
            // Swallow the trigger from the press until its key-up, auto-repeats included.
            if (transition == PushToTalkShortcutTransition.Pressed) isSwallowingTriggerKey = true;
            if (!isSwallowingTriggerKey) return false;
            if (!keyboardEvent.IsKeyDown) isSwallowingTriggerKey = false;
            return true;
        }

        /// <summary>Forgets held keys (a missed key-up), raising the release if the shortcut was down.</summary>
        public void Release()
        {
            Raise(StateMachine?.ResetHeldKeys() ?? PushToTalkShortcutTransition.None);
            isSwallowingTriggerKey = false;
        }

        private void Raise(PushToTalkShortcutTransition transition)
        {
            if (transition == PushToTalkShortcutTransition.None) return;
            try
            {
                raise(transition);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"{name} shortcut handler failed: {exception}");
            }
        }
    }

    private void ApplyPendingShortcut()
    {
        if (pendingShortcut is not { } shortcut || shortcut == shortcutStateMachine.Shortcut)
        {
            return;
        }

        RaiseShortcutTransition(shortcutStateMachine.ResetHeldKeys());
        shortcutStateMachine = new PushToTalkShortcutStateMachine(shortcut);
    }

    /// <summary>
    /// Installs a fresh hook, then removes the old one. Hook callbacks only arrive while this thread
    /// pumps, so nothing is delivered twice or missed in between. If the old handle was already gone
    /// (Windows dropped it), key-ups may have been missed while it was, so held keys are forgotten.
    /// </summary>
    private void ReinstallKeyboardHook()
    {
        IntPtr replacementHookHandle = nativeMethods.InstallKeyboardHook(keyboardHookCallback!);
        if (replacementHookHandle == IntPtr.Zero)
        {
            return; // keep the old hook; try again next tick
        }

        bool wasOldHookStillInstalled = nativeMethods.RemoveKeyboardHook(keyboardHookHandle);
        keyboardHookHandle = replacementHookHandle;
        KeyboardHookReinstallCount++;
        if (!wasOldHookStillInstalled)
        {
            RaiseShortcutTransition(shortcutStateMachine.ResetHeldKeys());
            dictation.Release();
            meeting.Release();
        }
    }

    /// <summary>A focus or desktop change mid-press can swallow the key-up (see ResetHeldKeys), so release rather than stick.</summary>
    private void HandleForegroundChanged(IntPtr eventHook, uint eventType, IntPtr windowHandle,
        int objectId, int childId, uint eventThreadId, uint eventTimeMilliseconds)
    {
        // Called straight from user32: an exception escaping it ends Clicky (0xC000041D).
        try
        {
            RaiseShortcutTransition(shortcutStateMachine.ResetHeldKeys());
            dictation.Release();
            meeting.Release();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning($"Push-to-talk focus hook failed: {exception.Message}");
        }
    }

    private void RaiseShortcutTransition(PushToTalkShortcutTransition shortcutTransition)
    {
        if (shortcutTransition == PushToTalkShortcutTransition.None)
        {
            return;
        }

        try
        {
            ShortcutTransitioned?.Invoke(shortcutTransition);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Push-to-talk transition handler failed: {exception}");
        }
    }

    private IntPtr HandleLowLevelKeyboardEvent(int hookCode, IntPtr keyboardMessage, IntPtr keyboardHookStructPointer)
    {
        // An exception escaping into user32 ends Clicky (0xC000041D); on any failure the key is passed on untouched.
        try
        {
            if (hookCode >= 0)
            {
                int message = keyboardMessage.ToInt32();
                // Alt (alone or with ctrl) turns key messages into WM_SYS*, so both families count.
                bool isKeyDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                bool isKeyUp = message is WM_KEYUP or WM_SYSKEYUP;
                if (isKeyDown || isKeyUp)
                {
                    uint virtualKeyCode = (uint)Marshal.ReadInt32(keyboardHookStructPointer); // KBDLLHOOKSTRUCT.vkCode is first
                    uint eventTime = (uint)Marshal.ReadInt32(keyboardHookStructPointer, 12); // then scanCode, flags, time
                    LowLevelKeyboardEvent keyboardEvent = new(virtualKeyCode, isKeyDown, eventTime);
                    try
                    {
                        KeyboardEventObserved?.Invoke(keyboardEvent);
                    }
                    catch (Exception exception)
                    {
                        // An exception escaping into user32 would crash the process; keep typing alive instead.
                        System.Diagnostics.Debug.WriteLine($"Push-to-talk keyboard handler failed: {exception}");
                    }

                    RaiseShortcutTransition(shortcutStateMachine.HandleKeyboardEvent(keyboardEvent));
                    bool isDictationKey = dictation.Handle(keyboardEvent);
                    if (meeting.Handle(keyboardEvent) | isDictationKey) return 1; // Both see every key, so neither misses a key-up.
                }
            }
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning($"Push-to-talk keyboard hook failed: {exception.Message}");
        }

        return nativeMethods.CallNextHook(hookCode, keyboardMessage, keyboardHookStructPointer);
    }

    public void Dispose()
    {
        if (hookThread == null)
        {
            return;
        }

        PostThreadMessage(hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        hookThread.Join();
        hookThread = null;
        keyboardHookCallback = null;
        foregroundEventCallback = null;
    }

    // ---- Win32 interop ----

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;
    private const uint PM_NOREMOVE = 0x0000;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_APP_CHANGE_SHORTCUT = 0x8000 + 1; // WM_APP + 1
    private const uint WM_APP_CHANGE_DICTATION_SHORTCUT = 0x8000 + 2;
    private const uint WM_APP_CHANGE_MEETING_SHORTCUT = 0x8000 + 3;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x0020;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    internal delegate IntPtr LowLevelKeyboardProc(int hookCode, IntPtr keyboardMessage, IntPtr keyboardHookStructPointer);

    internal delegate void WinEventCallback(IntPtr eventHook, uint eventType, IntPtr windowHandle,
        int objectId, int childId, uint eventThreadId, uint eventTimeMilliseconds);

    /// <summary>The Win32 calls that install, remove and chain the hooks; tests pass fakes.</summary>
    internal interface IKeyboardHookNativeMethods
    {
        IntPtr InstallKeyboardHook(LowLevelKeyboardProc callback);
        bool RemoveKeyboardHook(IntPtr hookHandle);
        IntPtr CallNextHook(int hookCode, IntPtr keyboardMessage, IntPtr keyboardHookStructPointer);
        IntPtr InstallWinEventHook(uint eventType, WinEventCallback callback);
        bool RemoveWinEventHook(IntPtr eventHook);
    }

    internal sealed class Win32KeyboardHookNativeMethods : IKeyboardHookNativeMethods
    {
        [ExcludeFromCodeCoverage(Justification = "Installs a real system-wide WH_KEYBOARD_LL hook; tests must never do that.")]
        public IntPtr InstallKeyboardHook(LowLevelKeyboardProc callback) => SetWindowsHookEx(WH_KEYBOARD_LL, callback, GetModuleHandle(null), 0);

        public bool RemoveKeyboardHook(IntPtr hookHandle) => UnhookWindowsHookEx(hookHandle);

        public IntPtr CallNextHook(int hookCode, IntPtr keyboardMessage, IntPtr keyboardHookStructPointer) =>
            CallNextHookEx(IntPtr.Zero, hookCode, keyboardMessage, keyboardHookStructPointer);

        [ExcludeFromCodeCoverage(Justification = "Installs a real system-wide WinEvent hook; tests must never do that.")]
        public IntPtr InstallWinEventHook(uint eventType, WinEventCallback callback) =>
            SetWinEventHook(eventType, eventType, IntPtr.Zero, callback, 0, 0, WINEVENT_OUTOFCONTEXT);

        public bool RemoveWinEventHook(IntPtr eventHook) => UnhookWinEvent(eventHook);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr WindowHandle;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, IntPtr moduleHandle, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hookHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hookHandle, int hookCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr windowHandle, UIntPtr timerId, uint intervalMilliseconds, IntPtr timerProc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr windowHandle, UIntPtr timerId);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr eventHookModule,
        WinEventCallback callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr eventHook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, IntPtr windowHandle, uint messageFilterMin, uint messageFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr windowHandle, uint messageFilterMin, uint messageFilterMax, uint removeFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);
}
