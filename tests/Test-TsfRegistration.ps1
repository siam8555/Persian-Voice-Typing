$ErrorActionPreference = "Stop"
$clsid = "{8d61f5a1-5b72-4df1-9a41-723d2c885110}"
$x64 = Join-Path $PWD "native/TsfTextService/x64/Release/PersianVoiceTypingTsf.dll"
$x86 = Join-Path $PWD "native/TsfTextService/Win32/Release/PersianVoiceTypingTsf.dll"
$reg64 = Join-Path $env:WINDIR "System32/regsvr32.exe"
$reg32 = Join-Path $env:WINDIR "SysWOW64/regsvr32.exe"
foreach ($item in @(@{ Name = "x64"; Reg = $reg64; Dll = $x64; View = "64" }, @{ Name = "x86"; Reg = $reg32; Dll = $x86; View = "32" })) {
    if (!(Test-Path $item.Dll)) { throw "$($item.Name) TSF DLL is missing: $($item.Dll)" }
    $p = Start-Process -FilePath $item.Reg -ArgumentList @("/s", ('"' + $item.Dll + '"')) -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "$($item.Name) TSF registration failed with exit code $($p.ExitCode)" }
    $key = "HKLM:\Software\Classes\CLSID\$clsid\InprocServer32"
    $actual = (Get-ItemProperty -LiteralPath $key -Name "(default)" -ErrorAction Stop)."(default)"
    if ([IO.Path]::GetFullPath($actual) -ne [IO.Path]::GetFullPath($item.Dll)) {
        throw "$($item.Name) COM registration points to '$actual', expected '$($item.Dll)'"
    }
    Write-Host "$($item.Name) TSF COM registration PASS: $actual"
}
Write-Host "Both architecture-specific COM registration calls completed."
