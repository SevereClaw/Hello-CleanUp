using System.ComponentModel;
using HelloCleanUp.Core;

namespace HelloCleanUp
{
    /// <summary>One program on the load page; its numbers are updated in place every few seconds.</summary>
    public sealed class LoadRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public LoadGroup Group { get; private set; }
        public LoadReason Reasons { get; private set; }

        public string Key { get { return Group.Key; } }
        public string Title { get { return Group.Title; } }

        /// <summary>What is wrong with it, or just which file it is.</summary>
        public string Note { get; private set; }
        public string Cpu { get { return Group.Cpu.ToString("0.0") + "%"; } }
        public string Memory { get { return FileWiper.Pretty(Group.Memory); } }
        public string Io { get { return LoadAdvisor.Speed(Group.Io); } }

        public bool IsHeavy { get { return Reasons != LoadReason.None; } }
        public bool CpuHeavy { get { return (Reasons & LoadReason.Cpu) != 0; } }
        public bool MemoryHeavy { get { return (Reasons & LoadReason.Memory) != 0; } }
        public bool IoHeavy { get { return (Reasons & LoadReason.Io) != 0; } }

        public LoadRow(LoadGroup group, LoadSnapshot snapshot, bool lowered)
        {
            Update(group, snapshot, lowered);
        }

        public void Update(LoadGroup group, LoadSnapshot snapshot, bool lowered)
        {
            Group = group;
            Reasons = LoadAdvisor.Reasons(group, snapshot);
            var file = group.Image + (group.Processes.Count > 1 ? " · процессов: " + group.Processes.Count : "");
            Note = (IsHeavy ? LoadAdvisor.Describe(Reasons) + " · " : "") + file + (lowered ? " · приоритет снижен" : "");
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(null)); // everything may have changed
        }
    }
}
