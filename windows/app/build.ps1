$ErrorActionPreference = 'Stop'
$appRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $appRoot 'src\Program.cs'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$dist = Join-Path $appRoot 'dist'

# Remove previous outputs first: a failed compile must not leave stale packages.
$releaseDir = Join-Path $appRoot '..\releases'
$generated = @(
    $dist,
    (Join-Path $appRoot 'build'),
    (Join-Path $appRoot 'XenaTV-Windows-0.1-portable.zip'),
    (Join-Path $releaseDir 'XenaTV-Windows-0.1-portable.zip'),
    (Join-Path $releaseDir 'XenaTV-Windows-0.1-Setup.exe')
)
foreach ($path in $generated) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}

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
    "/reference:$framework\System.Security.dll",
    "/reference:$framework\System.Xml.dll"
)

& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/out:$exe" "/win32manifest:$(Join-Path $appRoot 'app.manifest')" $references $source
if ($LASTEXITCODE -ne 0) { throw "Compilação falhou com código $LASTEXITCODE." }

Copy-Item -LiteralPath (Join-Path $appRoot 'XenaTV.Windows.exe.config') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'Start-XenaTV.cmd') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'README.md') -Destination $dist -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'fixtures') -Destination $dist -Recurse -Force
$distAssets = Join-Path $dist 'assets'
New-Item -ItemType Directory -Path $distAssets -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $appRoot 'assets\xenatv-cosmic-banner.jpg') -Destination $distAssets -Force
Copy-Item -LiteralPath (Join-Path $appRoot 'assets\xenatv-mark.png') -Destination $distAssets -Force

# Fixtures must exist beside the executable because SELFTEST resolves them from BaseDirectory.
# Run regression checks only after the runtime files have been staged.
& $exe --self-test
if ($LASTEXITCODE -ne 0) { throw "SELFTEST falhou com código $LASTEXITCODE; nenhum pacote será distribuído." }

try {
$portableName = 'XenaTV-Windows-0.1-portable.zip'
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$portable = Join-Path $appRoot $portableName
Compress-Archive -Path (Join-Path $dist '*') -DestinationPath $portable -CompressionLevel Optimal -Force
Copy-Item -LiteralPath $portable -Destination (Join-Path $releaseDir $portableName) -Force

$setupSource = Join-Path $appRoot 'installer\Setup.cs'
$setupExe = Join-Path $releaseDir 'XenaTV-Windows-0.1-Setup.exe'
$setupReferences = @(
    "/reference:$framework\System.Windows.Forms.dll",
    "/reference:$framework\System.Core.dll",
    "/reference:$framework\System.IO.Compression.dll"
)
& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/out:$setupExe" "/win32manifest:$(Join-Path $appRoot 'app.manifest')" "/resource:$portable,XenaTVPortable.zip" $setupReferences $setupSource
if ($LASTEXITCODE -ne 0) { throw "Compilação do instalador falhou com código $LASTEXITCODE." }

# Exercise the actual installer in an isolated temporary profile before publishing packages.
$installSmokeRoot = Join-Path $env:TEMP ("XenaTV-Installer-Smoke-" + [guid]::NewGuid().ToString('N'))
try {
    & $setupExe --self-test-install $installSmokeRoot
    if ($LASTEXITCODE -ne 0) { throw "SELFTEST do instalador falhou com código $LASTEXITCODE." }
}
finally {
    if (Test-Path -LiteralPath $installSmokeRoot) {
        Remove-Item -LiteralPath $installSmokeRoot -Recurse -Force
    }
}

Write-Output "Aplicativo compilado: $exe"
Write-Output "Pacote portátil: $(Join-Path $releaseDir $portableName)"
Write-Output "Instalador por usuário: $setupExe"
Write-Output 'O player requer VLC 64-bit instalado no Windows; nenhum runtime foi empacotado.'

$artifacts = @($exe, $portable, $setupExe)
Write-Output 'Tamanhos e hashes SHA-256 dos artefatos recém-gerados:'
foreach ($artifact in $artifacts) {
    $file = Get-Item -LiteralPath $artifact
    $hash = Get-FileHash -LiteralPath $artifact -Algorithm SHA256
    Write-Output ("{0} | {1} bytes | SHA256 {2}" -f $file.Name, $file.Length, $hash.Hash)
}
}
catch {
    # Never leave a failed or partially validated package looking distributable.
    foreach ($path in $generated) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
    throw
}
