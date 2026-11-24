using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Clicky.Windows.Companion;

namespace Clicky.Windows.Tests;

/// <summary>These tests swap <see cref="CompanionActions"/>' static clipboard and shell seams, so nothing else may run beside them.</summary>
[CollectionDefinition(nameof(CompanionActionsSeamCollection), DisableParallelization = true)]
public sealed class CompanionActionsSeamCollection;

/// <summary>Copy's retries and Open's refusals and failures, without the real clipboard or shell.</summary>
[Collection(nameof(CompanionActionsSeamCollection))]
public sealed class CompanionActionsCoverageTests : IDisposable
{
    private readonly Action<string> originalSetClipboardText = CompanionActions.SetClipboardText;
    private readonly Func<ProcessStartInfo, Process?> originalStartProcess = CompanionActions.StartProcess;

    public void Dispose()
    {
        CompanionActions.SetClipboardText = originalSetClipboardText;
        CompanionActions.StartProcess = originalStartProcess;
    }

    [Fact]
    public void Copy_RetriesWhileAnotherAppHoldsTheClipboard()
    {
        List<string> copiedTexts = [];
        int attempts = 0;
        CompanionActions.SetClipboardText = text =>
        {
            if (++attempts < 3) throw new COMException("clipboard locked");
            copiedTexts.Add(text);
        };

        Assert.True(CompanionActions.Copy("hello"));
        Assert.Equal(3, attempts);
        Assert.Equal(["hello"], copiedTexts);
    }

    [Fact]
    public void Copy_GivesUpAfterFiveAttempts()
    {
        int attempts = 0;
        CompanionActions.SetClipboardText = _ =>
        {
            attempts++;
            throw new COMException("clipboard locked");
        };

        Assert.False(CompanionActions.Copy("hello"));
        Assert.Equal(5, attempts);
    }

    [Fact]
    public void Open_RefusesAnythingButWebAndSettingsLinks_WithoutStartingAProcess()
    {
        List<ProcessStartInfo> startedProcesses = [];
        CompanionActions.StartProcess = startInfo => { startedProcesses.Add(startInfo); return null; };

        Assert.False(CompanionActions.Open("file:///C:/Windows/System32/cmd.exe"));
        Assert.False(CompanionActions.Open("notepad"));
        Assert.Empty(startedProcesses);
    }

    [Fact]
    public void Open_HandsAnAllowedLinkToTheShell_AndReleasesTheProcessHandle()
    {
        List<ProcessStartInfo> startedProcesses = [];
        CompanionActions.StartProcess = startInfo => { startedProcesses.Add(startInfo); return new Process(); };
        Assert.True(CompanionActions.Open("  https://example.com/menu "));

        CompanionActions.StartProcess = startInfo => { startedProcesses.Add(startInfo); return null; };
        Assert.True(CompanionActions.Open("ms-settings:bluetooth"));

        Assert.Equal(["https://example.com/menu", "ms-settings:bluetooth"], startedProcesses.Select(startInfo => startInfo.FileName));
        Assert.All(startedProcesses, startInfo => Assert.True(startInfo.UseShellExecute));
    }

    [Fact]
    public void Open_ReportsFailure_WhenTheShellCannotOpenIt()
    {
        CompanionActions.StartProcess = _ => throw new Win32Exception("no handler");
        Assert.False(CompanionActions.Open("https://example.com"));

        CompanionActions.StartProcess = _ => throw new InvalidOperationException("no file name");
        Assert.False(CompanionActions.Open("https://example.com"));
    }
}
