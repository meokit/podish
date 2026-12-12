using Fiberish.Auth.Permission;

namespace Fiberish.Core;

public sealed class CheckpointSeccompFilter
{
    public int PreviousId { get; set; }
    public byte[] Program { get; set; } = [];
}

// IDs are one-based and scoped to the entire image, including forked processes.
internal static class CheckpointSeccomp
{
    internal static int Version(int waitVersion, int filterCount) => filterCount == 0 ? waitVersion : waitVersion + 2;
    internal static bool MatchesVersion(int version, IReadOnlyList<CheckpointParkedTask>? parked, List<CheckpointSeccompFilter>? filters) =>
        parked != null && filters != null && version == Version(GuestCheckpointWaits.ImageVersion(parked), filters.Count);

    internal static void Capture(List<CheckpointSeccompFilter> records, IEnumerable<(FiberTask Task, CheckpointTask State)> tasks,
        IEnumerable<(Process Process, CheckpointProcess State)> processes)
    {
        var ids = new Dictionary<SeccompFilter, int>(ReferenceEqualityComparer.Instance);
        int Add(SeccompFilter? filter)
        {
            if (filter == null) return 0;
            var pending = new Stack<SeccompFilter>();
            var current = filter;
            while (current != null && !ids.ContainsKey(current))
            {
                pending.Push(current);
                current = current.Previous;
            }
            int previous = current == null ? 0 : ids[current];
            while (pending.TryPop(out var next))
            {
                int id = records.Count + 1;
                records.Add(new CheckpointSeccompFilter { PreviousId = previous, Program = next.CaptureBytes() });
                ids.Add(next, id);
                previous = id;
            }
            return ids[filter];
        }
        foreach (var (task, state) in tasks) state.SeccompFilterId = Add(task.SeccompFilters);
        foreach (var (process, state) in processes) state.IdentityCapabilityFilterId = Add(process.IdentityCapabilityConstraint);
    }

    internal static void Restore(List<CheckpointSeccompFilter>? records, IEnumerable<(FiberTask Task, CheckpointTask State)> tasks,
        IEnumerable<(Process Process, CheckpointProcess State)> processes)
    {
        if (records == null || records.Count > 65536) throw new InvalidDataException("Invalid seccomp filter table.");
        var filters = new SeccompFilter?[records.Count + 1];
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record == null || record.Program == null || record.PreviousId < 0 || record.PreviousId > i)
                throw new InvalidDataException("Invalid seccomp filter reference.");
            var filter = SeccompFilter.Verify(record.Program, filters[record.PreviousId]);
            if (filter == null || filter.PathLength > 32768) throw new InvalidDataException("Invalid seccomp filter program.");
            filters[i + 1] = filter;
        }
        SeccompFilter? Resolve(int id) => id >= 0 && id < filters.Length ? filters[id] : throw new InvalidDataException("Invalid seccomp filter ID.");
        var taskList = tasks.ToArray();
        var processList = processes.ToArray();
        foreach (var (task, state) in taskList) task.SeccompFilters = Resolve(state.SeccompFilterId);
        foreach (var (process, state) in processList)
        {
            var baseline = Resolve(state.IdentityCapabilityFilterId);
            if (baseline != null && (!process.StrictIdentityCapabilities || taskList.Where(t => ReferenceEquals(t.Task.Process, process)).Any(t =>
            {
                var chain = t.Task.SeccompFilters;
                while (chain != null && !ReferenceEquals(chain, baseline)) chain = chain.Previous;
                return chain == null;
            }))) throw new InvalidDataException("Invalid identity capability filter baseline.");
            process.IdentityCapabilityConstraint = baseline;
        }
        var reachable = new HashSet<SeccompFilter>(ReferenceEqualityComparer.Instance);
        void Mark(SeccompFilter? filter) { while (filter != null && reachable.Add(filter)) filter = filter.Previous; }
        foreach (var (task, _) in taskList) Mark(task.SeccompFilters);
        foreach (var (process, _) in processList) Mark(process.IdentityCapabilityConstraint);
        if (reachable.Count != records.Count) throw new InvalidDataException("Unreferenced seccomp filter.");
    }
}
