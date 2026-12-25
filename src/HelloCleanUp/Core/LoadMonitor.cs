using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace HelloCleanUp.Core
{
    /// <summary>A process that can't be confused with a later one that got the same PID.</summary>
    public struct ProcId : IEquatable<ProcId>
    {
        public readonly int Pid;

        /// <summary>Creation time as a FILETIME.</summary>
        public readonly long Created;

        public ProcId(int pid, long created) { Pid = pid; Created = created; }
        public bool Equals(ProcId other) { return Pid == other.Pid && Created == other.Created; }
        public override bool Equals(object obj) { return obj is ProcId && Equals((ProcId)obj); }
        public override int GetHashCode() { return Pid ^ Created.GetHashCode(); }
    }

    /// <summary>One program: all its processes together (a browser is dozens of them), or one svchost with its services.</summary>
    public sealed class LoadGroup
    {
        public string Key;
        public string Title;

        /// <summary>File name of the process, e.g. chrome.exe.</summary>
        public string Image;

        /// <summary>Full path of the exe; null for kernel processes.</summary>
        public string Path;
        public int Session;
        public IList<string> Services = new List<string>();
        public IList<ProcId> Processes = new List<ProcId>();

        /// <summary>Share of the whole processor (0–100), averaged over the monitor's window.</summary>
        public double Cpu;

        /// <summary>Bytes read and written per second (disk, network and pipes together), averaged over the window.</summary>
        public double Io;

        /// <summary>Memory that belongs only to this program (what Task Manager shows), right now.</summary>
        public long Memory;
        public double MemoryPercent;

        /// <summary>Watched long enough for the averages to mean a steady load and not a short spike.</summary>
        public bool Sustained;
    }

    public sealed class LoadSnapshot
    {
        /// <summary>False for the first sample: there is nothing to compare with yet.</summary>
        public bool Ready;
        public double Cpu;
        public long MemoryTotal, MemoryUsed;
        public double MemoryPercent { get { return MemoryTotal <= 0 ? 0 : 100.0 * MemoryUsed / MemoryTotal; } }
        public IList<LoadGroup> Groups = new List<LoadGroup>();
    }

    /// <summary>
    /// Measures what every running program takes. One NtQuerySystemInformation call returns all processes at once,
    /// protected ones (such as Defender) included, so watching costs next to nothing by itself.
    /// Not thread-safe: call Sample from one place at a time.
    /// </summary>
    public sealed class LoadMonitor
    {
        /// <summary>A longer pause between samples means the PC was asleep: old numbers are useless then.</summary>
        private const double MaxGapSeconds = 30;

        private struct Slice { public double Cpu, Capacity, Io, Seconds; }

        private sealed class Known { public string Path, Title; public IList<string> Services; }

        private readonly double _window, _sustain;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, Queue<Slice>> _history = new Dictionary<string, Queue<Slice>>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<Slice> _total = new Queue<Slice>();
        private readonly Dictionary<string, string> _titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<ProcId, Known> _known = new Dictionary<ProcId, Known>();
        private Dictionary<ProcId, RawProcess> _previous;
        private double _previousAt;
        private long _previousWall, _previousIdle, _previousCapacity;

        /// <param name="windowSeconds">Averages cover this many last seconds.</param>
        /// <param name="sustainSeconds">How long a program must be watched before its load counts as steady.</param>
        public LoadMonitor(double windowSeconds, double sustainSeconds)
        {
            _window = windowSeconds;
            _sustain = sustainSeconds;
        }

        public LoadSnapshot Sample()
        {
            var processes = ReadProcesses();
            var at = _clock.Elapsed.TotalSeconds;
            var wall = DateTime.UtcNow.ToFileTimeUtc();
            long idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) throw new Win32Exception();
            var capacity = kernel + user; // kernel time includes idle time

            var snapshot = new LoadSnapshot();
            var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            if (GlobalMemoryStatusEx(ref memory))
            {
                snapshot.MemoryTotal = (long)memory.ullTotalPhys;
                snapshot.MemoryUsed = (long)(memory.ullTotalPhys - memory.ullAvailPhys);
            }

            var seconds = at - _previousAt;
            bool comparable = _previous != null && seconds > 0 && seconds <= MaxGapSeconds && capacity > _previousCapacity;
            if (!comparable)
            {
                _history.Clear();
                _total.Clear();
            }

            Identify(processes);

            var groups = new Dictionary<string, LoadGroup>(StringComparer.OrdinalIgnoreCase);
            var deltas = new Dictionary<string, Slice>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in processes)
            {
                var known = _known[p.Id];
                var key = KeyOf(p, known);
                LoadGroup g;
                if (!groups.TryGetValue(key, out g))
                {
                    g = new LoadGroup { Key = key, Title = known.Title, Image = p.Image, Path = known.Path, Session = p.Session };
                    groups[key] = g;
                    deltas[key] = new Slice { Capacity = capacity - _previousCapacity, Seconds = seconds };
                }
                g.Processes.Add(p.Id);
                g.Memory += p.Memory;
                foreach (var s in known.Services)
                    if (!g.Services.Contains(s)) g.Services.Add(s);

                if (!comparable) continue;
                RawProcess before;
                bool seen = _previous.TryGetValue(p.Id, out before);
                if (!seen && p.Id.Created < _previousWall) continue; // was missed last time: its whole lifetime is not this interval's load
                var d = deltas[key];
                d.Cpu += Math.Max(0, p.CpuTime - before.CpuTime);
                d.Io += Math.Max(0, p.IoBytes - before.IoBytes);
                deltas[key] = d;
            }

            if (comparable)
            {
                Push(_total, new Slice { Cpu = capacity - _previousCapacity - (idle - _previousIdle), Capacity = capacity - _previousCapacity, Seconds = seconds });
                snapshot.Cpu = Percent(_total);
                foreach (var gone in _history.Keys.Where(k => !groups.ContainsKey(k)).ToList()) _history.Remove(gone);
                foreach (var g in groups.Values)
                {
                    Queue<Slice> h;
                    if (!_history.TryGetValue(g.Key, out h)) _history[g.Key] = h = new Queue<Slice>();
                    Push(h, deltas[g.Key]);
                    var covered = h.Sum(s => s.Seconds);
                    g.Cpu = Percent(h);
                    g.Io = h.Sum(s => s.Io) / covered;
                    g.Sustained = covered >= _sustain;
                }
            }
            foreach (var g in groups.Values)
                g.MemoryPercent = snapshot.MemoryTotal <= 0 ? 0 : 100.0 * g.Memory / snapshot.MemoryTotal;

            _previous = processes.ToDictionary(p => p.Id);
            _previousAt = at;
            _previousWall = wall;
            _previousIdle = idle;
            _previousCapacity = capacity;

            snapshot.Ready = comparable;
            snapshot.Groups = groups.Values.ToList();
            return snapshot;
        }

        private void Push(Queue<Slice> history, Slice slice)
        {
            history.Enqueue(slice);
            while (history.Count > 1 && history.Sum(s => s.Seconds) - history.Peek().Seconds >= _window) history.Dequeue();
        }

        private static double Percent(Queue<Slice> history)
        {
            var capacity = history.Sum(s => s.Capacity);
            return capacity <= 0 ? 0 : Math.Min(100, Math.Max(0, 100.0 * history.Sum(s => s.Cpu) / capacity));
        }

        // ---------------------------------------------------------------- who is who

        private static string KeyOf(RawProcess p, Known known)
        {
            // Every svchost is a different Windows service, so they are never added up.
            if (IsServiceHost(p.Image))
                return "svchost|" + (known.Services.Count > 0 ? string.Join(",", known.Services) : p.Id.Pid.ToString());
            return p.Session + "|" + (known.Path ?? p.Image);
        }

        private static bool IsServiceHost(string image)
        {
            return string.Equals(image, "svchost.exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Looks up path, name and services of processes not seen before; forgets the ones that ended.</summary>
        private void Identify(IList<RawProcess> processes)
        {
            Dictionary<int, List<string>> services = null;
            var next = new Dictionary<ProcId, Known>();
            foreach (var p in processes)
            {
                Known k;
                if (!_known.TryGetValue(p.Id, out k))
                {
                    if (services == null) services = ReadServices();
                    List<string> own;
                    k = new Known
                    {
                        Path = PathOf(p.Id.Pid),
                        Services = services.TryGetValue(p.Id.Pid, out own) ? own : new List<string>()
                    };
                    k.Title = IsServiceHost(p.Image)
                        ? (k.Services.Count > 0 ? "Служба: " + string.Join(", ", k.Services.Take(2)) + (k.Services.Count > 2 ? " и др." : "") : "Служба Windows")
                        : TitleOf(k.Path, p.Image);
                }
                next[p.Id] = k;
            }
            _known = next;
        }

        private string TitleOf(string path, string image)
        {
            if (path == null) return image;
            string title;
            if (_titles.TryGetValue(path, out title)) return title;
            try { title = FileVersionInfo.GetVersionInfo(path).FileDescription; } catch { title = null; }
            if (string.IsNullOrWhiteSpace(title)) title = image;
            title = title.Trim();
            _titles[path] = title;
            return title;
        }

        private static string PathOf(int pid)
        {
            var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(32768);
                int size = sb.Capacity;
                if (!QueryFullProcessImageName(handle, 0, sb, ref size)) return null;
                var path = sb.ToString();
                return path.IndexOf('\\') >= 0 ? path : null; // "Registry" and the like have no file
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        // ---------------------------------------------------------------- Windows calls

        private struct RawProcess
        {
            public ProcId Id;
            public string Image;
            public int Session;
            public long CpuTime, IoBytes, Memory;
        }

        private static List<RawProcess> ReadProcesses()
        {
            const int SystemProcessInformation = 5;
            const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
            int size = 1024 * 1024;
            while (true)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int needed;
                    int status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out needed);
                    if (status == STATUS_INFO_LENGTH_MISMATCH && size < 256 * 1024 * 1024)
                    {
                        size = Math.Max(needed, size) + 256 * 1024; // more processes may start before the next try
                        continue;
                    }
                    if (status != 0) throw new InvalidOperationException("Windows не отдала список процессов (0x" + status.ToString("X8") + ")");

                    var list = new List<RawProcess>();
                    var entry = buffer;
                    while (true)
                    {
                        var p = (SYSTEM_PROCESS_INFORMATION)Marshal.PtrToStructure(entry, typeof(SYSTEM_PROCESS_INFORMATION));
                        var pid = p.UniqueProcessId.ToInt32();
                        if (pid != 0) // 0 is "idle", i.e. free processor time
                        {
                            list.Add(new RawProcess
                            {
                                Id = new ProcId(pid, p.CreateTime),
                                Image = p.ImageName.Buffer == IntPtr.Zero ? "PID " + pid : Marshal.PtrToStringUni(p.ImageName.Buffer, p.ImageName.Length / 2),
                                Session = (int)p.SessionId,
                                CpuTime = p.UserTime + p.KernelTime,
                                IoBytes = p.ReadTransferCount + p.WriteTransferCount,
                                Memory = p.WorkingSetPrivateSize
                            });
                        }
                        if (p.NextEntryOffset == 0) return list;
                        entry = IntPtr.Add(entry, (int)p.NextEntryOffset);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        /// <summary>PID → display names of the services running in it. Empty when Windows does not answer.</summary>
        private static Dictionary<int, List<string>> ReadServices()
        {
            var result = new Dictionary<int, List<string>>();
            var manager = OpenSCManager(null, null, SC_MANAGER_ENUMERATE_SERVICE);
            if (manager == IntPtr.Zero) return result;
            try
            {
                int resume = 0, needed, count;
                EnumServicesStatusEx(manager, 0, SERVICE_WIN32, SERVICE_ACTIVE, IntPtr.Zero, 0, out needed, out count, ref resume, null);
                if (needed <= 0) return result;
                int size = needed + 64 * 1024;
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    resume = 0;
                    if (!EnumServicesStatusEx(manager, 0, SERVICE_WIN32, SERVICE_ACTIVE, buffer, size, out needed, out count, ref resume, null)) return result;
                    int step = Marshal.SizeOf(typeof(ENUM_SERVICE_STATUS_PROCESS));
                    for (int i = 0; i < count; i++)
                    {
                        var s = (ENUM_SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(IntPtr.Add(buffer, i * step), typeof(ENUM_SERVICE_STATUS_PROCESS));
                        if (s.ProcessId == 0) continue;
                        List<string> names;
                        if (!result.TryGetValue(s.ProcessId, out names)) result[s.ProcessId] = names = new List<string>();
                        names.Add(Marshal.PtrToStringUni(s.DisplayName) ?? Marshal.PtrToStringUni(s.ServiceName));
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
            return result;
        }

        private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int SC_MANAGER_ENUMERATE_SERVICE = 0x0004, SERVICE_WIN32 = 0x30, SERVICE_ACTIVE = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING
        {
            public ushort Length, MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_PROCESS_INFORMATION
        {
            public uint NextEntryOffset;
            public uint NumberOfThreads;
            public long WorkingSetPrivateSize;
            public uint HardFaultCount;
            public uint NumberOfThreadsHighWatermark;
            public ulong CycleTime;
            public long CreateTime;
            public long UserTime;
            public long KernelTime;
            public UNICODE_STRING ImageName;
            public int BasePriority;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
            public uint HandleCount;
            public uint SessionId;
            public IntPtr UniqueProcessKey;
            public IntPtr PeakVirtualSize;
            public IntPtr VirtualSize;
            public uint PageFaultCount;
            public IntPtr PeakWorkingSetSize;
            public IntPtr WorkingSetSize;
            public IntPtr QuotaPeakPagedPoolUsage;
            public IntPtr QuotaPagedPoolUsage;
            public IntPtr QuotaPeakNonPagedPoolUsage;
            public IntPtr QuotaNonPagedPoolUsage;
            public IntPtr PagefileUsage;
            public IntPtr PeakPagefileUsage;
            public IntPtr PrivatePageCount;
            public long ReadOperationCount;
            public long WriteOperationCount;
            public long OtherOperationCount;
            public long ReadTransferCount;
            public long WriteTransferCount;
            public long OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ENUM_SERVICE_STATUS_PROCESS
        {
            public IntPtr ServiceName;
            public IntPtr DisplayName;
            public int ServiceType;
            public int CurrentState;
            public int ControlsAccepted;
            public int Win32ExitCode;
            public int ServiceSpecificExitCode;
            public int CheckPoint;
            public int WaitHint;
            public int ProcessId;
            public int ServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int size, out int needed);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string machine, string database, int access);

        [DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "EnumServicesStatusExW")]
        private static extern bool EnumServicesStatusEx(IntPtr manager, int infoLevel, int serviceType, int serviceState,
            IntPtr buffer, int size, out int needed, out int count, ref int resume, string group);
    }
}
