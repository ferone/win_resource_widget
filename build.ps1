# Builds bin\ResourceOverlay.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }

$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

# A running overlay locks the exe; stop it first.
Get-Process ResourceOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 `
    "/out:$(Join-Path $bin 'ResourceOverlay.exe')" `
    "/win32manifest:$(Join-Path $PSScriptRoot 'src\app.manifest')" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    (Join-Path $PSScriptRoot 'src\ResourceOverlay.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Write-Host "Built $bin\ResourceOverlay.exe"
