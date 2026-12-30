using OiGame.Monitoring;

namespace OiGame.App;

// Snapshot values change every second. Rebuild the index only when sensor
// identities, names or order change, including hot-plugged network interfaces.
internal sealed class SensorIndex
{
    private IReadOnlyList<SensorSample> _samples = [];
    public string Filter { get; private set; } = "";
    public IReadOnlyList<Group> Groups { get; private set; } = [];
    public int MatchCount { get; private set; }

    internal sealed class Group
    {
        public (string Id, string Name) Key { get; }
        private readonly int[] _indices;
        private readonly string[] _search;
        public int[] Matches { get; private set; }

        public Group((string, string) key, int[] indices, IReadOnlyList<SensorSample> samples)
        {
            Key = key;
            Matches = _indices = indices;
            _search = new string[indices.Length];
            for (var i = 0; i < indices.Length; i++)
            {
                var s = samples[indices[i]];
                _search[i] = string.Join(" ", s.DeviceId, s.DisplayName,
                    s.IsDerived ? null : s.RawName, s.Metric, s.RawGroup);
            }
        }

        public void Filter(string text)
        {
            var matches = text.Length == 0 ? _indices : _indices.Where((_, i) =>
                _search[i].Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!matches.AsSpan().SequenceEqual(Matches)) Matches = matches;
        }
    }

    public bool Update(IReadOnlyList<SensorSample> samples, string filter)
    {
        var regroup = !SameSensors(samples);
        _samples = samples;
        if (regroup)
        {
            Groups = Enumerable.Range(0, samples.Count)
                .GroupBy(i => (samples[i].DeviceId, samples[i].RawGroup))
                .Select(g => new Group(g.Key, g.ToArray(), samples)).ToArray();
        }
        if (!regroup && filter == Filter) return false;
        Filter = filter;
        MatchCount = 0;
        foreach (var group in Groups)
        {
            group.Filter(filter);
            MatchCount += group.Matches.Length;
        }
        return true;
    }

    private bool SameSensors(IReadOnlyList<SensorSample> samples)
    {
        if (ReferenceEquals(_samples, samples)) return true;
        if (_samples.Count != samples.Count) return false;
        for (var i = 0; i < samples.Count; i++)
        {
            var a = _samples[i];
            var b = samples[i];
            if (a.DeviceId != b.DeviceId || a.RawGroup != b.RawGroup || a.Metric != b.Metric ||
                a.DisplayName != b.DisplayName || a.RawName != b.RawName || a.IsDerived != b.IsDerived)
                return false;
        }
        return true;
    }
}
