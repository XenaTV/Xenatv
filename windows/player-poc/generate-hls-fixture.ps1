param(
  [string]$OutputDirectory = (Join-Path $PSScriptRoot 'fixtures\hls-player-test'),
  [int]$TimeoutSeconds = 25
)
$ErrorActionPreference = 'Stop'
$vlc = 'C:\Program Files\VideoLAN\VLC\vlc.exe'
$source = Join-Path $PSScriptRoot 'fixtures\xenatv-poc.wav'
if (-not (Test-Path -LiteralPath $vlc -PathType Leaf)) { throw "Installed VLC executable not found: $vlc" }
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw 'Generate the synthetic WAV first with node .\generate-fixtures.mjs' }
$pocRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (-not $out.StartsWith($pocRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'OutputDirectory must remain inside the isolated player-poc folder' }
if (Test-Path -LiteralPath $out) { throw "Refusing to overwrite existing HLS output directory: $out" }
[void](New-Item -ItemType Directory -Path $out)
$invalidPlaylist = Join-Path $out 'invalid-missing-segment.m3u8'
[IO.File]::WriteAllText($invalidPlaylist, "#EXTM3U`n#EXT-X-VERSION:3`n#EXT-X-TARGETDURATION:1`n#EXT-X-MEDIA-SEQUENCE:1`n#EXTINF:1.0,`nmissing-segment-00000001.ts`n#EXT-X-ENDLIST`n", [Text.UTF8Encoding]::new($false))

$stdout = Join-Path $out 'vlc-stdout.log'
$stderr = Join-Path $out 'vlc-stderr.log'
$vlcLog = Join-Path $out 'vlc-hls-generator.log'
$sout = '#transcode{vcodec=none,acodec=mpga,ab=128,channels=2,samplerate=44100}:std{access=livehttp{seglen=1,delsegs=false,numsegs=0,splitanywhere=true,ratecontrol=true,index=fixture.m3u8,index-url=segment-########.ts},mux=ts,dst=segment-########.ts}'
$arguments = @('--no-one-instance', '--intf=dummy', '--aout=dummy', '--vout=dummy', '--no-video', '--play-and-exit', '--file-logging', '--verbose=2', "--logfile=$vlcLog", $source, "--sout=$sout")
$process = Start-Process -FilePath $vlc -ArgumentList $arguments -WorkingDirectory $out -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
try {
  if (-not $process.WaitForExit($TimeoutSeconds * 1000)) { Stop-Process -Id $process.Id -Force; throw "VLC HLS fixture generation exceeded ${TimeoutSeconds}s" }
  $process.Refresh()
} finally {
  if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force; Wait-Process -Id $process.Id -ErrorAction SilentlyContinue }
}

$playlist = Join-Path $out 'fixture.m3u8'
if ($process.ExitCode -ne 0) { throw "VLC exited with code $($process.ExitCode). Inspect the new logs in $out" }
if (-not (Test-Path -LiteralPath $playlist -PathType Leaf)) { throw "VLC did not create an HLS playlist. Inspect the new logs in $out" }
$lines = Get-Content -LiteralPath $playlist
$segments = @($lines | Where-Object { $_ -and -not $_.StartsWith('#') })
if ($segments.Count -lt 1) { throw "HLS playlist contains no segments. Inspect $playlist and the VLC logs" }
$missing = @($segments | Where-Object { -not (Test-Path -LiteralPath (Join-Path $out $_) -PathType Leaf) })
if ($missing.Count -gt 0) { throw "HLS playlist references missing segment(s): $($missing -join ', ')" }
$segmentInfo = foreach ($name in $segments) {
  $file = Join-Path $out $name
  $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
  [pscustomobject]@{ Segment=$name; Bytes=(Get-Item -LiteralPath $file).Length; SHA256=$hash }
}
[pscustomobject]@{ Result='HLS_FIXTURE_GENERATED'; VLCVersion=(Get-Item -LiteralPath $vlc).VersionInfo.FileVersion; Source=$source; Playlist=$playlist; SegmentCount=$segments.Count; ExitCode=$process.ExitCode; Logs=@($stdout,$stderr,$vlcLog); Segments=$segmentInfo }
