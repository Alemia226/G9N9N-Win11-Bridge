$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$out  = Join-Path $root "G9N9NKeyBridge.exe"

Write-Host "[Build] Compiling src\G9N9NKeyBridge.cs -> $out"
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /out:"$out" `
  /r:"$fw\System.Runtime.dll" `
  /r:"$fw\System.Runtime.WindowsRuntime.dll" `
  /r:"$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
  /r:System.Windows.Forms.dll `
  /r:System.Drawing.dll `
  /r:C:\Windows\System32\WinMetadata\Windows.Devices.winmd `
  /r:C:\Windows\System32\WinMetadata\Windows.Storage.winmd `
  /r:C:\Windows\System32\WinMetadata\Windows.Foundation.winmd `
  (Join-Path $root "src\G9N9NKeyBridge.cs")

if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }

Write-Host "[Test] Running --self-test..."
$p = Start-Process -FilePath $out -ArgumentList "--self-test" -Wait -PassThru -NoNewWindow
if ($p.ExitCode -ne 0) { throw "Self-test failed with exit code $($p.ExitCode)" }
Write-Host "[OK] Build & self-test passed!"
