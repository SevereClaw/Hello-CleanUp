# Window smoke test for CI: starts HelloCleanUp.exe without arguments, fails if it exits or shows a message box,
# then screenshots every page. Runs in Windows PowerShell 5.1 (UI Automation and System.Drawing are there).
# Keep this file UTF-8 *with BOM*: without it Windows PowerShell reads it as ANSI and the Russian text breaks the parser.
param(
  [Parameter(Mandatory = $true)] [string]$Exe,
  [Parameter(Mandatory = $true)] [string]$Shots
)
$ErrorActionPreference = 'Stop'

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

public sealed class WinInfo { public IntPtr Handle; public string Class; public string Title; public int Width; public int Height; }

public static class Win
{
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);

    public static List<WinInfo> Visible(int pid)
    {
        var list = new List<WinInfo>();
        EnumWindows((h, l) =>
        {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p != pid || !IsWindowVisible(h)) return true;
            var c = new StringBuilder(256); GetClassName(h, c, 256);
            var t = new StringBuilder(512); GetWindowText(h, t, 512);
            RECT r; GetWindowRect(h, out r);
            list.Add(new WinInfo { Handle = h, Class = c.ToString(), Title = t.ToString(), Width = r.Right - r.Left, Height = r.Bottom - r.Top });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Moves the window into the top-left corner, shrunk to fit the runner's small screen.</summary>
    public static void Fit(IntPtr h)
    {
        RECT r; GetWindowRect(h, out r);
        int w = Math.Min(r.Right - r.Left, GetSystemMetrics(0)), hgt = Math.Min(r.Bottom - r.Top, GetSystemMetrics(1));
        SetWindowPos(h, IntPtr.Zero, 0, 0, w, hgt, 0x0004 /* SWP_NOZORDER */);
    }

    public static void Shot(IntPtr h, string path)
    {
        SetForegroundWindow(h);
        System.Threading.Thread.Sleep(400);
        RECT r; GetWindowRect(h, out r);
        using (var bmp = new Bitmap(r.Right - r.Left, r.Bottom - r.Top))
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
            bmp.Save(path, ImageFormat.Png);
        }
    }
}
'@
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$exePath = (Resolve-Path $Exe).Path
$shotDir = (New-Item -ItemType Directory -Force $Shots).FullName
$p = Start-Process -FilePath $exePath -PassThru
function Assert-NoDialog {
  if ($p.HasExited) { throw "окно программы закрылось само, код $($p.ExitCode)" }
  $box = [Win]::Visible($p.Id) | Where-Object { $_.Class -eq '#32770' } | Select-Object -First 1
  if ($box) {
    [Win]::Shot($box.Handle, (Join-Path $shotDir 'error.png'))
    throw "программа показала окно с сообщением «$($box.Title)», снимок в артефакте screenshots"
  }
}
try {
  $main = $null
  for ($i = 0; $i -lt 60 -and -not $main; $i++) {
    Start-Sleep -Seconds 1
    Assert-NoDialog
    $main = [Win]::Visible($p.Id) | Where-Object { $_.Width -ge 800 } | Select-Object -First 1
  }
  if (-not $main) { throw 'главное окно не появилось за минуту' }
  Write-Host "Окно: $($main.Title), $($main.Width)×$($main.Height)"

  # The first scan reads apps through PowerShell; give it time and watch for error boxes meanwhile.
  for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Seconds 1; Assert-NoDialog }
  [Win]::Fit($main.Handle)

  $root = [System.Windows.Automation.AutomationElement]::FromHandle($main.Handle)
  foreach ($page in 'NavClean', 'NavTweaks', 'NavApps', 'NavLoad', 'NavLog') {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $page)
    $nav = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $nav) { throw "в окне нет кнопки $page" }
    $nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 800
    Assert-NoDialog
    [Win]::Shot($main.Handle, (Join-Path $shotDir "$page.png"))
  }
  Write-Host 'Окно открывается, все страницы на месте.'
} finally {
  if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
}
