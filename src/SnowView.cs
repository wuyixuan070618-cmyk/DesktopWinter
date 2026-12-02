using System;
using System.Windows;
using System.Diagnostics;
using System.Collections.Generic;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace DesktopWinter;
internal sealed class SnowView : FrameworkElement
{
    public Simulation Simulation {get;}=new();
    public Action? FrameRendered { get; set; }
    // Pre-bake rotation and alpha in premultiplied BGRA. Draw one image per flake.
    const int AngleBins = 24, SpritePixels = 48;
    const double Padding = SettledFlake.SpritePadding;
    readonly SpriteVariant?[,] variants = new SpriteVariant[48, AngleBins];
    byte[][]? originals;
    sealed record SpriteVariant(BitmapSource Bitmap, byte[] Alpha);
    public bool RasterMode {get;set;}=true;
    public double RasterMs {get;private set;}
    WriteableBitmap? raster;
    const int TileHeight = 64;
    ulong[] previousTiles = Array.Empty<ulong>(), currentTiles = Array.Empty<ulong>();
    readonly List<Int32Rect> dirtyTiles = new(24);
    int tileWidth;
    bool firstRasterFrame;
    readonly Dictionary<(int,int,int,int),byte[]> masks=new();
    // Cached scaled alpha sprites. One bitmap upload replaces thousands of WPF image commands.
    byte[] Mask(int sprite,int angle,int width,int height){
        var key=(sprite,angle,width,height);if(masks.TryGetValue(key,out var cached))return cached;
        var raw=Variant(sprite,angle).Alpha;
        // A transparent border removes four bounds checks per destination pixel.
        int stride = width + 2;
        var mask = new byte[stride * (height + 2)];
        for(int y=0;y<height;y++)for(int x=0;x<width;x++){
            double sx=Math.Clamp((x+.5)*SpritePixels/width-.5,0,SpritePixels-1),sy=Math.Clamp((y+.5)*SpritePixels/height-.5,0,SpritePixels-1);
            int ix=(int)sx,iy=(int)sy,jx=Math.Min(ix+1,SpritePixels-1),jy=Math.Min(iy+1,SpritePixels-1);double fx=sx-ix,fy=sy-iy;
            double a=raw[iy*SpritePixels+ix]*(1-fx)+raw[iy*SpritePixels+jx]*fx;
            double b=raw[jy*SpritePixels+ix]*(1-fx)+raw[jy*SpritePixels+jx]*fx;
            mask[(y + 1) * stride + x + 1] = (byte)Math.Round(a*(1-fy)+b*fy);
        }
        if(masks.Count>=24000)masks.Clear();masks[key]=mask;return mask;
    }

    static (int start, int end) TakeTileRun(ref ulong mask)
    {
        int start = BitOperations.TrailingZeroCount(mask);
        int end = start + BitOperations.TrailingZeroCount(~(mask >> start));
        mask &= end == 64 ? 0 : ulong.MaxValue << end;
        return (start, end);
    }

    void ClearRaster(Span<int> buffer, int stride, int width, int height)
    {
        int totalTiles = previousTiles.Length * ((width + tileWidth - 1) / tileWidth), touched = 0;
        foreach (ulong row in previousTiles) touched += BitOperations.PopCount(row);
        if (firstRasterFrame || touched * 2 >= totalTiles) { buffer.Clear(); return; }
        for (int row = 0; row < previousTiles.Length; row++)
        {
            ulong mask = previousTiles[row];
            while (mask != 0)
            {
                var (start, end) = TakeTileRun(ref mask);
                int x = start * tileWidth, count = Math.Min(width, end * tileWidth) - x;
                int bottom = Math.Min(height, (row + 1) * TileHeight);
                for (int y = row * TileHeight; y < bottom; y++) buffer.Slice(y * stride + x, count).Clear();
            }
        }
    }

    void CommitRaster(WriteableBitmap image, int width, int height)
    {
        dirtyTiles.Clear();
        for (int row = 0; row < currentTiles.Length && dirtyTiles.Count < 24 && !firstRasterFrame; row++)
        {
            ulong mask = previousTiles[row] | currentTiles[row];
            while (mask != 0 && dirtyTiles.Count < 24)
            {
                var (start, end) = TakeTileRun(ref mask);
                int x = start * tileWidth, y = row * TileHeight;
                dirtyTiles.Add(new Int32Rect(x, y, Math.Min(width, end * tileWidth) - x, Math.Min(TileHeight, height - y)));
            }
        }
        if (firstRasterFrame || dirtyTiles.Count == 24) image.AddDirtyRect(new Int32Rect(0, 0, width, height));
        else foreach (var rect in dirtyTiles) image.AddDirtyRect(rect);
        (previousTiles, currentTiles) = (currentTiles, previousTiles);
        firstRasterFrame = false;
    }

    unsafe void DrawRaster(DrawingContext dc)
    {
        long start = Stopwatch.GetTimestamp();
        int w = Math.Max(1, (int)Math.Ceiling(ActualWidth)), h = Math.Max(1, (int)Math.Ceiling(ActualHeight));
        if (raster == null || raster.PixelWidth != w || raster.PixelHeight != h)
        {
            raster = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            tileWidth = Math.Max(64, (w + 63) / 64);
            previousTiles = new ulong[(h + TileHeight - 1) / TileHeight];
            currentTiles = new ulong[previousTiles.Length];
            firstRasterFrame = true;
        }

        // Skip frames when WPF still owns the buffer. Write directly to avoid a full-frame copy.
        if (raster.TryLock(new Duration(TimeSpan.Zero)))
        {
            try
            {
                int stride = raster.BackBufferStride / sizeof(int);
                var buffer = new Span<int>(raster.BackBuffer.ToPointer(), stride * h);
                ClearRaster(buffer, stride, w, h);
                Array.Clear(currentTiles);
                foreach (var f in Simulation.Flakes)
                {
                    if (f.LayerSurface != null) continue;
                    double size = f.Radius * 2.7 * Padding;
                    int width = Math.Clamp((int)Math.Round(size * f.ScaleX), 2, 64);
                    int height = Math.Clamp((int)Math.Round(size * f.ScaleY), 2, 64);
                    int left = (int)Math.Floor(f.X - width * .5), top = (int)Math.Floor(f.Y - height * .5);
                    if (left >= w || top >= h || left + width < 0 || top + height < 0) continue;

                    var mask = Mask(f.Sprite, Rotation(f.Sprite, f.Angle), width, height);
                    int fade = (int)Math.Round(255 * f.Opacity);
                    // Fractional translation keeps small flakes from snapping to the pixel grid.
                    int wx = (int)Math.Round((f.X - width * .5 - left) * 256);
                    int wy = (int)Math.Round((f.Y - height * .5 - top) * 256);
                    int x0 = Math.Max(0, -left), x1 = Math.Min(width, w - 1 - left);
                    int y0 = Math.Max(0, -top), y1 = Math.Min(height, h - 1 - top);
                    ulong bits = (ulong.MaxValue << ((x0 + left) / tileWidth))
                        & (ulong.MaxValue >> (63 - (x1 + left) / tileWidth));
                    int lastTileRow = (top + y1) / TileHeight;
                    for (int tile = (top + y0) / TileHeight; tile <= lastTileRow; tile++) currentTiles[tile] |= bits;
                    int maskStride = width + 2;
                    for (int y = y0; y <= y1; y++)
                    {
                        int row = (top + y) * stride + left;
                        int alphaRow = (y + 1) * maskStride + 1;
                        for (int x = x0; x <= x1; x++)
                        {
                            int index = alphaRow + x;
                            int v00 = mask[index], v10 = mask[index - 1];
                            int v01 = mask[index - maskStride], v11 = mask[index - maskStride - 1];
                            int coverage = ((v00 * (256 - wx) + v10 * wx) * (256 - wy)
                                + (v01 * (256 - wx) + v11 * wx) * wy + 32768) >> 16;
                            int src = coverage * fade / 255;
                            if (src == 0) continue;
                            int old = (int)((uint)buffer[row + x] >> 24);
                            uint alpha = (uint)(src + (old * (255 - src) + 127) / 255);
                            buffer[row + x] = unchecked((int)(alpha * 0x01010101u));
                        }
                    }
                }
                CommitRaster(raster, w, h);
            }
            finally { raster.Unlock(); }
        }
        dc.DrawImage(raster, new Rect(0, 0, w, h));
        RasterMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    DrawingGroup? snowCache;
    int snowVersion = -1;
    readonly List<SettledFlake> resting = new();
    public void RefreshSnow()
    {
        snowVersion = -1;
        raster = null;
    }

    static int Rotations(int sprite) => sprite / 12 is 1 or 2 ? AngleBins : 8;
    static int Rotation(int sprite, double angle)
    {
        int rotations = Rotations(sprite);
        angle = (angle % 360 + 360) % 360;
        return (int)Math.Round(angle * rotations / 360) % rotations;
    }

    SpriteVariant Variant(int sprite, int bin)
    {
        if (variants[sprite, bin] is { } variant) return variant;
        if (originals == null)
        {
            var images = BuildSprites();
            originals = new byte[images.Length][];
            for (int i = 0; i < images.Length; i++)
            {
                originals[i] = new byte[64 * 64 * 4];
                images[i].CopyPixels(originals[i], 64 * 4, 0);
            }
        }
        var source = originals[sprite];
        var data = new byte[SpritePixels * SpritePixels * 4];
        var alpha = new byte[SpritePixels * SpritePixels];
        double angle = bin * 2 * Math.PI / Rotations(sprite);
        double c = Math.Cos(angle), s = Math.Sin(angle);
        for (int y = 0; y < SpritePixels; y++)
        for (int x = 0; x < SpritePixels; x++)
        {
            double u = ((x + .5) / SpritePixels - .5) * 64 * Padding;
            double v = ((y + .5) / SpritePixels - .5) * 64 * Padding;
            double sx = c * u + s * v + 31.5, sy = -s * u + c * v + 31.5;
            int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
            double fx = sx - ix, fy = sy - iy;
            int dst = y * SpritePixels + x;
            for (int k = 0; k < 4; k++)
            {
                double value = 0;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int px = ix + dx, py = iy + dy;
                    if ((uint)px < 64 && (uint)py < 64)
                        value += source[(py * 64 + px) * 4 + k] * (dx == 0 ? 1 - fx : fx) * (dy == 0 ? 1 - fy : fy);
                }
                data[dst * 4 + k] = (byte)Math.Clamp(Math.Round(value), 0, 255);
            }
            alpha[dst] = data[dst * 4 + 3];
        }
        var bitmap = BitmapSource.Create(SpritePixels, SpritePixels, 96, 96, PixelFormats.Pbgra32, null, data, SpritePixels * 4);
        bitmap.Freeze();
        return variants[sprite, bin] = new SpriteVariant(bitmap, alpha);
    }

    static Brush MakeBrush(byte a,byte r,byte g,byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a,r,g,b));
        brush.Freeze();
        return brush;
    }
    internal static BitmapSource[] BuildSprites(){
        var rng=new Random(742); var result=new BitmapSource[48];
        for(int i=0;i<48;i++){
            int type=i/12;var visual=new DrawingVisual();using(var dc=visual.RenderOpen()){
                if(type==1||type==2){
                    int clusters=type==1?1:rng.Next(3,7);
                    for(int c=0;c<clusters;c++){
                        double cx=32+(c==0?0:rng.NextDouble()*28-14),cy=32+(c==0?0:rng.NextDouble()*28-14),rad=type==1?22:9+rng.NextDouble()*8;
                        double rot=rng.NextDouble()*Math.PI;
                        var pen=new Pen(MakeBrush((byte)rng.Next(125,230),245,250,255),type==1?2.4:3.4);
                        for(int a=0;a<6;a++){
                            double angle=rot+a*Math.PI/3, len=rad*(.7+rng.NextDouble()*.3);
                            var end=new Point(cx+Math.Cos(angle)*len,cy+Math.Sin(angle)*len);
                            dc.DrawLine(pen,new Point(cx,cy),end);
                            for(int side=-1;side<=1;side+=2){double bx=cx+Math.Cos(angle)*len*.58,by=cy+Math.Sin(angle)*len*.58;double ba=angle+side*.85;dc.DrawLine(pen,new Point(bx,by),new Point(bx+Math.Cos(ba)*len*.31,by+Math.Sin(ba)*len*.31));}
                        }
                        if(type==2) for(int j=0;j<7;j++){double x=cx+rng.NextDouble()*16-8,y=cy+rng.NextDouble()*16-8;dc.DrawEllipse(MakeBrush((byte)rng.Next(70,175),244,249,255),null,new Point(x,y),2+rng.NextDouble()*5,2+rng.NextDouble()*5);}
                    }
                }else{
                    int n=type==0?4:12;for(int j=0;j<n;j++){double x=32+rng.NextDouble()*18-9,y=32+rng.NextDouble()*18-9;dc.DrawEllipse(MakeBrush((byte)rng.Next(80,180),245,250,255),null,new Point(x,y),9+rng.NextDouble()*8,8+rng.NextDouble()*8);}
                }
            }
            var bmp=new RenderTargetBitmap(64,64,96,96,PixelFormats.Pbgra32);bmp.Render(visual);bmp.Freeze();result[i]=bmp;
        }return result;
    }
    readonly List<Rect> clips = new();
    static readonly LinearGradientBrush compactedBrush = MakeCompactedBrush();

    static LinearGradientBrush MakeCompactedBrush()
    {
        var brush = new LinearGradientBrush(Color.FromRgb(250, 252, 255), Color.FromRgb(218, 231, 242), 90);
        brush.Freeze();
        return brush;
    }

    bool BeginSnowClip(DrawingContext dc, Rect bounds, int occluders, out bool clipped)
    {
        clipped = false;
        if (occluders > 0)
        {
            Simulation.ClipSnow(bounds, occluders, clips);
            if (clips.Count == 0) return false;
            clipped = clips.Count != 1 || clips[0] != bounds;
            if (clipped)
            {
                Geometry geometry;
                if (clips.Count == 1) geometry = new RectangleGeometry(clips[0]);
                else
                {
                    var group = new GeometryGroup { FillRule = FillRule.Nonzero };
                    foreach (var region in clips) group.Children.Add(new RectangleGeometry(region));
                    geometry = group;
                }
                geometry.Freeze();
                dc.PushClip(geometry);
            }
        }
        return true;
    }

    void DrawFlake(DrawingContext dc, double x, double y, double radius, double angle, double opacity,
        int sprite, double scaleX, double scaleY, int occluders)
    {
        var bounds = SettledFlake.SpriteBounds(x, y, radius, scaleX, scaleY);
        if (!BeginSnowClip(dc, bounds, occluders, out bool clipped)) return;
        dc.PushOpacity(opacity);
        dc.DrawImage(Variant(sprite, Rotation(sprite, angle)).Bitmap, bounds);
        dc.Pop();
        if (clipped) dc.Pop();
    }

    void DrawCompactedSnow(DrawingContext dc, ref int index)
    {
        var item = resting[index];
        var first = item.Base!.Value;
        var bounds = first.Bounds;
        int start = index;
        while (index + 1 < resting.Count &&
            resting[index + 1] is { Base: CompactedSnowSpan next } adjacent &&
            adjacent.Occluders == item.Occluders &&
            Math.Abs(next.Bounds.Bottom - bounds.Bottom) < 1e-7 && Math.Abs(next.Bounds.Left - bounds.Right) < 1e-7)
        {
            index++;
            bounds.Union(next.Bounds);
        }
        if (!BeginSnowClip(dc, bounds, item.Occluders, out bool clipped)) return;
        var polygon = new StreamGeometry();
        using (var path = polygon.Open())
        {
            path.BeginFigure(bounds.BottomLeft, true, true);
            path.LineTo(new Point(bounds.Left, bounds.Bottom - first.LeftDepth), true, false);
            for (int i = start; i <= index; i++)
            {
                var span = resting[i].Base!.Value;
                path.LineTo(new Point(span.Bounds.Right, span.Bounds.Bottom - span.RightDepth), true, false);
            }
            path.LineTo(bounds.BottomRight, true, false);
        }
        polygon.Freeze();
        dc.PushOpacity(item.Opacity);
        dc.DrawGeometry(compactedBrush, null, polygon);
        dc.Pop();
        if (clipped) dc.Pop();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (snowVersion != Simulation.SnowVersion)
        {
            Simulation.CopySettledTo(resting);
            var group = new DrawingGroup();
            using (var snow = group.Open())
                for (int i = 0; i < resting.Count; i++)
                {
                    var flake = resting[i];
                    if (flake.Base != null)
                        DrawCompactedSnow(snow, ref i);
                    else
                        DrawFlake(snow, flake.X, flake.Y, flake.Radius, flake.Angle, flake.Opacity,
                            flake.Sprite, flake.ScaleX, flake.ScaleY, flake.Occluders);
                }
            group.Freeze();
            snowCache = group;
            snowVersion = Simulation.SnowVersion;
        }
        dc.DrawDrawing(snowCache);
        foreach (var flake in Simulation.Flakes)
            if (flake.LayerSurface != null)
                DrawFlake(dc, flake.X, flake.Y, flake.Radius, flake.Angle, flake.Opacity,
                    flake.Sprite, flake.ScaleX, flake.ScaleY, Simulation.OccluderCount(flake));

        if (RasterMode) DrawRaster(dc);
        else
        {
            RasterMs = 0;
            foreach (var flake in Simulation.Flakes)
                if (flake.LayerSurface == null)
                    DrawFlake(dc, flake.X, flake.Y, flake.Radius, flake.Angle, flake.Opacity,
                        flake.Sprite, flake.ScaleX, flake.ScaleY, 0);
        }
        FrameRendered?.Invoke();
    }
}
