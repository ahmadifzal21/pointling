<#
Downloads the two real models the Windows tests load (Whisper base.en and Silero VAD) into %LOCALAPPDATA%\Clicky\models,
where the app keeps them, and checks their SHA-256. A file already there (from the workflow's cache step) is only checked.
Used by .github/workflows/release.yml and tests.yml: when a model changes here, change their cache key too.
#>
$ErrorActionPreference = 'Stop'
$models = Join-Path $env:LOCALAPPDATA 'Clicky\models'
New-Item -ItemType Directory -Force $models | Out-Null
$files = @(
    @{ Name = 'ggml-base.en.bin'; Url = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin'
       Sha256 = 'a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002' },
    @{ Name = 'silero_vad.onnx'; Url = 'https://github.com/snakers4/silero-vad/raw/v6.3/src/silero_vad/data/silero_vad.onnx'
       Sha256 = 'f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31' })
foreach ($file in $files) {
    $path = Join-Path $models $file.Name
    if (-not (Test-Path $path)) { Invoke-WebRequest $file.Url -OutFile $path }
    $hash = (Get-FileHash $path -Algorithm SHA256).Hash
    if ($hash -ne $file.Sha256) { Remove-Item $path; throw "$($file.Name) has SHA-256 $hash, expected $($file.Sha256)." }
}
