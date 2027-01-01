$ErrorActionPreference = 'Stop'
$installRoot = Join-Path $env:ProgramFiles 'PersianVoiceTyping'
$x64 = Join-Path $installRoot 'Tsf\x64\PersianVoiceTypingTsf.dll'
$x86 = Join-Path $installRoot 'Tsf\x86\PersianVoiceTypingTsf.dll'

if (Test-Path $x64) {
    & (Join-Path $env:WINDIR 'System32\regsvr32.exe') /u /s $x64
    if ($LASTEXITCODE -ne 0) { throw "64-bit TSF unregistration failed (exit code $LASTEXITCODE)." }
}
if (Test-Path $x86) {
    & (Join-Path $env:WINDIR 'SysWOW64\regsvr32.exe') /u /s $x86
    if ($LASTEXITCODE -ne 0) { throw "32-bit TSF unregistration failed (exit code $LASTEXITCODE)." }
}
if (Test-Path $installRoot) { Remove-Item $installRoot -Recurse -Force }
Write-Host 'Persian Voice Typing TSF unregistered and removed.'
