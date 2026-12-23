# The README's hero picture (tools/readme-shot, TOOLING.md "The README's pictures"):
# starts the exe with sessions.json, waits for the five tabs to connect and their
# login commands to run, and saves the window as hero.png. Run it in the build machine's
# desktop session (a scheduled task with /it), with this folder at %USERPROFILE%\shot.
$dir = (Join-Path $env:USERPROFILE 'shot')
. (Join-Path $env:USERPROFILE 'repos\shh\ci\infra.ps1')
$fixtureHost = Get-InfraValue 'FIXTURE_HOST'
$sessionsPath = "$dir\sessions.json"
# The test server's host key, trusted up front so no question fills a tab.
$hostKey = (Get-Content (Join-Path $env:USERPROFILE 'repos\shh\tests\sshd\out\host_ed25519.pub') -Raw).Trim() -split ' '
Set-Content "$dir\known_hosts" "[$fixtureHost]:2222 $($hostKey[0]) $($hostKey[1])"
# The sessions name the old build VM's profile in their key paths: the build
# machine's own takes its place (JSON-escaped).
$userHome = $env:USERPROFILE.Replace('\', '\\')
[IO.File]::WriteAllText($sessionsPath, [IO.File]::ReadAllText($sessionsPath).Replace('FIXTURE_HOST', $fixtureHost).Replace('C:\\Users\\test', $userHome))
$env:SSH_SESSIONS = "$dir\sessions.json"; $env:SSH_SETTINGS = "$dir\settings.json"; $env:SSH_WINDOW = "$dir\window.json"
$env:SSH_KNOWN_HOSTS = "$dir\known_hosts"; $env:SSH_RDP_KNOWN_HOSTS = "$dir\rdp_known_hosts"; $env:SSH_RECENT = "$dir\recent.json"
$env:SSH_RECENT_SESSIONS = "$dir\recent-sessions.json"; $env:SSH_FAVOURITES = "$dir\favourites.json"; $env:SSH_CONFIG = "$dir\config"; $env:SSH_KEY_DIR = "$dir\keys"
$env:SSH_AUTH_SOCK = '\\.\pipe\glitchpipe-shot-no-agent'; $env:SSH_INSTANCE_NAME = 'readme-shot'; $env:SSH_CREDENTIAL_PREFIX = 'readme-shot'
$env:SSH_PUTTY_SESSIONS = 'Software\GlitchPipeTests\NoPutty-shot'; $env:SSH_SECURECRT_CONFIG = "$dir\securecrt-none"; $env:SSH_CRASH_DIR = "$dir\crash"
# Pixels, not scaled points: at 150% an unaware script's sizes and capture are scaled by Windows.
Add-Type -Namespace ShotDpi -Name N -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);'
[void][ShotDpi.N]::SetProcessDpiAwarenessContext([IntPtr]-4)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W { [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
 public struct RECT { public int L, T, R, B; } }
"@
$p = Start-Process (Join-Path $env:USERPROFILE 'repos\shh\Ssh.App.exe') -PassThru
for ($i = 0; $i -lt 60 -and $p.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 500; $p.Refresh() }
$h = $p.MainWindowHandle
# 1120 by 700 at 100%: the same layout at any display scale (SetWindowPos takes pixels).
$scale = [W]::GetDpiForWindow($h) / 96.0
[void][W]::SetWindowPos($h, [IntPtr]::Zero, 20, 20, [int](1120 * $scale), [int](700 * $scale), 0x0040)
Start-Sleep -Seconds 32
[void][W]::SetForegroundWindow($h); Start-Sleep -Seconds 1
$r = New-Object W+RECT; [void][W]::GetWindowRect($h, [ref]$r)
$bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
$bmp.Save("$dir\hero.png", [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
"$($r.L),$($r.T),$($r.R),$($r.B)" | Set-Content "$dir\done.txt"
Stop-Process -Id $p.Id -Force