using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace HelloCleanUp.Core
{
    /// <summary>
    /// Closes programs and lowers their priority. Every call checks that the PID still belongs to the same process,
    /// so a program that ended meanwhile never makes an unrelated one suffer.
    /// </summary>
    public sealed class ProcessControl
    {
        // ---------------------------------------------------------------- closing

        /// <summary>Asks the program's windows to close, like the X button does. Returns how many windows were asked.</summary>
        public int RequestClose(LoadGroup g)
        {
            Guard(g);
            var pids = new HashSet<int>(g.Processes.Where(IsRunning).Select(p => p.Pid));
            int asked = 0;
            EnumWindows((window, _) =>
            {
                int pid;
                GetWindowThreadProcessId(window, out pid);
                if (pids.Contains(pid) && IsWindowVisible(window) && GetWindow(window, GW_OWNER) == IntPtr.Zero
                    && PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) asked++;
                return true;
            }, IntPtr.Zero);
            return asked;
        }

        /// <summary>Waits until all processes end; false when some are still running after the timeout.</summary>
        public static bool WaitForExit(IEnumerable<ProcId> processes, int timeoutMs)
        {
            var list = processes.ToList();
            var clock = Stopwatch.StartNew();
            while (list.Any(IsRunning))
            {
                if (clock.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(200);
            }
            return true;
        }

        /// <summary>Ends the program at once, unsaved data is lost. Returns the number of processes that could not be ended.</summary>
        public int Kill(LoadGroup g, Action<string> log)
        {
            Guard(g);
            int errors = 0;
            foreach (var p in g.Processes)
            {
                var h = Open(p, PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION);
                if (h == IntPtr.Zero)
                {
                    if (!IsRunning(p)) continue; // ended by itself, e.g. together with its parent
                    errors++;
                    log("  " + g.Image + " (PID " + p.Pid + "): Windows не даёт доступа к процессу");
                    continue;
                }
                try
                {
                    // Ending a process marked critical is an instant blue screen.
                    bool critical;
                    if (!IsProcessCritical(h, out critical) || critical)
                    {
                        errors++;
                        log("  " + g.Image + " (PID " + p.Pid + "): критический процесс Windows, не трогаю");
                    }
                    else if (!TerminateProcess(h, 1) && IsRunning(p))
                    {
                        errors++;
                        log("  " + g.Image + " (PID " + p.Pid + "): не удалось завершить");
                    }
                }
                finally
                {
                    CloseHandle(h);
                }
            }
            if (errors == 0) log("  завершено: " + g.Title + " (" + g.Image + ")");
            return errors;
        }

        // ---------------------------------------------------------------- priority

        private sealed class Lowered { public long Since; public readonly Dictionary<ProcId, uint> Original = new Dictionary<ProcId, uint>(); }

        private readonly Dictionary<string, Lowered> _lowered = new Dictionary<string, Lowered>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True while a process whose priority was lowered here is still running.</summary>
        public bool IsLowered(LoadGroup g)
        {
            Lowered l;
            return _lowered.TryGetValue(g.Key, out l) && g.Processes.Any(p => l.Original.ContainsKey(p));
        }

        /// <summary>
        /// "Below normal" priority plus Windows' power-saving mode (EcoQoS): the program yields to everything else.
        /// Lasts until the program restarts or RestorePriority. Returns the number of processes changed.
        /// </summary>
        public int LowerPriority(LoadGroup g, Action<string> log)
        {
            Guard(g);
            Lowered l;
            if (!_lowered.TryGetValue(g.Key, out l)) l = new Lowered { Since = DateTime.UtcNow.ToFileTimeUtc() };
            int changed = 0, denied = 0;
            foreach (var p in g.Processes)
            {
                var h = Open(p, PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION);
                if (h == IntPtr.Zero) { if (IsRunning(p)) denied++; continue; }
                try
                {
                    var current = GetPriorityClass(h);
                    if (current == IDLE_PRIORITY_CLASS || current == BELOW_NORMAL_PRIORITY_CLASS) continue; // low already
                    if (current == 0 || !SetPriorityClass(h, BELOW_NORMAL_PRIORITY_CLASS)) { denied++; continue; }
                    SetEco(h, true);
                    l.Original[p] = current;
                    changed++;
                }
                finally
                {
                    CloseHandle(h);
                }
            }
            if (changed > 0) _lowered[g.Key] = l;
            log("  " + g.Title + ": приоритет снижен у процессов: " + changed + (denied > 0 ? ", Windows не дала доступа: " + denied : ""));
            return changed;
        }

        /// <summary>Returns the number of processes that could not be restored.</summary>
        public int RestorePriority(LoadGroup g, Action<string> log)
        {
            Lowered l;
            if (!_lowered.TryGetValue(g.Key, out l)) return 0;
            int errors = 0;
            foreach (var p in g.Processes)
            {
                uint original;
                bool remembered = l.Original.TryGetValue(p, out original);
                // Processes the program started since then inherited the low priority.
                if (!remembered && p.Created < l.Since) continue;
                var h = Open(p, PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION);
                if (h == IntPtr.Zero) { if (IsRunning(p)) errors++; continue; }
                try
                {
                    if (!remembered && GetPriorityClass(h) != BELOW_NORMAL_PRIORITY_CLASS) continue;
                    if (!SetPriorityClass(h, remembered ? original : NORMAL_PRIORITY_CLASS)) errors++;
                    SetEco(h, false);
                }
                finally
                {
                    CloseHandle(h);
                }
            }
            if (errors == 0) _lowered.Remove(g.Key);
            log("  " + g.Title + (errors == 0 ? ": приоритет возвращён" : ": не удалось вернуть приоритет у процессов: " + errors));
            return errors;
        }

        private static void SetEco(IntPtr process, bool on)
        {
            // Missing before Windows 10 1709; the priority class alone still helps there.
            var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = on ? 1u : 0u, StateMask = on ? 1u : 0u };
            try { SetProcessInformation(process, ProcessPowerThrottling, ref state, Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE))); }
            catch (EntryPointNotFoundException) { }
        }

        // ---------------------------------------------------------------- helpers

        private static void Guard(LoadGroup g)
        {
            var why = LoadAdvisor.WhyProtected(g);
            if (why != null) throw new InvalidOperationException(why);
        }

        /// <summary>Opens the process only if it is the very same one; IntPtr.Zero otherwise.</summary>
        private static IntPtr Open(ProcId id, int access)
        {
            var h = OpenProcess(access, false, id.Pid);
            if (h == IntPtr.Zero) return h;
            long created, exited, kernel, user;
            if (GetProcessTimes(h, out created, out exited, out kernel, out user) && created == id.Created) return h;
            CloseHandle(h);
            return IntPtr.Zero;
        }

        private static bool IsRunning(ProcId id)
        {
            var h = Open(id, SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION);
            if (h == IntPtr.Zero) return false;
            try { return WaitForSingleObject(h, 0) == WAIT_TIMEOUT; }
            finally { CloseHandle(h); }
        }

        /// <summary>PID of the program whose window is in front; 0 when there is none.</summary>
        public static int ForegroundPid()
        {
            int pid = 0;
            var window = GetForegroundWindow();
            if (window != IntPtr.Zero) GetWindowThreadProcessId(window, out pid);
            return pid;
        }

        private const int PROCESS_TERMINATE = 0x0001, PROCESS_SET_INFORMATION = 0x0200, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x00100000;
        private const uint NORMAL_PRIORITY_CLASS = 0x20, IDLE_PRIORITY_CLASS = 0x40, BELOW_NORMAL_PRIORITY_CLASS = 0x4000;
        private const int ProcessPowerThrottling = 4;
        private const uint WAIT_TIMEOUT = 0x102, WM_CLOSE = 0x10, GW_OWNER = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessCritical(IntPtr process, out bool critical);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetPriorityClass(IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr window, out int pid);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
