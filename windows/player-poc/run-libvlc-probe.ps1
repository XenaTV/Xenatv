param(
  [string]$BaseUrl = 'http://127.0.0.1:4178',
  [int]$TimeoutSeconds = 8,
  [switch]$UseHttp,
  [string]$MediaPath,
  [string]$LogPath,
  [switch]$WaitForEnd
)
$ErrorActionPreference = 'Stop'
$vlcDir = 'C:\Program Files\VideoLAN\VLC'
$dll = Join-Path $vlcDir 'libvlc.dll'
if (-not (Test-Path -LiteralPath $dll)) { throw "LibVLC not found at expected installed path: $dll" }
if ([string]::IsNullOrWhiteSpace($MediaPath)) { $MediaPath = Join-Path $PSScriptRoot 'fixtures\xenatv-poc.wav' }
if (-not (Test-Path -LiteralPath $MediaPath -PathType Leaf)) { throw "Media file not found: $MediaPath" }
$mediaPathFull = (Resolve-Path -LiteralPath $MediaPath).Path
$logPathFull = $null
if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
  $pocRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
  $logPathFull = [IO.Path]::GetFullPath($LogPath)
  if (-not $logPathFull.StartsWith($pocRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'LogPath must remain under the isolated player-poc folder' }
  if (Test-Path -LiteralPath $logPathFull) { throw "Refusing to overwrite existing log: $logPathFull" }
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class XenaVlcProbe {
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetDllDirectory(string path);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr libvlc_new(int argc, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] argv);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] public static extern IntPtr libvlc_media_new_location(IntPtr instance, string location);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] public static extern IntPtr libvlc_media_new_path(IntPtr instance, string path);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] public static extern void libvlc_media_add_option(IntPtr media, string option);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr libvlc_media_player_new_from_media(IntPtr media);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int libvlc_media_player_play(IntPtr player);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int libvlc_media_player_get_state(IntPtr player);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void libvlc_media_player_stop(IntPtr player);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void libvlc_media_player_release(IntPtr player);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void libvlc_media_release(IntPtr media);
  [DllImport("C:\\Program Files\\VideoLAN\\VLC\\libvlc.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void libvlc_release(IntPtr instance);
}
'@

[void][XenaVlcProbe]::SetDllDirectory($vlcDir)
$env:VLC_PLUGIN_PATH = Join-Path $vlcDir 'plugins'
$base = $BaseUrl.TrimEnd('/')
$mediaUrl = "$base/probe/media?username=fixture-only&password=not-a-secret"
$agent = 'XenaTV-PoC-LibVLC/1.0'
$referer = "$base/local-player-test"
$instance = [IntPtr]::Zero; $media = [IntPtr]::Zero; $player = [IntPtr]::Zero
$sawPlaying = $false; $sawEnded = $false; $sawError = $false; $states = [System.Collections.Generic.List[int]]::new()
try {
  $vlcArgs = [System.Collections.Generic.List[string]]::new()
  foreach ($arg in @('--intf=dummy', '--aout=dummy', '--vout=dummy', '--quiet')) { $vlcArgs.Add($arg) }
  if ($logPathFull) { $vlcArgs.Add('--file-logging'); $vlcArgs.Add("--logfile=$logPathFull"); $vlcArgs.Add('--verbose=2') }
  $instance = [XenaVlcProbe]::libvlc_new($vlcArgs.Count, $vlcArgs.ToArray())
  if ($instance -eq [IntPtr]::Zero) { throw 'libvlc_new returned null' }
  if ($UseHttp) { $media = [XenaVlcProbe]::libvlc_media_new_location($instance, $mediaUrl) }
  else { $media = [XenaVlcProbe]::libvlc_media_new_path($instance, $mediaPathFull) }
  if ($media -eq [IntPtr]::Zero) { throw 'LibVLC failed to create a media object for the selected fixture' }
  if ($UseHttp) {
    [XenaVlcProbe]::libvlc_media_add_option($media, ":http-user-agent=$agent")
    [XenaVlcProbe]::libvlc_media_add_option($media, ":http-referrer=$referer")
  }
  $player = [XenaVlcProbe]::libvlc_media_player_new_from_media($media)
  if ($player -eq [IntPtr]::Zero) { throw 'libvlc_media_player_new_from_media returned null' }
  [XenaVlcProbe]::libvlc_media_release($media); $media = [IntPtr]::Zero
  $startedAt = [DateTime]::UtcNow
  $playResult = [XenaVlcProbe]::libvlc_media_player_play($player)
  if ($playResult -ne 0) { throw "libvlc_media_player_play returned $playResult" }
  do {
    $state = [XenaVlcProbe]::libvlc_media_player_get_state($player)
    if (-not $states.Contains($state)) { $states.Add($state) }
    if ($state -eq 3) { $sawPlaying = $true; if (-not $WaitForEnd) { break } }
    if ($state -eq 6) { $sawEnded = $true; break }
    if ($state -eq 7) { $sawError = $true; break }
    Start-Sleep -Milliseconds 100
  } while (([DateTime]::UtcNow - $startedAt).TotalSeconds -lt $TimeoutSeconds)
  $elapsedMs = [math]::Round(([DateTime]::UtcNow - $startedAt).TotalMilliseconds)
  $request = $null; $headersOk = $false
  if ($UseHttp) {
    $observations = @(Invoke-RestMethod -Uri "$base/probe/requests" -TimeoutSec 3)
    $request = $observations | Where-Object { $_.path -eq '/probe/media' -and $_.userAgent -eq $agent } | Select-Object -First 1
    $headersOk = $null -ne $request -and $request.accepted -and $request.hasReferer -and $request.referer -eq $referer
  }
  $outcome = if ($sawError) {'ERROR_STATE'} elseif ($sawPlaying -and $sawEnded) {'PLAYED_TO_END'} elseif ($sawPlaying) {'PLAYING'} elseif ($sawEnded) {'ENDED_WITHOUT_PLAYBACK'} else {'NO_PLAYING_STATE'}
  [pscustomobject]@{ Test='Installed LibVLC native C API / synthetic media'; Media=$mediaPathFull; Transport=if ($UseHttp) {'HTTP loopback'} else {'local file'}; Outcome=$outcome; SawPlayingState=$sawPlaying; SawEndState=$sawEnded; States=($states -join ','); ElapsedMs=$elapsedMs; SyntheticHeadersObserved=if ($UseHttp) {if ($headersOk) {'PASS'} else {'FAIL'}} else {'NOT TESTED'}; UserAgent=if ($request) {$request.userAgent} else {$null}; Referer=if ($request) {$request.referer} else {$null}; LogPath=$logPathFull; CredentialsUsed=$false }
} finally {
  if ($player -ne [IntPtr]::Zero) { [XenaVlcProbe]::libvlc_media_player_stop($player); [XenaVlcProbe]::libvlc_media_player_release($player) }
  if ($media -ne [IntPtr]::Zero) { [XenaVlcProbe]::libvlc_media_release($media) }
  if ($instance -ne [IntPtr]::Zero) { [XenaVlcProbe]::libvlc_release($instance) }
}
