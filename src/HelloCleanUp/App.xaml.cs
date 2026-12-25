using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace HelloCleanUp
{
    public partial class App : Application
    {
        private void OnStartup(object sender, StartupEventArgs e)
        {
            HelloCleanUp.Core.Updater.CleanupLeftovers();

            // Any argument switches to the command-line mode: no window, exit code for scripts.
            if (e.Args.Length > 0)
            {
                Shutdown(Cli.Run(e.Args));
                return;
            }
            // The window may be hidden next to the clock: starting the program again brings it back.
            if (ShowRunningCopy())
            {
                Shutdown(0);
                return;
            }
            new MainWindow().Show();
        }

        // ================================================================== one window per session

        private static EventWaitHandle _show;
        private static RegisteredWaitHandle _showWait;

        /// <summary>True when another copy with a window is running; it is asked to show itself.</summary>
        private bool ShowRunningCopy()
        {
            try
            {
                bool first;
                _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\HelloCleanUp.show", out first);
                if (!first)
                {
                    AllowSetForegroundWindow(-1);
                    _show.Set();
                    return true;
                }
                _showWait = ThreadPool.RegisterWaitForSingleObject(_show, (state, timedOut) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    var window = MainWindow as MainWindow;
                    if (window != null) window.ShowFromTray();
                })), null, Timeout.Infinite, false);
            }
            catch (UnauthorizedAccessException)
            {
                // Started by another account in this session: each works on its own.
            }
            return false;
        }

        /// <summary>Lets a new copy (after an update) open its own window while this one is still closing.</summary>
        internal static void ForgetRunningCopy()
        {
            if (_showWait != null) _showWait.Unregister(null);
            if (_show != null) _show.Dispose();
            _showWait = null;
            _show = null;
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);

        private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show("Что-то пошло не так:\n\n" + e.Exception.Message, "Hello, CleanUp.",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }
    }
}
