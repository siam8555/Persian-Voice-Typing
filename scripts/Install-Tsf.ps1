$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$x64 = Join-Path $root 'Tsf\x64\PersianVoiceTypingTsf.dll'
$x86 = Join-Path $root 'Tsf\x86\PersianVoiceTypingTsf.dll'

Write-Host ''
Write-Host 'Persian Voice Typing - Windows Text Services Framework (TSF)'
Write-Host 'This registers a per-user Windows text service; it does not grant blanket permission to control other applications.'
Write-Host 'No administrator elevation is normally required. Elevated applications may still enforce Windows integrity restrictions.'
Write-Host ''
$answer = Read-Host 'Do you want to register Persian Voice Typing for this Windows user? (Y/N)'
if ($answer -notin @('Y','y','Yes','yes')) {
    Write-Host 'No changes were made.'
    exit 0
}

if ([Environment]::Is64BitOperatingSystem) {
    if (!(Test-Path $x64)) { throw "64-bit TSF component not found: $x64" }
    $regsvr64 = Join-Path $env:WINDIR 'System32\regsvr32.exe'
    & $regsvr64 /s $x64
    if ($LASTEXITCODE -ne 0) { throw "64-bit TSF registration failed (exit code $LASTEXITCODE)." }

    if (Test-Path $x86) {
        $regsvr32 = Join-Path $env:WINDIR 'SysWOW64\regsvr32.exe'
        & $regsvr32 /s $x86
        if ($LASTEXITCODE -ne 0) { throw "32-bit TSF registration failed (exit code $LASTEXITCODE)." }
    }
} else {
    if (!(Test-Path $x86)) { throw "32-bit TSF component not found: $x86" }
    $regsvr32 = Join-Path $env:WINDIR 'System32\regsvr32.exe'
    & $regsvr32 /s $x86
    if ($LASTEXITCODE -ne 0) { throw "TSF registration failed (exit code $LASTEXITCODE)." }
}

Write-Host ''
Write-Host 'Registration commands completed for this Windows user.'
Write-Host 'Sign out and back in (or restart Windows), then choose "Persian Voice Typing" from the input-language / keyboard indicator.'
Write-Host 'The service inserts into the focused TSF text context. It does not guarantee support in non-TSF controls.'
