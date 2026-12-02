using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;

namespace DesktopWinter;

internal sealed class Flake
{
    public double X, Y, Vx, Vy, Radius, AreaDrag, Angle, Spin, Phase, Depth, Opacity;
    public double ScaleX = 1, ScaleY = 1;
    public double SettledThickness, Packing;
    public double Melted;
    public double ImpactFromX, ImpactFromY, ImpactScaleX, ImpactScaleY, PowderLife;
    public bool Compressing;
    public SnowSurface? LayerSurface;
    public double ReleasedTop = double.NaN;
    public bool CanRebound;
    public int Sprite;
    public double GustX, GustY, NoiseTime, NoisePeriod, TargetX, TargetY, Frequency;
    public SnowSurface? SlideSurface;
    public double SlideFromX, SlideFromY, SlideToX, SlideToY, SlideTime, SlideDuration;
    public int SlideColumn;
}

internal sealed class SnowSurface
{
    public const double Cell = 6;
    public Rect Bounds;
    public int Order;
    public bool Active = true;
    public bool SupportsSnow;
    public int MaxDepth;
    public List<Flake>?[] Columns;
    public double[] Heights;
    public double[] PackedDepths;
    public List<SettledFlake>? CachedStamps;
    public bool StampsDirty = true;

    public SnowSurface(Rect bounds, bool supportsSnow, int maxDepth)
    {
        Bounds = bounds;
        SupportsSnow = supportsSnow;
        MaxDepth = maxDepth;
        Columns = new List<Flake>?[supportsSnow ? ColumnCount(bounds) : 0];
        Heights = new double[Columns.Length];
        PackedDepths = new double[Columns.Length];
    }

    public static int ColumnCount(Rect bounds) => Math.Max(1, (int)Math.Ceiling(bounds.Width / Cell));
    public int Index(double x) => Math.Clamp((int)((x - Bounds.Left) / Cell), 0, Columns.Length - 1);
    public double Center(int index) => Math.Min(Bounds.Width - .5, (index + .5) * Cell);
    public double PileTop(int index) => Bounds.Top - DepthAt(index, Center(index));

    public double DepthAt(int index, double localX)
    {
        double depth = Heights[index];
        if (depth == 0) return 0;

        // Keep the texture on the surface and soften only the outline of adjacent columns.
        double left = index > 0 ? Heights[index - 1] : 0;
        double right = index + 1 < Heights.Length ? Heights[index + 1] : 0;
        double offset = Math.Clamp((localX - Center(index)) / Cell, -.5, .5);
        double shift = .12 * (left + right - 2 * depth) + .24 * offset * (right - left);
        return Math.Clamp(depth + Math.Clamp(shift, -.85, .85), 0, MaxDepth);
    }

    public double DisplayY(int index, double localX, double depth)
        => Bounds.Top - depth * DepthAt(index, localX) / Heights[index];

    public double FlakeY(int index, Flake flake)
    {
        double half = flake.Radius * flake.ScaleY * .50;
        return DisplayY(index, flake.X, -flake.Y - half) - half;
    }
}

internal sealed class Simulation
{
    public const int MaxAirborne = 4500, MaxSettled = 10500, MaxSnowStamps = MaxSettled * 3;
    const int MaxMovingSnow = MaxAirborne + MaxSettled;
    const double Step = 1.0 / 120, CollisionBand = 48;
    const double StripWidth = 96;
    const int StripCount = 64, BandCount = 64;
    const int SineSize = 4096;
    static readonly double[] SinTable = CreateSinTable();
    static readonly int[] TypeCounts = { 7, 17, 13, 3 };
    readonly Random rng;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly Dictionary<IntPtr, SnowSurface> surfaces = new();
    readonly List<SnowSurface> ordered = new();
    readonly List<SnowSurface> nextOrder = new();
    readonly List<IntPtr> removed = new();
    readonly List<(int Column, double Y)> excessSnow = new();
    readonly List<SettledFlake> exposedGrains = new();
    double[] packedOutline = Array.Empty<double>(), joinedOutline = Array.Empty<double>();
    readonly List<SnowSurface>[] bands = new List<SnowSurface>[BandCount * StripCount];
    readonly List<SnowSurface>[] occluderCells = new List<SnowSurface>[BandCount * StripCount];
    readonly List<SnowSurface>[] occluderStrips = new List<SnowSurface>[StripCount];
    readonly List<SnowSurface>[] occluderRows = new List<SnowSurface>[BandCount];
    readonly Stack<Flake> pool = new();
    readonly int[] mix = new int[40];
    int mixIndex = 40, settled;
    double last, carry, time, accumulator, powderBudget = 10;
    Point oldMouse = new(-10000, -10000);
    Vector mouseVelocity;
    public readonly List<Flake> Flakes = new(MaxAirborne);
    public int SnowVersion { get; private set; }
    public const int DefaultSnowHeight = 18;
    public int MaxSnowHeight { get; private set; } = DefaultSnowHeight;
    public double Rate = 115;
    public bool MeltSnow;
    double meltCarry;

    public Simulation() : this(new Random()) { }
    internal Simulation(Random random) => rng = random;

    static int Band(double y) => Math.Clamp((int)Math.Floor(y / CollisionBand) + 1, 0, BandCount - 1);
    static int Strip(double x) => Math.Clamp((int)(x / StripWidth), 0, StripCount - 1);

    static double[] CreateSinTable()
    {
        var table = new double[SineSize + 1];
        for (int i = 0; i < SineSize; i++) table[i] = Math.Sin(i * (Math.PI * 2 / SineSize));
        return table;
    }

    // Linear interpolation error is below 3e-7 for this table.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double WindSin(double angle)
    {
        double sample = angle * (SineSize / (Math.PI * 2));
        long floor = (long)Math.Floor(sample);
        int index = (int)(floor & (SineSize - 1));
        return SinTable[index] + (SinTable[index + 1] - SinTable[index]) * (sample - floor);
    }
    double R(double a, double b) => a + rng.NextDouble() * (b - a);
    public void SetSnowHeight(int height)
    {
        height = Math.Clamp(height, 8, 36);
        if (height == MaxSnowHeight) return;
        foreach (var surface in ordered)
        {
            if (height < MaxSnowHeight) ReleaseAboveLimit(surface, height);
            surface.MaxDepth = height;
            surface.StampsDirty = true;
        }
        MaxSnowHeight = height;
        RebuildBands();
        SnowVersion++;
    }

    public void ResetClock()
    {
        last = clock.Elapsed.TotalSeconds;
        accumulator = 0;
        oldMouse = new Point(-10000, -10000);
        mouseVelocity = default;
    }

    public void Clear()
    {
        foreach (var f in Flakes) Recycle(f);
        Flakes.Clear();
        foreach (var surface in ordered)
        {
            foreach (var column in surface.Columns)
            {
                if (column == null) continue;
                foreach (var f in column) Recycle(f);
                column.Clear();
            }
            Array.Clear(surface.Heights);
            Array.Clear(surface.PackedDepths);
            surface.StampsDirty = true;
        }
        settled = 0;
        carry = 0;
        powderBudget = 10;
        meltCarry = 0;
        SnowVersion++;
    }

    bool Exposed(SnowSurface surface, double x, double y)
    {
        if (occluderCells[Strip(x) * BandCount + Band(y)] is not { } candidates) return true;
        foreach (var candidate in candidates)
        {
            if (candidate.Order >= surface.Order) break;
            if (candidate.Bounds.Contains(new Point(x, y))) return false;
        }
        return true;
    }

    internal int OccluderCount(Flake flake) => flake.LayerSurface is SnowSurface layer
        ? Math.Clamp(layer.Order + (layer.Active && flake.SlideSurface == null ? 1 : 0), 0, ordered.Count)
        : 0;

    internal void ClipSnow(Rect sprite, int occluders, List<Rect> visible)
    {
        visible.Clear();
        visible.Add(sprite);
        if (occluders == 0) return;
        int firstStrip = Strip(sprite.Left);
        // Most sprites fit in one strip. Keep Z order for sprites that straddle a boundary.
        int firstBand = Band(sprite.Top);
        bool sameBand = firstBand == Band(sprite.Bottom);
        var candidates = firstStrip == Strip(sprite.Right)
            ? sameBand ? occluderCells[firstStrip * BandCount + firstBand] : occluderStrips[firstStrip]
            : sameBand ? occluderRows[firstBand] : ordered;
        if (candidates == null) return;
        foreach (var candidate in candidates)
        {
            if (candidate.Order >= occluders || visible.Count == 0) return;
            Rect cover = candidate.Bounds;
            if (!cover.IntersectsWith(sprite)) continue;
            for (int i = visible.Count - 1; i >= 0; i--)
            {
                Rect part = visible[i];
                Rect cut = Rect.Intersect(part, cover);
                if (cut.IsEmpty || cut.Width <= 0 || cut.Height <= 0) continue;
                visible[i] = visible[^1];
                visible.RemoveAt(visible.Count - 1);
                if (cut.Top > part.Top) visible.Add(new Rect(part.Left, part.Top, part.Width, cut.Top - part.Top));
                if (cut.Bottom < part.Bottom) visible.Add(new Rect(part.Left, cut.Bottom, part.Width, part.Bottom - cut.Bottom));
                if (cut.Left > part.Left) visible.Add(new Rect(part.Left, cut.Top, cut.Left - part.Left, cut.Height));
                if (cut.Right < part.Right) visible.Add(new Rect(cut.Right, cut.Top, part.Right - cut.Right, cut.Height));
            }
        }
    }

    public void CopySettledTo(List<SettledFlake> destination)
    {
        destination.Clear();
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            var surface = ordered[i];
            if (surface.StampsDirty) BuildStamps(surface);
            if (surface.CachedStamps != null) destination.AddRange(surface.CachedStamps);
        }
    }

    void BuildStamps(SnowSurface surface)
    {
        surface.StampsDirty = false;
        var destination = surface.CachedStamps;
        destination?.Clear();
        exposedGrains.Clear();
        for (int j = 0; j < surface.Columns.Length; j++)
        {
            if (surface.Columns[j] is not { Count: > 0 } column) continue;
            destination ??= surface.CachedStamps = new List<SettledFlake>();
            var profile = BaseProfile(surface, j);
            AddPackedSnow(exposedGrains, surface, j, column.Count, profile);
            foreach (var f in column)
            {
                double opacity = f.Opacity * (1 - SmoothStep(.45, 1, f.Packing)) * MeltOpacity(f);
                if (opacity <= .012) continue;
                double x = surface.Bounds.Left + f.X, y = surface.FlakeY(j, f);
                exposedGrains.Add(new SettledFlake(f, x, y, f.Radius, f.Angle, opacity,
                    f.Sprite, f.ScaleX, f.ScaleY, surface.Order));
            }
        }
        if (destination == null) return;
        if (Array.Exists(surface.PackedDepths, static depth => depth > .10))
            AddCompactedBase(destination, surface);
        destination.AddRange(exposedGrains);
        exposedGrains.Clear();
    }

    static double SmoothBase(SnowSurface surface, int index)
    {
        if ((uint)index >= (uint)surface.PackedDepths.Length || surface.PackedDepths[index] <= .10) return 0;
        double left = index > 0 ? surface.PackedDepths[index - 1] : 0;
        double right = index + 1 < surface.PackedDepths.Length ? surface.PackedDepths[index + 1] : 0;
        return Math.Min(Math.Max(0, surface.Heights[index] - 1.2),
            surface.PackedDepths[index] * .66 + (left + right) * .17);
    }

    static double SmoothStep(double start, double end, double value)
    {
        double t = Math.Clamp((value - start) / (end - start), 0, 1);
        return t * t * (3 - 2 * t);
    }

    readonly record struct SnowBaseProfile(double Width, double Left, double Center, double Right)
    {
        public double At(double localX)
        {
            if (Center <= .10) return 0;
            double offset = Math.Clamp(localX / Width, 0, 1) * 2;
            return offset <= 1 ? Left + (Center - Left) * offset : Center + (Right - Center) * (offset - 1);
        }
    }

    static SnowBaseProfile BaseProfile(SnowSurface surface, int index)
    {
        double center = SmoothBase(surface, index);
        if (center <= .10) return default;
        double left = SmoothBase(surface, index - 1), right = SmoothBase(surface, index + 1);
        double width = Math.Min(SnowSurface.Cell, surface.Bounds.Width - index * SnowSurface.Cell);
        return new SnowBaseProfile(width, left > .10 ? (left + center) * .5 : 0,
            center, right > .10 ? (center + right) * .5 : 0);
    }

    void AddCompactedBase(List<SettledFlake> destination, SnowSurface surface)
    {
        const double sampleWidth = 2;
        var bounds = surface.Bounds;
        int segments = Math.Max(1, (int)Math.Ceiling(bounds.Width / sampleWidth));
        double step = bounds.Width / segments;
        if (packedOutline.Length < segments + 1)
        {
            int capacity = Math.Max(segments + 1, packedOutline.Length * 2);
            packedOutline = new double[capacity];
            joinedOutline = new double[capacity];
        }
        double bottom = bounds.Top + .38;
        int previousColumn = -1;
        SnowBaseProfile profile = default;
        for (int i = 0; i <= segments; i++)
        {
            double localX = i * step;
            int column = surface.Index(bounds.Left + localX);
            if (column != previousColumn)
            {
                profile = BaseProfile(surface, column);
                previousColumn = column;
            }
            joinedOutline[i] = packedOutline[i] = profile.At(localX - column * SnowSurface.Cell);
        }

        foreach (var grain in exposedGrains)
            JoinGrain(grain, surface, bottom, step, segments);

        for (int i = 0; i < segments; i++)
        {
            double x = bounds.Left + i * step;
            double a = joinedOutline[i], b = joinedOutline[i + 1];
            double height = Math.Max(a, b);
            if (height <= .10) continue;
            var span = new CompactedSnowSpan(new Rect(x, bottom - height, step, height), a, b);
            destination.Add(new SettledFlake(null, 0, 0, 0, 0, .97, -1, 1, 1, surface.Order, span));
        }
    }

    void JoinGrain(SettledFlake grain, SnowSurface surface, double bottom, double step, int segments)
    {
        double x = grain.X - surface.Bounds.Left;
        double height = bottom - grain.Y;
        double rx = grain.Radius * grain.ScaleX, ry = grain.Radius * grain.ScaleY;
        double root = height - ry * .84;
        double contact = Math.Max(SamplePacked(x, step, segments),
            Math.Max(SamplePacked(x - rx * .54, step, segments), SamplePacked(x + rx * .54, step, segments)) - .45);
        // Isolated grains keep their gaps. Only extend existing material into a nearby root.
        if (contact <= .10 || root > contact + .85 || height <= contact - ry * .2) return;
        double reach = Math.Max(1.05, rx * 1.24);
        double crest = Math.Min(surface.MaxDepth, height + ry * .12);
        double meltWeight = grain.Flake is Flake resting ? MeltOpacity(resting) : 1;
        int first = Math.Max(0, (int)Math.Ceiling((x - reach) / step));
        int last = Math.Min(segments, (int)Math.Floor((x + reach) / step));
        for (int i = first; i <= last; i++)
        {
            double distance = Math.Abs(i * step - x) / reach;
            double influence = (1 - SmoothStep(0, 1, distance)) * meltWeight;
            double baseDepth = packedOutline[i];
            joinedOutline[i] = Math.Max(joinedOutline[i], baseDepth + (crest - baseDepth) * influence);
        }
    }

    double SamplePacked(double x, double step, int segments)
    {
        double position = Math.Clamp(x / step, 0, segments);
        int i = Math.Min((int)position, segments - 1);
        return packedOutline[i] + (packedOutline[i + 1] - packedOutline[i]) * (position - i);
    }

    void AddPackedSnow(List<SettledFlake> destination, SnowSurface surface, int index, int layers, SnowBaseProfile profile)
    {
        int left = index == 0 ? 0 : surface.Columns[index - 1]?.Count ?? 0;
        int right = index == surface.Columns.Length - 1 ? 0 : surface.Columns[index + 1]?.Count ?? 0;
        int neighbors = Math.Max(left, right);
        if (layers + neighbors < 3) return;
        double x = surface.Bounds.Left + surface.Center(index);

        // Stable positions keep existing snow still while new deposits thicken the layer.
        int stamps = Math.Min(2 * layers, 1 + layers + neighbors / 2);
        double height = surface.Heights[index];
        double edgeBias = Math.Clamp(right - left, -2, 2) * .43;
        for (int j = 0; j < stamps; j++)
        {
            uint seed = unchecked((uint)index * 747796405u + (uint)j * 2891336453u + 277803737u);
            seed = (seed ^ (seed >> 16)) * 2246822519u;
            double offset = ((seed & 255) / 255.0 - .5) * 4.6 + edgeBias;
            double depth = .7 + j * 1.8;
            if (depth > height - .8) break;
            double localX = surface.Center(index) + offset;
            double y = surface.DisplayY(index, localX, depth);
            double alpha = Math.Min(.92, .51 + layers * .058 + neighbors * .024);
            double compacted = profile.At(localX - index * SnowSurface.Cell);
            if (compacted > .10 && surface.Bounds.Top + .38 - y < compacted - 1.5) continue;
            destination.Add(new SettledFlake(null, x + offset, y, 3 + ((seed >> 8) & 7) * .15,
                (seed >> 16) % 360, alpha, 36 + (int)(seed % 12), 1.50, .83, surface.Order));
        }
    }

    public void SetSurfaces(List<SurfaceInfo> snapshot)
    {
        nextOrder.Clear();
        bool changed = false;
        foreach (var info in snapshot)
        {
            if (!surfaces.TryGetValue(info.Id, out var surface))
            {
                surfaces.Add(info.Id, surface = new SnowSurface(info.Bounds, info.SupportsSnow, MaxSnowHeight));
                changed = true;
            }
            else if (surface.Bounds != info.Bounds || surface.SupportsSnow != info.SupportsSnow)
            {
                ChangeSurfaceBounds(surface, info.Bounds, info.SupportsSnow, info.Id != IntPtr.Zero);
                changed = true;
            }

            if (surface.Order != nextOrder.Count)
            {
                surface.StampsDirty = true;
                changed = true;
            }
            surface.Order = nextOrder.Count;
            surface.Active = true;
            nextOrder.Add(surface);
        }
        if (!changed && surfaces.Count == nextOrder.Count) return;

        removed.Clear();
        foreach (var entry in surfaces)
        {
            var surface = entry.Value;
            if (surface.Order < nextOrder.Count && nextOrder[surface.Order] == surface) continue;
            Shed(surface, 0);
            surface.Active = false;
            removed.Add(entry.Key);
        }
        foreach (var id in removed) surfaces.Remove(id);

        ordered.Clear();
        ordered.AddRange(nextOrder);
        RebuildBands();
        SnowVersion++;
    }

    public bool TryUpdateSurfaceBounds(IntPtr id, Rect bounds, out bool changed)
    {
        changed = false;
        if (!surfaces.TryGetValue(id, out var surface)) return false;
        var old = surface.Bounds;
        if ((old.Width >= 50 && old.Height >= 22) != (bounds.Width >= 50 && bounds.Height >= 22)) return false;
        if (old == bounds) return true;

        var before = GetIndexRange(old);
        var after = GetIndexRange(bounds);
        ChangeSurfaceBounds(surface, bounds, surface.SupportsSnow, id != IntPtr.Zero);
        if (before != after)
        {
            IndexSurface(surface, before, false);
            IndexSurface(surface, after, true);
        }
        SnowVersion++;
        changed = true;
        return true;
    }

    void ChangeSurfaceBounds(SnowSurface surface, Rect next, bool supportsSnow, bool canMove)
    {
        var old = surface.Bounds;
        int count = supportsSnow ? SnowSurface.ColumnCount(next) : 0;
        if ((canMove && old.TopLeft != next.TopLeft) || !supportsSnow) Shed(surface, 0);
        else if (next.Width < old.Width)
            Shed(surface, Math.Min(count, (int)(next.Width / SnowSurface.Cell)));
        if (count != surface.Columns.Length)
        {
            Array.Resize(ref surface.Columns, count);
            Array.Resize(ref surface.Heights, count);
            Array.Resize(ref surface.PackedDepths, count);
        }
        surface.Bounds = next;
        surface.SupportsSnow = supportsSnow;
        surface.StampsDirty = true;
    }

    readonly record struct IndexRange(int Left, int Right, int Top, int Bottom, int FirstCollision, int LastCollision);

    IndexRange GetIndexRange(Rect rect) =>
        new(Strip(rect.Left), Strip(rect.Right), Band(rect.Top), Band(rect.Bottom),
            Band(rect.Top - MaxSnowHeight - 1), Band(rect.Top));

    static void ChangeMembership(ref List<SnowSurface> slot, SnowSurface surface, bool add)
    {
        if (!add) { slot?.Remove(surface); return; }
        var list = slot ??= new List<SnowSurface>();
        int index = list.Count;
        while (index > 0 && list[index - 1].Order > surface.Order) index--;
        list.Insert(index, surface);
    }

    void IndexSurface(SnowSurface surface, IndexRange range, bool add)
    {
        for (int y = range.Top; y <= range.Bottom; y++)
            ChangeMembership(ref occluderRows[y], surface, add);
        for (int x = range.Left; x <= range.Right; x++)
        {
            ChangeMembership(ref occluderStrips[x], surface, add);
            for (int y = range.Top; y <= range.Bottom; y++)
                ChangeMembership(ref occluderCells[x * BandCount + y], surface, add);
            if (!surface.SupportsSnow) continue;
            for (int y = range.FirstCollision; y <= range.LastCollision; y++)
                ChangeMembership(ref bands[x * BandCount + y], surface, add);
        }
    }

    void RebuildBands()
    {
        foreach (var band in bands) band?.Clear();
        foreach (var cell in occluderCells) cell?.Clear();
        foreach (var strip in occluderStrips) strip?.Clear();
        foreach (var row in occluderRows) row?.Clear();
        foreach (var surface in ordered)
            IndexSurface(surface, GetIndexRange(surface.Bounds), true);
    }

    static double Thickness(Flake f) => Math.Clamp(f.Radius * f.ScaleY * 1.12, .95, 4.3);

    Flake Pop(SnowSurface surface, int index)
    {
        var column = surface.Columns[index]!;
        var f = column[^1];
        column.RemoveAt(column.Count - 1);
        surface.Heights[index] = Math.Max(0, surface.Heights[index] - f.SettledThickness);
        surface.PackedDepths[index] = Math.Max(0, surface.PackedDepths[index] - PackedVolume(f));
        settled--;
        surface.StampsDirty = true;
        SnowVersion++;
        return f;
    }

    void ReleaseAboveLimit(SnowSurface surface, int limit)
    {
        // Capture the positions before changing the profile so falling snow starts in place.
        excessSnow.Clear();
        for (int i = 0; i < surface.Columns.Length; i++)
        {
            double depth = surface.Heights[i];
            if (depth <= limit || surface.Columns[i] is not { Count: > 0 } column) continue;
            for (int j = column.Count - 1; j >= 0 && depth > limit + 1e-9; j--)
            {
                var f = column[j];
                excessSnow.Add((i, surface.FlakeY(i, f)));
                depth -= f.SettledThickness;
            }
        }
        foreach (var (column, y) in excessSnow)
        {
            var f = Pop(surface, column);
            f.X += surface.Bounds.Left;
            f.Y = y;
            Release(f, surface);
        }
    }

    void Shed(SnowSurface surface, int firstColumn)
    {
        // Contacts already in progress use screen coordinates and must be released too.
        foreach (var f in Flakes)
            if (f.SlideSurface == surface &&
                (firstColumn == 0 || surface.Index(f.X) >= firstColumn || f.SlideColumn >= firstColumn))
                Detach(f, surface);

        // Measure the visible positions before emptying any neighboring column.
        for (int i = firstColumn; i < surface.Columns.Length; i++)
        {
            if (surface.Columns[i] is not { Count: > 0 } column) continue;
            foreach (var f in column)
            {
                f.Y = surface.FlakeY(i, f);
                f.X += surface.Bounds.Left;
            }
        }
        for (int i = firstColumn; i < surface.Columns.Length; i++)
        {
            var column = surface.Columns[i];
            if (column == null || column.Count == 0) continue;
            while (column.Count > 0)
            {
                var f = Pop(surface, i);
                Release(f, surface);
            }
        }
    }

    void Release(Flake f, SnowSurface surface)
    {
        if (Flakes.Count >= MaxMovingSnow) { Recycle(f); return; }
        Detach(f, surface);
        Flakes.Add(f);
    }

    void Detach(Flake f, SnowSurface surface)
    {
        f.SlideSurface = null;
        f.Compressing = false;
        f.LayerSurface = surface;
        f.ReleasedTop = surface.Bounds.Top;
        f.CanRebound = true;
        f.Vx = R(-11, 11);
        f.Vy = R(0, 9);
    }

    int NextSprite()
    {
        if (mixIndex == mix.Length)
        {
            int next = 0;
            for (int type = 0; type < TypeCounts.Length; type++)
                for (int i = 0; i < TypeCounts[type]; i++) mix[next++] = type;
            rng.Shuffle(mix.AsSpan());
            mixIndex = 0;
        }
        return mix[mixIndex++] * 12 + rng.Next(12);
    }

    Flake Create(double x, double y)
    {
        var f = Rent();
        f.Sprite = NextSprite();
        double radius, mass, area;
        switch (f.Sprite / 12)
        {
            case 0: radius = R(.55, 1.4); mass = R(.035, .10); area = R(.65, 1.25); break;
            case 1: radius = R(1.4, 3.1); mass = R(.18, .48); area = R(.9, 1.8); break;
            case 2: radius = R(2.5, 5.2); mass = R(.65, 1.5); area = R(1.4, 2.5); break;
            default: radius = R(1.4, 3.0); mass = R(1.2, 2.4); area = R(.8, 1.5); break;
        }
        f.X = x; f.Y = y; f.Depth = R(.65, 1.2); f.Radius = radius * f.Depth;
        f.AreaDrag = .055 * area / mass;
        f.Angle = R(0, 360); f.Spin = R(-95, 95); f.Phase = R(0, Math.PI * 2);
        f.Opacity = R(.48, .96); f.Vx = R(-25, 25); f.Vy = R(8, 25);
        f.Frequency = R(.55, 2.6); f.NoisePeriod = R(.18, .8);
        f.TargetX = R(-30, 30); f.TargetY = R(-10, 10);
        f.GustX = f.GustY = f.NoiseTime = 0;
        return f;
    }

    Flake Rent()
    {
        var f = pool.TryPop(out var cached) ? cached : new Flake();
        f.ScaleX = f.ScaleY = 1;
        f.Melted = 0;
        f.PowderLife = 0;
        f.Compressing = false;
        f.LayerSurface = null;
        f.ReleasedTop = double.NaN;
        f.CanRebound = false;
        return f;
    }

    void Recycle(Flake f)
    {
        f.SlideSurface = null;
        f.LayerSurface = null;
        if (pool.Count < MaxAirborne) pool.Push(f);
    }

    void RemoveAirborne(int index)
    {
        int lastIndex = Flakes.Count - 1;
        Flakes[index] = Flakes[lastIndex];
        Flakes.RemoveAt(lastIndex);
    }

    public void Update(double width, double height, Point mouse)
    {
        double now = clock.Elapsed.TotalSeconds;
        Advance(width, height, mouse, last == 0 ? 1.0 / 60 : Math.Clamp(now - last, 0, .067));
        last = now;
    }

    internal void Advance(double width, double height, Point mouse, double elapsed)
    {
        if (elapsed <= 0) return;
        Vector delta = mouse - oldMouse;
        oldMouse = mouse;
        double keep = Math.Exp(-elapsed * 17.25);
        if (delta.LengthSquared < 90000)
        {
            var target = delta / elapsed;
            if (target.LengthSquared > 810000) target *= 900 / target.Length;
            mouseVelocity = mouseVelocity * keep + target * (1 - keep);
        }
        else mouseVelocity *= keep;

        accumulator += elapsed;
        while (accumulator + 1e-9 >= Step)
        {
            accumulator -= Step;
            SimulateStep(width, height, mouse);
        }
        if (MeltSnow && Rate <= 45 && settled > 0)
        {
            meltCarry += elapsed;
            if (meltCarry >= .5)
            {
                MeltExposed(meltCarry);
                meltCarry = 0;
            }
        }
        else meltCarry = 0;
    }

    static double MeltOpacity(Flake flake) => flake.Melted <= .56 ? 1 : 1 - SmoothStep(.56, 1, flake.Melted);

    void MeltExposed(double elapsed)
    {
        bool faded = false;
        foreach (var surface in ordered)
        {
            for (int i = 0; i < surface.Columns.Length; i++)
            {
                if (surface.Columns[i] is not { Count: > 0 } column) continue;
                var f = column[^1];
                double lifetime = 45 + f.Radius * 6 + f.Packing * 160;
                f.Melted += elapsed / lifetime;
                if (f.Melted >= 1) Recycle(Pop(surface, i));
                else if (f.Melted > .56 && f.Packing < 1)
                {
                    surface.StampsDirty = true;
                    faded = true;
                }
            }
        }
        if (faded) SnowVersion++;
    }

    void SimulateStep(double width, double height, Point mouse)
    {
        time += Step;
        powderBudget = Math.Min(10, powderBudget + Step * 18);
        carry += Rate * Step;
        int count = (int)carry;
        carry -= count;
        for (int i = 0; i < count && Flakes.Count < MaxAirborne; i++)
            Flakes.Add(Create(R(-50, width + 50), R(-25, -3)));

        double wind = 18 * Math.Sin(time * .29), verticalPhase = time * .47;
        double crossPhase = time * .63, gustPhase = time * .41;
        const double gustBlend = .0327838995179941; // 1 - exp(-4 * Step)
        bool mouseMoving = mouseVelocity.LengthSquared > .1;
        for (int i = Flakes.Count - 1; i >= 0; i--)
        {
            var f = Flakes[i];
            if (f.SlideSurface is SnowSurface slide)
            {
                if (AdvanceSlide(f, slide)) RemoveAirborne(i);
                continue;
            }

            double ox = f.X, oy = f.Y;
            if (f.PowderLife > 0)
            {
                f.PowderLife -= Step;
                if (f.PowderLife <= 0)
                {
                    RemoveAirborne(i);
                    Recycle(f);
                    continue;
                }
                f.Opacity = Math.Min(f.Opacity, f.PowderLife * 2);
                f.Vx += (wind - f.Vx) * Step * 1.8;
                f.Vy = Math.Min(112, f.Vy + 165 * Step);
                f.X += f.Vx * Step;
                f.Y += f.Vy * Step;
                f.Angle += f.Spin * Step;
                if (f.Y > height)
                {
                    Recycle(f);
                    RemoveAirborne(i);
                }
                else if (Hit(f, ox, oy)) RemoveAirborne(i);
                continue;
            }
            f.NoiseTime += Step;
            if (f.NoiseTime >= f.NoisePeriod)
            {
                f.NoiseTime = 0;
                f.NoisePeriod = R(.18, .85);
                f.TargetX = R(-42, 42); f.TargetY = R(-14, 14);
            }
            f.GustX += (f.TargetX - f.GustX) * gustBlend;
            f.GustY += (f.TargetY - f.GustY) * gustBlend;
            double wx = wind + 18 * WindSin(oy * .009 + crossPhase)
                + 12 * WindSin(ox * .007 - oy * .004 - gustPhase) + f.GustX
                + 13 * WindSin(time * f.Frequency + f.Phase);
            double wy = 8 * WindSin(ox * .012 + verticalPhase) + f.GustY;
            if (mouseMoving)
            {
                double mx = ox - mouse.X, my = oy - mouse.Y, distance = mx * mx + my * my;
                if (distance < 40000)
                {
                    double influence = Math.Exp(-distance / 4200) * .38;
                    wx += mouseVelocity.X * influence;
                    wy += mouseVelocity.Y * influence;
                }
            }
            double rx = f.Vx - wx, ry = f.Vy - wy;
            double drag = f.AreaDrag * (1 + .22 * WindSin(f.Angle * (Math.PI / 90) + f.Phase))
                * Math.Sqrt(rx * rx + ry * ry);
            f.Vx -= Math.Clamp(drag * rx, -3000, 3000) * Step;
            f.Vy += (220 - Math.Clamp(drag * ry, -3000, 3000)) * Step;
            f.X += f.Vx * Step * f.Depth;
            f.Y += f.Vy * Step * f.Depth;
            f.Angle += f.Spin * Step;

            if (f.Y >= oy && Hit(f, ox, oy)) { RemoveAirborne(i); continue; }
            if (f.Y > height + 30 || f.Y < -120 || f.X < -150 || f.X > width + 150)
            {
                RemoveAirborne(i);
                Recycle(f);
            }
        }
    }

    bool Hit(Flake f, double ox, double oy)
    {
        double foot = f.Radius * f.ScaleY;
        double previous = oy + foot, current = f.Y + foot;
        SnowSurface? best = null;
        double first = double.PositiveInfinity, landingX = 0;
        int columnStart = Strip(f.X) * BandCount;
        int end = columnStart + Band(current);
        for (int band = columnStart + Band(previous - 1); band <= end; band++)
        {
            if (bands[band] is not { } candidates) continue;
            foreach (var surface in candidates)
            {
                if (surface == f.LayerSurface && surface.Bounds.Top <= f.ReleasedTop + 1) continue;
                var r = surface.Bounds;
                if (f.X < r.Left || f.X >= r.Right || previous > r.Top + 1 || current < r.Top - MaxSnowHeight - 1) continue;
                double top = ContactTop(surface, f.X, f.Radius * f.ScaleX);
                if (previous > top + 1 || current < top) continue;
                double fraction = Math.Clamp((top - previous) / Math.Max(.0001, current - previous), 0, 1);
                if (fraction > first || (fraction == first && best != null && surface.Order >= best.Order)) continue;
                double x = ox + (f.X - ox) * fraction;
                if (x < r.Left || x >= r.Right || !Exposed(surface, x, r.Top + .5)) continue;
                first = fraction; best = surface; landingX = x;
            }
        }
        if (best == null) return false;
        if (f.PowderLife > 0)
        {
            Recycle(f);
            return true;
        }

        int column = best.Index(landingX);
        f.X = landingX;
        f.Y = ContactTop(best, landingX, f.Radius * f.ScaleX) - foot;
        if (f.CanRebound && f.Vy > 55)
        {
            f.CanRebound = false;
            f.LayerSurface = best;
            f.ReleasedTop = double.NaN;
            f.Y -= .35;
            f.Vy *= -.27;
            f.Vx *= .67;
            return false;
        }
        f.CanRebound = false;
        f.ReleasedTop = double.NaN;
        f.LayerSurface = best;
        var contact = ContactShape(f, best, column);
        if (contact.width > f.ScaleX + .015)
        {
            BeginCompression(f, best, column, contact.width, contact.height);
            return false;
        }
        return FinishContact(f, best, column);
    }

    static double ContactTop(SnowSurface surface, double x, double reach)
    {
        int column = surface.Index(x);
        double height = surface.DepthAt(column, x - surface.Bounds.Left);
        double center = surface.Bounds.Left + surface.Center(column);
        int neighbor = column + (x < center ? -1 : 1);
        if (surface.Heights[column] == 0 && neighbor >= 0 && neighbor < surface.Columns.Length)
        {
            double fromBoundary = Math.Abs(x - center) - SnowSurface.Cell / 2;
            double overlap = Math.Clamp(1 + fromBoundary / Math.Max(1.8, reach), 0, 1);
            height = surface.DepthAt(neighbor, surface.Center(neighbor)) * overlap * .58;
        }
        return surface.Bounds.Top - height;
    }

    static (double width, double height) ContactShape(Flake f, SnowSurface surface, int column)
    {
        bool clump = f.Sprite / 12 == 2 || f.Radius >= 3.5;
        double own = surface.Heights[column];
        double adjacent = 0;
        if (column > 0) adjacent = surface.Heights[column - 1];
        if (column + 1 < surface.Heights.Length) adjacent = Math.Max(adjacent, surface.Heights[column + 1]);
        double bonding = Math.Clamp((own + adjacent * .33) / 5, 0, 1);
        if (clump)
        {
            double impact = Math.Clamp(f.Vy / 150, 0, 1);
            return (1.32 + .18 * impact + .12 * bonding, .61 - .15 * impact - .04 * bonding);
        }
        return (1 + .30 * bonding, 1 - .32 * bonding);
    }

    void BeginCompression(Flake f, SnowSurface surface, int column, double width, double height)
    {
        f.ImpactFromX = f.ScaleX;
        f.ImpactFromY = f.ScaleY;
        f.ImpactScaleX = width;
        f.ImpactScaleY = Math.Min(height, f.ScaleY);
        f.Compressing = true;
        f.LayerSurface = surface;
        f.SlideSurface = surface;
        f.SlideColumn = column;
        f.SlideFromX = f.X - surface.Bounds.Left;
        f.SlideFromY = f.Y - surface.Bounds.Top;
        f.SlideToX = f.SlideFromX + (surface.Center(column) - f.SlideFromX) * .32;
        f.SlideTime = 0;
        f.SlideDuration = .075;
    }

    bool FinishContact(Flake f, SnowSurface best, int column)
    {
        int downhill = Downhill(best, column, f);
        if (downhill != column)
        {
            BeginSlide(f, best, downhill);
            return false;
        }
        if (CanSettle(best, column, f)) Settle(f, best, column);
        else Recycle(f);
        return true;
    }

    static bool HasRoom(SnowSurface surface, int column, Flake f)
        => surface.Heights[column] + Thickness(f) <= surface.MaxDepth;

    bool CanSettle(SnowSurface surface, int column, Flake f)
        => settled < MaxSettled && HasRoom(surface, column, f);

    int Downhill(SnowSurface surface, int column, Flake f)
    {
        double height = surface.Heights[column];
        bool full = !HasRoom(surface, column, f);
        // Repose threshold prevents every flake from rolling away from a gentle pile.
        double required = full ? .1 : 4.5 + f.Radius * .45;
        int direction = f.Vx < 0 ? -1 : 1;
        int best = column;
        for (int side = 0; side < 2; side++, direction = -direction)
        {
            int neighbor = column + direction;
            bool outside = neighbor < 0 || neighbor >= surface.Columns.Length;
            if (outside && surface.Order == ordered.Count - 1) continue; // The screen floor has no ledge.
            if (!outside && !HasRoom(surface, neighbor, f)) continue;
            double drop = height - (outside ? 2 : surface.Heights[neighbor]);
            if (drop <= required) continue;
            required = drop;
            best = neighbor;
        }
        return best;
    }

    void Settle(Flake f, SnowSurface surface, int index)
    {
        var column = surface.Columns[index] ??= new List<Flake>(7);
        double left = index * SnowSurface.Cell, right = Math.Min(surface.Bounds.Width, left + SnowSurface.Cell);
        f.X = Math.Clamp(f.X - surface.Bounds.Left, left, Math.Max(left, right - .01));
        f.Y = -surface.Heights[index] - f.Radius * f.ScaleY * .50;
        f.SlideSurface = null;
        f.Packing = 0;
        f.SettledThickness = Thickness(f);
        column.Add(f);
        surface.Heights[index] += f.SettledThickness;
        if (surface.Heights[index] > 5) CompactColumn(surface, index, column);
        settled++;
        surface.StampsDirty = true;
        SnowVersion++;
        if (surface.Order < ordered.Count - 1 && surface.Heights[index] >= 4.5 && rng.NextDouble() < .28)
        {
            int side = index == 0 ? -1 : index == surface.Columns.Length - 1 ? 1 : 0;
            if (side != 0)
            {
                double edge = side < 0 ? surface.Bounds.Left : surface.Bounds.Right;
                if (Exposed(surface, edge, surface.Bounds.Top + .5))
                    ReleasePowder(surface, edge, surface.Bounds.Top - surface.Heights[index] * .38, side, 2);
            }
        }
        ReleaseUnstableNeighbor(surface, index);
    }

    static double PackedVolume(Flake f) => f.SettledThickness * Math.Clamp((f.Packing - .18) / .72, 0, 1);

    static void CompactColumn(SnowSurface surface, int index, List<Flake> column)
    {
        double stillAbove = surface.Heights[index], depth = 0, packed = 0;
        foreach (var f in column)
        {
            stillAbove -= f.SettledThickness;
            double pressure = Math.Clamp((stillAbove - 3.5) / 6, 0, 1);
            f.Packing = Math.Max(f.Packing, pressure);
            f.SettledThickness = Thickness(f) * (1 - .36 * f.Packing);
            f.Y = -depth - f.Radius * f.ScaleY * .50;
            depth += f.SettledThickness;
            packed += PackedVolume(f);
        }
        surface.Heights[index] = depth;
        surface.PackedDepths[index] = packed;
    }

    void ReleaseUnstableNeighbor(SnowSurface surface, int impact)
    {
        if (Flakes.Count >= MaxAirborne) return;
        int first = Math.Max(0, impact - 1), last = Math.Min(surface.Columns.Length - 1, impact + 1);
        for (int column = first; column <= last; column++)
        {
            if (column == impact || surface.Columns[column] is not { Count: >= 3 } stack) continue;
            var resting = stack[^1];
            int target = Downhill(surface, column, resting);
            if (target == column) continue;
            double support = target < 0 || target >= surface.Columns.Length ? 2 : surface.Heights[target];
            if (surface.Heights[column] - support < 8.5) continue;

            double y = surface.FlakeY(column, resting);
            var flake = Pop(surface, column);
            flake.X += surface.Bounds.Left;
            flake.Y = y;
            BeginSlide(flake, surface, target);
            Flakes.Add(flake);
            return;
        }
    }

    void BeginSlide(Flake f, SnowSurface surface, int target)
    {
        bool outside = target < 0 || target >= surface.Columns.Length;
        int source = surface.Index(f.X);
        if (!outside && source != target && surface.Heights[source] - surface.Heights[target] >= 7
            && Exposed(surface, f.X, surface.Bounds.Top + .5))
        {
            int direction = Math.Sign(target - source);
            double boundary = surface.Bounds.Left + Math.Max(source, target) * SnowSurface.Cell;
            ReleasePowder(surface, boundary, surface.PileTop(source) + 1.5, direction, 2);
        }
        f.Compressing = false;
        f.LayerSurface = surface;
        f.SlideSurface = surface;
        f.SlideColumn = target;
        f.SlideFromX = f.X - surface.Bounds.Left;
        f.SlideFromY = f.Y - surface.Bounds.Top;
        f.SlideToX = outside ? (target < 0 ? -f.Radius : surface.Bounds.Width + f.Radius) : surface.Center(target);
        f.SlideToY = outside ? f.Radius * .8 : surface.PileTop(target) - surface.Bounds.Top - f.Radius * f.ScaleY * .50;
        f.SlideTime = 0;
        f.SlideDuration = .11 + Math.Abs(f.SlideToX - f.SlideFromX) / 75;
    }

    bool AdvanceSlide(Flake f, SnowSurface surface)
    {
        if (!surface.Active)
        {
            f.SlideSurface = null;
            f.Compressing = false;
            f.Vy = 35;
            return false;
        }
        f.SlideTime += Step;
        double t = Math.Min(1, f.SlideTime / f.SlideDuration);
        if (f.Compressing)
        {
            double progress = 1 - (1 - t) * (1 - t);
            int contact = surface.Index(surface.Bounds.Left + f.SlideToX);
            f.ScaleX = f.ImpactFromX + (f.ImpactScaleX - f.ImpactFromX) * progress;
            f.ScaleY = f.ImpactFromY + (f.ImpactScaleY - f.ImpactFromY) * progress;
            f.X = surface.Bounds.Left + f.SlideFromX + (f.SlideToX - f.SlideFromX) * progress;
            double rest = surface.PileTop(contact) - surface.Bounds.Top - f.Radius * f.ScaleY * .50;
            f.Y = surface.Bounds.Top + f.SlideFromY + (rest - f.SlideFromY) * progress;
            if (t < 1) return false;
            f.Compressing = false;
            f.SlideSurface = null;
            return FinishContact(f, surface, contact);
        }
        double ease = t * (.45 + .55 * t);
        f.X = surface.Bounds.Left + f.SlideFromX + (f.SlideToX - f.SlideFromX) * ease;
        f.Y = surface.Bounds.Top + f.SlideFromY + (f.SlideToY - f.SlideFromY) * ease;
        f.Angle += Math.Sign(f.SlideToX - f.SlideFromX) * 100 * Step;
        if (t < 1) return false;

        int column = f.SlideColumn;
        if (column >= 0 && column < surface.Columns.Length)
        {
            int next = Downhill(surface, column, f);
            if (next != column) { BeginSlide(f, surface, next); return false; }
            if (CanSettle(surface, column, f)) Settle(f, surface, column);
            else Recycle(f);
            return true;
        }

        f.SlideSurface = null;
        int side = Math.Sign(f.SlideToX - f.SlideFromX);
        f.Vx = side * (28 + Math.Abs(f.Vx) * .35);
        f.Vy = 34;
        if (Exposed(surface, f.X, surface.Bounds.Top + .5))
            ReleasePowder(surface, f.X, f.Y, side, Math.Clamp((int)Math.Round(f.Radius), 2, 5));
        return false;
    }

    void ReleasePowder(SnowSurface surface, double x, double y, int side, int count)
    {
        for (int j = 0; j < count && powderBudget >= 1 && Flakes.Count < MaxAirborne; j++)
        {
            powderBudget--;
            var grain = Rent();
            grain.LayerSurface = surface;
            grain.X = x + side * R(.8, 4.2);
            grain.Y = y + R(-2, 4);
            grain.Vx = side * R(9, 32);
            grain.Vy = R(13, 44);
            grain.Radius = R(.45, 1.0);
            grain.ScaleX = R(.85, 1.10);
            grain.ScaleY = R(.8, 1.08);
            grain.Opacity = R(.48, .85);
            grain.Sprite = rng.Next(12);
            grain.Angle = R(0, 360);
            grain.Spin = R(-155, 155);
            grain.PowderLife = R(.8, 1.8);
            Flakes.Add(grain);
        }
    }
}

internal readonly record struct CompactedSnowSpan(Rect Bounds, double LeftDepth, double RightDepth);

internal readonly record struct SettledFlake(Flake? Flake, double X, double Y, double Radius,
    double Angle, double Opacity, int Sprite, double ScaleX, double ScaleY, int Occluders,
    CompactedSnowSpan? Base = null)
{
    public const double SpritePadding = 1.45;

    public static Rect SpriteBounds(double x, double y, double radius, double scaleX, double scaleY)
    {
        double size = radius * 2.7 * SpritePadding;
        double width = size * scaleX, height = size * scaleY;
        return new Rect(x - width / 2, y - height / 2, width, height);
    }
}
