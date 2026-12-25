using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HelloCleanUp.Core
{
    [Flags]
    public enum LoadReason { None = 0, Cpu = 1, Memory = 2, Io = 4 }

    /// <summary>Decides which programs are a burden, which must never be closed, and what to advise about each.</summary>
    public static class LoadAdvisor
    {
        /// <summary>Share of the whole processor that counts as heavy when it lasts.</summary>
        public const double HeavyCpu = 20;

        /// <summary>Share of RAM that is heavy by itself, and when memory is nearly full.</summary>
        public const double HeavyMemory = 25, HeavyMemoryWhenFull = 10, MemoryNearlyFull = 85;

        /// <summary>Bytes per second read and written.</summary>
        public const double HeavyIo = 30.0 * 1024 * 1024;

        // ---------------------------------------------------------------- how heavy

        public static LoadReason Reasons(LoadGroup g, LoadSnapshot s)
        {
            if (Is(g, "Memory Compression")) return LoadReason.None; // squeezed memory of other programs, not a program
            var r = LoadReason.None;
            if (g.Sustained && g.Cpu >= HeavyCpu) r |= LoadReason.Cpu;
            if (g.Sustained && g.Io >= HeavyIo) r |= LoadReason.Io;
            if (g.MemoryPercent >= HeavyMemory || (s.MemoryPercent >= MemoryNearlyFull && g.MemoryPercent >= HeavyMemoryWhenFull))
                r |= LoadReason.Memory;
            return r;
        }

        /// <summary>For sorting: 1 is about the point where a program becomes heavy.</summary>
        public static double Score(LoadGroup g)
        {
            return Math.Max(g.Cpu / HeavyCpu, Math.Max(g.MemoryPercent / HeavyMemory, g.Io / HeavyIo));
        }

        /// <summary>"грузит процессор и занимает много памяти"; empty when nothing is wrong.</summary>
        public static string Describe(LoadReason r)
        {
            var parts = new List<string>();
            if ((r & LoadReason.Cpu) != 0) parts.Add("грузит процессор");
            if ((r & LoadReason.Memory) != 0) parts.Add("занимает много памяти");
            if ((r & LoadReason.Io) != 0) parts.Add("много читает и пишет");
            if (parts.Count < 2) return string.Concat(parts);
            return string.Join(", ", parts.Take(parts.Count - 1)) + " и " + parts[parts.Count - 1];
        }

        public static string Numbers(LoadGroup g)
        {
            return "процессор " + g.Cpu.ToString("0") + "%, память " + FileWiper.Pretty(g.Memory) + ", чтение и запись " + Speed(g.Io);
        }

        public static string Speed(double bytesPerSecond) { return FileWiper.Pretty((long)bytesPerSecond) + "/с"; }

        // ---------------------------------------------------------------- what may be closed

        /// <summary>Ordinary programs that happen to live in the Windows folder: scripts and small tools may be closed.</summary>
        private static readonly HashSet<string> ClosableWindowsTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "powershell.exe", "powershell_ise.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe",
            "notepad.exe", "write.exe", "mspaint.exe", "calc.exe", "mmc.exe", "msinfo32.exe", "charmap.exe"
        };

        /// <summary>Why the program must be left alone (not closed, not slowed down); null when it may be touched.</summary>
        public static string WhyProtected(LoadGroup g)
        {
            using (var self = Process.GetCurrentProcess())
            {
                if (g.Processes.Any(p => p.Pid == self.Id)) return "Это сам Hello, CleanUp.";
                if (g.Path == null) return "Это системный процесс Windows — закрывать его нельзя.";
                if (IsSecurity(g)) return "Это защита компьютера — программа её не трогает.";
                if (Under(g.Path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) && !ClosableWindowsTools.Contains(g.Image))
                    return "Это часть Windows — закрывать её нельзя.";
                if (g.Session == 0)
                    return "Это служба, она работает в фоне без окна" + (g.Services.Count > 0 ? " («" + string.Join("», «", g.Services) + "»)" : "") + ", и закрывать её отсюда нельзя.";
                if (g.Session != self.SessionId) return "Это программа другого пользователя, который тоже вошёл в Windows.";
            }
            return null;
        }

        private static bool IsSecurity(LoadGroup g)
        {
            return Is(g, "MsMpEng.exe") || Is(g, "NisSrv.exe") || Is(g, "MpDefenderCoreService.exe")
                || Is(g, "SecurityHealthService.exe") || Is(g, "SecurityHealthSystray.exe")
                || g.Path.IndexOf("\\Windows Defender", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---------------------------------------------------------------- advice

        private static readonly Dictionary<string, string> Tips = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "MsMpEng.exe", "Защитник Windows проверяет файлы. Обычно это заканчивается само за 10–30 минут. Если нагрузка постоянная, запусти полную проверку на ночь в «Безопасности Windows»." },
            { "TiWorker.exe", "Windows ставит обновления или прибирается после них. Дай ей закончить и не выключай компьютер, потом перезагрузись." },
            { "TrustedInstaller.exe", "Windows ставит обновления. Дай ей закончить и не выключай компьютер, потом перезагрузись." },
            { "MoUsoCoreWorker.exe", "Windows ищет и готовит обновления. Дай ей закончить, потом перезагрузись." },
            { "CompatTelRunner.exe", "Это сбор телеметрии Windows. Его можно отключить на странице «Телеметрия и реклама» — пункт «Задачи сбора данных в планировщике»." },
            { "SearchIndexer.exe", "Поиск Windows заносит файлы в индекс. После переустановки или копирования большого числа файлов это нормально и проходит само. Лишние папки можно исключить: «Параметры» → «Конфиденциальность» → «Поиск в Windows»." },
            { "SearchProtocolHost.exe", "Поиск Windows заносит файлы в индекс. Это проходит само." },
            { "explorer.exe", "Проводник обычно грузит компьютер из-за открытой папки с большим числом файлов или стороннего расширения. Закрой лишние окна, а если не помогло — открой Диспетчер задач (Ctrl+Shift+Esc), выбери «Проводник» и нажми «Перезапустить»." },
            { "dwm.exe", "Диспетчер окон рисует рабочий стол. Чаще всего помогает обновить драйвер видеокарты, закрыть живые обои и лишние окна с видео." },
            { "WmiPrvSE.exe", "Его нагружает другая программа, которая постоянно спрашивает Windows о состоянии компьютера, — обычно утилиты для подсветки, вентиляторов и мониторинга. Попробуй закрыть их." },
            { "audiodg.exe", "Это обработка звука. Отключи звуковые эффекты в свойствах динамиков и микрофона или обнови драйвер звука." },
            { "System", "Это ядро Windows и драйверы. Если нагрузка держится, обнови драйверы (в первую очередь сеть, диск, видеокарта) и перезагрузись." },
            { "vmmem", "Это виртуальная машина: WSL, Docker, песочница или эмулятор. Закрой их; WSL можно остановить командой wsl --shutdown." },
            { "vmmemWSL", "Это Linux внутри Windows (WSL), в том числе Docker. Остановить можно командой wsl --shutdown, а ограничить память — в файле .wslconfig." },
            { "OneDrive.exe", "OneDrive синхронизирует файлы. Дождись конца или поставь синхронизацию на паузу: значок облака возле часов → шестерёнка." }
        };

        private static readonly HashSet<string> Browsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome.exe", "msedge.exe", "firefox.exe", "browser.exe", "opera.exe", "brave.exe", "vivaldi.exe"
        };

        /// <summary>What to do about the program: shown in the window and by /load.</summary>
        public static string Advice(LoadGroup g, LoadReason reasons)
        {
            var parts = new List<string>();
            var protectedBy = WhyProtected(g);
            string tip;
            if (Tips.TryGetValue(g.Image, out tip))
            {
                parts.Add(tip);
                if (protectedBy != null && g.Path != null) parts.Add(protectedBy);
            }
            else if (protectedBy != null)
            {
                parts.Add(protectedBy);
                if (g.Path != null && g.Session == 0)
                    parts.Add(Under(g.Path, Environment.GetFolderPath(Environment.SpecialFolder.Windows))
                        ? "Если нагрузка не спадает час и дольше, перезагрузи компьютер."
                        : "Если она не нужна, удали её программу или поменяй тип запуска: Win+R → services.msc.");
            }
            else if (Browsers.Contains(g.Image))
            {
                parts.Add("Чаще всего виновата одна вкладка или расширение: нажми в браузере Shift+Esc (в Firefox открой about:processes) — там видно, какая именно. Закрой её и отключи лишние расширения.");
            }
            else if (reasons == LoadReason.None)
            {
                parts.Add("Сейчас сильно не нагружает. Если программа не нужна, её можно закрыть.");
            }
            else
            {
                if ((reasons & LoadReason.Cpu) != 0)
                    parts.Add("Если ты ей не пользуешься — закрой. Если нужна, но мешает остальным — снизь приоритет: она будет работать медленнее, а компьютер станет отзывчивее.");
                if ((reasons & LoadReason.Memory) != 0)
                    parts.Add("Память освободится, когда программа закроется. Если её расход растёт сам по себе, помогает перезапуск программы.");
                if ((reasons & LoadReason.Io) != 0)
                    parts.Add("Похоже, она качает, обновляется или копирует файлы: дождись конца или поставь на паузу в самой программе.");
            }

            if (g.Path != null && protectedBy == null && Under(g.Path, Path.GetTempPath()))
                parts.Add("Запущена из временной папки: так делают установщики, но и вредоносные программы тоже. Если не узнаёшь её — проверь файл Защитником Windows.");
            return string.Join(" ", parts);
        }

        // ---------------------------------------------------------------- helpers

        private static bool Is(LoadGroup g, string image)
        {
            return string.Equals(g.Image, image, StringComparison.OrdinalIgnoreCase);
        }

        public static bool Under(string path, string folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder)) return false;
            return path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }
}
