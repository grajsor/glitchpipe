# The README's first picture (TOOLING.md "The README's pictures"): starts the
# exe with three arranged tabs on the scene of scene.sh, and saves its window
# as hero.png beside this file. Run it in the build machine's desktop session
# (an Interactive scheduled task), from a new folder of its own.
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$repo = Join-Path $env:USERPROFILE 'repos\shh'
. "$repo\ci\infra.ps1"
$port = 22022
Remove-Item "$dir\hero.png", "$dir\done.txt" -ErrorAction SilentlyContinue

# What the app reads, all in this folder: nothing of the user's is touched.
$tabs = @(
    @{ name = 'build-runner'; folder = 'ci'; colour = 'amber'; run = 'code.sh' }
    @{ name = 'atlas'; folder = 'home'; colour = 'blue'; run = 'top.sh' }
    @{ name = 'web-01'; folder = 'prod'; colour = 'red'; run = 'graph.sh' })
function Save-Json([string]$Name, $Value) { [IO.File]::WriteAllText("$dir\$Name", (ConvertTo-Json $Value -Depth 9)) }
Save-Json 'sessions.json' @{
    version = 5; folders = @('prod', 'ci', 'home')
    sessions = @($tabs | ForEach-Object {
            @{ name = $_.name; folder = $_.folder; colour = $_.colour; host = "$($_.name).localhost"; port = $port; user = 'sshtest'
                auth = 'key'; keyPath = "$repo\tests\sshd\out\client_ed25519"; terminal = 'xterm-256color'
                loginCommands = "clear; /home/sshtest/shot/$($_.run)" } })
}
$window = @{
    tabs = @($tabs | ForEach-Object { @{ session = $_.name } }); keyboard = 1
    layout = @{ split = 'columns'; sizes = @(0.40, 0.60); children = @(
            @{ tabs = @(0); front = 0 }
            @{ split = 'rows'; sizes = @(0.63, 0.37); children = @(@{ tabs = @(1); front = 1 }, @{ tabs = @(2); front = 2 }) }) }
}
Save-Json 'tabs.json' (@{ version = 3; windows = @($window); active = 0 } + $window)
Save-Json 'settings.json' @{ terminalFontSize = 10; reopenTabs = $true; checkForUpdates = $false }
# In points: the same layout at any display scale.
Save-Json 'window.json' @{ Left = 20; Top = 20; Width = 1240; Height = 780; Maximized = $false; ImportOffered = $true }
# The test server's host key, trusted up front so no question fills a tab.
$hostKey = (Get-Content "$repo\tests\sshd\out\host_ed25519.pub" -Raw).Trim() -split ' '
[IO.File]::WriteAllText("$dir\known_hosts", -join ($tabs | ForEach-Object { "[$($_.name).localhost]:$port $($hostKey[0]) $($hostKey[1])`n" }))

$files = @{ SESSIONS = 'sessions.json'; SETTINGS = 'settings.json'; WINDOW = 'window.json'; KNOWN_HOSTS = 'known_hosts'; RDP_KNOWN_HOSTS = 'rdp_known_hosts'
    RECENT = 'recent.json'; RECENT_SESSIONS = 'recent-sessions.json'; FAVOURITES = 'favourites.json'; CONFIG = 'config'; KEY_DIR = 'keys'
    SECURECRT_CONFIG = 'securecrt-none'; CRASH_DIR = 'crash' }
foreach ($name in $files.Keys) { Set-Item "env:SSH_$name" "$dir\$($files[$name])" }
$env:SSH_AUTH_SOCK = '\\.\pipe\glitchpipe-shot-no-agent'; $env:SSH_INSTANCE_NAME = 'readme-shot'; $env:SSH_CREDENTIAL_PREFIX = 'readme-shot'
$env:SSH_PUTTY_SESSIONS = 'Software\GlitchPipeTests\NoPutty-shot'; $env:SSH_LINK_REGISTRY = 'Software\GlitchPipeTests\NoLinks-shot'
$env:SSH_UPDATE_VERSION = '261225.2' # any release: a build without one shows its age beside the menu

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Net; using System.Net.Sockets; using System.Runtime.InteropServices; using System.Threading.Tasks;
public static class Shot
{
    public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);

    // The tabs' made-up names (*.localhost) lead to this PC; what comes in goes on to the test server.
    public static void Relay(int port, string host)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Task.Run(async () =>
        {
            while (true)
            {
                TcpClient near = await listener.AcceptTcpClientAsync();
                Task one = Task.Run(async () =>
                {
                    using (near)
                    using (var far = new TcpClient())
                    {
                        await far.ConnectAsync(host, 2222);
                        await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream()), far.GetStream().CopyToAsync(near.GetStream()));
                    }
                });
            }
        });
    }
}
"@
# Pixels, not scaled points: Windows scales an unaware script's sizes and capture.
[void][Shot]::SetProcessDpiAwarenessContext([IntPtr]-4)
[Shot]::Relay($port, (Get-InfraValue 'FIXTURE_HOST'))

$app = Start-Process "$repo\GlitchPipe.exe" -PassThru
try {
    for ($i = 0; $i -lt 60 -and $app.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 500; $app.Refresh() }
    Start-Sleep -Seconds 24 # btop's graphs fill
    [void][Shot]::SetForegroundWindow($app.MainWindowHandle)
    Start-Sleep -Seconds 1
    $at = New-Object Shot+Rect
    [void][Shot]::DwmGetWindowAttribute($app.MainWindowHandle, 9, [ref]$at, 16) # the frame that is seen, without its shadow
    $picture = New-Object System.Drawing.Bitmap ($at.Right - $at.Left), ($at.Bottom - $at.Top)
    [System.Drawing.Graphics]::FromImage($picture).CopyFromScreen($at.Left, $at.Top, 0, 0, $picture.Size)
    $picture.Save("$dir\hero.png", [System.Drawing.Imaging.ImageFormat]::Png)
}
finally {
    Stop-Process -Id $app.Id -Force
    Set-Content "$dir\done.txt" "$($at.Left),$($at.Top),$($at.Right),$($at.Bottom)"
}
