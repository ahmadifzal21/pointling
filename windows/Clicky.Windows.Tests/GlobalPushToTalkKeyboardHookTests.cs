using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

public sealed class GlobalPushToTalkKeyboardHookTests
{
    private const ushort VK_F24 = 0x87; // no app binds F24, so injecting it is harmless

    [Fact]
    public void InstalledHook_SeesInjectedKeyDownThenUp_AndStopsOnDispose()
    {
        ConcurrentQueue<LowLevelKeyboardEvent> observedEvents = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        keyboardHook.KeyboardEventObserved += observedEvents.Enqueue;

        Assert.True(keyboardHook.Start());
        Assert.True(keyboardHook.Start()); // second Start is a no-op
        SendKey(VK_F24, isKeyUp: false);
        SendKey(VK_F24, isKeyUp: true);
        Assert.True(SpinWait.SpinUntil(() => observedEvents.Count(e => e.VirtualKeyCode == VK_F24) >= 2, TimeSpan.FromSeconds(5)));
        LowLevelKeyboardEvent[] f24Events = observedEvents.Where(e => e.VirtualKeyCode == VK_F24).ToArray();
        Assert.Equal(new[] { true, false }, f24Events.Select(e => e.IsKeyDown).ToArray());
        Assert.All(f24Events, e => Assert.NotEqual(0u, e.TimeMilliseconds)); // Windows' own time for each key.

        keyboardHook.Dispose();
        Assert.False(keyboardHook.IsInstalled);
        observedEvents.Clear();
        SendKey(VK_F24, isKeyUp: false);
        SendKey(VK_F24, isKeyUp: true);
        Thread.Sleep(200);
        Assert.DoesNotContain(observedEvents, e => e.VirtualKeyCode == VK_F24);
    }

    [Fact]
    public void InstalledHook_TurnsInjectedCtrlAltIntoPressedThenReleased()
    {
        const ushort VK_LCONTROL = 0xA2, VK_LMENU = 0xA4;
        ConcurrentQueue<PushToTalkShortcutTransition> observedTransitions = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        keyboardHook.ShortcutTransitioned += observedTransitions.Enqueue;
        Assert.True(keyboardHook.Start());
        try
        {
            SendKey(VK_LCONTROL, isKeyUp: false);
            SendKey(VK_LMENU, isKeyUp: false);
        }
        finally
        {
            // Always let go, so a failure can't leave ctrl+alt held down on the test machine.
            SendKey(VK_LMENU, isKeyUp: true);
            SendKey(VK_LCONTROL, isKeyUp: true);
        }

        Assert.True(SpinWait.SpinUntil(() => observedTransitions.Count >= 2, TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, observedTransitions.ToArray());
    }

    [Fact]
    public void PeriodicReinstall_ReplacesTheHookAndKeysStillArrive()
    {
        ConcurrentQueue<LowLevelKeyboardEvent> observedEvents = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, TimeSpan.FromMilliseconds(50));
        keyboardHook.KeyboardEventObserved += observedEvents.Enqueue;
        Assert.True(keyboardHook.Start());
        Assert.True(SpinWait.SpinUntil(() => keyboardHook.KeyboardHookReinstallCount >= 3, TimeSpan.FromSeconds(5)));
        Assert.True(keyboardHook.IsInstalled);

        SendKey(VK_F24, isKeyUp: false);
        SendKey(VK_F24, isKeyUp: true);
        Assert.True(SpinWait.SpinUntil(() => observedEvents.Count(e => e.VirtualKeyCode == VK_F24) >= 2, TimeSpan.FromSeconds(5)));
        Thread.Sleep(100);
        Assert.Equal(2, observedEvents.Count(e => e.VirtualKeyCode == VK_F24)); // each key seen once, not once per hook
    }

    [Fact]
    public void ChangeShortcut_ReleasesAPressInProgressAndUsesTheNewShortcut()
    {
        const ushort VK_LCONTROL = 0xA2, VK_LMENU = 0xA4, VK_LSHIFT = 0xA0;
        ConcurrentQueue<PushToTalkShortcutTransition> observedTransitions = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        keyboardHook.ShortcutTransitioned += observedTransitions.Enqueue;
        Assert.True(keyboardHook.Start());
        Assert.True(PushToTalkShortcut.TryParse("ctrl+shift+f24", out PushToTalkShortcut newShortcut));
        try
        {
            SendKey(VK_LCONTROL, isKeyUp: false);
            SendKey(VK_LMENU, isKeyUp: false);
            Assert.True(SpinWait.SpinUntil(() => observedTransitions.Count >= 1, TimeSpan.FromSeconds(5)));
            keyboardHook.ChangeShortcut(newShortcut);
            Assert.True(SpinWait.SpinUntil(() => observedTransitions.Count >= 2, TimeSpan.FromSeconds(5)));
            // The new shortcut starts with no held keys, so ctrl is pressed again, as a user would.
            SendKey(VK_LMENU, isKeyUp: true);
            SendKey(VK_LCONTROL, isKeyUp: true);
            SendKey(VK_LCONTROL, isKeyUp: false);
            SendKey(VK_LSHIFT, isKeyUp: false);
            SendKey(VK_F24, isKeyUp: false);
        }
        finally
        {
            SendKey(VK_F24, isKeyUp: true);
            SendKey(VK_LSHIFT, isKeyUp: true);
            SendKey(VK_LMENU, isKeyUp: true);
            SendKey(VK_LCONTROL, isKeyUp: true);
        }

        Assert.True(SpinWait.SpinUntil(() => observedTransitions.Count >= 4, TimeSpan.FromSeconds(5)));
        Assert.Equal(
            new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released, PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released },
            observedTransitions.ToArray());
    }

    [Fact]
    public void DictationShortcut_IsReported_AndItsTriggerKeyIsSwallowed()
    {
        const ushort VK_LCONTROL = 0xA2;
        // Hooks installed later run first, so this earlier one only sees keys the dictation hook passed on.
        ConcurrentQueue<LowLevelKeyboardEvent> keysPassedOn = new();
        using GlobalPushToTalkKeyboardHook observer = new(PushToTalkShortcut.Default);
        observer.KeyboardEventObserved += keysPassedOn.Enqueue;
        Assert.True(observer.Start());

        ConcurrentQueue<PushToTalkShortcutTransition> dictationTransitions = new();
        ConcurrentQueue<PushToTalkShortcutTransition> pushToTalkTransitions = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        keyboardHook.ChangeDictationShortcut(new PushToTalkShortcut(PushToTalkModifierKeys.Control, VK_F24));
        keyboardHook.DictationShortcutTransitioned += dictationTransitions.Enqueue;
        keyboardHook.ShortcutTransitioned += pushToTalkTransitions.Enqueue;
        Assert.True(keyboardHook.Start());
        try
        {
            SendKey(VK_LCONTROL, isKeyUp: false);
            SendKey(VK_F24, isKeyUp: false);
            SendKey(VK_F24, isKeyUp: true);
        }
        finally
        {
            SendKey(VK_LCONTROL, isKeyUp: true);
        }

        Assert.True(SpinWait.SpinUntil(() => dictationTransitions.Count >= 2 && keysPassedOn.Count(e => e.VirtualKeyCode == VK_LCONTROL) >= 2, TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, dictationTransitions.ToArray());
        Assert.DoesNotContain(keysPassedOn, e => e.VirtualKeyCode == VK_F24); // Swallowed: the app in front never sees it.
        Assert.Empty(pushToTalkTransitions); // ctrl alone isn't push-to-talk's ctrl+alt.

        Assert.Throws<ArgumentException>(() => keyboardHook.ChangeDictationShortcut(PushToTalkShortcut.Default)); // Nothing to swallow.
    }

    private static void SendKey(ushort virtualKey, bool isKeyUp)
    {
        KeyboardInput[] inputs = [new KeyboardInput { Type = 1, VirtualKey = virtualKey, Flags = isKeyUp ? 2u : 0u }];
        Assert.Equal(1u, SendInput(1, inputs, Marshal.SizeOf<KeyboardInput>()));
    }

    /// <summary>INPUT with a KEYBDINPUT payload, padded to the size of the union's largest member (MOUSEINPUT).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)] // x64 layout: the union starts at 8 for pointer alignment
    private struct KeyboardInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort VirtualKey;
        [FieldOffset(10)] public ushort ScanCode;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, KeyboardInput[] inputs, int inputSize);
}
