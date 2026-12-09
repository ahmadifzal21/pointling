# Part A: download page, release workflow and self-contained build (Tasks A1–A7)

Part of `docs/superpowers/plans/2026-12-08-first-run-setup.md`; its Global Constraints apply. Spec Parts 1 and 2.

Decisions:
- One shared script, `windows/add-cpp-runtime.ps1`, copies Microsoft's C++ runtime files and checks every import. Both
  `release.yml` and `publish.ps1` call it.
- `-Installer` and `-Giveaway` both mean self-contained plus the C++ runtime (they already share the
  `<sha>-selfcontained` folder). With no switch, the owner's everyday publish stays framework-dependent.
- Release notes come from `.github/scripts/release-notes.ps1`, which writes two files; a final `notes` job
  (ubuntu-latest, the only job with `contents: write`) makes the `gh` calls. It takes the Setup with
  `gh release download` from the download repo release the release job just published (the bytes users get; no 180 MB
  artifact between jobs). It runs only on tag pushes, so Run workflow publishes nothing.
- The download button is `docs/download-for-windows.svg`. No C# changes, so the coverage gate is untouched.

### Task A1: C++ runtime copy and import check

**Files:** Create `windows/add-cpp-runtime.ps1`. Modify `AGENTS.md` (a Key Files row after line 78).

**Interfaces:**
- Produces `add-cpp-runtime.ps1 -PublishFolder <folder>`: throws on any failure; on success prints
  `Copied 6 C++ runtime files (<version>) from <crt> and <openmp>`, one `Copied <file names> into <subfolder>` line per
  subfolder that needed copies, and `Import check passed: <N> .dll/.exe files`.
- Produces `-SelfTest`: prints the three paths it found, then `SELF-TEST PASSED`. Consumed by A2 and A3.

- [ ] **Step 1: Write the failing self-check.** Write the `-SelfTest` block first. `Assert-Equal` is a plain helper that
  joins both arrays with `|` and throws if they differ.
```powershell
$dumpbinOutput = 'Dump of file C:\p\onnxruntime.dll','','  Image has the following dependencies:','',
  '    KERNEL32.dll','    MSVCP140.dll','    VCRUNTIME140_1.dll','    api-ms-win-crt-heap-l1-1-0.dll','',
  '  Image has the following delay load dependencies:','','    VCOMP140.DLL','','  Summary','','        1000 .data'
Assert-Equal (Get-ImportedDllNames $dumpbinOutput) ('KERNEL32.dll','MSVCP140.dll','VCRUNTIME140_1.dll','api-ms-win-crt-heap-l1-1-0.dll','VCOMP140.DLL')
$six = 'vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_atomic_wait.dll','vcomp140.dll'
Assert-Equal (Find-MissingCppRuntimeImports @{ 'onnxruntime.dll' = 'MSVCP140.dll','VCOMP140.DLL' } $six) @()
Assert-Equal (Find-MissingCppRuntimeImports @{ 'wpfgfx_cor3.dll' = @('vcruntime140_cor3.dll') } ($six + 'vcruntime140_cor3.dll')) @()
Assert-Equal (Find-MissingCppRuntimeImports @{ 'llama.dll' = 'msvcp140_2.dll','concrt140.dll','ucrtbase.dll','KERNEL32.dll' } $six) ('llama.dll imports msvcp140_2.dll','llama.dll imports concrt140.dll')
Find-CppRuntimeFolders | Out-Host
```
- [ ] **Step 2: Run it and see it fail.** `pwsh -File windows/add-cpp-runtime.ps1 -SelfTest`. Expected: "The term
  'Get-ImportedDllNames' is not recognized".
- [ ] **Step 3: Implement.**
  - `param([string]$PublishFolder, [switch]$SelfTest)`, `$ErrorActionPreference = 'Stop'`.
  - `Get-ImportedDllNames([string[]]$dumpbinOutputLines)`: every line matching `^\s+(\S+\.dll)\s*$`, case-insensitive
    (catches the normal and the delay-load lists).
  - `Find-MissingCppRuntimeImports([hashtable]$importedDllNamesByFile, [string[]]$fileNamesBesideExe)`: imports matching
    `^(vcruntime140|msvcp140|vcomp140|concrt140)` that aren't in the folder, reported as `"<file> imports <dll>"`;
    every comparison case-insensitive.
  - `Find-CppRuntimeFolders` with `${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe`:
    - CRT: `-latest -products * -requires Microsoft.VisualStudio.Component.VC.Redist.14.Latest -find 'VC\Redist\MSVC\*\x64\Microsoft.VC14*.CRT'`;
      if several, the newest by `[version]` of the version folder, never by text order.
    - OpenMP: `Microsoft.VC14*.OpenMP` in the same `x64` folder as the chosen CRT folder.
    - dumpbin: `-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'VC\Tools\MSVC\**\bin\Hostx64\x64\dumpbin.exe'`, the last result.
    - Anything missing throws, naming the pattern and the Visual Studio component to add. (Checked 8 Dec on the owner's
      PC: both `-requires` ids find VS 2022 Community; `Redist\MSVC\v143` holds only `vc_redist` installers and the
      pattern doesn't match it.)
  - Main run:
    1. Throw unless `$PublishFolder\Pointling.exe` exists.
    2. Copy the five CRT files and `vcomp140.dll` beside `Pointling.exe` with `-Force`; a missing source file throws.
    3. Run `dumpbin /nologo /dependents` on every `.dll` and `.exe`, subfolders too. A non-zero exit code throws.
    4. Copy into every other folder that holds a file importing any of the six the ones its files import (Ruling, 8
       Dec: Whisper's and LLamaSharp's DLLs under `runtimes\` load through `NativeLibrary.TryLoad` with their own
       folder searched instead of the exe's, so a copy beside the exe alone leaves them on System32's runtime or none).
    5. Throw if no file imports `vcruntime140*` at all (a parse that read nothing must not pass).
    6. Throw listing every import its own folder doesn't have, followed by "add it to the copy list here and to
       CREDITS.md".
  - AGENTS.md row: `windows/add-cpp-runtime.ps1`, about 90 lines: what it copies and checks, `-SelfTest`, its two callers.
- [ ] **Step 4: Run it and see it pass.** Same command. Expected: the CRT and OpenMP paths under `14.44.35112`, the
  dumpbin path, then `SELF-TEST PASSED`.
- [ ] **Step 5: Commit.** `git add windows/add-cpp-runtime.ps1 AGENTS.md`, message "Add the C++ runtime copy and import
  check for self-contained builds".

### Task A2: `publish.ps1 -Installer` goes self-contained

**Files:** Modify `windows/publish.ps1`: lines 6–7 (usage text), delete lines 18–19, line 27, lines 35–36, insert after
line 38, line 57. Modify `AGENTS.md` lines 197–198.

**Interfaces:** Consumes A1. Produces: `-Installer` and `-Giveaway` publish to `windows\publish\<sha>-selfcontained\`
with the six files, and `-Installer` packs that folder. With no switch, nothing changes.

- [ ] **Step 1: Write the failing check.**
```powershell
$folder = "windows\publish\$(git rev-parse --short HEAD)-selfcontained"
$six = 'vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_atomic_wait.dll','vcomp140.dll'
if ($six | ? { -not (Test-Path "$folder\$_") }) { throw 'C++ runtime files missing' }
if (-not (Test-Path releases\velopack\PointlingApp-1.3.0-test-delta.nupkg)) { throw 'no delta from 1.2.1' }
```
- [ ] **Step 2: Run it and see it fail.** `pwsh -File windows/publish.ps1 -Installer -Giveaway`. Today it throws at once:
  "-Installer packages the framework-dependent publish; drop -Giveaway."
- [ ] **Step 3: Implement.**
  1. `$selfContained = $Giveaway -or $Installer` drives the folder suffix (line 27) and the `--self-contained` value
     (lines 35–36).
  2. Delete lines 18–19.
  3. After the publish block (after line 38): `if ($selfContained) { & (Join-Path $windowsDir 'add-cpp-runtime.ps1') -PublishFolder $publishDir }`.
     Outside the "already exists" check, so a reused folder is still checked; before the zip, so the zip carries the
     files.
  4. Line 57: drop `--framework net10.0-x64-desktop`.
  5. Usage lines and AGENTS.md lines 197–198: `-Giveaway` and `-Installer` are self-contained with Microsoft's C++
     runtime files and the import check, and `-Installer` packs that folder as `release.yml` does.
- [ ] **Step 4: Run it and see it pass** (no `-Smoke`, no Setup run: those are Phase 6, owner present).
```
cd windows; dotnet tool restore
dotnet vpk download github --repoUrl https://github.com/ahmadifzal21/pointling-releases --outputDir ..\releases\velopack
cd ..; pwsh -File windows\publish.ps1 -Installer -Version 1.3.0-test
```
  Expected output: `Copied 6 C++ runtime files`, `Import check passed`, `Installer …`. Step 1's check passes. Record for
  the pull request: the size of `releases\velopack\PointlingApp-win-Setup.exe` (1.2.1 was 183,795,749 bytes) and of
  `PointlingApp-1.3.0-test-delta.nupkg` (the first update from 1.2.1).
- [ ] **Step 5: Commit.** `git add windows/publish.ps1 AGENTS.md`, message "Make publish.ps1 -Installer self-contained,
  like the release".

### Task A3: `release.yml` publishes self-contained with the C++ runtime

**Files:** Modify `.github/workflows/release.yml` (lines 1–2 header, 13 permissions comment, a new step after line 60,
line 95, a new step after line 96, line 115), `AGENTS.md` (lines 40, 77, 208, 210), `CREDITS.md` (after line 77),
`windows/Clicky.Windows/Clicky.Windows.csproj` (the comment on lines 38–40), `docs/windows-guide.md` (lines 59–61).

**Interfaces:** Consumes A1.

- [ ] **Step 1: Write the failing check.**
```powershell
$yml = Get-Content .github/workflows/release.yml -Raw
'--self-contained true','add-cpp-runtime.ps1 -PublishFolder publish','add-cpp-runtime.ps1 -SelfTest' | % { if (-not $yml.Contains($_)) { throw "lacks $_" } }
if ($yml -match '--framework|--self-contained false') { throw 'still framework-dependent' }
```
- [ ] **Step 2: Run it and see it fail.** Expected: `lacks --self-contained true`.
- [ ] **Step 3: Implement.**
  - New step after Restore, "Self-test the release scripts", on tag pushes and on Run workflow:
    `./windows/add-cpp-runtime.ps1 -SelfTest` (a runner without the redistributable fails here, before the tests).
  - Line 95: `--self-contained true`.
  - New step after Publish, `if: github.event_name == 'push'`, named "Add Microsoft's C++ runtime, and check every
    import": `./windows/add-cpp-runtime.ps1 -PublishFolder publish`.
  - Line 115: drop `--framework net10.0-x64-desktop`.
  - AGENTS.md: line 40 "a self-contained Velopack Setup (.NET and Microsoft's C++ runtime inside)"; line 77 the
    `release.yml` row says self-contained publish, then the C++ step; line 208 drop "(private)" (the repo is public),
    describe the self-contained publish, the C++ step and the self-test step (also on Run workflow); line 210 pack
    options without `--framework`, replace "installs the .NET 10 Desktop Runtime when missing" with "needs no runtime
    install (.NET and the C++ runtime ship inside)", and add: after each monthly .NET security release, bump
    `windows/global.json` and tag a release; the C++ files come from the build machine's Visual Studio, so each release
    carries the newest.
  - CREDITS.md, two rows in the Libraries table:
```
| [.NET runtime](https://github.com/dotnet/runtime), [WPF](https://github.com/dotnet/wpf) and [Windows Forms](https://github.com/dotnet/winforms), shipped inside Pointling's installer | MIT |
| Microsoft Visual C++ runtime (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140.dll`, `msvcp140_1.dll`, `msvcp140_atomic_wait.dll`, `vcomp140.dll`), copied from Visual Studio beside `Pointling.exe` and the native libraries that use them | [Visual Studio redistribution terms](https://learn.microsoft.com/visualstudio/releases/2026/redistribution) |
```
  - csproj comment: "`publish.ps1 -Giveaway`/`-Installer` and release.yml publish self-contained, with the C++ runtime
    files".
  - `docs/windows-guide.md` step 3: replace the .NET sentence with "Nothing else needs installing: .NET and Microsoft's
    Visual C++ runtime come inside Pointling."
- [ ] **Step 4: Run it and see it pass.** The check passes. (The workflow dispatch run is in Phase 7.)
- [ ] **Step 5: Commit.** `git add .github/workflows/release.yml AGENTS.md CREDITS.md windows/Clicky.Windows/Clicky.Windows.csproj docs/windows-guide.md`,
  message "Release self-contained with Microsoft's C++ runtime, so Setup installs nothing else".

### Task A4: Release notes script

**Files:** Create `.github/scripts/release-notes.ps1`. Modify `AGENTS.md` (a Key Files row).

**Interfaces:**
- Produces `release-notes.ps1 -Tag vX.Y.Z -OutputFolder <dir>`: writes `<dir>/code-repo.md` and
  `<dir>/download-repo.md` as UTF-8. Produces `-SelfTest`. Consumed by A5 and A7.
- The template links to the README anchor `#install-in-three-steps`, created in A6.

- [ ] **Step 1: Write the failing self-check.** `Assert-Contains` and `Assert-Lacks` are plain helpers.
```powershell
Assert-Equal (Get-PreviousVersionTag 'v1.3.0' ('v1.1.0','v1.2.0','v1.2.1','v1.3.0','v1.10.0','v1.3.0-beta','nightly')) 'v1.2.1'
Assert-Equal (Get-PreviousVersionTag 'v1.10.0' ('v1.2.1','v1.9.0','v1.10.0')) 'v1.9.0'
Assert-Equal (Get-PreviousVersionTag 'v1.1.0' ('v1.1.0','v1.2.0')) $null
$generated = "## What's Changed`n* Meeting window buttons in https://github.com/ahmadifzal21/pointling/pull/8`n`n**Full Changelog**: https://github.com/ahmadifzal21/pointling/compare/v1.2.1...v1.3.0"
$code = New-ReleaseNotes 'v1.3.0' $generated; $download = New-ReleaseNotes 'v1.3.0' $generated -ForDownloadRepo
Assert-Contains $code 'releases/download/v1.3.0/PointlingApp-win-Setup.exe','pointling#install-in-three-steps','No admin rights needed.',"## What's new",'/pull/8','[ahmadifzal21/pointling at v1.3.0](https://github.com/ahmadifzal21/pointling/tree/v1.3.0)'
Assert-Lacks $code "What's Changed",'automatic updates','download page'
Assert-Contains $download "The other files are for Pointling's automatic updates.",'only this download page, not Pointling'
```
- [ ] **Step 2: Run it and see it fail.** `pwsh -File .github/scripts/release-notes.ps1 -SelfTest`. Expected:
  "Get-PreviousVersionTag is not recognized".
- [ ] **Step 3: Implement.**
  - `Get-PreviousVersionTag`: the highest tag matching `^v\d+\.\d+\.\d+$` whose `[version]` is below `$Tag`, or `$null`.
  - Main run: throw unless `$Tag` matches `^v\d+\.\d+\.\d+$`; get tags with
    `gh api repos/ahmadifzal21/pointling/tags --paginate --jq '.[].name'` (GitHub's tags, not local git: the owner's
    local `v1.0.0` and `v1.0.1` aren't on GitHub); get "What's new" with
    `gh api repos/ahmadifzal21/pointling/releases/generate-notes -f tag_name=$Tag [-f previous_tag_name=$previous] --jq .body`;
    write the two files.
  - `New-ReleaseNotes` drops GitHub's leading `## What's Changed` line. The text (lines marked `{download}` only in
    `download-repo.md`):
```
## Download
[**PointlingApp-win-Setup.exe**](https://github.com/ahmadifzal21/pointling-releases/releases/download/<tag>/PointlingApp-win-Setup.exe) is the only file you need.{download: " The other files are for Pointling's automatic updates."}
New here? [Install in three steps](https://github.com/ahmadifzal21/pointling#install-in-three-steps). No admin rights needed.

## What's new
<generated list>

## Source code
The code for this version: [ahmadifzal21/pointling at <tag>](https://github.com/ahmadifzal21/pointling/tree/<tag>).
{download: The "Source code" files below are only this download page, not Pointling's code.}
```
  - AGENTS.md row: `.github/scripts/release-notes.ps1`, about 70 lines.
- [ ] **Step 4: Run it and see it pass.** `-SelfTest` prints `SELF-TEST PASSED`. A real run (generate-notes creates
  nothing on GitHub): `pwsh -File .github/scripts/release-notes.ps1 -Tag v1.2.1 -OutputFolder $env:TEMP\notes-v1.2.1`;
  `code-repo.md` lists PR #7 and links `compare/v1.2.0...v1.2.1`.
- [ ] **Step 5: Commit.** `git add .github/scripts/release-notes.ps1 AGENTS.md`, message "Add the release notes script
  for both repos".

### Task A5: The notes job

**Files:** Modify `.github/workflows/release.yml` (the self-test step, plus a new job after line 127). Modify `AGENTS.md`
lines 77 and 208.

**Interfaces:** Consumes A4 and the release job's upload to the download repo.

- [ ] **Step 1: Write the failing check.** Each of `'  notes:'`, `'needs: release'`, `'contents: write'`,
  `'release-notes.ps1 -Tag'`, `'release-notes.ps1 -SelfTest'`, `'gh release edit'`, `'gh release download'` and
  `'--verify-tag'` must appear in `release.yml`.
- [ ] **Step 2: Run it and see it fail.** Expected: `lacks   notes:`.
- [ ] **Step 3: Implement.**
  - Add `./.github/scripts/release-notes.ps1 -SelfTest` to the self-test step. Line 13 comment: "only the notes job
    writes this repo". Header (lines 1–2): add "then writes the release notes on both repos".
  - The new job (each `gh` call throws on a non-zero exit):
```yaml
  notes: # The only job that writes this repo: generate-notes and creating its release need contents: write.
    needs: release
    if: github.event_name == 'push'
    runs-on: ubuntu-latest
    timeout-minutes: 15
    permissions: { contents: write }
    defaults: { run: { shell: pwsh } }
    env: { TAG_NAME: '${{ github.ref_name }}' }
    steps:
      - uses: actions/checkout@v7
      - name: Write the notes
        env: { GH_TOKEN: '${{ github.token }}' }
        run: ./.github/scripts/release-notes.ps1 -Tag $env:TAG_NAME -OutputFolder notes
      - name: Notes on the releases repo, and its Setup
        env: { GH_TOKEN: '${{ secrets.RELEASES_TOKEN }}' }
        run: # gh release edit $env:TAG_NAME --repo ahmadifzal21/pointling-releases --notes-file notes/download-repo.md
             # gh release download $env:TAG_NAME --repo ahmadifzal21/pointling-releases --pattern PointlingApp-win-Setup.exe --dir notes
      - name: This repo's release, with the Setup
        env: { GH_TOKEN: '${{ github.token }}' }
        run: # gh release create $env:TAG_NAME notes/PointlingApp-win-Setup.exe --repo $env:GITHUB_REPOSITORY --verify-tag --title "Pointling <X.Y.Z>" --notes-file notes/code-repo.md
```
  - AGENTS.md: the notes job and the script, in the line 77 row and line 208.
- [ ] **Step 4: Run it and see it pass.** The check passes. (The dispatch run is in Phase 7: `release` green, `notes`
  skipped.)
- [ ] **Step 5: Commit.** `git add .github/workflows/release.yml AGENTS.md`, message "Write release notes on both repos
  and attach Setup to this repo's release".

### Task A6: README and the download button

**Files:** Create `docs/download-for-windows.svg`. Modify `README.md`: insert after line 7; move lines 72–93 to just
before line 236; lines 95 and 119.

- [ ] **Step 1: Write the failing check.** `README.md` contains `## Install in three steps`,
  `releases/latest/download/PointlingApp-win-Setup.exe`, `(docs/download-for-windows.svg)`, `## Build it yourself` and
  `(https://github.com/ahmadifzal21/pointling/releases)`; it no longer contains `## Quick start (Windows)`;
  `## Build it yourself` comes just before `## Documentation`; `[xml](Get-Content docs\download-for-windows.svg -Raw)`
  parses.
- [ ] **Step 2: Run it and see it fail.** Expected: `lacks ## Install in three steps`.
- [ ] **Step 3: Implement.**
  - The SVG: about 260×52, self-contained; a rounded rect filled `#3380FF` (the icon's blue,
    `windows/installer/make-icon.ps1` line 20); white text "Download for Windows", 20 px bold (large text, so 3.7:1
    contrast passes); `role="img"` with `<title>`; no scripts, fonts or images.
  - After the unofficial-port line (line 7):
```markdown
[![Download Pointling for Windows](docs/download-for-windows.svg)](https://github.com/ahmadifzal21/pointling-releases/releases/latest/download/PointlingApp-win-Setup.exe)
&nbsp; [All versions and what's new](https://github.com/ahmadifzal21/pointling/releases)

## Install in three steps

1. Download the installer with the button above.
2. Run it. Windows may show "Windows protected your PC" because the installer isn't signed yet: click **More info**,
   then **Run anyway**. No admin rights, .NET or WSL needed.
3. Pointling appears in the tray (the **^** by the clock), and a short tour sets it up.

You need:

- Windows 10 (version 2004 or later) or Windows 11, 64-bit
- a microphone
- about 1.2 GB downloaded at first start (the speech models)
- an existing Claude or ChatGPT plan, or an API key
```
  - The Credit blockquote follows, unchanged. Lines 74–93 move word for word under `## Build it yourself`, just before
    `## Documentation`. `### Voice settings` and `### Dictation notepad` lose their parent section, so they become `##`
    where they are.
- [ ] **Step 4: Run it and see it pass.** The check passes. `curl -sIL` on the button link ends at `200` with
  `Content-Length: 183795749` (1.2.1 today).
- [ ] **Step 5: Commit.** `git add README.md docs/download-for-windows.svg`, message "README: one-click download and three
  install steps up top".

### Task A7: GitHub changes — OWNER APPROVAL REQUIRED, Phase 7 only

**Files:** none. Show the owner every text below (and the backfill files from (b)) and run nothing until the owner says
yes, for each of (a) to (d).

- [ ] **(a) Code repo About** (any time after the merge):
  `gh repo edit ahmadifzal21/pointling --homepage https://github.com/ahmadifzal21/pointling-releases/releases/latest --add-topic windows,ai-assistant,voice-assistant`
- [ ] **(b) Backfill** (after the merge, so the README anchor exists; before v1.3.0; generate all three before the code
  repo's first release exists):
```powershell
$notes = Join-Path $env:TEMP 'pointling-backfill'
foreach ($tag in 'v1.1.0','v1.2.0','v1.2.1') { pwsh -File .github/scripts/release-notes.ps1 -Tag $tag -OutputFolder "$notes\$tag" }
# These Setups could still ask for admin rights (their .NET step):
Get-ChildItem $notes -Recurse -Filter *.md | % { Set-Content $_ ((Get-Content $_ -Raw).Replace(' No admin rights needed.', '')) -NoNewline }
# owner reviews the six files, then:
foreach ($tag in 'v1.1.0','v1.2.0','v1.2.1') { gh release edit $tag --repo ahmadifzal21/pointling-releases --notes-file "$notes\$tag\download-repo.md" }
gh release download v1.2.1 --repo ahmadifzal21/pointling-releases --pattern PointlingApp-win-Setup.exe --dir $notes
gh release create v1.2.1 "$notes\PointlingApp-win-Setup.exe" --repo ahmadifzal21/pointling --verify-tag --title "Pointling 1.2.1" --notes-file "$notes\v1.2.1\code-repo.md"
```
- [ ] **(c) Tag v1.3.0**, the owner's own step, after Parts B to D merge: `git tag v1.3.0; git push origin v1.3.0`.
- [ ] **(d) Download repo README** (only after 1.3.0 is live; before that "no .NET step" would be wrong for 1.2.1):
  1. Fetch it: `$current = gh api repos/ahmadifzal21/pointling-releases/contents/README.md | ConvertFrom-Json`, decode
     `$current.content` from base64 to a file.
  2. Edits:
     1. Blockquote: "The source code is at [ahmadifzal21/pointling](…); the code for each version is linked from its
        release. The AI models…"
     2. Step 1: `1. Download **[PointlingApp-win-Setup.exe](https://github.com/ahmadifzal21/pointling-releases/releases/latest/download/PointlingApp-win-Setup.exe)**, the latest version (every [release](../../releases) says what's new).`
     3. Step 2 begins "Run it. It installs for your Windows account only: no admin rights needed, and nothing else to
        install (.NET and Microsoft's C++ runtime come inside)."
     4. Delete the ".NET 10 Desktop Runtime" sub-bullet.
     5. The privacy bullet: "…hidden from screenshots and screen sharing, except during the very first setup tour, so
        someone helping you over a call can follow it; the meeting notes window is always hidden. Password boxes are
        never read."
     6. Add one line under Source code: the "Source code" files GitHub adds to a release are only this download page,
        not Pointling.
  3. Show the owner `git diff --no-index` of the old and new files.
  4. Push: `gh api -X PUT repos/ahmadifzal21/pointling-releases/contents/README.md -f message="Download links to the Setup; no .NET step" -f sha=$($current.sha) -f content=<base64 of new file>`.
  - Ask the owner whether to fix in the same push: the download repo's About still says "Free for personal,
    non-commercial use", and its README still credits Parakeet and Gemma, which were removed.
- [ ] **Verify:** `gh release view v1.3.0 --repo ahmadifzal21/pointling-releases --json body,assets` shows the notes, the
  Setup and `PointlingApp-1.3.0-delta.nupkg`; the same for `--repo ahmadifzal21/pointling` shows the notes and
  `PointlingApp-win-Setup.exe`; `curl -sIL` on the README button redirects to `releases/download/v1.3.0/`;
  `gh repo view ahmadifzal21/pointling --json homepageUrl,repositoryTopics` shows the website and topics.
