using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>
/// The keyboard hook's thread, shortcut swaps, resets and key swallowing, driven through fake hook calls: no real
/// system-wide hook is installed and no key is injected; the test calls the hook callbacks itself.
/// </summary>
public sealed class InputKeyboardHookCoverageTests
{
    private const uint VK_LCONTROL = 0xA2, VK_LMENU = 0xA4, VK_LSHIFT = 0xA0, VK_F24 = 0x87;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private static readonly TimeSpan NoReinstall = TimeSpan.FromHours(1);
    private static readonly PushToTalkShortcut ControlF24 = new(PushToTalkModifierKeys.Control, VK_F24);

    [Fact]
    public void KeyMessages_AreReportedAndPassedOn_AndBrokenHandlersNeverStopTyping()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        Assert.True(keyboardHook.Start());
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN)); // No handlers yet,
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN)); // even for a press
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_SYSKEYUP)); // and its release.

        ConcurrentQueue<LowLevelKeyboardEvent> observedKeys = new();
        ConcurrentQueue<PushToTalkShortcutTransition> transitions = new();
        keyboardHook.KeyboardEventObserved += keyEvent => { observedKeys.Enqueue(keyEvent); throw new InvalidOperationException("handler bug"); };
        keyboardHook.ShortcutTransitioned += transition => { transitions.Enqueue(transition); throw new InvalidOperationException("handler bug"); };

        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN));
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_CHAR)); // Not a key down or up.
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN, hookCode: -1));
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LMENU, WM_SYSKEYUP));
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LCONTROL, WM_KEYUP));

        Assert.Equal(new[] { new LowLevelKeyboardEvent(VK_LMENU, true), new LowLevelKeyboardEvent(VK_LMENU, false), new LowLevelKeyboardEvent(VK_LCONTROL, false) },
            observedKeys.ToArray());
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, transitions.ToArray());
        Assert.Equal(8, nativeMethods.ChainedCallCount); // Every message went on to the next hook.
    }

    [Fact]
    public void TheAppsConstructors_InstallNothingUntilStart()
    {
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default);
        using GlobalPushToTalkKeyboardHook shortIntervalHook = new(PushToTalkShortcut.Default, TimeSpan.FromMilliseconds(50));
        keyboardHook.ChangeShortcut(ControlF24);
        keyboardHook.ChangeDictationShortcut(ControlF24);

        Assert.False(keyboardHook.IsInstalled);
        Assert.False(shortIntervalHook.IsInstalled);
        // A modifier-only dictation shortcut would leave no key to swallow.
        Assert.Throws<ArgumentException>(() => keyboardHook.ChangeDictationShortcut(PushToTalkShortcut.Default));
    }

    [Fact]
    public void Start_InstallsTheKeyboardAndFocusHooks_AndDisposeRemovesThem()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);

        Assert.True(keyboardHook.Start());
        Assert.True(keyboardHook.Start()); // Already running: nothing new is installed.
        Assert.Equal(1, nativeMethods.KeyboardInstallCount);
        Assert.NotEqual(KeyboardHookTestNative.GetCurrentThreadId(), nativeMethods.HookThreadId);
        Assert.Equal(new uint[] { 0x0003, 0x0020 }, nativeMethods.WinEventTypes.ToArray()); // Foreground change, desktop switch.

        keyboardHook.Dispose();
        keyboardHook.Dispose();
        Assert.False(keyboardHook.IsInstalled);
        Assert.Equal(new IntPtr[] { 1 }, nativeMethods.RemovedKeyboardHooks.ToArray());
        Assert.Equal(new IntPtr[] { 1003, 1032 }, nativeMethods.RemovedWinEventHooks.ToArray());
    }

    [Fact]
    public void FocusHooksWindowsRefuses_AreNotRemoved()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new() { WinEventInstallResult = _ => IntPtr.Zero };
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);

        Assert.True(keyboardHook.Start());
        keyboardHook.Dispose();

        Assert.Empty(nativeMethods.RemovedWinEventHooks);
        Assert.Equal(new IntPtr[] { 1 }, nativeMethods.RemovedKeyboardHooks.ToArray());
    }

    [Fact]
    public void AKeyboardHookWindowsRefuses_MakesStartReportFalse_AndInstallsNothingElse()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new() { KeyboardInstallResult = _ => IntPtr.Zero };
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);

        Assert.False(keyboardHook.Start());
        Assert.False(keyboardHook.Start());

        Assert.Empty(nativeMethods.WinEventTypes);
        Assert.False(keyboardHook.IsInstalled);
    }

    [Fact]
    public void DisposeBeforeStart_DoesNothing()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        new GlobalPushToTalkKeyboardHook(PushToTalkShortcut.Default, NoReinstall, nativeMethods).Dispose();
        Assert.Equal(0, nativeMethods.KeyboardInstallCount);
    }

    [Fact]
    public void TheHookReadsEachKeysTime_SoAltGrTypingIsNotThePushToTalkShortcut()
    {
        const uint VK_RMENU = 0xA5;
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        ConcurrentQueue<LowLevelKeyboardEvent> observedKeys = new();
        ConcurrentQueue<PushToTalkShortcutTransition> transitions = new();
        keyboardHook.KeyboardEventObserved += observedKeys.Enqueue;
        keyboardHook.ShortcutTransitioned += transitions.Enqueue;
        Assert.True(keyboardHook.Start());

        // AltGr: Windows sends Left Ctrl and Right Alt with one time.
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN, timeMilliseconds: 5000);
        nativeMethods.SendKey(VK_RMENU, WM_SYSKEYDOWN, timeMilliseconds: 5000);
        nativeMethods.SendKey(VK_RMENU, WM_KEYUP, timeMilliseconds: 5100);
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYUP, timeMilliseconds: 5100);
        Assert.Empty(transitions);

        // A real Ctrl, then Right Alt a moment later: the shortcut.
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN, timeMilliseconds: 6000);
        nativeMethods.SendKey(VK_RMENU, WM_SYSKEYDOWN, timeMilliseconds: 6150);
        Assert.Equal([PushToTalkShortcutTransition.Pressed], transitions.ToArray());
        Assert.Equal(new LowLevelKeyboardEvent(VK_RMENU, true, 6150), observedKeys.Last());
    }

    [Fact]
    public void AKeyHookCallThatThrows_IsTraced_AndTheKeyIsStillPassedOn()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        Assert.True(keyboardHook.Start());
        using ThreadTraceCapture traceCapture = new();

        // No key data to read: reading it throws, as running out of memory would.
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKeyWithoutData(WM_KEYDOWN));

        Assert.Equal(1, nativeMethods.ChainedCallCount);
        Assert.Single(traceCapture.Messages, message => message.Contains("Push-to-talk keyboard hook failed"));
    }

    [Fact]
    public void AFocusChangeThatThrows_IsTraced_AndTheHookThreadCarriesOn()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        // Even reporting the handler's failure fails, as building the message would with no memory left.
        keyboardHook.ShortcutTransitioned += _ => throw new ExceptionThatCannotBeDescribed();
        Assert.True(keyboardHook.Start());
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        using ThreadTraceCapture traceCapture = new();

        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN); // The press: its handler fails inside the key hook.
        nativeMethods.RaiseForegroundChange(); // The release: its handler fails inside the focus hook.

        Assert.Single(traceCapture.Messages, message => message.Contains("Push-to-talk keyboard hook failed"));
        Assert.Single(traceCapture.Messages, message => message.Contains("Push-to-talk focus hook failed"));
        Assert.Equal(2, nativeMethods.ChainedCallCount); // Both keys still went on to the next hook.
    }

    /// <summary>Its description throws; the hook writes it with Debug.WriteLine, which the Debug test build keeps.</summary>
    private sealed class ExceptionThatCannotBeDescribed : Exception
    {
        public override string ToString() => throw new OutOfMemoryException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFocusChangeMidPress_ReleasesBothShortcuts_AndStopsSwallowing(bool withDictation)
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        if (withDictation) keyboardHook.ChangeDictationShortcut(ControlF24);
        ConcurrentQueue<PushToTalkShortcutTransition> pushToTalk = new(), dictation = new();
        keyboardHook.ShortcutTransitioned += pushToTalk.Enqueue;
        keyboardHook.DictationShortcutTransitioned += dictation.Enqueue;
        Assert.True(keyboardHook.Start());

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN);
        IntPtr triggerDown = nativeMethods.SendKey(VK_F24, WM_SYSKEYDOWN);
        nativeMethods.RaiseForegroundChange();
        IntPtr triggerUpAfterReset = nativeMethods.SendKey(VK_F24, WM_SYSKEYUP);

        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, pushToTalk.ToArray());
        if (withDictation)
        {
            Assert.Equal((IntPtr)1, triggerDown); // Swallowed while the dictation shortcut is down.
            Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, dictation.ToArray());
        }
        else
        {
            Assert.Equal(KeyboardHookTestNative.ChainedResult, triggerDown);
            Assert.Empty(dictation);
        }
        Assert.Equal(KeyboardHookTestNative.ChainedResult, triggerUpAfterReset); // The reset stopped the swallowing.
    }

    [Fact]
    public void ChangeShortcutBeforeStart_IsUsedRightAway()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        Assert.True(PushToTalkShortcut.TryParse("ctrl+shift+f24", out PushToTalkShortcut controlShiftF24));
        keyboardHook.ChangeShortcut(controlShiftF24);
        ConcurrentQueue<PushToTalkShortcutTransition> transitions = new();
        keyboardHook.ShortcutTransitioned += transitions.Enqueue;
        Assert.True(keyboardHook.Start());

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN); // ctrl+alt is no longer the shortcut.
        Assert.Empty(transitions);
        nativeMethods.SendKey(VK_LSHIFT, WM_SYSKEYDOWN);
        nativeMethods.SendKey(VK_F24, WM_SYSKEYDOWN);
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed }, transitions.ToArray());
    }

    [Fact]
    public void ChangeShortcutWhileRunning_ReleasesThePress_AndAChangeToTheSameShortcutDoesNothing()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        ConcurrentQueue<PushToTalkShortcutTransition> transitions = new();
        keyboardHook.ShortcutTransitioned += transitions.Enqueue;
        Assert.True(keyboardHook.Start());

        keyboardHook.ChangeShortcut(PushToTalkShortcut.Default);
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN);
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed }, transitions.ToArray());

        keyboardHook.ChangeShortcut(ControlF24);
        Assert.True(SpinWait.SpinUntil(() => transitions.Count >= 2, TimeSpan.FromSeconds(5)), "the press in progress was never released");
        keyboardHook.Dispose(); // Every posted change has been handled once this returns.

        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, transitions.ToArray());
        nativeMethods.SendKey(VK_F24, WM_KEYDOWN); // The new state machine forgot the held keys: ctrl must be pressed again.
        nativeMethods.SendKey(VK_F24, WM_KEYUP);
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_F24, WM_KEYDOWN);
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released, PushToTalkShortcutTransition.Pressed },
            transitions.ToArray());
    }

    [Fact]
    public void ChangeDictationShortcutWhileRunning_TakesEffect_AndTurningItOffReleasesAPress()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        keyboardHook.ChangeDictationShortcut(null); // Off while off: nothing to release.
        ConcurrentQueue<PushToTalkShortcutTransition> dictation = new();
        keyboardHook.DictationShortcutTransitioned += transition => { dictation.Enqueue(transition); throw new InvalidOperationException("handler bug"); };
        Assert.True(keyboardHook.Start());

        keyboardHook.ChangeDictationShortcut(ControlF24);
        keyboardHook.ChangeDictationShortcut(null);
        keyboardHook.ChangeDictationShortcut(ControlF24);
        keyboardHook.Dispose(); // The posted changes have all been applied once this returns.

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_F24, WM_KEYDOWN));
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed }, dictation.ToArray());
    }

    [Fact]
    public void TheMeetingShortcut_IsReportedAndSwallowed_BesideTheDictationShortcut()
    {
        const uint VK_M = 0x4D, VK_SPACE = 0x20;
        FakeKeyboardHookNativeMethods nativeMethods = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        Assert.Throws<ArgumentException>(() => keyboardHook.ChangeMeetingShortcut(PushToTalkShortcut.Default)); // Nothing to swallow.
        keyboardHook.ChangeDictationShortcut(new PushToTalkShortcut(PushToTalkModifierKeys.Control | PushToTalkModifierKeys.Alt, VK_SPACE));
        ConcurrentQueue<PushToTalkShortcutTransition> meeting = new(), dictation = new();
        keyboardHook.MeetingShortcutTransitioned += transition => { meeting.Enqueue(transition); throw new InvalidOperationException("handler bug"); };
        keyboardHook.DictationShortcutTransitioned += dictation.Enqueue;
        Assert.True(keyboardHook.Start());
        keyboardHook.ChangeMeetingShortcut(new PushToTalkShortcut(PushToTalkModifierKeys.Control | PushToTalkModifierKeys.Alt, VK_M));
        keyboardHook.Dispose(); // The posted change has been applied once this returns.

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN);
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_M, WM_SYSKEYDOWN));
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_M, WM_SYSKEYUP));
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_SPACE, WM_SYSKEYDOWN));
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_SPACE, WM_SYSKEYUP));
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, meeting.ToArray());
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, dictation.ToArray());

        keyboardHook.ChangeMeetingShortcut(null); // Not running: applied at once.
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_M, WM_SYSKEYDOWN));

        FakeKeyboardHookNativeMethods unheardNative = new();
        using GlobalPushToTalkKeyboardHook unheard = new(PushToTalkShortcut.Default, NoReinstall, unheardNative);
        unheard.ChangeMeetingShortcut(new PushToTalkShortcut(PushToTalkModifierKeys.Control, VK_M));
        Assert.True(unheard.Start());
        unheardNative.SendKey(VK_LCONTROL, WM_KEYDOWN);
        Assert.Equal((IntPtr)1, unheardNative.SendKey(VK_M, WM_KEYDOWN)); // Pressed with nobody listening: still swallowed.
    }

    [Fact]
    public void TurningDictationOffMidPress_ReleasesIt_AndTheTriggerKeyUpIsPassedOn()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        keyboardHook.ChangeDictationShortcut(ControlF24);
        ConcurrentQueue<PushToTalkShortcutTransition> dictation = new();
        keyboardHook.DictationShortcutTransitioned += dictation.Enqueue;
        Assert.True(keyboardHook.Start());

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_F24, WM_KEYDOWN));
        keyboardHook.ChangeDictationShortcut(null);
        Assert.True(SpinWait.SpinUntil(() => dictation.Count >= 2, TimeSpan.FromSeconds(5)), "the dictation press was never released");

        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, dictation.ToArray());
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_KEYUP));
    }

    [Fact]
    public void TheTriggerKey_IsSwallowedOnlyFromThePressUntilItsKeyUp_AutoRepeatIncluded()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        keyboardHook.ChangeDictationShortcut(ControlF24);
        Assert.True(keyboardHook.Start());

        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_KEYDOWN)); // No ctrl: an ordinary F24.
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_KEYUP));
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_F24, WM_KEYDOWN));
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_F24, WM_KEYDOWN)); // Auto-repeat.
        Assert.Equal((IntPtr)1, nativeMethods.SendKey(VK_F24, WM_KEYUP));
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_KEYUP)); // A stray second key-up.
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_LCONTROL, WM_KEYUP));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReinstallThatFindsTheOldHookGone_ReleasesHeldShortcuts_AndARefusedOneKeepsTheOldHook(bool withDictation)
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        nativeMethods.KeyboardInstallResult = callNumber => callNumber == 1 || nativeMethods.AllowReinstall ? callNumber : IntPtr.Zero;
        nativeMethods.KeyboardRemoveResult = hookHandle => hookHandle != 1; // Windows had silently dropped the first hook.
        using GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, TimeSpan.FromMilliseconds(10), nativeMethods);
        if (withDictation) keyboardHook.ChangeDictationShortcut(ControlF24);
        ConcurrentQueue<PushToTalkShortcutTransition> pushToTalk = new(), dictation = new();
        keyboardHook.ShortcutTransitioned += pushToTalk.Enqueue;
        keyboardHook.DictationShortcutTransitioned += dictation.Enqueue;
        Assert.True(keyboardHook.Start());

        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN);
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN);
        nativeMethods.SendKey(VK_F24, WM_SYSKEYDOWN);
        Assert.True(SpinWait.SpinUntil(() => nativeMethods.KeyboardInstallCount >= 3, TimeSpan.FromSeconds(10)), "the reinstall timer never fired");
        Assert.Equal(0, keyboardHook.KeyboardHookReinstallCount); // Refused reinstalls keep the old hook.
        Assert.Empty(nativeMethods.RemovedKeyboardHooks);

        nativeMethods.AllowReinstall = true;
        Assert.True(SpinWait.SpinUntil(() => keyboardHook.KeyboardHookReinstallCount >= 2, TimeSpan.FromSeconds(10)), "the hook was never reinstalled");

        Assert.Equal((IntPtr)1, nativeMethods.RemovedKeyboardHooks.First());
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released }, pushToTalk.ToArray());
        PushToTalkShortcutTransition[] expectedDictation = withDictation ? [PushToTalkShortcutTransition.Pressed, PushToTalkShortcutTransition.Released] : [];
        Assert.Equal(expectedDictation, dictation.ToArray());
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_SYSKEYUP)); // No longer swallowed.
    }

    [Fact]
    public void StrayThreadMessages_AreDispatched_AndChangeMessagesWithNothingPendingChangeNothing()
    {
        FakeKeyboardHookNativeMethods nativeMethods = new();
        GlobalPushToTalkKeyboardHook keyboardHook = new(PushToTalkShortcut.Default, NoReinstall, nativeMethods);
        ConcurrentQueue<PushToTalkShortcutTransition> transitions = new();
        keyboardHook.ShortcutTransitioned += transitions.Enqueue;
        Assert.True(keyboardHook.Start());
        Assert.True(KeyboardHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, KeyboardHookTestNative.WM_APP + 1, IntPtr.Zero, IntPtr.Zero));
        Assert.True(KeyboardHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, KeyboardHookTestNative.WM_APP + 2, IntPtr.Zero, IntPtr.Zero));
        Assert.True(KeyboardHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, KeyboardHookTestNative.WM_APP + 3, IntPtr.Zero, IntPtr.Zero));

        Assert.True(KeyboardHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, KeyboardHookTestNative.WM_TIMER, 12345, IntPtr.Zero));
        Assert.True(KeyboardHookTestNative.PostThreadMessage(nativeMethods.HookThreadId, KeyboardHookTestNative.WM_APP + 9, IntPtr.Zero, IntPtr.Zero));
        keyboardHook.Dispose();

        Assert.Equal(1, nativeMethods.KeyboardInstallCount);
        Assert.Equal(0, keyboardHook.KeyboardHookReinstallCount);
        Assert.Equal(new IntPtr[] { 1 }, nativeMethods.RemovedKeyboardHooks.ToArray());
        nativeMethods.SendKey(VK_LCONTROL, WM_KEYDOWN); // Still ctrl+alt, and no dictation shortcut appeared.
        nativeMethods.SendKey(VK_LMENU, WM_SYSKEYDOWN);
        Assert.Equal(KeyboardHookTestNative.ChainedResult, nativeMethods.SendKey(VK_F24, WM_SYSKEYDOWN));
        Assert.Equal(new[] { PushToTalkShortcutTransition.Pressed }, transitions.ToArray());
    }

    [Fact]
    public void TheWin32Calls_RemoveAndChainWithoutAHook()
    {
        GlobalPushToTalkKeyboardHook.Win32KeyboardHookNativeMethods win32 = new();
        Assert.False(win32.RemoveKeyboardHook(IntPtr.Zero));
        Assert.False(win32.RemoveWinEventHook(IntPtr.Zero));
        Assert.Equal(IntPtr.Zero, win32.CallNextHook(-1, IntPtr.Zero, IntPtr.Zero));
    }
}

file sealed class FakeKeyboardHookNativeMethods : GlobalPushToTalkKeyboardHook.IKeyboardHookNativeMethods
{
    private int keyboardInstallCount;
    private int chainedCallCount;
    private volatile bool allowReinstall;
    private GlobalPushToTalkKeyboardHook.LowLevelKeyboardProc? keyboardCallback;
    private volatile GlobalPushToTalkKeyboardHook.WinEventCallback? winEventCallback;

    /// <summary>The handle returned by keyboard install call N (1-based); a call's number by default.</summary>
    public Func<int, IntPtr> KeyboardInstallResult { get; set; } = callNumber => callNumber;
    public Func<IntPtr, bool> KeyboardRemoveResult { get; set; } = _ => true;
    public Func<uint, IntPtr> WinEventInstallResult { get; init; } = eventType => (IntPtr)(1000 + eventType);
    public bool AllowReinstall { get => allowReinstall; set => allowReinstall = value; }
    public int KeyboardInstallCount => Volatile.Read(ref keyboardInstallCount);
    public int ChainedCallCount => Volatile.Read(ref chainedCallCount);
    public uint HookThreadId { get; private set; }
    public ConcurrentQueue<uint> WinEventTypes { get; } = new();
    public ConcurrentQueue<IntPtr> RemovedKeyboardHooks { get; } = new();
    public ConcurrentQueue<IntPtr> RemovedWinEventHooks { get; } = new();

    public IntPtr InstallKeyboardHook(GlobalPushToTalkKeyboardHook.LowLevelKeyboardProc callback)
    {
        keyboardCallback = callback;
        HookThreadId = KeyboardHookTestNative.GetCurrentThreadId();
        return KeyboardInstallResult(Interlocked.Increment(ref keyboardInstallCount));
    }

    public bool RemoveKeyboardHook(IntPtr hookHandle)
    {
        RemovedKeyboardHooks.Enqueue(hookHandle);
        return KeyboardRemoveResult(hookHandle);
    }

    public IntPtr CallNextHook(int hookCode, IntPtr keyboardMessage, IntPtr keyboardHookStructPointer)
    {
        Interlocked.Increment(ref chainedCallCount);
        return KeyboardHookTestNative.ChainedResult;
    }

    public IntPtr InstallWinEventHook(uint eventType, GlobalPushToTalkKeyboardHook.WinEventCallback callback)
    {
        winEventCallback = callback;
        WinEventTypes.Enqueue(eventType);
        return WinEventInstallResult(eventType);
    }

    public bool RemoveWinEventHook(IntPtr eventHook)
    {
        RemovedWinEventHooks.Enqueue(eventHook);
        return true;
    }

    public IntPtr SendKeyWithoutData(int keyboardMessage) => keyboardCallback!(0, keyboardMessage, IntPtr.Zero);

    /// <summary>Calls the keyboard hook callback the way Windows would, with a KBDLLHOOKSTRUCT holding the key.</summary>
    public IntPtr SendKey(uint virtualKeyCode, int keyboardMessage, int hookCode = 0, uint timeMilliseconds = 0)
    {
        IntPtr hookStruct = Marshal.AllocHGlobal(24);
        try
        {
            for (int offset = 0; offset < 24; offset += 4) Marshal.WriteInt32(hookStruct, offset, 0);
            Marshal.WriteInt32(hookStruct, (int)virtualKeyCode);
            Marshal.WriteInt32(hookStruct, 12, (int)timeMilliseconds);
            return keyboardCallback!(hookCode, keyboardMessage, hookStruct);
        }
        finally { Marshal.FreeHGlobal(hookStruct); }
    }

    /// <summary>Start returns once the keyboard hook is in; the hook thread installs the foreground hook just after, so wait for it.</summary>
    public void RaiseForegroundChange()
    {
        Assert.True(SpinWait.SpinUntil(() => winEventCallback is not null, TimeSpan.FromSeconds(5)), "The foreground hook was never installed.");
        winEventCallback!(IntPtr.Zero, 0x0003, IntPtr.Zero, 0, 0, 0, 0);
    }
}

file static class KeyboardHookTestNative
{
    public static readonly IntPtr ChainedResult = 7;
    public const uint WM_TIMER = 0x0113, WM_APP = 0x8000;

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, IntPtr lParam);
}
