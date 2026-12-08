<#
A self-contained publish carries .NET but not Microsoft's Visual C++ runtime, which almost every native file Pointling
ships imports, and installing Microsoft's redistributable needs admin rights. So this copies the runtime files from this
PC's Visual Studio beside Pointling.exe (Windows looks there first, so they also win over an older installed runtime),
then reads the imports of every .dll and .exe in the folder and fails if one needs a C++ runtime file it doesn't have.
Called by publish.ps1 (-Installer, -Giveaway) and .github/workflows/release.yml.
  pwsh -File windows/add-cpp-runtime.ps1 -PublishFolder <folder>   # copy the files, then check every import
  pwsh -File windows/add-cpp-runtime.ps1 -SelfTest                 # check the parsing and print the three Visual Studio paths
#>
param([string]$PublishFolder, [switch]$SelfTest)
$ErrorActionPreference = 'Stop'

# dumpbin /dependents lists each import indented on its own line, under "dependencies" and "delay load dependencies".
function Get-ImportedDllNames([string[]]$dumpbinOutputLines) {
    foreach ($line in $dumpbinOutputLines) { if ($line -match '^\s+(\S+\.dll)\s*$') { $Matches[1] } }
}

function Find-MissingCppRuntimeImports([hashtable]$importedDllNamesByFile, [string[]]$fileNamesBesideExe) {
    foreach ($file in $importedDllNamesByFile.Keys | Sort-Object) {
        # -match and -notcontains ignore case, as Windows does with DLL names.
        $importedDllNamesByFile[$file] |
            Where-Object { $_ -match '^(vcruntime140|msvcp140|vcomp140|concrt140)' -and $fileNamesBesideExe -notcontains $_ } |
            ForEach-Object { "$file imports $_" }
    }
}

# Found by pattern, never by a fixed path: the folder names carry the version, and GitHub's runner has a newer Visual
# Studio than the owner's PC.
function Find-CppRuntimeFolders {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    function Find-InVisualStudio([string]$component, [string]$pattern) {
        $found = if (Test-Path $vswhere) { & $vswhere -latest -products * -requires $component -find $pattern }
        if (-not $found) {
            throw "No Visual Studio file matches $pattern. In the Visual Studio Installer (2022 or later, or Build Tools), add the component $component."
        }
        $found
    }
    $redistComponent = 'Microsoft.VisualStudio.Component.VC.Redist.14.Latest'
    # The version is the folder above x64; compared as text, 14.100 would lose to 14.99.
    $crtFolder = Find-InVisualStudio $redistComponent 'VC\Redist\MSVC\*\x64\Microsoft.VC14*.CRT' |
        Sort-Object { ($_ -split '\\')[-3] -as [version] } | Select-Object -Last 1
    $openMpFolder = Get-ChildItem (Split-Path $crtFolder) -Directory -Filter 'Microsoft.VC14*.OpenMP' |
        Select-Object -Last 1 -ExpandProperty FullName
    if (-not $openMpFolder) { throw "No Microsoft.VC14*.OpenMP folder beside $crtFolder. Add the component $redistComponent." }
    $dumpbin = Find-InVisualStudio 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' 'VC\Tools\MSVC\**\bin\Hostx64\x64\dumpbin.exe' |
        Select-Object -Last 1
    $crtFolder, $openMpFolder, $dumpbin
}

if ($SelfTest) {
    function Assert-Equal($actual, $expected) {
        if (($actual -join '|') -cne ($expected -join '|')) { throw "Expected '$($expected -join '|')', got '$($actual -join '|')'." }
    }
    $dumpbinOutput = 'Dump of file C:\p\onnxruntime.dll','','  Image has the following dependencies:','',
      '    KERNEL32.dll','    MSVCP140.dll','    VCRUNTIME140_1.dll','    api-ms-win-crt-heap-l1-1-0.dll','',
      '  Image has the following delay load dependencies:','','    VCOMP140.DLL','','  Summary','','        1000 .data'
    Assert-Equal (Get-ImportedDllNames $dumpbinOutput) ('KERNEL32.dll','MSVCP140.dll','VCRUNTIME140_1.dll','api-ms-win-crt-heap-l1-1-0.dll','VCOMP140.DLL')
    $six = 'vcruntime140.dll','vcruntime140_1.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_atomic_wait.dll','vcomp140.dll'
    Assert-Equal (Find-MissingCppRuntimeImports @{ 'onnxruntime.dll' = 'MSVCP140.dll','VCOMP140.DLL' } $six) @()
    Assert-Equal (Find-MissingCppRuntimeImports @{ 'wpfgfx_cor3.dll' = @('vcruntime140_cor3.dll') } ($six + 'vcruntime140_cor3.dll')) @()
    Assert-Equal (Find-MissingCppRuntimeImports @{ 'llama.dll' = 'msvcp140_2.dll','concrt140.dll','ucrtbase.dll','KERNEL32.dll' } $six) ('llama.dll imports msvcp140_2.dll','llama.dll imports concrt140.dll')
    Find-CppRuntimeFolders | Out-Host
    Write-Output 'SELF-TEST PASSED'
    return
}

if (-not (Test-Path "$PublishFolder\Pointling.exe")) { throw "No Pointling.exe in '$PublishFolder'." }
$crtFolder, $openMpFolder, $dumpbin = Find-CppRuntimeFolders
# Keep this list in step with CREDITS.md.
$runtimeFiles = @('vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_atomic_wait.dll' |
    ForEach-Object { Join-Path $crtFolder $_ }) + (Join-Path $openMpFolder 'vcomp140.dll')
Copy-Item $runtimeFiles $PublishFolder -Force
$runtimeVersion = (Get-Item "$PublishFolder\vcruntime140.dll").VersionInfo.FileVersion
Write-Output "Copied $($runtimeFiles.Count) C++ runtime files ($runtimeVersion) from $crtFolder and $openMpFolder"

# DLLs in subfolders (runtimes\) load their imports from the exe's folder too, so every file is checked against it.
$importedDllNamesByFile = @{}
foreach ($file in Get-ChildItem $PublishFolder -Recurse -File -Include *.dll, *.exe) {
    $dumpbinOutput = & $dumpbin /nologo /dependents $file.FullName
    if ($LASTEXITCODE -ne 0) { throw "dumpbin exited $LASTEXITCODE on $($file.FullName): $dumpbinOutput" }
    $importedDllNamesByFile[$file.FullName] = @(Get-ImportedDllNames $dumpbinOutput)
}
# Output that wasn't parsed would show nothing missing, so a pass needs the import every C++ file has.
if (-not ($importedDllNamesByFile.Keys | Where-Object { $importedDllNamesByFile[$_] -match '^vcruntime140' })) {
    throw "No file in $PublishFolder imports vcruntime140*: the dumpbin output wasn't read."
}
$missingImports = Find-MissingCppRuntimeImports $importedDllNamesByFile (Get-ChildItem $PublishFolder -File).Name
if ($missingImports) {
    throw "C++ runtime files missing beside Pointling.exe: $($missingImports -join '; '). For each, add it to the copy list here and to CREDITS.md."
}
Write-Output "Import check passed: $($importedDllNamesByFile.Count) .dll/.exe files"
