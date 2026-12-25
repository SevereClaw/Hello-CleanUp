using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace HelloCleanUp.Core
{
    /// <summary>One thing Windows starts at sign-in.</summary>
    public sealed class StartupEntry
    {
        public string Name;
        public string Command;

        /// <summary>Where Task Manager keeps its on/off switch, e.g. HKCU\…\StartupApproved\Run.</summary>
        public string ApprovedPath;
        public bool Enabled;

        /// <summary>Switched off by Hello CleanUp (there is an original value in the backup).</summary>
        public bool DisabledHere;
    }

    /// <summary>
    /// Finds what starts a program at sign-in and switches it off the way Task Manager does: the entry itself stays,
    /// only its StartupApproved flag changes. The flag goes through <see cref="RegAction"/>, so "revert everything" restores it.
    /// </summary>
    public static class StartupApps
    {
        private const string Run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string Run32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
        private const string Approved = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        /// <summary>Entries that start this exe or its launcher (Discord is started by Update.exe one folder above it).</summary>
        public static IList<StartupEntry> FindFor(string exePath, BackupStore backup)
        {
            if (string.IsNullOrEmpty(exePath)) return new List<StartupEntry>();
            return All(backup).Where(e => Starts(e.Command, exePath)).ToList();
        }

        public static IList<StartupEntry> All(BackupStore backup)
        {
            var list = new List<StartupEntry>();
            FromRegistry(list, RegistryHive.CurrentUser, Run, "HKCU\\" + Approved + "Run");
            FromRegistry(list, RegistryHive.LocalMachine, Run, "HKLM\\" + Approved + "Run");
            if (Environment.Is64BitOperatingSystem) FromRegistry(list, RegistryHive.LocalMachine, Run32, "HKLM\\" + Approved + "Run32");
            FromFolder(list, Environment.SpecialFolder.Startup, "HKCU\\" + Approved + "StartupFolder");
            FromFolder(list, Environment.SpecialFolder.CommonStartup, "HKLM\\" + Approved + "StartupFolder");
            foreach (var e in list)
            {
                var flag = Switch(e).Current() as byte[];
                e.Enabled = flag == null || flag.Length == 0 || (flag[0] & 1) == 0; // odd first byte = switched off
                e.DisabledHere = !e.Enabled && Switch(e).HasBackup(backup);
            }
            return list;
        }

        public static void Disable(StartupEntry e, BackupStore backup, Action<string> log)
        {
            Switch(e).Apply(backup, log);
            log("  автозагрузка: «" + e.Name + "» больше не запускается вместе с Windows");
        }

        public static void Restore(StartupEntry e, BackupStore backup, Action<string> log)
        {
            Switch(e).Revert(backup, log);
            log("  автозагрузка: «" + e.Name + "» — как было");
        }

        private static RegAction Switch(StartupEntry e)
        {
            var value = new byte[12];
            value[0] = 3;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(value, 4); // Task Manager stores the time too
            return RegAction.Binary(e.ApprovedPath, e.Name, value);
        }

        // ---------------------------------------------------------------- reading

        private static void FromRegistry(List<StartupEntry> list, RegistryHive hive, string path, string approved)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = b.OpenSubKey(path, false))
                {
                    if (k == null) return;
                    foreach (var name in k.GetValueNames())
                        Add(list, name, k.GetValue(name) as string, approved);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)
            {
            }
        }

        private static void FromFolder(List<StartupEntry> list, Environment.SpecialFolder folder, string approved)
        {
            try
            {
                var dir = Environment.GetFolderPath(folder);
                if (dir.Length == 0 || !Directory.Exists(dir)) return;
                foreach (var file in Directory.GetFiles(dir))
                {
                    var target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(file) : file;
                    Add(list, Path.GetFileName(file), target == null ? null : "\"" + target + "\"", approved);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
            }
        }

        private static void Add(List<StartupEntry> list, string name, string command, string approved)
        {
            // "|" and line breaks separate fields in the backup file: such a change could not be reverted.
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(command) || name.IndexOfAny(new[] { '|', '\t', '\r', '\n' }) >= 0) return;
            list.Add(new StartupEntry { Name = name, Command = command, ApprovedPath = approved });
        }

        private static string ShortcutTarget(string lnk)
        {
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                var shell = Activator.CreateInstance(type);
                var shortcut = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
            }
            catch
            {
                return null; // a broken shortcut starts nothing
            }
        }

        // ---------------------------------------------------------------- matching

        public static bool Starts(string command, string exePath)
        {
            var exe = ExeOf(command);
            if (exe == null) return false;
            if (string.Equals(exe, exePath, StringComparison.OrdinalIgnoreCase)) return true;
            var slash = exe.LastIndexOf('\\');
            if (slash <= 0) return false;
            var folder = exe.Substring(0, slash);
            return !IsSharedFolder(folder) && LoadAdvisor.Under(exePath, folder);
        }

        /// <summary>The exe a command line starts, or null.</summary>
        public static string ExeOf(string command)
        {
            var c = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
            if (c.StartsWith("\"", StringComparison.Ordinal))
            {
                var end = c.IndexOf('"', 1);
                return end > 1 ? c.Substring(1, end - 1) : null;
            }
            for (int i = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); i >= 0; i = c.IndexOf(".exe", i + 4, StringComparison.OrdinalIgnoreCase))
                if (i + 4 == c.Length || char.IsWhiteSpace(c[i + 4])) return c.Substring(0, i + 4);
            return null;
        }

        /// <summary>Folders where unrelated programs live side by side: being in one of them proves nothing.</summary>
        private static bool IsSharedFolder(string folder)
        {
            if (folder.EndsWith(":", StringComparison.Ordinal)) return true;
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (Same(folder, windows) || LoadAdvisor.Under(folder, windows)) return true;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return new[]
            {
                profile, local, local + "\\Programs", profile + "\\Downloads", profile + "\\AppData",
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles)
            }.Any(f => Same(folder, f));
        }

        private static bool Same(string a, string b)
        {
            return !string.IsNullOrEmpty(b) && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }
}
