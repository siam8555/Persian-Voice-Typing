$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dll = Join-Path $root 'Tsf\PersianVoiceTypingTsf.dll'
if (!(Test-Path $dll)) { throw "TSF component not found: $dll" }
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    $regsvr = "$env:WINDIR\Sysnative\regsvr32.exe"
} else {
    $regsvr = "$env:WINDIR\System32\regsvr32.exe"
}
Write-Host 'Registering the Persian Voice Typing text service for this Windows user...'
& $regsvr /s $dll
if ($LASTEXITCODE -ne 0) { throw "TSF registration failed (regsvr32 exit code $LASTEXITCODE)." }
Write-Host 'TSF registration command completed.'
Write-Host 'Sign out and back in, or restart the target application, then select "Persian Voice Typing" from the Windows input/keyboard indicator if it is not selected automatically.'
