$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dll = Join-Path $root 'Tsf\PersianVoiceTypingTsf.dll'
if (!(Test-Path $dll)) { Write-Host 'TSF component not found; nothing to unregister.'; exit 0 }
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    $regsvr = "$env:WINDIR\Sysnative\regsvr32.exe"
} else {
    $regsvr = "$env:WINDIR\System32\regsvr32.exe"
}
& $regsvr /u /s $dll
if ($LASTEXITCODE -ne 0) { throw "TSF unregistration failed (regsvr32 exit code $LASTEXITCODE)." }
Write-Host 'Persian Voice Typing TSF registration removed for this user.'
