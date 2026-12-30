namespace OiGame.Lighting;

public enum SegmentDirection { Horizontal, Vertical, Custom }
public sealed record SpaceSegment(DeviceKey Device, int ChannelIndex, SegmentDirection Direction, double Column, double Row, int Count = 1);
public sealed record SpaceLayoutResult(int Width, int Height, IReadOnlyList<ChannelConfiguration> Channels);
public static class SpaceLayout
{
    /// <summary>Preserves the documented vertical algorithm, then normalizes into the native canvas.</summary>
    public static SpaceLayoutResult Build(IEnumerable<SpaceSegment> segments)
    {
        var points = new Dictionary<(DeviceKey Device, int Channel), List<LedPoint>>();
        foreach (var segment in segments)
        {
            if (!double.IsFinite(segment.Column) || !double.IsFinite(segment.Row) || segment.Column < 0 || segment.Row < 0 || segment.Column > 99 || segment.Row > 99 || segment.Count is < 1 or > 100 || !Enum.IsDefined(segment.Direction)) throw new ArgumentException("空间片段的坐标或灯珠数无效。");
            if (segment.Direction == SegmentDirection.Custom && segment.Count != 1) throw new ArgumentException("每个自定义片段描述一个坐标。");
            var key = (segment.Device, segment.ChannelIndex);
            if (!points.TryGetValue(key, out var list)) points[key] = list = [];
            for (var i = 0; i < segment.Count; i++)
            {
                // UI uses the documented 100 - row transform; out-of-grid 100 is rejected.
                var point = segment.Direction switch
                {
                    SegmentDirection.Horizontal => new LedPoint((int)segment.Column + i, 100 - (int)segment.Row),
                    SegmentDirection.Vertical => new LedPoint((int)segment.Column, 100 - (int)(segment.Row + segment.Count) + i),
                    _ => new LedPoint((int)segment.Column, 100 - (int)segment.Row)
                };
                if (point.X is < 0 or > 99 || point.Y is < 0 or > 99) throw new ArgumentException("生成坐标超出 0..99；边界 100 不会传给原生数组。");
                list.Add(point);
            }
            if (list.Count > 100) throw new ArgumentException("同一通道累计灯珠数超过 100。");
        }
        if (points.Count == 0) throw new ArgumentException("空间布局为空。");
        var all = points.Values.SelectMany(p => p).ToArray();
        var minX = all.Min(p => p.X); var minY = all.Min(p => p.Y);
        return new(Math.Max(20, all.Max(p => p.X) - minX + 1), Math.Max(11, all.Max(p => p.Y) - minY + 1), Array.AsReadOnly(points.Select(pair => new ChannelConfiguration
        {
            Device = pair.Key.Device, ChannelIndex = pair.Key.Channel, Length = pair.Value.Count,
            Points = Array.AsReadOnly(pair.Value.Select(p => new LedPoint(p.X - minX, p.Y - minY)).ToArray())
        }).ToArray()));
    }
}
