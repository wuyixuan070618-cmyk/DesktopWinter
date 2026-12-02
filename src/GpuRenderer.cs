using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;

namespace DesktopWinter;

// Native code owns all Direct3D resources. WPF supplies the particle positions and sprites.
internal sealed class GpuRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Instance
    {
        public float X, Y, W, H, Angle, Alpha, Sprite, Padding;
        public float Left, Top, Right, Bottom;
    }

    readonly List<Instance> airborne = new(Simulation.MaxAirborne);
    readonly List<Instance> settled = new(Simulation.MaxSnowStamps);
    readonly List<Rect> clips = new();
    readonly List<SettledFlake> visibleSnow = new(Simulation.MaxSnowStamps);
    readonly int pixelWidth, pixelHeight;
    int snowVersion = -1;
    bool timerResolution;
    IntPtr handle;
    public IntPtr Hwnd { get; private set; }
    public bool Visible => handle != IntPtr.Zero && SnowVisible(handle) != 0;

    public GpuRenderer(int width, int height)
    {
        pixelWidth = width;
        pixelHeight = height;
        var sprites = SnowView.BuildSprites();
        var bytes = new byte[48 * 64 * 64 * 4];
        for (int i = 0; i < 48; i++) sprites[i].CopyPixels(bytes, 64 * 4, i * 64 * 64 * 4);
        int hr = SnowCreate(width, height, bytes, out handle, out var window);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        Hwnd = window;
        timerResolution = timeBeginPeriod(1) == 0;
    }

    public void Show(bool visible) => SnowShow(handle, visible ? 1 : 0);

    void AddSprite(List<Instance> target, Simulation simulation, int occluders,
        double x, double y, double radius, double angle, double opacity,
        int sprite, double scaleX, double scaleY, double sx, double sy)
    {
        double diameter = radius * 2.7;
        var item = new Instance
        {
            X = (float)(x * sx), Y = (float)(y * sy),
            W = (float)(diameter * scaleX * sx), H = (float)(diameter * scaleY * sy),
            Angle = (float)(angle * (Math.PI / 180)), Alpha = (float)opacity, Sprite = sprite
        };
        // The largest projection of the rotated unit quad is sqrt(2) times its half-size.
        float extentX = item.W * .71f, extentY = item.H * .71f;
        if (item.X + extentX <= 0 || item.Y + extentY <= 0 ||
            item.X - extentX >= pixelWidth || item.Y - extentY >= pixelHeight) return;
        var bounds = occluders == 0 ? Rect.Empty : SettledFlake.SpriteBounds(x, y, radius, scaleX, scaleY);
        AddClipped(target, simulation, item, bounds, occluders, sx, sy);
    }

    void AddCompactedSnow(Simulation simulation, CompactedSnowSpan snow, double alpha, int occluders, double sx, double sy)
    {
        var bounds = snow.Bounds;
        if (bounds.Right <= 0 || bounds.Bottom <= 0 || bounds.Left * sx >= pixelWidth || bounds.Top * sy >= pixelHeight) return;
        var instance = new Instance
        {
            X = (float)((bounds.Left + bounds.Width * .5) * sx), Y = (float)(bounds.Bottom * sy),
            W = (float)(bounds.Width * sx), H = (float)(bounds.Height * sy),
            Angle = (float)(snow.LeftDepth * sy), Padding = (float)(snow.RightDepth * sy),
            Alpha = (float)alpha, Sprite = -1
        };
        AddClipped(settled, simulation, instance, bounds, occluders, sx, sy);
    }

    void AddClipped(List<Instance> target, Simulation simulation, Instance item, Rect bounds,
        int occluders, double sx, double sy)
    {
        if (occluders == 0)
        {
            item.Left = item.Top = -1e6f;
            item.Right = item.Bottom = 1e6f;
            target.Add(item);
            return;
        }
        simulation.ClipSnow(bounds, occluders, clips);
        foreach (var region in clips)
        {
            item.Left = (float)(region.Left * sx);
            item.Top = (float)(region.Top * sy);
            item.Right = (float)(region.Right * sx);
            item.Bottom = (float)(region.Bottom * sy);
            if (item.Right <= 0 || item.Bottom <= 0 || item.Left >= pixelWidth || item.Top >= pixelHeight) continue;
            target.Add(item);
        }
    }

    public unsafe bool Draw(Simulation simulation, double sx, double sy)
    {
        if (SnowReady(handle) == 0) return false;
        if (snowVersion != simulation.SnowVersion)
        {
            simulation.CopySettledTo(visibleSnow);
            settled.Clear();
            foreach (var flake in visibleSnow)
            {
                if (flake.Base is CompactedSnowSpan span)
                    AddCompactedSnow(simulation, span, flake.Opacity, flake.Occluders, sx, sy);
                else
                    AddSprite(settled, simulation, flake.Occluders, flake.X, flake.Y, flake.Radius, flake.Angle,
                        flake.Opacity, flake.Sprite, flake.ScaleX, flake.ScaleY, sx, sy);
            }
            fixed (Instance* buffer = CollectionsMarshal.AsSpan(settled))
            {
                int result = SnowSettle(handle, buffer, settled.Count);
                if (result < 0) Marshal.ThrowExceptionForHR(result);
            }
            snowVersion = simulation.SnowVersion;
        }

        airborne.Clear();
        foreach (var flake in simulation.Flakes)
            if (flake.LayerSurface != null)
                AddSprite(airborne, simulation, simulation.OccluderCount(flake), flake.X, flake.Y, flake.Radius,
                    flake.Angle, flake.Opacity, flake.Sprite, flake.ScaleX, flake.ScaleY, sx, sy);
        foreach (var flake in simulation.Flakes)
            if (flake.LayerSurface == null)
                AddSprite(airborne, simulation, 0, flake.X, flake.Y, flake.Radius, flake.Angle,
                    flake.Opacity, flake.Sprite, flake.ScaleX, flake.ScaleY, sx, sy);
        fixed (Instance* buffer = CollectionsMarshal.AsSpan(airborne))
        {
            int hr = SnowDraw(handle, buffer, airborne.Count);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            return hr == 0;
        }
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            SnowDestroy(handle);
            handle = IntPtr.Zero;
            Hwnd = IntPtr.Zero;
        }
        if (timerResolution)
        {
            timeEndPeriod(1);
            timerResolution = false;
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint period);
    const string Dll = "SnowGpu.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int SnowCreate(int width, int height, [In] byte[] pixels, out IntPtr renderer, out IntPtr hwnd);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int SnowReady(IntPtr renderer);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern unsafe int SnowSettle(IntPtr renderer, Instance* data, int count);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern unsafe int SnowDraw(IntPtr renderer, Instance* data, int count);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void SnowShow(IntPtr renderer, int visible);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int SnowVisible(IntPtr renderer);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern void SnowDestroy(IntPtr renderer);
}
