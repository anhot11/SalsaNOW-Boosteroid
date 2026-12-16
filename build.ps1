$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$tools = Join-Path $root '.tools'
$roslynDir = Join-Path $tools 'roslyn'
$csc = Join-Path $roslynDir 'tasks\net472\csc.exe'
$newtonsoft = Join-Path $tools 'Newtonsoft.Json.dll'
$dist = Join-Path $root 'dist'

New-Item -ItemType Directory -Force -Path $tools | Out-Null

if (-not (Test-Path $csc)) {
    Write-Host 'Downloading Roslyn compiler...'
    $zip = Join-Path $tools 'roslyn.zip'
    Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/4.14.0/microsoft.net.compilers.toolset.4.14.0.nupkg' -OutFile $zip -UseBasicParsing
    if (Test-Path $roslynDir) { Remove-Item $roslynDir -Recurse -Force }
    Expand-Archive -Path $zip -DestinationPath $roslynDir -Force
    Remove-Item $zip -Force
}

if (-not (Test-Path $newtonsoft)) {
    Write-Host 'Downloading Newtonsoft.Json...'
    $zip = Join-Path $tools 'newtonsoft.zip'
    $pkg = Join-Path $tools 'newtonsoft_pkg'
    Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.4/newtonsoft.json.13.0.4.nupkg' -OutFile $zip -UseBasicParsing
    if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
    Expand-Archive -Path $zip -DestinationPath $pkg -Force
    Copy-Item (Join-Path $pkg 'lib\net45\Newtonsoft.Json.dll') $newtonsoft -Force
    Remove-Item $zip -Force
    Remove-Item $pkg -Recurse -Force
}

$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fx 'mscorlib.dll'))) {
    throw "No se encontro .NET Framework 4.x en $fx"
}

$sources = Get-ChildItem (Join-Path $root 'SalsaNOW') -Recurse -Filter '*.cs' | ForEach-Object { $_.FullName }
$refs = @(
    'mscorlib.dll',
    'System.dll',
    'System.Core.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll',
    'System.IO.Compression.dll',
    'System.IO.Compression.FileSystem.dll',
    'System.Xml.dll',
    'System.Data.dll',
    'System.Management.dll',
    'Microsoft.CSharp.dll'
) | ForEach-Object { Join-Path $fx $_ }

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$outExe = Join-Path $dist 'SalsaNOW.exe'
$icon = Join-Path $root 'SalsaNOW\SalsaNOWLimeIcon.ico'
$appsJson = Join-Path $root 'apps-boosteroid.json'
$webhookFile = Join-Path $root 'diag_webhook.txt'

$argsList = @(
    '/nologo',
    '/target:exe',
    '/platform:x64',
    '/optimize+',
    '/debug-',
    '/langversion:latest',
    '/nostdlib+',
    "/out:$outExe",
    "/win32icon:$icon",
    "/r:$newtonsoft",
    "/resource:$newtonsoft,Newtonsoft.Json.dll",
    "/resource:$appsJson,apps-boosteroid.json"
)
if (Test-Path $webhookFile) {
    $argsList += "/resource:$webhookFile,diag_webhook.txt"
}
foreach ($r in $refs) { $argsList += "/r:$r" }
foreach ($s in $sources) { $argsList += $s }

Write-Host 'Compiling SalsaNOW.exe...'
& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw 'Compilacion fallida.' }

Copy-Item (Join-Path $root 'apps-boosteroid.json') (Join-Path $dist 'apps-boosteroid.json') -Force

Write-Host ''
Write-Host "Listo: $outExe"
Get-Item $outExe | Select-Object FullName, Length
