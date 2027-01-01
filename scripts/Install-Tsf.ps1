param([switch]$Confirmed)
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$x64 = Join-Path $root 'Tsf\x64\PersianVoiceTypingTsf.dll'
$x86 = Join-Path $root 'Tsf\x86\PersianVoiceTypingTsf.dll'
$installRoot = Join-Path $env:ProgramFiles 'PersianVoiceTyping'
$target64 = Join-Path $installRoot 'Tsf\x64\PersianVoiceTypingTsf.dll'
$target86 = Join-Path $installRoot 'Tsf\x86\PersianVoiceTypingTsf.dll'
$logDir = Join-Path $env:ProgramData 'PersianVoiceTyping\Logs'
$logFile = Join-Path $logDir 'tsf-install.log'

New-Item -ItemType Directory -Force $logDir | Out-Null
Start-Transcript -Path $logFile -Append | Out-Null

function Invoke-Registration([string]$Label, [string]$Regsvr, [string]$Dll) {
    Write-Host "STEP: $Label"
    Write-Host "REGSVR: $Regsvr"
    Write-Host "DLL: $Dll"
    if (!(Test-Path $Regsvr)) { throw "regsvr32 executable not found: $Regsvr" }
    if (!(Test-Path $Dll)) { throw "TSF DLL not found: $Dll" }
    $quotedDll = '"' + $Dll + '"'
    $p = Start-Process -FilePath $Regsvr -ArgumentList @('/s', $quotedDll) -Wait -PassThru
    Write-Host "RESULT: $Label exit code = $($p.ExitCode)"
    if ($p.ExitCode -ne 0) {
        throw "$Label failed. regsvr32 exit code: $($p.ExitCode). Check Windows Event Viewer and this log."
    }
}

try {
    Write-Host "=== Persian Voice Typing TSF installation ==="
    Write-Host "Time: $(Get-Date -Format o)"
    Write-Host "OS: $([Environment]::OSVersion.VersionString)"
    Write-Host "PowerShell: $($PSVersionTable.PSVersion)"
    Write-Host "64-bit process: $([Environment]::Is64BitProcess)"
    Write-Host "Script root: $root"
    Write-Host "Program Files: $env:ProgramFiles"

    if (-not $Confirmed) {
        $answer = Read-Host 'Register the Persian Voice Typing Windows text service system-wide? (Y/N)'
        if ($answer -notin @('Y','y','Yes','yes')) {
            Write-Host 'No changes were made.'
            Stop-Transcript | Out-Null
            exit 0
        }
    }

    if (!(Test-Path $x64)) { throw "64-bit TSF component not found: $x64" }
    if (!(Test-Path $x86)) { throw "32-bit TSF component not found: $x86" }

    New-Item -ItemType Directory -Force (Split-Path $target64), (Split-Path $target86) | Out-Null
    Copy-Item $x64 $target64 -Force
    Copy-Item $x86 $target86 -Force
    Write-Host "Copied TSF DLLs into $installRoot"

    Invoke-Registration '64-bit TSF registration' (Join-Path $env:WINDIR 'System32\regsvr32.exe') $target64
    Invoke-Registration '32-bit TSF registration' (Join-Path $env:WINDIR 'SysWOW64\regsvr32.exe') $target86

    Set-Content -Path (Join-Path $installRoot 'tsf-installed.flag') -Value (Get-Date).ToUniversalTime().ToString('o')
    Write-Host 'SUCCESS: TSF registered for 32-bit and 64-bit applications.'
    Write-Host 'Log file: ' $logFile
    Stop-Transcript | Out-Null
    exit 0
}
catch {
    Write-Host "INSTALLATION FAILED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Full log: $logFile"
    try { Stop-Transcript | Out-Null } catch {}
    exit 1
}
