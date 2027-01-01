$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$x64 = Join-Path $root 'Tsf\x64\PersianVoiceTypingTsf.dll'
$x86 = Join-Path $root 'Tsf\x86\PersianVoiceTypingTsf.dll'

Write-Host 'This removes the Persian Voice Typing TSF keyboard profile for the current Windows user.'
$answer = Read-Host 'Continue? (Y/N)'
if ($answer -notin @('Y','y','Yes','yes')) { Write-Host 'No changes were made.'; exit 0 }

if ([Environment]::Is64BitOperatingSystem) {
    if (Test-Path $x64) {
        & (Join-Path $env:WINDIR 'System32\regsvr32.exe') /u /s $x64
        if ($LASTEXITCODE -ne 0) { throw "64-bit TSF unregistration failed (exit code $LASTEXITCODE)." }
    }
    if (Test-Path $x86) {
        & (Join-Path $env:WINDIR 'SysWOW64\regsvr32.exe') /u /s $x86
        if ($LASTEXITCODE -ne 0) { throw "32-bit TSF unregistration failed (exit code $LASTEXITCODE)." }
    }
} elseif (Test-Path $x86) {
    & (Join-Path $env:WINDIR 'System32\regsvr32.exe') /u /s $x86
    if ($LASTEXITCODE -ne 0) { throw "TSF unregistration failed (exit code $LASTEXITCODE)." }
}
Write-Host 'TSF registration removed.'
