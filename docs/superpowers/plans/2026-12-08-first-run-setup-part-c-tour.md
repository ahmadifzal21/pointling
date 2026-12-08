# Part C: the first-run tour (Tasks C1–C12)

Part of `docs/superpowers/plans/2026-12-08-first-run-setup.md`; its Global Constraints apply. Spec Part 3. Each task
ends with its filter, then the full gate at 100%.

Step ids after this part: Welcome `0.1`; Set up `5.1` (Pick your AI), `5.2`–`5.7` (install, sign in, API, as today),
`1.5` (Pointling's voice), `4.1` (Meeting transcripts, reusing the removed Keys chapter's id); Try it: talk `1.1` (Hold
to talk, merged with 1.2), `1.3`, `1.4`; Try it: dictate `2.1` (merged with 2.2); Try it: meeting notes `3.1`, `3.2`
(merged with 3.7); finish card `0.done`.

### Task C1: New configs start with no backup and no hard-question AI

**Files:** Modify `windows/Clicky.Windows/Configuration/ClickyConfiguration.cs` (line 175
`Fallback = ChatBackendKind.CodexCli` → `= null`; line 181 the same for `Complex`). Test
`windows/Clicky.Windows.Tests/ClickyConfigurationStoreTests.cs` (a new test next to `MissingFile_IsCreatedWithDefaults`,
lines 155-170; delete its line 162). Fix tests that relied on the old defaults: `GuideSetupChaptersTests.cs` lines 235
and 255 set `JobRouting = { Fallback = ChatBackendKind.CodexCli, Complex = ChatBackendKind.CodexCli }` explicitly, line
604 becomes `Assert.Null(...Fallback)`; `GuidePresenterTests.cs:346` expects
`[ConfigChanged("jobRouting.answer"), ChoiceMade("5.1","codex")]`.

**Interfaces:** Produces `JobBackendRouting.Fallback` and `.Complex` defaulting to `null`.

- [ ] **Step 1: Write the failing test** `ClickyConfigurationStoreTests.ANewConfig_HasNoBackupOrHardQuestionAi_ButASavedOneKeepsBoth`
```csharp
var created = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
Assert.Equal(((ChatBackendKind?)null, (ChatBackendKind?)null), (created.CurrentConfiguration.JobRouting.Fallback, created.CurrentConfiguration.JobRouting.Complex));
Assert.Contains("\"fallback\": null", File.ReadAllText(TemporaryConfigurationFilePath));
// then write {"jobRouting":{"answer":"claude-code-cli","fallback":"codex-cli","complex":"codex-cli"}} to a second path, LoadOrCreate it:
Assert.Equal((ChatBackendKind.CodexCli, ChatBackendKind.CodexCli), (saved.JobRouting.Fallback, saved.JobRouting.Complex));
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~ClickyConfigurationStoreTests"`. Expected:
  `Assert.Equal() Failure` (CodexCli, not null).
- [ ] **Step 3: Implement** the two `= null` defaults (doc comments 171-180 already say what null means).
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate; fix any other test that relied on the defaults
  by setting them explicitly (router tests already do).
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Configuration/ClickyConfiguration.cs windows/Clicky.Windows.Tests/ClickyConfigurationStoreTests.cs windows/Clicky.Windows.Tests/GuideSetupChaptersTests.cs windows/Clicky.Windows.Tests/GuidePresenterTests.cs`,
  message "Start new configs with no backup or hard-question AI".

### Task C2: Executable lookup finds programs installed since start

**Files:** Modify `windows/Clicky.Windows/AI/CliChatProcess.cs:180-188` (`ResolveForStart`) and
`windows/Clicky.Windows/AI/CliSignInProbe.cs` (lines 37-38 the seam type, 48, 105, 150). Test `CliChatProcessTests.cs`
(after line 155). Update fakes to two arguments: `CliSignInProbeTests.cs` lines 46-48, 185, 230, 246;
`GuideSetupChaptersTests.cs:470` becomes `(name, _) => ...`. Docs `AGENTS.md` line 119 (CliChatProcess row: the lookup
order) and line 120 (CliSignInProbe row: the sign-in console gets the resolved path).

**Interfaces:**
- Produces `internal static string CliChatProcess.ProgramSearchPath(Func<string, EnvironmentVariableTarget, string?> getEnvironmentVariable)`
  and `internal static string CliChatProcess.ResolveForStart(string fileName, Func<string, EnvironmentVariableTarget, string?> getEnvironmentVariable)`.
- The `CliSignInProbe` constructor's third parameter becomes `Func<string, EnvironmentVariableTarget, string?>? getEnvironmentVariable = null`.
- Callers that pick the change up unchanged through the one-argument `ResolveForStart`: `CliChatProcess.cs:28`,
  `ClaudeSessionProcess.cs:31`, `AgentJobManager.cs:161`; the probe's `RunProcessAsync` goes through
  `CliChatProcess.RunAsync`.

- [ ] **Step 1: Write the failing test** `CliChatProcessTests.ResolveForStart_FindsAProgramInstalledSinceStart_OnTheSavedPathsThenLocalBin_AndKeepsAFullPath`
  (temp directories, cleaned up in `finally` as the test at line 122 does):
```csharp
Func<string, EnvironmentVariableTarget, string?> environment = (name, target) => (name, target) switch {
    ("PATH", EnvironmentVariableTarget.Process) => processDir, ("PATH", EnvironmentVariableTarget.User) => userDir,
    ("PATH", EnvironmentVariableTarget.Machine) => machineDir, ("USERPROFILE", EnvironmentVariableTarget.Process) => profile, _ => null };
// codex.exe in userDir, tool.exe in machineDir, claude.exe in profile\.local\bin
Assert.Equal(Path.Combine(userDir, "codex.exe"), CliChatProcess.ResolveForStart("codex", environment));
Assert.Equal(Path.Combine(machineDir, "tool.exe"), CliChatProcess.ResolveForStart("tool", environment));
Assert.Equal(Path.Combine(profile, ".local", "bin", "claude.exe"), CliChatProcess.ResolveForStart("claude", environment));
// add codex.exe to processDir: the process PATH wins
Assert.Equal(Path.Combine(processDir, "codex.exe"), CliChatProcess.ResolveForStart("codex", environment));
Assert.Equal(@"C:\tools\codex.exe", CliChatProcess.ResolveForStart(@"C:\tools\codex.exe", environment));
Assert.Equal(2, Assert.Throws<Win32Exception>(() => CliChatProcess.ResolveForStart("claude", (n, _) => n == "PATH" ? processDir : null)).NativeErrorCode); // no profile: no relative .local\bin
```
  Also add to `CliSignInProbeTests.SignIn_RunsEachCliOwnLoginInAVisibleWindow`: with
  `(name, _) => name == "USERPROFILE" ? profile : ""` and `claude.exe` in `profile\.local\bin`, expect
  `"& '<profile>\.local\bin\claude.exe' auth login"`.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~CliChatProcessTests|FullyQualifiedName~CliSignInProbeTests"`.
  Expected: CS1501 (no two-argument `ResolveForStart`).
- [ ] **Step 3: Implement**
```csharp
internal static string ProgramSearchPath(Func<string, EnvironmentVariableTarget, string?> getEnvironmentVariable) =>
    string.Join(Path.PathSeparator, getEnvironmentVariable("PATH", EnvironmentVariableTarget.Process),
        getEnvironmentVariable("PATH", EnvironmentVariableTarget.User), getEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        getEnvironmentVariable("USERPROFILE", EnvironmentVariableTarget.Process) is { Length: > 0 } profile ? Path.Combine(profile, ".local", "bin") : null);
internal static string ResolveForStart(string fileName) => ResolveForStart(fileName, Environment.GetEnvironmentVariable);
```
  - The two-argument overload keeps today's body but reads `ProgramSearchPath(getEnvironmentVariable)`. Doc comment: the
    saved User and Machine PATH are read fresh on every lookup, so an install since start is found.
  - `ResolveExecutablePath` stays: a name with a directory comes back as given. `ClickyConfigurationStore.DropProgramPaths`
    (lines 112-121) stays: a config beside the exe still can't choose the executable.
  - The probe: default seam `Environment.GetEnvironmentVariable` (method group); `IsSet` reads
    `EnvironmentVariableTarget.Process`; line 105 uses
    `CliChatProcess.ResolveExecutablePath(GetExecutablePath(tool), CliChatProcess.ProgramSearchPath(getEnvironmentVariable))`
    (the sign-in console inherits Pointling's old PATH).
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/AI/CliChatProcess.cs windows/Clicky.Windows/AI/CliSignInProbe.cs windows/Clicky.Windows.Tests/CliChatProcessTests.cs windows/Clicky.Windows.Tests/CliSignInProbeTests.cs windows/Clicky.Windows.Tests/GuideSetupChaptersTests.cs AGENTS.md`,
  message "Find CLIs installed since Pointling started".

### Task C3: Install launch in the CLI probe

**Files:** Modify `windows/Clicky.Windows/AI/CliSignInProbe.cs:98-130`. Test `CliSignInProbeTests.cs` (after line 259).
Docs `AGENTS.md` lines 120 and 170.

**Interfaces:** Produces `public const string CliSignInProbe.ClaudeCodeInstallCommand = "irm https://claude.ai/install.ps1 | iex"`,
`public const string CliSignInProbe.CodexInstallCommand = "irm https://chatgpt.com/codex/install.ps1 | iex"`,
`internal ProcessStartInfo BuildInstallStartInfo(CliTool tool)` and `[ExcludeFromCodeCoverage] public bool LaunchInstall(CliTool tool)`
(C6 consumes it).

- [ ] **Step 1: Write the failing test** `CliSignInProbeTests.Install_RunsTheVendorsCommandInAVisibleWindow_CodexWithItsPolicyBypass`
```csharp
CliSignInProbe probe = new(() => new ClickyConfiguration(), getSystemDirectory: () => @"C:\Windows\System32");
ProcessStartInfo claude = probe.BuildInstallStartInfo(CliTool.ClaudeCode);
Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", claude.FileName);
Assert.Equal(["-NoExit", "-NoLogo", "-Command", "irm https://claude.ai/install.ps1 | iex"], claude.ArgumentList);
Assert.Equal((false, false), (claude.UseShellExecute, claude.CreateNoWindow));
Assert.Equal(["-NoExit", "-NoLogo", "-ExecutionPolicy", "Bypass", "-Command", "irm https://chatgpt.com/codex/install.ps1 | iex"],
    probe.BuildInstallStartInfo(CliTool.Codex).ArgumentList);
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~CliSignInProbeTests"`. Expected: CS1061 (no
  `BuildInstallStartInfo`).
- [ ] **Step 3: Implement.** Extract `private ProcessStartInfo PowerShellWindow(params string[] arguments)` holding today's
  lines 107-113 (System32 path, `UseShellExecute=false`, `CreateNoWindow=false`, `ArgumentList`), used by
  `BuildSignInStartInfo` and `BuildInstallStartInfo`. The commands are fixed strings, never built from input.
  `[ExcludeFromCodeCoverage] private static bool Launch(ProcessStartInfo)` holds today's try / `Process.Start` / catch
  `Win32Exception` (lines 121-129); `LaunchSignIn => Launch(BuildSignInStartInfo(tool))`,
  `LaunchInstall => Launch(BuildInstallStartInfo(tool))`, both `[ExcludeFromCodeCoverage]` with justifications.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/AI/CliSignInProbe.cs windows/Clicky.Windows.Tests/CliSignInProbeTests.cs AGENTS.md`,
  message "Launch the Claude Code and Codex installers from the CLI probe".

### Task C4: An explicit chapter order, and old guide.json files still load

**Files:** Modify `Guide/GuideStep.cs:7-15` (the enum), `Guide/GuideChapters.cs:11-30`, `Guide/GuideRunner.cs` (lines
70-71, 79, 96, 120, 126, 169, 175-196), `Guide/GuideProgress.cs:59-61`, `Guide/Chapters/TalkChapter.cs:52-53`
(`SignIn` → `SetUp`). All under `windows/Clicky.Windows/`. Update tests:
- `GuideRunnerTests.cs`: rig at 20-23 becomes `[SetUp] = [s1, s2]`; `Back_FromAChaptersFirstStep…` (124): Back from
  `t1` lands on `s2`; `SkipChapter_…` (198-220): one Skip fewer to reach the finish card, and Back from the finish gives
  `m1`; `NextOnTheFinishCard_…` (223-237): start at `Meetings`; lines 165, 281, 298: `SetUp`.
- `GuideProgressAndEventsTests.cs:62-71`: the default is `SetUp`; `[SetUp, Talk]` done resumes at `Dictate`; all done
  resumes at `SetUp`.
- `GuideScriptTests.cs`: line 16 iterates `GuideChapters.Order`; lines 80-81 use `SetUp`.
- `GuideSetupChaptersTests.cs`: lines 50-57, 558, 580 use `SetUp`; line 203 expects "Set up";
  `AMainAiThatIsReady…` (602-603): Next now leads to `GuideChapterId.Talk`, not closed; line 661:
  `PumpUntil(() => rig.Runner.CurrentChapter == GuideChapterId.Talk)`.
- `GuidePresenterTests.cs`: 202 "Try it: talk"; 342 `SetUp`; 348-349 SkipChapter leads to `Talk`; 384 "5.1"; 403 `SetUp`.

Docs `AGENTS.md` line 65 (order, Back, resume), 173, 176.

**Interfaces:** Produces `GuideChapterId.SetUp` (replaces `SignIn`, saved as `"signIn"`; `Keys` kept, never walked) and
`public static readonly IReadOnlyList<GuideChapterId> GuideChapters.Order`. Unchanged for Part D:
`ClickyGuide.OfferFirstRun` → `Runner.Start(Welcome, GuideTrigger.FirstRun)`, and `Closed`.

- [ ] **Step 1: Write the failing tests**
  - `GuideRunnerTests.TheWalk_FollowsTheChapterOrder_SetUpBeforeTalk_AndNeverEntersKeys`: put `[Keys] = [Step("k1")]` in
    the rig, add `FoundTargets.Add("t2")`, start at Welcome and Next until the finish card.
```csharp
Assert.Equal(["w1", "s1", "s2", "t1", "t2", "t3", "m1", "done"], walked);
rig.Runner.Back(); Assert.Equal("m1", rig.Current);
rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray); rig.Runner.Back(); Assert.Equal("s2", rig.Current);
```
  - `GuideProgressAndEventsTests.AnOlderGuideJson_KeepsItsProgress_AndSignInCountsAsSetUp`: write
    `{"firstRunOffered":true,"chaptersDone":["welcome","talk","dictate","meetings","keys","signIn"]}`, then Load.
```csharp
Assert.True(progress.FirstRunOffered);
Assert.Equal([Welcome, Talk, Dictate, Meetings, Keys, SetUp], progress.ChaptersDone);
Assert.Equal(GuideChapterId.SetUp, progress.ResumeChapter());
progress.Save(path); Assert.Contains("\"signIn\"", File.ReadAllText(path)); // an older build reads it too
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideRunnerTests|FullyQualifiedName~GuideProgressAndEventsTests"`.
  Expected: CS0117 (no `SetUp`).
- [ ] **Step 3: Implement**
  - Enum: keep the member order; rename the last member to `[JsonStringEnumMemberName("signIn")] SetUp` (add
    `using System.Text.Json.Serialization;`). If the compat test shows the attribute doesn't beat the camelCase policy,
    keep the member name `SignIn` and only change the order and the chapter line. `Keys` gets the comment "never
    walked; kept so an older guide.json loads".
  - `Order = [Welcome, SetUp, Talk, Dictate, Meetings]`.
  - Chapter names: `Welcome`→"Welcome", `SetUp`→"Set up", `Talk`→"Try it: talk", `Dictate`→"Try it: dictate",
    `_`→"Try it: meeting notes".
  - Runner: `private static int PositionOf(GuideChapterId chapter) => GuideChapters.Order.TakeWhile(each => each != chapter).Count();`
    (a chapter missing from the order counts as after the last). `EnterFirstChapterFrom(int position)` walks
    `Order.Skip(position)`; `ChaptersWithStepsBefore(int position)` and `EnterLastChapterBefore(int position)` use
    `Order.Take(position)`; Start and the divert use `PositionOf(chapter)`; LeaveChapter uses
    `PositionOf(CurrentChapter) + 1`; on the finish card CanGoBack and Back use `Order.Count`.
  - `ResumeChapter() => GuideChapters.Order.Skip(1).Where(c => !ChaptersDone.Contains(c)).DefaultIfEmpty(GuideChapterId.SetUp).First()`.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add` the 5 source files, the 5 test files named above and `AGENTS.md`; message "Walk guide
  chapters in an explicit order with Set up second".

### Task C5: Remove the Service keys chapter

**Files:** Delete `Guide/Chapters/KeysChapter.cs`. Modify `Guide/GuideChapters.cs` (explicit
`SetUp => SignInChapter.Steps`, `Meetings => …`, `_ => []` for Keys), `Guide/GuideStep.cs:76` (delete
`OpenKeySettings`), `Guide/GuideSetupActions.cs` (doc 11-15; delete the registrations at 24-25; 40-44 `OpenSettings`
keeps only `dispatcher.BeginInvoke(markTargetAgain, DispatcherPriority.Loaded)`), `Guide/GuideSignal.Setup.cs:23-24`
(delete `SettingsOpened`, nothing reads it). Update tests: `GuideSetupChaptersTests.cs` delete 74-143; 145-176 rename to
`EveryKeyRow_AndTheApiKeyStepsRow_AreFoundInTheRealSettingsWindow` and drop the KeysChapter targets (158, 163 and the
Meetings-page block), keeping the ApiKeySlots loop and the 5.7 check; `GuideSetupActionsTests` (793-801): `marks` is 0
before `DrainDispatcher` and 2 after; line 837 expects 7. Docs `AGENTS.md` 174, 175, 185.

**Interfaces:** Removes `KeysChapter.*`, `GuideActionIds.OpenKeySettings`, `GuideSignal.SettingsOpened`.

- [ ] **Step 1: Write the failing test.** Add `Assert.Empty(GuideChapters.Steps(GuideChapterId.Keys, new ClickyConfiguration()));`
  to the compat test from C4.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideProgressAndEventsTests"`. Expected: not
  empty (3 steps).
- [ ] **Step 3: Implement** the deletions above.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git rm windows/Clicky.Windows/Guide/Chapters/KeysChapter.cs` and `git add` the other files
  above; message "Remove the guide's Service keys chapter".

### Task C6: Set up, part 1: Pick your AI, no backup, Install buttons, blocked-install hint

**Files:** Modify `Guide/Chapters/SignInChapter.cs` (doc 6-11; delete 14-19, 22, 27, 40-41; CliWaits 43-50; 54-83: 5.1
changes and the backup step goes; 86-145 `SetupSteps()` without parameters; delete 157-165 `BackupChoiceState` and
190-195 `SetBackup`; comments at 186, 197), `Guide/GuideStep.cs:73-82` (GuideActionIds), `Guide/GuideSetupActions.cs`
(the Register signature; delete `TryCopy` and `using System.Runtime.InteropServices`), `App.xaml.cs` (line 263 comment,
266-267). Update tests: `GuideSetupChaptersTests.cs` (180-216: the Context helper loses `backupChoice`, `Answering`'s
backup defaults to null; 232-259 SetMain only; delete 284-325 and 644-662; 326-372 Install; 589-605 the rename; 623
`PumpUntil(Talk)`; 664-677 add the install give-up), `GuideSetupActionsTests`, `GuideScriptTests.cs:25-27` (the worst
case becomes `new GuideContext(DefaultConfiguration, null)`), `GuideCardWindowTests.cs:110`
(`GuideActionIds.InstallClaude`). Docs `AGENTS.md` 65, 174, 175, 185.

**Interfaces:** Consumes `CliSignInProbe.LaunchInstall` (C3). Produces `GuideActionIds.InstallClaude = "installClaude"`
and `InstallCodex = "installCodex"` (`CopyInstallCommand` and `OpenCodexDocs` are gone) and:
```csharp
public static void Register(Action<string, Action> register, Dispatcher dispatcher, Action<string> openSettingsPage,
    Action markTargetAgain, Func<CliTool, bool> launchInstall, Func<CliTool, bool> launchSignIn)
```

- [ ] **Step 1: Write the failing tests**
  - `GuideSetupChaptersTests.PickYourAi_SaysItSetsUpWhatsMissing_AndOffersNoBackup`
```csharp
Assert.Equal(("5.1", "Pick your AI", "Pointling answers with an AI you already pay for. Pick one, and Pointling sets up whatever it still needs."), (main.Id, main.Title, main.Body));
Assert.Equal(["5.1","5.2","5.3","5.4","5.5","5.6","5.7"], SignInChapter.Steps(DefaultConfiguration).Select(s => s.Id));
Assert.Equal(["Claude plan · Checking…", "ChatGPT plan · Checking…", "OpenAI, Anthropic, OpenRouter or a model on this PC"], Details(Context(DefaultConfiguration, null)));
// with the API set up: "OpenAI, Anthropic, OpenRouter or a model on this PC · Set up"
```
  - `Install_RunsTheVendorsCommand_AndAPollThatGivesUpSuggestsAnApiKey`
```csharp
Assert.Equal(("Install Claude Code", new GuideAction("Install", GuideActionIds.InstallClaude)), (claude.Title, claude.Action));
Assert.Equal("Press Install. PowerShell opens and installs it; it can sit quiet for a minute. No WSL, Git or admin rights needed.", claude.Body);
Assert.Equal("Press Install. PowerShell opens and installs Codex; no WSL needed. When it asks to start Codex, press Enter. Pointling notices when it's done.", codex.Body);
const string blocked = "Still not installed? A company PC may block installs; press Back and choose API key, which needs nothing installed.";
Assert.Equal(blocked, claude.StuckHint(new GuideSignal.CliStatusChanged(Status(CliTool.ClaudeCode, false))));
Assert.Null(claude.StuckHint(new GuideSignal.CliStatusChanged(Status(CliTool.Codex, false))));
```
  - In `GuideSetupActionsTests`: `InstallClaude` and `InstallCodex` reach `launchInstall` in order; `actions.Count` is 7.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideSetupChaptersTests|FullyQualifiedName~GuideSetupActionsTests"`.
  Expected: CS0117 (no `GuideActionIds.InstallClaude`).
- [ ] **Step 3: Implement**
  - CliWaits is a literal dictionary: `{"5.2":(ClaudeCode,false), "5.3":(Codex,false), "5.4":(ClaudeCode,true), "5.5":(Codex,true)}`.
  - `SetupSteps()` reads `context.Configuration.JobRouting.Answer` and uses literal ids.
  - Each install step's `StuckHint` is `signal is GuideSignal.CliStatusChanged { Status.Tool: CliTool.X } ? BlockedInstallHint : null`
    (IsDone runs first, so it only fires on the 15-minute give-up).
  - `SetMain` unchanged.
  - Registration: `register(GuideActionIds.InstallClaude, () => launchInstall(CliTool.ClaudeCode))`, the same for Codex.
  - `App.xaml.cs:266-267`: `Register(guide.RegisterAction, Dispatcher, openSettings, guide.Presenter.MarkTargetAgain, cliSignInProbe.LaunchInstall, cliSignInProbe.LaunchSignIn)`.
  - Watcher test: in `APollThatGivesUp_ShowsTheStillWaitingHint`, add: nothing installed, Next goes to "5.2", and the
    give-up shows `blocked`.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add` the 4 source files, `GuideSetupChaptersTests.cs`, `GuideSetupActionsTests` (its
  file), `GuideScriptTests.cs`, `GuideCardWindowTests.cs` and `AGENTS.md`; message "Pick your AI without a backup;
  Install buttons and blocked-install hint".

### Task C7: Pointling's voice moves into Set up, with the Python note

**Files:** Create `Guide/Chapters/SetUpChapter.cs`. Modify `Guide/Chapters/TalkChapter.cs` (delete line 3 the Voice
using, 17-23 moved constants, 69, 73-98; doc 7-11), `Guide/GuideChapters.cs` (`SetUp => SetUpChapter.Steps`),
`Guide/GuideStep.cs:67-70`, `Guide/GuideRunner.cs:63`, `Guide/GuideSetupActions.cs:33-34`. Update tests:
`GuideScriptTests.cs:98-123`, `WoofAvailabilityTests.cs:50-56` (`SetUpChapter.VoiceStep()`), `GuideSetupActionsTests`
(828-835, the new constants), `GuideSetupChaptersTests.cs` (the 604 area: Next from 5.1 leads to "1.5"; 623:
`PumpUntil(() => rig.StepId == SetUpChapter.VoiceStepId)`), the `GuideRunnerTests` divert test (158: assert
`Context.IsDiverted`). Docs `AGENTS.md` 59, 65 (`GuideContext` now includes IsDiverted), 174.

**Interfaces:** Produces in `SetUpChapter`: `VoiceStepId = "1.5"`, `WoofChoice`, `KokoroChoice`,
`OpenWoofLicenseActionId`, `WoofLicenseUrl` (moved unchanged); `public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration)`;
`internal static GuideStep VoiceStep()`; `internal static void ChooseVoice(string, ClickyConfiguration)`. Produces
`GuideContext.IsDiverted { get; init; }`, set by the runner in `Context => context() with { Choices = choices, IsDiverted = IsDiverted }`.

- [ ] **Step 1: Write the failing test.** Rewrite `GuideScriptTests.TheVoiceStep_…` to use
  `SetUpChapter.Steps(DefaultConfiguration).Single(s => s.Id == SetUpChapter.VoiceStepId)` and the `SetUpChapter.*`
  constants, and add:
```csharp
Assert.Equal("Pick how Pointling sounds. Woof sets up in the background, adding Python if this PC has none. Change it later in Settings, Voice.", voice.Body);
GuideContext chosen = new(DefaultConfiguration, null) { Choices = new Dictionary<string, string> { [SetUpChapter.VoiceStepId] = SetUpChapter.KokoroChoice } };
Assert.True(voice.ShowWhen(chosen));                                 // first pass: Back still reaches it
Assert.False(voice.ShowWhen(chosen with { IsDiverted = true }));      // a divert's rerun skips it
Assert.True(voice.ShowWhen(new GuideContext(DefaultConfiguration, null) { IsDiverted = true }));
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideScriptTests"`. Expected: CS0103 (no
  `SetUpChapter`).
- [ ] **Step 3: Implement.** `Steps => [.. SignInChapter.Steps(configuration), VoiceStep()]`. Only the Woof body
  changes; the no-Woof body stays.
  `private static Func<GuideContext, bool> UnlessChosenBeforeADivert(string stepId) => context => !context.IsDiverted || !context.Choices.ContainsKey(stepId);`
  with the comment: on a live first pass, hiding by choice would hide the card on screen.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add` the 7 source and test files above and `AGENTS.md`; message "Move Pointling's voice
  card into Set up, mentioning Python".

### Task C8: Meeting transcripts card

**Files:** Modify `Guide/Chapters/SetUpChapter.cs`, `Guide/GuideSetupActions.cs` (a new method), `App.xaml.cs`
(264-267, 286). Test `GuideSetupChaptersTests.cs` (a new test) and a new `GuideSetupActionsTests` test. Docs `AGENTS.md`
65, 174, 175.

**Interfaces:** Produces `SetUpChapter.MeetingTranscriptsStepId = "4.1"`, `SetUpChapter.KeyNotSavedName = "Meeting key not saved"`,
`public static void GuideSetupActions.FollowMeetingServiceChoices(GuideSignalHub signals, Func<string, Window> openKeyDialog, Func<ClickyConfiguration> currentConfiguration)`.
Consumes `ApiKeyDialog.Open(store, provider, tester)` (`Settings/ApiKeyDialog.cs:41-47`), the tray's handler.

- [ ] **Step 1: Write the failing tests**
  - `MeetingTranscripts_OffersThisPcAndThreeServices_MarksTheCurrentOne_AndIsDoneOnceMeetingsUseThePick` (config local,
    no keys):
```csharp
Assert.Equal(("Meeting transcripts", "Who writes down what people say in your meetings? This PC is free and private. A service needs your own key."), (card.Title, card.Body));
Assert.Equal(["This PC", "ElevenLabs", "AssemblyAI", "Deepgram"], card.Choices.Select(c => c.Label));
Assert.Equal(["Free, and nothing leaves your PC · Current", "Best when people talk over each other · your key", "Your key", "Your key"], details);
// Deepgram key saved -> "Key saved"; Choose("assemblyai") leaves "local"; Choose("deepgram") switches -> "Key saved · Current"
Assert.True(card.IsDone(new GuideSignal.ConfigChanged("meeting.transcription.provider")));
Assert.True(card.IsDone(new GuideSignal.ChoiceMade("4.1", "local")));     // already local: no config change
Assert.False(card.IsDone(new GuideSignal.ChoiceMade("4.1", "assemblyai"))); // keyless: the key box opens instead
Assert.Equal("No key was saved, so meetings stay on This PC. Pick again or press Next.", card.StuckHint(new GuideSignal.ButtonClicked(SetUpChapter.KeyNotSavedName)));
```
  - `GuideSetupActionsTests.AKeylessMeetingService_OpensTheTraysKeyBox_AndACancelSaysNoKeyWasSaved` (STA). The fake
    opener records the provider and returns an off-screen, `ShowActivated=false` Window it has shown. Publish
    `ChoiceMade(4.1, local)`, `ChoiceMade(4.1, assemblyai)` with a key, `ChoiceMade(5.1, deepgram)`: nothing opened.
    Then `ChoiceMade(4.1, deepgram)` gives `["deepgram"]`; `Close()` publishes `ButtonClicked(KeyNotSavedName)`; a second
    open where the provider is switched before `Close()` publishes nothing.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideSetupChaptersTests|FullyQualifiedName~GuideSetupActionsTests"`.
  Expected: CS0117.
- [ ] **Step 3: Implement**
  - `Steps => [.., VoiceStep(), MeetingTranscriptsStep(configuration)]`.
  - Choice ids `LocalProvider`, `ElevenLabsProvider`, `AssemblyAiProvider`, `DeepgramProvider`; labels: local "This PC",
    services `DisplayName(provider)`; `ShowWhen = UnlessChosenBeforeADivert(MeetingTranscriptsStepId)`.
  - Choose: `if (chosen.Meeting.Transcription.GetService(choice) is not { HasKey: false }) chosen.Meeting.Transcription.Provider = choice;`
    (the tray's test from `TrayContextMenu.cs:147-148`).
  - IsDone: `ConfigChanged { Path: "meeting.transcription.provider" }`, or
    `ChoiceMade { StepId: 4.1, ChoiceId: var c } && c == configuration.Meeting.Transcription.GetProvider()` (reuse the
    "shortcut:" comment from `SignInChapter.cs:68`).
  - ChoiceState: " · Current" appended to the current provider's detail. The hint uses the current provider's label.
  - `FollowMeetingServiceChoices` subscribes to `signals.Published`; on `ChoiceMade { StepId: 4.1 }` for a keyless
    service it calls `openKeyDialog(provider).Closed += …` and publishes `ButtonClicked(KeyNotSavedName)` if the provider
    didn't change. No BeginInvoke: `ClickyGuide.MakeChoice` (60-65) publishes ChoiceMade after `UpdateAndSave`
    returns, so the box never opens inside the config update.
  - App:
```csharp
Func<string, Window> openMeetingServiceKey = [ExcludeFromCodeCoverage] (provider) => Settings.ApiKeyDialog.Open(clickyConfigurationStore, provider, apiKeyTester);
Guide.GuideSetupActions.FollowMeetingServiceChoices(guide.Signals, openMeetingServiceKey, currentConfiguration); // the probe's lambda, hoisted
meetingServiceKeyRequested: [ExcludeFromCodeCoverage] (provider) => openMeetingServiceKey(provider),
```
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Guide/Chapters/SetUpChapter.cs windows/Clicky.Windows/Guide/GuideSetupActions.cs windows/Clicky.Windows/App.xaml.cs windows/Clicky.Windows.Tests/GuideSetupChaptersTests.cs AGENTS.md`
  plus the `GuideSetupActionsTests` file; message "Add the Meeting transcripts card to Set up".

### Task C9: Hold to talk absorbs Watch it point; the watcher keeps the hint, the pre-flight and the divert

**Files:** Modify `Guide/Chapters/TalkChapter.cs` (doc 7-11, steps 31-57), `Guide/GuideStepWatcher.cs` (20-23, 34-37,
46-62, doc 76). Update tests: `GuideScriptTests.cs:56-96` (merge the two tests; HandsFree index `[1]`),
`GuideSetupChaptersTests.cs` (36-60 use `Steps[0]`; 65 becomes `[2]`; 515-587 the watcher tests; one new test). Docs
`AGENTS.md` 65, 174.

**Interfaces:** Produces `TalkChapter.HoldToTalkStepId = "1.1"`; Talk's steps are `[1.1, 1.3, 1.4]`.

- [ ] **Step 1: Write the failing tests**
  - `GuideScriptTests.HoldToTalk_IsDoneWhenPointlingAnswersOrPoints_AndASignInProblemDivertsToSetUp`
```csharp
Assert.Equal("Hold Ctrl + Alt, ask \"What's on my screen?\", then let go. Pointling answers out loud and points at what it means.", hold.Body);
Assert.True(hold.IsDone(new GuideSignal.PointerLanded())); Assert.True(hold.IsDone(new GuideSignal.TurnEnded(Answered: true)));
Assert.False(hold.IsDone(new GuideSignal.TranscriptReady("What's on my screen?")));
Assert.Equal(GuideChapterId.SetUp, hold.DivertTo(new GuideSignal.TurnFailed(notLoggedIn)));
Assert.Equal("Keep holding while you talk.", hold.StuckHint(stopAndDiscard)); // plus TurnFailed text, NoTalkKeyYet, ModelProgress
```
  - `GuideSetupChaptersTests.ADivert_RerunsSetUp_WithoutTheCardsChosenThisTour_ThenBackToHoldToTalk` (`WatcherRig` with
    `TalkKeyDelay = _ => Task.CompletedTask`): start at SetUp and `Settle`, `StepCount` is 5; publish
    `ChoiceMade(1.5, kokoro)` and `ChoiceMade(4.1, local)`, `StepCount` still 5; `SkipChapter`, `Settle`, expect
    `(SetUp, "5.1", 3)`; `SkipChapter`, `Settle`, expect `(Talk, "1.1")`.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideScriptTests|FullyQualifiedName~GuideSetupChaptersTests"`.
  Expected: CS0117 (no `HoldToTalkStepId`).
- [ ] **Step 3: Implement**
  - The merged 1.1 keeps Keys and the Change shortcut action, takes 1.2's IsDone and DivertTo (to `SetUp`), and keeps
    today's 1.1 StuckHint arms.
  - Watcher: delete `watchedStepId`; a field `talkKeyHintCancellation`, re-created in Watch with
    `CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)`; the Published handler cancels only that source
    on `ShortcutHeld { IsHeld: true }`; the new switch arm:
```csharp
TalkChapter.HoldToTalkStepId => Task.WhenAll(HintWithoutTalkKeyAsync(talkKeyHintCancellation.Token),
    hasPreflighted ? Task.CompletedTask : PreflightAsync(cancellationToken)),
```
  - Hint test: lines 544-547 "1.2" becomes "1.3"; part 2 clears `Published` first, then asserts a `CliReportReady` still
    arrives after the keys went down. Pre-flight test: `TalkKeyDelay` completes; drop the `Next()` calls at 556, 570,
    578, 583; "1.2" becomes `HoldToTalkStepId`.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add` the 2 source files, the 2 test files and `AGENTS.md`; message "Merge Hold to talk and
  Watch it point, keeping the hint, pre-flight and divert".

### Task C10: Dictate anywhere and the meeting practice run, merged

**Files:** Modify `Guide/Chapters/DictateChapter.cs` (8-42; delete `ModelPickerName`), `Guide/Chapters/MeetingsChapter.cs`
(5-56), `Guide/GuideMeetingPanel.cs` (1, 10-68: only Stop & save is tagged), `Guide/GuideSignal.Dictate.cs:9` (delete
`OtherAppFocused`), `Guide/ClickyGuide.cs` (doc line 10; delete line 69), `App.xaml.cs` (delete 255-256),
`Overlay/CursorOverlayManager.cs` (delete 79-80 and 477). Update tests: `GuideDictateAndMeetingsTests.cs` (27-66, 65
becomes `steps[0]`; 68-107; 117-143), `DictationNotepadWindowTests.cs` lines 40, 42, 44 (`GuideTarget.Named("Dictation model")`,
keeping the resolver's hit-test branch covered), `GuidePresenterTests.cs:387-389`, `OverlayCursorCoverageTests.cs`
(130-131, 137), and **every caller of `GuideMeetingPanel.Watch` with two arguments, including the tests Part B added**
(`MeetingPanelWindowTests.Close_WhileRunning_AsksInARow_ItsStopAndSaveIsTodays_ThenClosesOnceSaved` and
`GuideDictateAndMeetingsTests.StopAndSave_InAMinimizedPanel_IsNotFound`) → `GuideMeetingPanel.Watch(panel)`. Docs
`AGENTS.md` 65, 174, 178, 184.

**Interfaces:** Produces Dictate `[2.1]`, Meetings `[3.1, 3.2]`, and `GuideMeetingPanel.Watch(MeetingPanelWindow panel)`
(no `publish`; `Follow` keeps its signature, `App.xaml.cs:289`). `StopText` must equal the text on Part B's header Stop
& save button.

- [ ] **Step 1: Write the failing tests**
```csharp
GuideStep dictate = Assert.Single(DictateChapter.Steps(DefaultConfiguration));
Assert.Equal(("2.1", "Dictate anywhere", "Press Open Notepad. Then press Ctrl + Alt + Space, talk, and press it again. Your words land in Notepad."), (dictate.Id, dictate.Title, dictate.Body));
Assert.Equal(new GuideAction("Open Notepad", GuideActionIds.OpenNotepad), dictate.Action);
Assert.True(dictate.IsDone(new GuideSignal.DictationFinished(TextInsertionResult.Inserted)));
IReadOnlyList<GuideStep> meetings = MeetingsChapter.Steps(DefaultConfiguration);
Assert.Equal(["3.1", "3.2"], meetings.Select(s => s.Id));
Assert.Equal(("Say a sentence, then stop", "Your words appear as Me. In a real call, paste the consent note in the chat first. Then press Stop & save."), (meetings[1].Title, meetings[1].Body));
Assert.Equal((GuideTarget.Element(GuideMeetingPanel.StopId), true), (meetings[1].Target, meetings[1].RequiresTarget));
```
  Also `StopAndSave_IsFoundInARealPanel_OnlyOnceItIsWatched`: the target is null before `GuideMeetingPanel.Watch(panel)`
  and not null after (use the file's `ShowPanel` as Part B left it).
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideDictateAndMeetingsTests"`. Expected:
  `Assert.Single` fails (3 steps).
- [ ] **Step 3: Implement.** 2.1: Keys = the dictation keys; done on `DictationFinished { Result: Inserted }`;
  `StuckHint` is `TryAgainHint`; the chapter stays empty when the shortcut is off. 3.2: today's 3.7 target,
  RequiresTarget and IsDone, with the new copy. Watch:
  `foreach (Button stop in Elements(panel).OfType<Button>().Where(b => b.Content is StopText)) AutomationProperties.SetAutomationId(stop, StopId);`
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add` the 7 source files, the changed test files and `AGENTS.md`; message "Merge Dictate
  anywhere and the meeting practice run".

### Task C11: You're all set, the "Done" chapter line, the whole tour, windows-guide.md

**Files:** Modify `Guide/Chapters/WelcomeChapter.cs:22-31`, `Guide/GuidePresenter.cs:119` ("Finished" → "Done"). Test
`GuideScriptTests.cs` (a new test; the body at line 53) and `GuidePresenterTests.cs:212`. Docs:
`docs/windows-guide.md:123-132` (item 5 becomes Welcome → Set up (Pick your AI with Install / Sign in or API key, the
voice with the Python note, meeting transcripts) → Try it: talk / dictate / meeting notes → You're all set; the buttons
and "never speaks or moves on by itself" stay) and `AGENTS.md:174`.

**Interfaces:** `WelcomeChapter.AllSet(ClickyConfiguration)` keeps its signature, `NextLabel` "Done". Part D's `Closed`
fires on Done, × or Skip on this card, as before.

- [ ] **Step 1: Write the failing test** `GuideScriptTests.TheTour_RunsWelcomeSetUpAndEachTryIt_ToYoureAllSet` (real
  chapters, `_ => true` targets, `AllSet` as the finish card; collect `StepViewed` and Next until closed):
```csharp
Assert.Equal(["Welcome 0.1", "Set up 5.1", "Set up 1.5", "Set up 4.1", "Try it: talk 1.1", "Try it: talk 1.3", "Try it: talk 1.4",
    "Try it: dictate 2.1", "Try it: meeting notes 3.1", "Try it: meeting notes 3.2", "0.done"], Walk(claudeSignedIn));
Assert.Equal(13, Walk(null).Count); // not probed: Install Claude Code and Sign in too
Assert.Equal("Hold Ctrl + Alt any time. Right-click Pointling to type, start meeting notes or see the tour again. Pointling now stays hidden in screen shares.",
    WelcomeChapter.AllSet(DefaultConfiguration).Body);
```
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuideScriptTests"`. Expected: the body assertion
  fails.
- [ ] **Step 3: Implement.** Body:
  `$"Hold {keys} any time. Right-click Pointling to type, start meeting notes or see the tour again. Pointling now stays hidden in screen shares."`
  (25 words with Ctrl + Alt).
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Guide/Chapters/WelcomeChapter.cs windows/Clicky.Windows/Guide/GuidePresenter.cs windows/Clicky.Windows.Tests/GuideScriptTests.cs windows/Clicky.Windows.Tests/GuidePresenterTests.cs docs/windows-guide.md AGENTS.md`,
  message "Finish the tour with You're all set; document the new first run".

### Task C12: Speech model download line on the Set up cards

**Files:** Modify `Guide/GuideCardWindow.xaml` (after HintText, 152-154), `Guide/GuideCardWindow.xaml.cs` (record 24-30,
ShowStep 99-124, a new method after 133, ApplyLook 188), `Guide/GuidePresenter.cs` (31-33, 70-80, 117-120). Test
`GuideCardWindowTests.cs` and `GuidePresenterTests.cs`. Docs `docs/windows-guide.md:119-120` (the Set up cards show the
download) and `AGENTS.md` 65, 179.

**Interfaces:** `GuideCardContent.ModelStatus { get; init; }` (`string?`); `public void GuideCardWindow.SetModelStatus(string? status)`;
named elements `ModelStatusPanel`, `ModelStatusText` (`Guide.ModelStatus`), `ModelProgressBar` (`Guide.ModelProgress`).

- [ ] **Step 1: Write the failing tests**
  - `GuidePresenterTests.TheSetUpCards_ShowTheSpeechModelsDownload_UntilItIsReady`, with `rig.Chapters[SetUp] = [s1]`:
    1. Start at SetUp: the panel is collapsed.
    2. `ModelProgress("Downloading live speech model: 42%")`: `(Visible, text, 42.0)`.
    3. `"Live speech model ready."`: collapsed.
    4. A downloading status, then Next to Talk: collapsed.
    5. Close; publish `"Loading live speech model..."`; start at SetUp: the text shows at once, the bar is collapsed (no %).
  - `GuideCardWindowTests`: with high contrast on, `ModelStatusText.Foreground` is `SystemColors.WindowTextBrush`.
- [ ] **Step 2: Run it and see it fail.** `--filter "FullyQualifiedName~GuidePresenterTests|FullyQualifiedName~GuideCardWindowTests"`.
  Expected: CS1061 (no `ModelStatusPanel`).
- [ ] **Step 3: Implement**
  - XAML: a collapsed `StackPanel ModelStatusPanel`, margin 0,8,0,0, holding a `TextBlock` (FontSize 11, TextWrapping
    Wrap, `DS.TextSecondary`, no LiveSetting so a changing percentage isn't read aloud) and a `ProgressBar` (Height 3,
    BorderThickness 0, Maximum 100, `DS.Surface4` background, `DS.Accent` foreground).
  - Card: a private `ShowModelStatus` used by ShowStep and `SetModelStatus` (which then calls EaseHeight); the bar shows
    only when `Regex.Match(status, @"(\d+)%")` succeeds. High contrast: the text joins the list in ApplyLook (188); the
    bar gets WindowTextBrush / WindowBrush.
  - Presenter: `latestModelStatus` set from ModelProgress before `runner.Handle`, even while closed. Shown status:
    `CurrentChapter == SetUp && latestModelStatus is { } s && !s.EndsWith("ready.") ? s : null`. On a change,
    HandleSignal calls `Card!.SetModelStatus(...)` and `PlaceCard()` before the choice-states early return.
- [ ] **Step 4: Run it and see it pass.** The filter, then the full gate.
- [ ] **Step 5: Commit.** `git add windows/Clicky.Windows/Guide/GuideCardWindow.xaml windows/Clicky.Windows/Guide/GuideCardWindow.xaml.cs windows/Clicky.Windows/Guide/GuidePresenter.cs windows/Clicky.Windows.Tests/GuideCardWindowTests.cs windows/Clicky.Windows.Tests/GuidePresenterTests.cs docs/windows-guide.md AGENTS.md`,
  message "Show the speech model download on the Set up cards".

Notes: an existing user who finished the old signIn chapter skips the new voice and meeting cards on resume (signIn
loads as SetUp, done). The resume fallback is now Set up. `TranscriptReady` stays although no step reads it. The model
line can flicker briefly when Whisper's "ready." status lands while the live model still downloads.
