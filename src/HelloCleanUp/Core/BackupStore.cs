using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace HelloCleanUp.Core
{
    /// <summary>
    /// Remembers the original value of everything Hello CleanUp changes, so it can be reverted.
    /// Stored in %ProgramData%\HelloCleanUp\backup.txt as "key TAB base64(value)" lines, oldest first.
    /// Only the FIRST original value is kept: re-applying a tweak never overwrites the backup.
    ///
    /// Keys: "reg|HKLM\path|name", "reg|HKU\{SID}\path|name" (per-user values), "svc|name", "task|\path".
    /// v1.0 wrote per-user values as "reg|HKCU\..." without a SID; those are migrated on load to the
    /// account the program runs as.
    ///
    /// The program can sit in the tray for days while a script runs a second copy, so the file is re-read whenever
    /// another copy has changed it, and only one copy writes at a time. Otherwise the last writer would erase
    /// the other's original values.
    /// </summary>
    public sealed class BackupStore
    {
        private readonly Dictionary<string, string> _items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _order = new List<string>();
        private readonly object _lock = new object();

        /// <summary>True when the file exists but could not be read: nothing may be written, or the backup would be lost.</summary>
        private bool _unreadable;

        /// <summary>Write time and size of the file as last read or written here; null before the first read.</summary>
        private Tuple<DateTime, long> _stamp;

        /// <summary>Set when something was wrong with the backup file on load; shown to the user.</summary>
        public string LoadProblem { get; private set; }

        public static string Folder
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HelloCleanUp");
            }
        }

        public static string FilePath { get { return Path.Combine(Folder, "backup.txt"); } }

        public BackupStore()
        {
            RefreshForReading();
        }

        // ---------------------------------------------------------------- several copies of the program

        private sealed class Release : IDisposable
        {
            private readonly Mutex _mutex;
            public Release(Mutex mutex) { _mutex = mutex; }
            public void Dispose() { if (_mutex != null) { _mutex.ReleaseMutex(); _mutex.Dispose(); } }
        }

        /// <summary>Keeps other copies of the program away from the file until disposed.</summary>
        private static IDisposable Exclusive()
        {
            Mutex mutex;
            try { mutex = new Mutex(false, @"Global\HelloCleanUp.backup"); }
            catch (UnauthorizedAccessException) { return new Release(null); } // made by an account we can't share it with
            try
            {
                if (mutex.WaitOne(15000)) return new Release(mutex);
            }
            catch (AbandonedMutexException)
            {
                return new Release(mutex); // the other copy was killed; the file itself is always replaced atomically
            }
            mutex.Dispose();
            throw new IOException("файл бэкапа занят другой копией программы");
        }

        private static Tuple<DateTime, long> Stamp()
        {
            var f = new FileInfo(FilePath);
            return f.Exists ? Tuple.Create(f.LastWriteTimeUtc, f.Length) : null;
        }

        private bool Changed()
        {
            var now = Stamp();
            return now != null && !now.Equals(_stamp); // a deleted file keeps what is in memory: the next write brings it back
        }

        /// <summary>Reads the file if another copy of the program has changed it. Call inside Exclusive().</summary>
        private void Refresh()
        {
            if (!Changed()) return;
            var previous = _stamp;
            _stamp = Stamp(); // before reading: a change made meanwhile is noticed next time; migration in Load moves it on
            Load();
            if (_unreadable) _stamp = previous; // try again on the next use
        }

        private void RefreshForReading()
        {
            if (!Changed()) return;
            try { using (Exclusive()) Refresh(); }
            catch (IOException) { /* busy: what is in memory is good enough to show */ }
        }

        private void Load()
        {
            _unreadable = false;

            string[] lines;
            try
            {
                lines = File.ReadAllLines(FilePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                _unreadable = true;
                LoadProblem = "Не удалось прочитать файл бэкапа (" + ex.Message + "). Пока он не читается, новые изменения не применяются, чтобы не потерять старые исходные значения.";
                return;
            }

            _items.Clear();
            _order.Clear();
            int bad = 0;
            foreach (var line in lines)
            {
                if (line.Trim().Length == 0) continue;
                try
                {
                    var tab = line.IndexOf('\t');
                    if (tab <= 0) throw new FormatException();
                    var key = line.Substring(0, tab);
                    var val = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(tab + 1).Trim()));
                    if (!_items.ContainsKey(key)) _order.Add(key);
                    _items[key] = val;
                }
                catch
                {
                    bad++;
                }
            }

            if (bad > 0)
            {
                // Keep the damaged original next to it before anything rewrites backup.txt.
                var copy = Path.Combine(Folder, "backup.broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                try { File.Copy(FilePath, copy, true); } catch { }
                LoadProblem = "В файле бэкапа повреждено строк: " + bad + ". Остальные значения загружены, копия исходного файла сохранена: " + copy;
            }

            MigrateLegacyUserKeys();
        }

        private void MigrateLegacyUserKeys()
        {
            const string legacy = "reg|HKCU\\";
            bool changed = false;
            for (int i = 0; i < _order.Count; i++)
            {
                var key = _order[i];
                if (!key.StartsWith(legacy, StringComparison.OrdinalIgnoreCase)) continue;
                var migrated = "reg|HKU\\" + UserContext.Sid + "\\" + key.Substring(legacy.Length);
                var value = _items[key];
                _items.Remove(key);
                if (_items.ContainsKey(migrated))
                {
                    _order.RemoveAt(i);
                    i--;
                }
                else
                {
                    _items[migrated] = value;
                    _order[i] = migrated;
                }
                changed = true;
            }
            if (changed)
            {
                try { Save(); } catch { /* retried on the next write */ }
            }
        }

        private void Save()
        {
            if (_unreadable)
                throw new IOException("файл бэкапа " + FilePath + " не читается — изменение не применено, чтобы его не перезаписать");

            Directory.CreateDirectory(Folder);
            var sb = new StringBuilder();
            foreach (var key in _order)
            {
                sb.Append(key).Append('\t')
                  .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(_items[key])))
                  .Append("\r\n");
            }
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, null, true); // atomic: backup.txt is never missing
            else
                File.Move(tmp, FilePath);
            _stamp = Stamp();
        }

        public bool Has(string key)
        {
            lock (_lock)
            {
                RefreshForReading();
                return _items.ContainsKey(key);
            }
        }

        public string Get(string key)
        {
            lock (_lock)
            {
                RefreshForReading();
                string v;
                return _items.TryGetValue(key, out v) ? v : null;
            }
        }

        /// <summary>Stores the original value unless one is already stored. Throws if it can't be stored, so the change is not made.</summary>
        public void RememberOnce(string key, string originalValue)
        {
            lock (_lock)
            using (Exclusive())
            {
                Refresh();
                if (_items.ContainsKey(key)) return;
                _items[key] = originalValue;
                _order.Add(key);
                try
                {
                    Save();
                }
                catch
                {
                    _items.Remove(key);
                    _order.Remove(key);
                    throw;
                }
            }
        }

        public void Forget(string key)
        {
            lock (_lock)
            using (Exclusive())
            {
                Refresh();
                if (_items.Remove(key))
                {
                    _order.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                    Save();
                }
            }
        }

        /// <summary>All stored keys, newest first — the order to undo them in.</summary>
        public IList<string> KeysNewestFirst()
        {
            lock (_lock)
            {
                RefreshForReading();
                return Enumerable.Reverse(_order).ToList();
            }
        }

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    RefreshForReading();
                    return _items.Count;
                }
            }
        }
    }
}
