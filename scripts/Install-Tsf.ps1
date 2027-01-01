param([switch]$Confirmed)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$x64 = Join-Path $root 'Tsf\x64\PersianVoiceTypingTsf.dll'
$x86 = Join-Path $root 'Tsf\x86\PersianVoiceTypingTsf.dll'
$installRoot = Join-Path $env:ProgramFiles 'PersianVoiceTyping'
$target64 = Join-Path $installRoot 'Tsf\x64\PersianVoiceTypingTsf.dll'
$target86 = Join-Path $installRoot 'Tsf\x86\PersianVoiceTypingTsf.dll'

if (-not $Confirmed) {
    $answer = Read-Host 'Register the Persian Voice Typing Windows text service system-wide? (Y/N)'
    if ($answer -notin @('Y','y','Yes','yes')) { Write-Host 'No changes were made.'; exit 0 }
}
if (!(Test-Path $x64)) { throw "64-bit TSF component not found: $x64" }
if (!(Test-Path $x86)) { throw "32-bit TSF component not found: $x86" }

New-Item -ItemType Directory -Force (Split-Path $target64), (Split-Path $target86) | Out-Null
Copy-Item $x64 $target64 -Force
Copy-Item $x86 $target86 -Force

& (Join-Path $env:WINDIR 'System32\regsvr32.exe') /s $target64
if ($LASTEXITCODE -ne 0) { throw "64-bit TSF registration failed (exit code $LASTEXITCODE)." }
& (Join-Path $env:WINDIR 'SysWOW64\regsvr32.exe') /s $target86
if ($LASTEXITCODE -ne 0) { throw "32-bit TSF registration failed (exit code $LASTEXITCODE)." }

Set-Content -Path (Join-Path $installRoot 'tsf-installed.flag') -Value (Get-Date).ToUniversalTime().ToString('o')
Write-Host 'Persian Voice Typing TSF registered for 32-bit and 64-bit applications.'
Write-Host 'Select Persian Voice Typing from the Windows input-language / keyboard indicator. Sign out and back in if it is not listed yet.'
