using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Diagnostics;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace DesktopWinter;
internal static class Program
{
    [STAThread] public static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new SnowWindow();
        app.Run(window);
    }
}
internal sealed class SnowWindow : Window
{
    readonly SnowView view = new();
    readonly Forms.NotifyIcon tray = new();
    readonly DispatcherTimer scan = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(24) };
    readonly DispatcherTimer frame = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1000.0/60) };
    readonly DispatcherTimer status = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer fullscreenCheck = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(225) };
    readonly DragCadence dragCadence = new();
    readonly Forms.ToolStripMenuItem dragStats = new("拖窗帧间隔 / Drag cadence") { Enabled = false };
    readonly Stopwatch meter = Stopwatch.StartNew();
    readonly Forms.ToolStripMenuItem stats = new("Starting...") { Enabled = false };
    int frameCount, requestedFps, activeFps, submitted, dropped;
    double renderMs, worstGap, lastFrameTime;
    readonly Forms.ToolStripMenuItem renderer=new("Renderer / 渲染方式");
    GpuRenderer? gpu; double width,height,sx=1,sy=1,nextFrame; bool scanning, initialized;
    readonly bool useGpu = !Array.Exists(Environment.GetCommandLineArgs(), x=>x=="--wpf");
    static readonly int[] SnowHeights = { 8, 12, 18, 26, 36 };
    static readonly string HeightPreference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopWinter", "snow-height.txt");
    double updateMs;
    IntPtr hwnd;
    HwndSource? overlaySource;
    Native.WindowChanges? windowChanges;
    readonly HashSet<IntPtr> movedWindows = new();
    readonly HashSet<IntPtr> retryMoves = new();
    readonly HashSet<IntPtr> movesDuringScan = new();
    bool windowsDirty = true;
    long nextWindowRefresh;
    bool paused, manualPause, fullscreenPause, pauseForFullscreen, hotkeyRegistered;
    long fullscreenHoldUntil;
    public SnowWindow()
    {
        pauseForFullscreen = ReadToggle("fullscreen-pause.txt", true);
        view.Simulation.MeltSnow = ReadToggle("melt-snow.txt", false);
        view.FrameRendered = () => { if (!paused && gpu == null) dragCadence.Observe(Stopwatch.GetTimestamp()); };
        Title = "Desktop Winter"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true;
        ShowInTaskbar = false; ShowActivated = false; Left = 0; Top = 0;
        Width = SystemParameters.PrimaryScreenWidth; Height = SystemParameters.PrimaryScreenHeight;
        Content = view; IsHitTestVisible = false;
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeOverlay(hwnd);
            overlaySource = HwndSource.FromHwnd(hwnd);
            overlaySource?.AddHook(WindowMessage);
            hotkeyRegistered = Native.RegisterPauseHotKey(hwnd);
        };
        Loaded += (_, _) => {
            if(initialized)return;initialized=true;
            width=ActualWidth; height=ActualHeight; var dpi=VisualTreeHelper.GetDpi(this); sx=dpi.DpiScaleX;sy=dpi.DpiScaleY;
            if(useGpu){try{gpu=new GpuRenderer((int)Math.Round(width*sx),(int)Math.Round(height*sy)); Hide(); renderer.Enabled=false;}
                catch(Exception ex){gpu?.Dispose();gpu=null;LogError(ex);}}
            windowChanges = new Native.WindowChanges(WindowChanged, DragChanged);
            ApplyFrameRate();
            RefreshFullscreen();
            ApplyPause(force: true);
            if (pauseForFullscreen) fullscreenCheck.Start();
            status.Start();
        };
        frame.Tick += Render;
        status.Tick += (_, _) => UpdateStatus();
        scan.Tick += (_, _) => Scan();
        fullscreenCheck.Tick += (_, _) => RefreshFullscreen();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Light snow / 小雪", null, (_, _) => view.Simulation.Rate = 45);
        menu.Items.Add("Normal / 中雪", null, (_, _) => view.Simulation.Rate = 115);
        menu.Items.Add("Heavy snow / 大雪", null, (_, _) => view.Simulation.Rate = 280);
        menu.Items.Add("Stop snowfall / 停雪", null, (_, _) => view.Simulation.Rate = 0);
        AddHeightMenu(menu);
        var melting = new Forms.ToolStripMenuItem("小雪或停雪时缓慢消融 / Slow melt") { Checked = view.Simulation.MeltSnow, CheckOnClick = true };
        melting.CheckedChanged += (_, _) =>
        {
            view.Simulation.MeltSnow = melting.Checked;
            SaveToggle("melt-snow.txt", melting.Checked);
        };
        menu.Items.Add(melting);
        var fullscreen = new Forms.ToolStripMenuItem("全屏时自动暂停 / Pause in fullscreen") { Checked = pauseForFullscreen, CheckOnClick = true };
        fullscreen.CheckedChanged += (_, _) =>
        {
            pauseForFullscreen = fullscreen.Checked;
            SaveToggle("fullscreen-pause.txt", pauseForFullscreen);
            if (pauseForFullscreen) fullscreenCheck.Start(); else fullscreenCheck.Stop();
            RefreshFullscreen();
        };
        menu.Items.Add(fullscreen);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var modes = new Forms.ToolStripMenuItem("Frame rate / 帧率");
        foreach (int fps in new[] {0, 30, 45, 60, 120, 240}) {
            int selected = fps;
            var item = new Forms.ToolStripMenuItem(fps == 0 ? "Auto / 电池30 插电60" : $"{fps} FPS") { Checked = fps == 0 };
            item.Click += (_, _) => { requestedFps = selected; foreach (Forms.ToolStripMenuItem m in modes.DropDownItems) m.Checked = m == item; ApplyFrameRate(); };
            modes.DropDownItems.Add(item);
        }
        menu.Items.Add(modes);
        
        var rasterItem=new Forms.ToolStripMenuItem("Bitmap batch / 位图批处理") {Checked=true};
        var wpfItem=new Forms.ToolStripMenuItem("WPF sprites / 原版逐粒子");
        rasterItem.Click+=(_,_)=>{if(gpu!=null)return;view.RasterMode=true;rasterItem.Checked=true;wpfItem.Checked=false;view.InvalidateVisual();};
        wpfItem.Click+=(_,_)=>{if(gpu!=null)return;view.RasterMode=false;rasterItem.Checked=false;wpfItem.Checked=true;view.InvalidateVisual();};
        renderer.DropDownItems.Add(rasterItem);renderer.DropDownItems.Add(wpfItem);menu.Items.Add(renderer);menu.Items.Add(stats); menu.Items.Add(dragStats);
        menu.Items.Add("Pause / Resume 暂停或恢复", null, (_, _) => ToggleManualPause());
        menu.Items.Add("Clear snow / 清除积雪", null, (_, _) => { view.Simulation.Clear(); view.RefreshSnow(); if(gpu==null)view.InvalidateVisual(); });
        menu.Items.Add("Exit / 退出", null, (_, _) => Application.Current.Shutdown());
        tray.Icon = System.Drawing.SystemIcons.Information; tray.Text = "Desktop Winter"; tray.ContextMenuStrip = menu; tray.Visible = true;
        Closed += (_, _) =>
        {
            scan.Stop(); frame.Stop(); status.Stop(); fullscreenCheck.Stop();
            windowChanges?.Dispose();
            if (hotkeyRegistered) Native.UnregisterPauseHotKey(hwnd);
            overlaySource?.RemoveHook(WindowMessage);
            gpu?.Dispose(); tray.Visible = false; tray.Dispose(); menu.Dispose(); Application.Current.Shutdown();
        };
    }

    static string Preference(string name) => Path.Combine(Path.GetDirectoryName(HeightPreference)!, name);

    static bool ReadToggle(string name, bool fallback)
    {
        try { if (bool.TryParse(File.ReadAllText(Preference(name)), out bool value)) return value; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return fallback;
    }

    static void SaveToggle(string name, bool value)
    {
        try
        {
            var path = Preference(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value.ToString());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam.ToInt32() == Native.PauseHotKey)
        {
            handled = true;
            ToggleManualPause();
            return IntPtr.Zero;
        }
        return Native.OverlayMessage(window, message, wParam, lParam, ref handled);
    }

    void ToggleManualPause()
    {
        manualPause = !manualPause;
        ApplyPause();
    }

    void RefreshFullscreen()
    {
        long now = Environment.TickCount64;
        bool detected = pauseForFullscreen && Native.IsFullscreenOnPrimary(hwnd, gpu?.Hwnd ?? IntPtr.Zero);
        if (detected) fullscreenHoldUntil = now + 320;
        fullscreenPause = pauseForFullscreen && (detected || now < fullscreenHoldUntil);
        ApplyPause();
    }

    void ApplyPause(bool force = false)
    {
        bool shouldPause = manualPause || fullscreenPause;
        if (!initialized || (!force && paused == shouldPause)) return;
        paused = shouldPause;
        view.Simulation.ResetClock();
        nextFrame = 0;
        lastFrameTime = 0;
        windowsDirty = true;
        if (paused)
        {
            frame.Stop();
            scan.Stop();
            movedWindows.Clear();
            retryMoves.Clear();
            DragChanged(false);
            if (gpu != null) gpu.Show(false);
            else if (IsVisible) Hide();
        }
        else
        {
            if (gpu != null) gpu.Show(true);
            else if (!IsVisible) Show();
            Scan();
            scan.Start();
            frame.Start();
        }
    }

    void DragChanged(bool active)
    {
        if (active && !paused) dragCadence.Begin();
        else if (dragCadence.Active) dragCadence.End();
        UpdateDragStats();
    }

    void UpdateDragStats()
    {
        var cadence = dragCadence.Read();
        if (cadence.Count == 0)
        {
            dragStats.Text = dragCadence.Active ? "正在测量拖窗帧间隔…" : "拖窗帧间隔 / 尚未测量";
            return;
        }
        string source = gpu != null ? "GPU 提交" : "WPF 绘制";
        string skip = gpu == null ? "" : $" | 跳过 {cadence.Skipped}";
        dragStats.Text = $"拖窗 {source} | P95 {cadence.P95:F1} ms | 最长 {cadence.Worst:F1} ms{skip}";
    }

    void AddHeightMenu(Forms.ContextMenuStrip menu)
    {
        try
        {
            if (File.Exists(HeightPreference)
                && int.TryParse(File.ReadAllText(HeightPreference), out int value)
                && Array.IndexOf(SnowHeights, value) >= 0)
                view.Simulation.SetSnowHeight(value);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var heights = new Forms.ToolStripMenuItem("积雪最大高度 / Max snow depth");
        foreach (int height in SnowHeights)
        {
            string label = height == Simulation.DefaultSnowHeight ? $"{height} px（默认）" : $"{height} px";
            var item = new Forms.ToolStripMenuItem(label) { Checked = height == view.Simulation.MaxSnowHeight };
            item.Click += (_, _) =>
            {
                view.Simulation.SetSnowHeight(height);
                foreach (Forms.ToolStripMenuItem choice in heights.DropDownItems) choice.Checked = choice == item;
                if (gpu == null) view.InvalidateVisual();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(HeightPreference)!);
                    File.WriteAllText(HeightPreference, height.ToString());
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };
            heights.DropDownItems.Add(item);
        }
        menu.Items.Add(heights);
    }

    static void LogError(Exception ex)
    {
        try{System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory,"gpu-error.txt"),ex.ToString());}catch{Debug.WriteLine(ex);}
    }
    void ApplyFrameRate()
    {
        int fps = requestedFps != 0 ? requestedFps : Forms.SystemInformation.PowerStatus.PowerLineStatus == Forms.PowerLineStatus.Online ? 60 : 30;
        if (fps == activeFps) return;
        activeFps = fps; nextFrame=0;lastFrameTime=0; frame.Interval = TimeSpan.FromMilliseconds(1000.0/fps);
    }
    void UpdateStatus()
    {
        ApplyFrameRate();
        UpdateDragStats();
        double seconds = Math.Max(.001, meter.Elapsed.TotalSeconds);
        double fps = frameCount / seconds;
        stats.Text = paused ? manualPause ? "Paused / 手动暂停" : "Paused / 全屏暂停" : gpu!=null ? $"D3D11 | Tick {fps:F1}/{activeFps} | submitted {submitted/seconds:F1}/s | dropped {dropped} | Snow {view.Simulation.Flakes.Count} | CPU {updateMs/Math.Max(1,frameCount):F2} ms | Submit {renderMs/Math.Max(1,frameCount):F2} ms | Max gap {worstGap:F1} ms" : $"Tick {fps:F1}/{activeFps} | Snow {view.Simulation.Flakes.Count} | CPU update {updateMs/Math.Max(1,frameCount):F2} ms | Bitmap {view.RasterMs:F2} ms";
        tray.Text = paused ? manualPause ? "Desktop Winter - manual pause" : "Desktop Winter - fullscreen pause" : $"Desktop Winter | {fps:F0}/{activeFps} tick | {view.Simulation.Flakes.Count} flakes";
        meter.Restart(); frameCount = 0; submitted=0; dropped=0; updateMs = 0;renderMs=0;worstGap=0;
    }
    async void Scan()
    {
        if (hwnd == IntPtr.Zero || paused || scanning || (gpu != null && !gpu.Visible)) return;
        long now = Environment.TickCount64;
        if (windowChanges?.Available == true && !windowsDirty && now < nextWindowRefresh) return;
        windowsDirty = false;
        nextWindowRefresh = now + 1000;
        scanning=true;
        movesDuringScan.Clear();
        try {
            IntPtr own=gpu?.Hwnd??hwnd; double x=sx,y=sy,w=width,h=height;
            var snapshot=await System.Threading.Tasks.Task.Run(()=>Native.GetSurfaces(own,x,y,w,h));
            if (!paused && !Dispatcher.HasShutdownStarted)
            {
                // A worker result must not rewind geometry already sampled on a newer frame.
                if (movesDuringScan.Count > 0)
                    for (int i = snapshot.Count - 1; i >= 0; i--)
                    {
                        var info = snapshot[i];
                        if (!movesDuringScan.Contains(info.Id)) continue;
                        if (Native.TryGetWindowBounds(info.Id, sx, sy, width, height, out var bounds))
                            snapshot[i] = info with { Bounds = bounds };
                        else snapshot.RemoveAt(i);
                    }
                view.Simulation.SetSurfaces(snapshot);
            }
        } catch(Exception ex){ windowsDirty = true; Debug.WriteLine(ex); } finally {scanning=false;}
    }

    void WindowChanged(IntPtr window, bool locationOnly)
    {
        if (!locationOnly || paused) { windowsDirty = true; return; }
        if (movedWindows.Count < 128) movedWindows.Add(window);
        else windowsDirty = true;
        if (scanning) movesDuringScan.Add(window);
    }

    void RefreshMovingWindows()
    {
        foreach (var window in retryMoves)
            if (!movedWindows.Contains(window)) RefreshWindow(window);
        retryMoves.Clear();
        foreach (var window in movedWindows)
        {
            RefreshWindow(window);
            // DWM's visible frame can arrive after its location notification.
            retryMoves.Add(window);
        }
        movedWindows.Clear();
    }

    void RefreshWindow(IntPtr window)
    {
        if (!Native.TryGetWindowBounds(window, sx, sy, width, height, out var bounds) ||
            !view.Simulation.TryUpdateSurfaceBounds(window, bounds, out _))
            windowsDirty = true;
    }

    void Render(object? sender, EventArgs e)
    {
        if (paused || width < 1 || height < 1) return;
        if(gpu!=null){
            if (!gpu.Visible)
            {
                view.Simulation.ResetClock();
                nextFrame = 0;
                lastFrameTime = 0;
                frame.Interval = TimeSpan.FromMilliseconds(100);
                return;
            }
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            double interval = 1.0 / activeFps;
            if (now + .0005 < nextFrame)
            {
                frame.Interval = TimeSpan.FromSeconds(Math.Max(.001, nextFrame - now));
                return;
            }
            nextFrame = nextFrame == 0 || now - nextFrame > interval ? now + interval : nextFrame + interval;
            frame.Interval = TimeSpan.FromSeconds(Math.Max(.001, nextFrame - now));
        }
        double frameTime=Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
        if(lastFrameTime>0)worstGap=Math.Max(worstGap,(frameTime-lastFrameTime)*1000);lastFrameTime=frameTime;
        var mouse = Native.Cursor(sx,sy);
        long start = Stopwatch.GetTimestamp();
        RefreshMovingWindows();
        view.Simulation.Update(width,height,mouse);
        updateMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        frameCount++;
        if(gpu==null){view.InvalidateVisual();return;}
        try
        {
            long drawStart = Stopwatch.GetTimestamp();
            if (gpu.Draw(view.Simulation, sx, sy))
            {
                submitted++;
                dragCadence.Observe(Stopwatch.GetTimestamp());
            }
            else
            {
                dropped++;
                dragCadence.Skip();
            }
            renderMs += Stopwatch.GetElapsedTime(drawStart).TotalMilliseconds;
        }
        catch(Exception ex){gpu.Dispose();gpu=null;renderer.Enabled=true;Show();view.InvalidateVisual();nextFrame=0;activeFps=0;ApplyFrameRate();LogError(ex);}
    }
}
