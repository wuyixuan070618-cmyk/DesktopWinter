using System;
using System.Diagnostics;

namespace DesktopWinter;

internal sealed class DragCadence
{
    readonly double[] gaps = new double[2048];
    readonly double[] sorted = new double[2048];
    int cursor, count, skipped;
    long last;
    public bool Active { get; private set; }

    public void Begin()
    {
        Active = true;
        cursor = count = skipped = 0;
        last = 0;
    }

    public void End() => Active = false;

    public void Observe(long timestamp)
    {
        if (!Active) return;
        if (last != 0)
        {
            gaps[cursor] = Stopwatch.GetElapsedTime(last, timestamp).TotalMilliseconds;
            cursor = (cursor + 1) % gaps.Length;
            count = Math.Min(count + 1, gaps.Length);
        }
        last = timestamp;
    }

    public void Skip() { if (Active) skipped++; }

    public (int Count, double P95, double Worst, int Skipped) Read()
    {
        if (count == 0) return (0, 0, 0, skipped);
        Array.Copy(gaps, sorted, count);
        Array.Sort(sorted, 0, count);
        return (count, sorted[(int)Math.Ceiling(count * .95) - 1], sorted[count - 1], skipped);
    }
}
