using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using HelloCleanUp.Core;
using Forms = System.Windows.Forms;

namespace HelloCleanUp
{
    /// <summary>The "Нагрузка" page: watches what loads the PC, warns about it and helps to deal with it.</summary>
    public partial class MainWindow
    {
        private const int SampleEveryMs = 3000, MaxRows = 15, CloseTimeoutMs = 8000;

        /// <summary>The same program is not reported again sooner than this, even if its load comes and goes.</summary>
        private static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(30);

        private readonly LoadMonitor _monitor = new LoadMonitor(30, 24);
        private readonly ProcessControl _control = new ProcessControl();
        private readonly ObservableCollection<LoadRow> _loadRows = new ObservableCollection<LoadRow>();
        private readonly Dictionary<string, DateTime> _reported = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private LoadSnapshot _load;
        private Forms.NotifyIcon _tray;
        private string _noticeKey;
        private bool _exiting, _closed, _trayExplained;

        /// <summary>What starts the selected program at sign-in; null while it is being looked up.</summary>
        private IList<StartupEntry> _startup;
        private string _startupKey;

        private LoadRow SelectedLoad { get { return LoadList.SelectedItem as LoadRow; } }

        private void InitLoadPage()
        {
            LoadList.ItemsSource = _loadRows;
            UpdateLoadActions(true);
            CreateTrayIcon();
            Closing += OnWindowClosing;
            Closed += (s, e) =>
            {
                _closed = true;
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            };
            Application.Current.SessionEnding += (s, e) => _exiting = true;
        }

        // ================================================================== watching

        private async void WatchLoadAsync()
        {
            bool failed = false;
            while (!_closed)
            {
                try
                {
                    var snapshot = await Task.Run(() => _monitor.Sample());
                    if (_closed) return;
                    failed = false;
                    if (snapshot.Ready)
                    {
                        _load = snapshot;
                        ShowLoad();
                        WarnAboutLoad();
                    }
                }
                catch (Exception ex)
                {
                    if (!failed) Log("Нагрузка: не удалось измерить (" + ex.Message + ")");
                    failed = true;
                    LoadEmptyText.Text = "Не удалось измерить нагрузку: " + ex.Message;
                }
                await Task.Delay(SampleEveryMs);
            }
        }

        private void ShowLoad()
        {
            var s = _load;
            LoadCpuText.Text = s.Cpu.ToString("0") + "%";
            LoadMemoryText.Text = s.MemoryPercent.ToString("0") + "%";
            LoadMemoryLabel.Text = "память, всего " + FileWiper.Pretty(s.MemoryTotal);

            var selectedKey = SelectedLoad == null ? null : SelectedLoad.Key;
            var ranked = s.Groups.OrderByDescending(LoadAdvisor.Score).ToList();
            var show = ranked.Take(MaxRows).ToList();
            var selected = selectedKey == null ? null : ranked.FirstOrDefault(g => SameKey(g.Key, selectedKey));
            if (selected != null && !show.Contains(selected)) show.Add(selected);

            for (int i = _loadRows.Count - 1; i >= 0; i--)
                if (!show.Any(g => SameKey(g.Key, _loadRows[i].Key))) _loadRows.RemoveAt(i);

            // Rows don't change places under the mouse.
            bool keepOrder = LoadList.IsMouseOver;
            for (int i = 0; i < show.Count; i++)
            {
                var g = show[i];
                int at = IndexOfRow(g.Key);
                if (at < 0)
                {
                    var row = new LoadRow(g, s, _control.IsLowered(g));
                    if (keepOrder) _loadRows.Add(row); else _loadRows.Insert(i, row);
                    continue;
                }
                _loadRows[at].Update(g, s, _control.IsLowered(g));
                if (!keepOrder && at != i) _loadRows.Move(at, i);
            }

            LoadEmptyText.Visibility = _loadRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            int heavy = s.Groups.Count(g => LoadAdvisor.Reasons(g, s) != LoadReason.None);
            NavLoad.Content = heavy == 0 ? "Нагрузка" : "Нагрузка · " + heavy;
            ShowAdvice();
            UpdateLoadActions(!_busy);
        }

        private static bool SameKey(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        private int IndexOfRow(string key)
        {
            for (int i = 0; i < _loadRows.Count; i++)
                if (SameKey(_loadRows[i].Key, key)) return i;
            return -1;
        }

        // ================================================================== warning

        /// <summary>Tells about the heaviest program that was not reported yet, one at a time.</summary>
        private void WarnAboutLoad()
        {
            var s = _load;
            var front = ProcessControl.ForegroundPid();
            bool watchingPage = IsActive && IsVisible && NavLoad.IsChecked == true;
            if (watchingPage) return; // it is all on the screen already

            using (var self = Process.GetCurrentProcess())
            {
                foreach (var g in s.Groups.OrderByDescending(LoadAdvisor.Score))
                {
                    var reasons = LoadAdvisor.Reasons(g, s);
                    if (reasons == LoadReason.None || g.Processes.Any(p => p.Pid == self.Id)) continue;
                    // The program in front (a game, a video editor) is loaded because the user is busy with it.
                    if (front != 0 && g.Processes.Any(p => p.Pid == front)) continue;
                    DateTime last;
                    if (_reported.TryGetValue(g.Key, out last) && DateTime.UtcNow - last < QuietPeriod) continue;

                    _reported[g.Key] = DateTime.UtcNow;
                    Log("Нагрузка: " + g.Title + " " + LoadAdvisor.Describe(reasons) + " (" + LoadAdvisor.Numbers(g) + ")");
                    Notify(g.Title + " " + LoadAdvisor.Describe(reasons),
                        "В среднем за полминуты: " + LoadAdvisor.Numbers(g) + ". Нажми, чтобы посмотреть, что можно сделать.", g.Key);
                    return;
                }
            }
        }

        private void Notify(string title, string text, string key)
        {
            if (_tray == null) return;
            _noticeKey = key;
            // Windows allows 63 characters in the title and 255 in the text.
            _tray.ShowBalloonTip(10000, Cut(title, 63), Cut(text, 255), key == null ? Forms.ToolTipIcon.None : Forms.ToolTipIcon.Warning);
        }

        private static string Cut(string text, int max) { return text.Length <= max ? text : text.Substring(0, max - 1) + "…"; }

        // ================================================================== icon next to the clock

        private void CreateTrayIcon()
        {
            try
            {
                System.Drawing.Icon icon;
                using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream)
                    icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("Открыть", null, (s, e) => ShowFromTray());
                menu.Items.Add("Нагрузка", null, (s, e) => ShowLoadPage(null));
                menu.Items.Add(new Forms.ToolStripSeparator());
                menu.Items.Add("Выход", null, (s, e) => { _exiting = true; Close(); });
                _tray = new Forms.NotifyIcon { Icon = icon, Text = "Hello, CleanUp.", ContextMenuStrip = menu, Visible = true };
                _tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowFromTray(); };
                _tray.BalloonTipClicked += (s, e) => { if (_noticeKey == null) ShowFromTray(); else ShowLoadPage(_noticeKey); };
            }
            catch (Exception ex)
            {
                // No taskbar (e.g. a replaced shell): the page itself still works.
                _tray = null;
                BackgroundCheck.IsEnabled = false;
                Log("Значок возле часов не создан: " + ex.Message);
            }
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (_exiting || _tray == null || BackgroundCheck.IsChecked != true) return;
            e.Cancel = true;
            Hide();
            if (_trayExplained) return;
            _trayExplained = true;
            Notify("Hello, CleanUp. следит за нагрузкой", "Окно закрыто, но программа работает. Выйти: правой кнопкой по значку возле часов → «Выход».", null);
        }

        /// <summary>From now on closing the window ends the program, and a new copy may start.</summary>
        private void ExitForReal()
        {
            _exiting = true;
            App.ForgetRunningCopy();
        }

        public void ShowFromTray()
        {
            if (_closed) return;
            Show();
            if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
            Activate();
        }

        private void ShowLoadPage(string key)
        {
            if (_closed) return;
            ShowFromTray();
            NavLoad.IsChecked = true;
            int at = key == null ? -1 : IndexOfRow(key);
            if (at < 0) return;
            LoadList.SelectedIndex = at;
            LoadList.ScrollIntoView(_loadRows[at]);
        }

        // ================================================================== selected program

        private void OnLoadSelected(object sender, RoutedEventArgs e)
        {
            ShowAdvice();
            UpdateLoadActions(!_busy);
            var row = SelectedLoad;
            if (row == null || !SameKey(row.Key, _startupKey)) RefreshStartup();
        }

        private void ShowAdvice()
        {
            var row = SelectedLoad;
            if (row == null)
            {
                LoadAdviceTitle.Text = "Программа не выбрана";
                LoadAdviceText.Text = "Выбери программу в списке — здесь появится совет.";
                return;
            }
            var advice = LoadAdvisor.Advice(row.Group, row.Reasons);
            if (_startup != null && LoadAdvisor.WhyProtected(row.Group) == null)
            {
                if (_startup.Any(x => x.Enabled)) advice += " Запускается вместе с Windows: если это не нужно, убери её из автозагрузки.";
                else if (_startup.Any(x => x.DisabledHere)) advice += " Из автозагрузки убрана.";
            }
            LoadAdviceTitle.Text = row.Title;
            LoadAdviceText.Text = advice;
        }

        /// <summary>Looks up in the background what starts the selected program. May be called from any thread.</summary>
        private void RefreshStartup()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshStartup));
                return;
            }
            FindStartupAsync();
        }

        private async void FindStartupAsync()
        {
            var row = SelectedLoad;
            var key = row == null ? null : row.Key;
            _startupKey = key;
            _startup = null;
            if (row == null) return;
            var path = row.Group.Path;
            IList<StartupEntry> found;
            try { found = await Task.Run(() => StartupApps.FindFor(path, _backup)); }
            catch (Exception ex)
            {
                Log("Автозагрузка: " + ex.Message);
                found = new List<StartupEntry>();
            }
            if (!SameKey(_startupKey, key)) return; // another program was selected meanwhile
            _startup = found;
            ShowAdvice();
            UpdateLoadActions(!_busy);
        }

        private void UpdateLoadActions(bool on)
        {
            var row = SelectedLoad;
            bool mine = on && row != null && LoadAdvisor.WhyProtected(row.Group) == null;
            LoadCloseButton.IsEnabled = mine;
            LoadPriorityButton.IsEnabled = mine;
            LoadPriorityButton.Content = row != null && _control.IsLowered(row.Group) ? "Вернуть приоритет" : "Снизить приоритет";
            bool canDisable = _startup != null && _startup.Any(x => x.Enabled);
            bool canRestore = !canDisable && _startup != null && _startup.Any(x => x.DisabledHere);
            LoadStartupButton.IsEnabled = mine && (canDisable || canRestore);
            LoadStartupButton.Content = canRestore ? "Вернуть в автозагрузку" : "Убрать из автозагрузки";
            LoadFolderButton.IsEnabled = row != null && row.Group.Path != null;
        }

        // ================================================================== actions

        private bool Ask(string text, MessageBoxImage image)
        {
            return MessageBox.Show(this, text, "Hello, CleanUp.", MessageBoxButton.YesNo, image) == MessageBoxResult.Yes;
        }

        /// <summary>The program as it is now: it may have started more processes since the question was asked.</summary>
        private LoadGroup Latest(LoadGroup g)
        {
            var now = _load == null ? null : _load.Groups.FirstOrDefault(x => SameKey(x.Key, g.Key));
            return now ?? g;
        }

        private async void OnLoadClose(object sender, RoutedEventArgs e)
        {
            var row = SelectedLoad;
            if (row == null || _busy) return;
            var g = row.Group;
            if (!Ask("Закрыть «" + g.Title + "» (" + g.Image + ")?\n\nПрограмма закроется обычным способом и сможет спросить о несохранённых файлах.", MessageBoxImage.Question))
                return;

            int windows = 0;
            bool closed = false, asked = false;
            await RunBusy("Закрываю " + g.Title + "…", () =>
            {
                Log("— Закрываю " + g.Title + " —");
                windows = _control.RequestClose(g);
                asked = true;
                closed = windows > 0 && ProcessControl.WaitForExit(g.Processes, CloseTimeoutMs);
            });
            if (!asked) return; // failed: RunBusy already said why
            if (closed)
            {
                Log("  закрылась сама");
                StatusText.Text = g.Title + ": закрыто.";
                return;
            }

            var why = windows == 0
                ? "У «" + g.Title + "» нет окна, которое можно закрыть."
                : "«" + g.Title + "» ещё работает. Возможно, программа спрашивает о сохранении или спряталась возле часов.";
            if (!Ask(why + "\n\nЗавершить принудительно? Всё несохранённое в ней пропадёт.", MessageBoxImage.Warning))
            {
                StatusText.Text = g.Title + ": принудительно не завершаю.";
                return;
            }
            g = Latest(g);
            await RunBusy("Завершаю " + g.Title + "…", () =>
            {
                var errors = _control.Kill(g, Log);
                Status(errors == 0 ? g.Title + ": завершено." : g.Title + ": завершить не удалось. Подробности в журнале.");
            });
        }

        private async void OnLoadPriority(object sender, RoutedEventArgs e)
        {
            var row = SelectedLoad;
            if (row == null || _busy) return;
            var g = row.Group;
            bool restore = _control.IsLowered(g);
            await RunBusy(restore ? "Возвращаю приоритет…" : "Снижаю приоритет…", () =>
            {
                if (restore)
                {
                    Log("— Возврат приоритета —");
                    var errors = _control.RestorePriority(g, Log);
                    Status(errors == 0 ? g.Title + ": приоритет возвращён." : "Не удалось вернуть приоритет. Подробности в журнале.");
                    return;
                }
                Log("— Снижение приоритета —");
                var changed = _control.LowerPriority(g, Log);
                Status(changed > 0
                    ? g.Title + ": приоритет снижен, пока программа не перезапустится."
                    : g.Title + ": приоритет уже низкий, или Windows не даёт его менять.");
            });
            if (_load != null) ShowLoad();
        }

        private async void OnLoadStartup(object sender, RoutedEventArgs e)
        {
            var row = SelectedLoad;
            var startup = _startup;
            if (row == null || startup == null || _busy) return;

            var disable = startup.Where(x => x.Enabled).ToList();
            if (disable.Count == 0)
            {
                var restore = startup.Where(x => x.DisabledHere).ToList();
                await RunBusy("Возвращаю в автозагрузку…", () =>
                {
                    Log("— Возврат в автозагрузку —");
                    foreach (var x in restore) StartupApps.Restore(x, _backup, Log);
                    Status(row.Title + ": снова запускается вместе с Windows.");
                });
                RefreshStartup();
                return;
            }

            var preview = new StringBuilder();
            foreach (var x in disable)
            {
                if (preview.Length > 0) preview.AppendLine();
                preview.AppendLine(x.Name + ": включено → отключено");
                preview.AppendLine("    запускает: " + x.Command);
                preview.AppendLine("    реестр " + x.ApprovedPath);
            }
            var dialog = new PreviewDialog(this, "Убрать из автозагрузки",
                "«" + row.Title + "» перестанет запускаться вместе с Windows, но открыть её по-прежнему можно. " +
                "Исходное значение сохранится в бэкап: вернуть можно этой же кнопкой, кнопкой «Откатить всё» или в Диспетчере задач.",
                preview.ToString().TrimEnd(), "Убрать");
            if (dialog.ShowDialog() != true)
            {
                StatusText.Text = "Отменено, ничего не изменено.";
                return;
            }
            await RunBusy("Убираю из автозагрузки…", () =>
            {
                Log("— Автозагрузка —");
                foreach (var x in disable) StartupApps.Disable(x, _backup, Log);
                Status(row.Title + ": больше не запускается вместе с Windows.");
            });
            RefreshStartup();
        }

        private void OnLoadFolder(object sender, RoutedEventArgs e)
        {
            var row = SelectedLoad;
            if (row == null || row.Group.Path == null) return;
            try { Process.Start("explorer.exe", "/select,\"" + row.Group.Path + "\""); }
            catch (Exception ex) { StatusText.Text = "Не удалось открыть папку: " + ex.Message; }
        }
    }
}
