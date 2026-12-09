$ErrorActionPreference = 'Stop'
$appRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $appRoot 'src\Program.cs'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$dist = Join-Path $appRoot 'dist'

if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'O compilador C# do .NET Framework 64-bit não foi encontrado. Nenhuma dependência foi instalada.'
}
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw 'Fonte do aplicativo ausente.'
}

New-Item -ItemType Directory -Path $dist -Force | Out-Null
$exe = Join-Path $dist 'XenaTV.Windows.exe'
$references = @(
    "/reference:$framework\System.Windows.Forms.dll",
    "/reference:$framework\System.Drawing.dll",
    "/reference:$framework\System.Core.dll",
    "/reference:$framework\System.Web.Extensions.dll",
    "/reference:$framework\System.Security.dll"
)

& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/out:$exe" "/win32manifest:$(Join-Path $appRoot 'app.manifest')" $references $source
if ($LASTEXITCODE -ne 0) { throw "Compilação falhou com código $LASTEXITCODE." }

Copy-Item -LiteralPath (Join-Path $appRoot 'XenaTV.Windows.exe.config') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'Start-XenaTV.cmd') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'README.md') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'fixtures') -Destination $dist -Recurse -Force

Write-Output "Aplicativo compilado: $exe"
Write-Output 'O player requer VLC 64-bit instalado no Windows; nenhum runtime foi empacotado.'
