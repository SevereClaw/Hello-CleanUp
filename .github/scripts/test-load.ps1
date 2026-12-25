# Checks the load page on a real (throwaway) Windows: measuring, closing, priority, startup with rollback, and the window.
# Only touches programs and entries it creates itself.
# Windows PowerShell 5.1 only: it runs on .NET Framework, so it can call the classes inside the exe directly.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
New-Item -ItemType Directory -Force $Out | Out-Null

function Check([bool]$ok, [string]$what) {
  if (-not $ok) { throw "ПРОВАЛ: $what" }
  Write-Host "ok  $what"
}
function Wait-For([scriptblock]$condition, [string]$what, [int]$seconds = 60) {
  $until = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $until) {
    $r = & $condition
    if ($r) { Write-Host "ok  $what"; return $r }
    Start-Sleep -Milliseconds 500
  }
  throw "ПРОВАЛ (ждал $seconds с): $what"
}

# A program with a window that keeps two processor cores busy; with "stubborn" it ignores the X button.
$dir = Join-Path $env:LOCALAPPDATA 'HcuBurner'
New-Item -ItemType Directory -Force $dir | Out-Null
$burner = Join-Path $dir 'HcuBurner.exe'
Add-Type -OutputAssembly $burner -OutputType WindowsApplication -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System.Threading; using System.Windows.Forms; using System.Reflection;
[assembly: AssemblyTitle("HCU Burner")]
public static class Burner {
  [System.STAThread] public static void Main(string[] args) {
    for (int i = 0; i < 2; i++) new Thread(() => { while (true) { } }) { IsBackground = true }.Start();
    var form = new Form { Text = "HCU Burner", Width = 300, Height = 200 };
    if (args.Length > 0 && args[0] == "stubborn") form.FormClosing += (s, e) => e.Cancel = true;
    Application.Run(form);
  }
}
'@

[Reflection.Assembly]::LoadFrom($Exe) | Out-Null
$log = [Action[string]] { param($line) Write-Host "    $line" }
$control = New-Object HelloCleanUp.Core.ProcessControl
function Measure-Load([int]$seconds = 6) {
  $m = New-Object HelloCleanUp.Core.LoadMonitor($seconds, ($seconds * 0.6))
  $m.Sample() | Out-Null
  for ($i = 0; $i -lt $seconds; $i++) { Start-Sleep 1; $s = $m.Sample() }
  return $s
}
function Get-Burner($snapshot) { return $snapshot.Groups | Where-Object Image -eq 'HcuBurner.exe' | Select-Object -First 1 }

# The CI runner itself may work at a low priority, and programs inherit it: start from "normal", as on a user's PC.
function Start-Burner([string]$mode = 'normal') {
  $x = Start-Process $burner $mode -PassThru
  Write-Host "    HcuBurner запущен, приоритет от раннера: $($x.PriorityClass)"
  $x.PriorityClass = 'Normal'
  return $x
}

$app = $null
$started = @()
try {
  Write-Host '== измерение'
  $p = Start-Burner; $started += $p
  $s = Measure-Load
  $g = Get-Burner $s
  $expected = 200.0 / [Environment]::ProcessorCount
  Write-Host ("    всего {0:0}%, память {1:0}%, программ {2}; HcuBurner {3:0.0}% (ожидаю около {4:0}%), сеанс {5}" -f $s.Cpu, $s.MemoryPercent, $s.Groups.Count, $g.Cpu, $expected, $g.Session)
  Check ($s.Ready -and $s.Cpu -gt 0 -and $s.Cpu -le 100) 'общая загрузка процессора правдоподобна'
  Check ($s.MemoryPercent -gt 5 -and $s.MemoryPercent -lt 100) 'память правдоподобна'
  Check ($g.Cpu -gt $expected * 0.5 -and $g.Cpu -lt $expected * 1.3) 'нагрузка тестовой программы измерена верно'
  Check ($g.Title -eq 'HCU Burner' -and $g.Path -eq $burner) 'имя и путь прочитаны'
  Check ($g.Memory -gt 1MB -and $g.Memory -lt 500MB) 'память тестовой программы правдоподобна'
  Check (@($s.Groups | Where-Object { $_.Title -like 'Служба: *' }).Count -gt 5) 'службы svchost названы'
  $reasons = [HelloCleanUp.Core.LoadAdvisor]::Reasons($g, $s)
  Check ("$reasons" -match 'Cpu') 'тестовая программа отмечена как нагружающая процессор'

  Write-Host '== что нельзя закрывать'
  foreach ($name in 'System', 'csrss.exe', 'wininit.exe', 'winlogon.exe', 'services.exe', 'lsass.exe', 'svchost.exe', 'dwm.exe', 'explorer.exe', 'MsMpEng.exe') {
    foreach ($x in @($s.Groups | Where-Object Image -eq $name)) {
      $why = [HelloCleanUp.Core.LoadAdvisor]::WhyProtected($x)
      Check ([bool]$why) "$name защищён: $why"
    }
  }
  Check ([HelloCleanUp.Core.LoadAdvisor]::WhyProtected($g) -eq $null) 'обычную программу закрыть можно'

  Write-Host '== приоритет'
  Check ($control.LowerPriority($g, $log) -eq 1) 'приоритет снижен'
  Check ($control.LowerPriority($g, $log) -eq 0) 'уже сниженный второй раз не меняется'
  $p.Refresh(); Check ($p.PriorityClass -eq 'BelowNormal' -and $control.IsLowered($g)) 'Windows видит низкий приоритет'
  Check ($control.RestorePriority($g, $log) -eq 0) 'приоритет возвращён'
  $p.Refresh(); Check ($p.PriorityClass -eq 'Normal' -and -not $control.IsLowered($g)) 'Windows видит обычный приоритет'

  Write-Host '== закрытие'
  Check ($control.RequestClose($g) -eq 1) 'окно попросили закрыться'
  Check ([HelloCleanUp.Core.ProcessControl]::WaitForExit($g.Processes, 8000)) 'программа закрылась сама'
  $p = Start-Burner 'stubborn'; $started += $p
  $g = Get-Burner (Measure-Load 3)
  Check ($control.RequestClose($g) -eq 1) 'упрямое окно попросили закрыться'
  Check (-not [HelloCleanUp.Core.ProcessControl]::WaitForExit($g.Processes, 2000)) 'упрямая программа осталась'
  Check ($control.Kill($g, $log) -eq 0) 'упрямая программа завершена принудительно'
  Check ($p.WaitForExit(5000)) 'процесса больше нет'

  Write-Host '== автозагрузка и откат'
  $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
  $approved = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
  if (-not (Test-Path $run)) { New-Item $run -Force | Out-Null }
  Set-ItemProperty $run 'HcuBurner' "`"$burner`" -silent"
  $lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'HcuBurner.lnk'
  New-Item -ItemType Directory -Force (Split-Path $lnk) | Out-Null
  $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk); $shortcut.TargetPath = $burner; $shortcut.Save()

  $a = New-Object HelloCleanUp.Core.BackupStore
  $before = $a.Count
  $entries = [HelloCleanUp.Core.StartupApps]::FindFor($burner, $a)
  Check ($entries.Count -eq 2 -and -not ($entries | Where-Object { -not $_.Enabled })) 'найдены запись реестра и ярлык, обе включены'
  Check ([HelloCleanUp.Core.StartupApps]::FindFor("$dir\app-1.0\Other.exe", $a).Count -eq 2) 'запускающая программа папкой выше тоже найдена'
  Check ([HelloCleanUp.Core.StartupApps]::FindFor("$env:LOCALAPPDATA\Other\Other.exe", $a).Count -eq 0) 'чужая программа не найдена'
  foreach ($e in $entries) { [HelloCleanUp.Core.StartupApps]::Disable($e, $a, $log) }
  Check ((Get-ItemProperty $approved).HcuBurner[0] -eq 3) 'в реестре стоит отметка «отключено»'
  $entries = [HelloCleanUp.Core.StartupApps]::FindFor($burner, $a)
  Check (-not ($entries | Where-Object { $_.Enabled -or -not $_.DisabledHere })) 'обе записи отключены нами'

  $b = New-Object HelloCleanUp.Core.BackupStore
  $a.RememberOnce('reg|HKLM\SOFTWARE\HcuTest|a', 'absent')
  $b.RememberOnce('reg|HKLM\SOFTWARE\HcuTest|b', 'absent')
  $a.RememberOnce('reg|HKLM\SOFTWARE\HcuTest|c', 'absent')
  $fresh = New-Object HelloCleanUp.Core.BackupStore
  Check ($fresh.Count -eq $before + 5 -and $a.Count -eq $fresh.Count -and $b.Count -eq $fresh.Count) 'две копии программы не затирают бэкап друг друга'

  Check ([HelloCleanUp.Core.Rollback]::RevertAll($b, $log, $null) -eq 0) '«Откатить всё» вернуло автозагрузку'
  Check ((Get-ItemProperty $approved).HcuBurner -eq $null) 'отметка «отключено» убрана'
  Check (-not ([HelloCleanUp.Core.StartupApps]::FindFor($burner, $a) | Where-Object { -not $_.Enabled })) 'обе записи снова включены'

  Write-Host '== /load'
  $p = Start-Burner; $started += $p
  $cliLog = Join-Path $Out 'load.log'
  $cli = Start-Process $Exe "/load:6 /log:$cliLog" -Wait -PassThru
  Get-Content $cliLog -Encoding UTF8 | Write-Host
  Check ($cli.ExitCode -eq 0) '/load завершился без ошибок'
  Check ([bool](Select-String $cliLog -Pattern '! HCU Burner' -Encoding UTF8 -Quiet)) '/load нашёл тестовую программу'

  Write-Host '== окно'
  Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
  $root = [Windows.Automation.AutomationElement]::RootElement
  function Find($parent, [string]$property, $value) {
    if (-not $parent) { return $null }
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::$property, $value)
    return $parent.FindFirst('Descendants', $c)
  }
  function Get-Window {
    $c = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id)
    return $root.FindAll('Children', $c) | Where-Object { $_.Current.Name -eq 'Hello, CleanUp.' } | Select-Object -First 1
  }
  function Save-Screen([string]$name) {
    $v = [Windows.Forms.SystemInformation]::VirtualScreen
    $bmp = New-Object Drawing.Bitmap($v.Width, $v.Height)
    $gr = [Drawing.Graphics]::FromImage($bmp); $gr.CopyFromScreen($v.Location, [Drawing.Point]::Empty, $v.Size)
    $bmp.Save((Join-Path $Out $name)); $gr.Dispose(); $bmp.Dispose()
  }
  # Everything on the page must fit into the window, top to bottom, without covering each other.
  function Check-Layout([string]$when) {
    $win = $w.Current.BoundingRectangle
    $box = @{}
    foreach ($id in 'LoadCpuText', 'LoadMemoryText', 'LoadList', 'LoadAdviceTitle', 'LoadAdviceText', 'LoadCloseButton', 'LoadPriorityButton', 'LoadStartupButton', 'LoadFolderButton', 'BackgroundCheck') {
      $e = Find $w AutomationIdProperty $id
      if (-not $e) { throw "ПРОВАЛ: на странице нет $id" }
      $b = $e.Current.BoundingRectangle; $box[$id] = $b
      Write-Host ("    {0,-20} x {1,5:0}..{2,-5:0} y {3,4:0}..{4,-4:0} {5}" -f $id, ($b.Left - $win.Left), ($b.Right - $win.Left), ($b.Top - $win.Top), ($b.Bottom - $win.Top), $e.Current.Name)
      if ($b.IsEmpty -or $b.Width -lt 5 -or $b.Height -lt 5 -or $b.Left -lt $win.Left -or $b.Right -gt $win.Right -or $b.Top -lt $win.Top -or $b.Bottom -gt $win.Bottom) { throw "ПРОВАЛ: $id не помещается в окно ($when)" }
    }
    $order = 'LoadCpuText', 'LoadList', 'LoadAdviceTitle', 'LoadAdviceText', 'LoadCloseButton', 'BackgroundCheck'
    for ($i = 1; $i -lt $order.Count; $i++) {
      if ($box[$order[$i]].Top -lt $box[$order[$i - 1]].Bottom - 1) { throw "ПРОВАЛ: $($order[$i]) перекрывает $($order[$i - 1]) ($when)" }
    }
    Check ($box['LoadCpuText'].Right -le $box['LoadMemoryText'].Left + 1) "цифры в шапке не перекрываются ($when)"
    Check ($box['LoadList'].Height -ge 120) "список достаточно высокий: $([int]$box['LoadList'].Height) ($when)"
    Check $true "вёрстка в порядке, окно $([int]$win.Width)×$([int]$win.Height) ($when)"
  }
  $select = [Windows.Automation.SelectionItemPattern]::Pattern
  $toggle = [Windows.Automation.TogglePattern]::Pattern

  $app = Start-Process $Exe -PassThru
  $w = Wait-For { Get-Window } 'окно открылось'
  (Find $w AutomationIdProperty 'NavLoad').GetCurrentPattern($select).Select()
  $row = Wait-For { Find (Find $w AutomationIdProperty 'LoadList') NameProperty 'HCU Burner' } 'тестовая программа видна в списке'
  $row.GetCurrentPattern($select).Select()
  Wait-For { (Find $w AutomationIdProperty 'LoadCloseButton').Current.IsEnabled } 'кнопка «Закрыть» доступна' 90 | Out-Null
  Wait-For { (Find $w AutomationIdProperty 'LoadStartupButton').Current.IsEnabled } 'кнопка автозагрузки доступна' | Out-Null
  Wait-For { (Find $w AutomationIdProperty 'NavLoad').Current.Name -like 'Нагрузка · *' } 'в меню видно, что есть нагрузка' | Out-Null
  Save-Screen 'load-page.png'
  Check-Layout 'обычный размер'
  $size = $w.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
  $full = $w.Current.BoundingRectangle
  $size.Resize(100, 100) # Windows stops at the window's minimum size
  Start-Sleep 2
  Save-Screen 'load-page-min.png'
  Check-Layout 'минимальный размер'
  $size.Resize($full.Width, $full.Height)
  (Find $w AutomationIdProperty 'LoadPriorityButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
  Wait-For { $p.Refresh(); $p.PriorityClass -eq 'BelowNormal' } 'кнопка снизила приоритет' | Out-Null
  Wait-For { (Find $w AutomationIdProperty 'LoadPriorityButton').Current.Name -eq 'Вернуть приоритет' } 'кнопка предлагает вернуть приоритет' | Out-Null

  Write-Host '== работа возле часов'
  (Find $w AutomationIdProperty 'BackgroundCheck').GetCurrentPattern($toggle).Toggle()
  $app.Refresh(); $app.CloseMainWindow() | Out-Null
  Wait-For { -not (Get-Window) } 'окно спряталось' | Out-Null
  $app.Refresh(); Check (-not $app.HasExited) 'программа продолжает работать'
  $second = Start-Process $Exe -PassThru; $started += $second
  Check ($second.WaitForExit(20000)) 'второй запуск не открывает вторую копию'
  $w = Wait-For { Get-Window } 'второй запуск вернул окно'
  Save-Screen 'back-from-tray.png'
  (Find $w AutomationIdProperty 'BackgroundCheck').GetCurrentPattern($toggle).Toggle()
  $app.Refresh(); $app.CloseMainWindow() | Out-Null
  Check ($app.WaitForExit(15000)) 'без галочки окно закрывает программу'
  Write-Host 'Всё работает.'
}
catch {
  try { Save-Screen 'failure.png' } catch { }
  throw
}
finally {
  foreach ($x in @($started) + $app) { if ($x -and -not $x.HasExited) { $x.Kill() } }
  Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' 'HcuBurner' -ErrorAction SilentlyContinue
  Remove-Item (Join-Path ([Environment]::GetFolderPath('Startup')) 'HcuBurner.lnk') -ErrorAction SilentlyContinue
}
