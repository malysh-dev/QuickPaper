using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Screen = System.Windows.Forms.Screen;

internal static class DesktopTransition
{
    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitor, [MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitor, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        void GetMonitorDevicePathAt(uint index, [MarshalAs(UnmanagedType.LPWStr)] out string monitor);
        void GetMonitorDevicePathCount(out uint count);
        void GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitor, out MonitorRect rect);
        void SetBackgroundColor(uint color);
        void GetBackgroundColor(out uint color);
        void SetPosition(int position);
        void GetPosition(out int position);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        public int Left, Top, Right, Bottom;

    }

    private sealed class DesktopLayer
    {
        internal IntPtr Parent, Icons, Wallpaper;

        internal static DesktopLayer Find()
        {
            IntPtr progman = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Progman", null);
            if (progman == IntPtr.Zero) return null;
            IntPtr wallpaper = Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            if (wallpaper == IntPtr.Zero)
            {
                IntPtr result;
                Native.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 2, 500, out result);
                wallpaper = Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            }
            IntPtr icons = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (icons != IntPtr.Zero && wallpaper != IntPtr.Zero)
                return new DesktopLayer { Parent = progman, Icons = icons, Wallpaper = wallpaper };

            IntPtr worker = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr window, IntPtr unused) {
                if (Native.FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero)
                    return true;
                worker = Native.FindWindowEx(IntPtr.Zero, window, "WorkerW", null);
                return worker == IntPtr.Zero;
            }, IntPtr.Zero);
            return worker != IntPtr.Zero ? new DesktopLayer { Parent = worker } : null;
        }
    }

    private static IDesktopWallpaper OpenWallpaper()
    {
        return (IDesktopWallpaper)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD")));
    }

    internal static string CurrentWallpaper()
    {
        using (var desktop = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
        {
            return desktop == null ? null : desktop.GetValue("Wallpaper") as string;
        }
    }


    private sealed class Display
    {
        internal Rect Bounds;
        internal string Previous;
        internal Drawing Before;
        internal Drawing After;
        internal HwndSource Window;
        internal IntPtr Host;
    }

    private enum Effect { Fade, Wave, Outer, Grow }

    // One coordinate system in physical desktop pixels, including negative origins.
    private sealed class Sweep
    {
        internal Rect Desktop;
        internal Vector Direction;
        internal Point Center;
        internal Effect Mode;
        internal bool Multiple;
        internal double Amplitude, Wavelength;

        internal Sweep(List<Display> displays, Random random)
        {
            Mode = (Effect)random.Next(4);
            var first = Screen.PrimaryScreen.Bounds;
            var primary = displays.FirstOrDefault(d => d.Bounds.Contains(first.Left + 1, first.Top + 1)) ?? displays[0];
            Point finish = Midpoint(primary.Bounds);
            var secondary = displays.OrderByDescending(d => (Midpoint(d.Bounds) - finish).LengthSquared).First();
            Multiple = displays.Count > 1;
            double angle = random.NextDouble() * Math.PI * 2;
            Direction = Multiple ? finish - Midpoint(secondary.Bounds) : new Vector(Math.Cos(angle), Math.Sin(angle));
            if (Direction.LengthSquared < 0.01) Direction = new Vector(1, 0);
            Direction.Normalize();
            Desktop = Rect.Empty;
            foreach (var display in displays) Desktop.Union(display.Bounds);
            Rect origin = Mode == Effect.Outer ? primary.Bounds : secondary.Bounds;
            Center = new Point(origin.X + origin.Width * (0.25 + 0.5 * random.NextDouble()),
                origin.Y + origin.Height * (0.25 + 0.5 * random.NextDouble()));
            Amplitude = 8 + random.NextDouble() * 85;
            Wavelength = 45 + random.NextDouble() * 420;
        }

        private static Point Midpoint(Rect r) { return new Point(r.X + r.Width / 2, r.Y + r.Height / 2); }

        internal DrawingGroup Scene(Display display, List<Action<AnimationClock>> animations)
        {
            bool outer = Mode == Effect.Outer;
            var reveal = new DrawingGroup();
            reveal.Children.Add(outer ? display.Before : display.After);
            var scene = new DrawingGroup();
            scene.Children.Add(outer ? display.After : display.Before);
            scene.Children.Add(reveal);
            Point mid = Midpoint(Desktop);
            var corners = new[] { Desktop.TopLeft, Desktop.TopRight, Desktop.BottomLeft, Desktop.BottomRight };
            if (Mode == Effect.Grow || outer)
            {
                double radius = corners.Max(p => (p - Center).Length) + 2;
                var circle = new EllipseGeometry(Center, radius, radius);
                var scale = new ScaleTransform(outer ? 1 : 0, outer ? 1 : 0, Center.X, Center.Y);
                circle.Transform = scale;
                reveal.ClipGeometry = circle;
                animations.Add(clock => {
                    scale.ApplyAnimationClock(ScaleTransform.ScaleXProperty, clock);
                    scale.ApplyAnimationClock(ScaleTransform.ScaleYProperty, clock);
                });
            }
            else if (Mode == Effect.Fade && !Multiple)
            {
                reveal.Opacity = 0;
                animations.Add(clock => reveal.ApplyAnimationClock(DrawingGroup.OpacityProperty, clock));
            }
            else
            {
                Vector across = new Vector(-Direction.Y, Direction.X);
                double extent = corners.Max(p => Math.Abs((p - mid) * Direction));
                double side = corners.Max(p => Math.Abs((p - mid) * across)) + 4;
                double feather = Mode == Effect.Fade ? Math.Min(650, extent * 0.55) : Amplitude;
                double distance = extent + feather + 3;
                // Animate a unit translation and stretch it into the sweep vector.
                // All monitor clips share the very same compositor clock.
                var shift = new TranslateTransform();
                var transforms = new TransformGroup();
                transforms.Children.Add(shift);
                transforms.Children.Add(new MatrixTransform(Direction.X * 2 * distance, Direction.Y * 2 * distance,
                    across.X, across.Y, mid.X - Direction.X * distance, mid.Y - Direction.Y * distance));
                if (Mode == Effect.Fade)
                {
                    var mask = new LinearGradientBrush(Colors.White, Colors.Transparent, 0) {
                        MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(-feather / (2 * distance), 0),
                        EndPoint = new Point(feather / (2 * distance), 0), Transform = transforms
                    };
                    reveal.OpacityMask = mask;
                }
                else
                {
                    var wave = new StreamGeometry();
                    using (var ctx = wave.Open())
                    {
                        ctx.BeginFigure(new Point(-2, -side), true, true);
                        int samples = (int)Math.Ceiling(2 * side / Math.Min(6, Wavelength / 16));
                        for (int i = 0; i <= samples; i++)
                        {
                            double v = -side + 2 * side * i / samples;
                            ctx.LineTo(new Point(Amplitude * Math.Sin(v * 2 * Math.PI / Wavelength) / (2 * distance), v), true, false);
                        }
                        ctx.LineTo(new Point(-2, side), true, false);
                    }
                    wave.Transform = transforms;
                    reveal.ClipGeometry = wave;
                }
                animations.Add(clock => shift.ApplyAnimationClock(TranslateTransform.XProperty, clock));
            }
            return scene;
        }
    }

    private static BitmapSource Decode(string path, int width, int height, int position)
    {
        if (String.IsNullOrEmpty(path)) return null;
        using (var stream = File.OpenRead(path))
        {
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            double ratio = Math.Max(width / (double)frame.PixelWidth, height / (double)frame.PixelHeight);
            var image = new BitmapImage();
            stream.Position = 0;
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            if (position >= 2 && ratio < 1)
                image.DecodePixelWidth = Math.Max(1, (int)Math.Ceiling(frame.PixelWidth * ratio));
            image.EndInit();
            image.Freeze();
            return image;
        }
    }

    private static Drawing ImageDrawing(BitmapSource image, Rect bounds, Rect desktop, int position, Color color)
    {
        var result = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };
        using (var dc = result.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(color), null, bounds);
            if (image != null)
            {
                Rect area = position == 5 ? desktop : bounds;
                double w = image.PixelWidth, h = image.PixelHeight;
                if (position == 1)
                {
                    var brush = new ImageBrush(image) { ViewportUnits = BrushMappingMode.Absolute,
                        Viewport = new Rect(bounds.X, bounds.Y, w, h), TileMode = TileMode.Tile };
                    dc.DrawRectangle(brush, null, bounds);
                }
                else
                {
                    double scale = position >= 4 ? Math.Max(area.Width / w, area.Height / h) :
                        position == 3 ? Math.Min(area.Width / w, area.Height / h) : 1;
                    w = position == 2 ? area.Width : w * scale;
                    h = position == 2 ? area.Height : h * scale;
                    dc.DrawImage(image, new Rect(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
                }
            }
        }
        result.Freeze();
        return result;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);

    private static HwndSource Attach(DesktopLayer layer, Display display, Drawing scene)
    {
        Rect bounds = display.Bounds;
        var point = new System.Drawing.Point((int)bounds.X, (int)bounds.Y);
        if (!Native.ScreenToClient(layer.Parent, ref point)) throw new InvalidOperationException("ScreenToClient");
        int width = (int)bounds.Width, height = (int)bounds.Height;
        display.Host = CreateWindowEx(0x08000020 | (layer.Icons == IntPtr.Zero ? 0 : 0x80000),
            "Static", "QuickPaper.Surface", 0x42000000, point.X, point.Y, width, height,
            layer.Parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (display.Host == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        if (layer.Icons != IntPtr.Zero && !Native.SetLayeredWindowAttributes(display.Host, 0, 255, 2))
            throw new InvalidOperationException("SetLayeredWindowAttributes");
        var parameters = new HwndSourceParameters("QuickPaper.Transition") {
            ParentWindow = display.Host, WindowStyle = 0x50000000, Width = width, Height = height, PositionX = 0, PositionY = 0
        };
        var window = new HwndSource(parameters);
        try
        {
            Matrix units = window.CompositionTarget.TransformFromDevice;
            var visual = new DrawingVisual();
            visual.Transform = new MatrixTransform(units.M11, 0, 0, units.M22, -bounds.X * units.M11, -bounds.Y * units.M22);
            using (var context = visual.RenderOpen()) context.DrawDrawing(scene);
            window.RootVisual = visual;
            if (!Native.SetWindowPos(display.Host, layer.Icons, point.X, point.Y, (int)bounds.Width, (int)bounds.Height, 0x50))
                throw new InvalidOperationException("SetWindowPos");
            return window;
        }
        catch { window.Dispose(); throw; }
    }

    internal static async Task<bool> Apply(string path, Random random)
    {
        var wallpaper = OpenWallpaper();
        var displays = new List<Display>();
        try
        {
            var layer = DesktopLayer.Find();
            if (layer != null)
            {
                try
                {
                    uint count, background;
                    int position;
                    wallpaper.GetMonitorDevicePathCount(out count);
                    wallpaper.GetBackgroundColor(out background);
                    wallpaper.GetPosition(out position);
                    for (uint i = 0; i < count; i++)
                    {
                        string id, previous;
                        MonitorRect rect;
                        wallpaper.GetMonitorDevicePathAt(i, out id);
                        wallpaper.GetMonitorRECT(id, out rect);
                        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) continue;
                        wallpaper.GetWallpaper(id, out previous);
                        displays.Add(new Display { Previous = previous, Bounds = new Rect(rect.Left, rect.Top,
                            rect.Right - rect.Left, rect.Bottom - rect.Top) });
                    }
                    if (displays.Count == 0) throw new InvalidOperationException("No desktop monitors.");
                    var sweep = new Sweep(displays, random);
                    Color color = Color.FromRgb((byte)background, (byte)(background >> 8), (byte)(background >> 16));
                    int w = (int)(position == 5 ? sweep.Desktop.Width : displays.Max(d => d.Bounds.Width));
                    int h = (int)(position == 5 ? sweep.Desktop.Height : displays.Max(d => d.Bounds.Height));
                    var files = displays.Select(d => d.Previous).Concat(new[] { path }).Where(p => !String.IsNullOrEmpty(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, p => Task.Run(() => Decode(p, w, h, position)),
                            StringComparer.OrdinalIgnoreCase);
                    await Task.WhenAll(files.Values);
                    var animations = new List<Action<AnimationClock>>();
                    foreach (var display in displays)
                    {
                        display.Before = ImageDrawing(String.IsNullOrEmpty(display.Previous) ? null : files[display.Previous].Result,
                            display.Bounds, sweep.Desktop, position, color);
                        display.After = ImageDrawing(files[path].Result, display.Bounds, sweep.Desktop, position, color);
                        display.Window = Attach(layer, display, sweep.Scene(display, animations));
                    }
                    if (layer.Wallpaper != IntPtr.Zero)
                        Native.SetWindowPos(layer.Wallpaper, new IntPtr(1), 0, 0, 0, 0, 0x13);
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    wallpaper.SetWallpaper(null, path);
                    bool reverse = sweep.Mode == Effect.Outer;
                    var motion = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1) };
                    motion.KeyFrames.Add(new DiscreteDoubleKeyFrame(reverse ? 1 : 0, KeyTime.FromPercent(0)));
                    motion.KeyFrames.Add(new SplineDoubleKeyFrame(reverse ? 0 : 1, KeyTime.FromPercent(1),
                        new KeySpline(0.54, 0, 0.34, 0.99)));
                    var clock = (AnimationClock)motion.CreateClock();
                    foreach (var start in animations) start(clock);
                    await Task.Delay(2400);
                    return true;
                }
                catch (Exception error) { Trace.WriteLine(error); }
            }
            wallpaper.SetWallpaper(null, path);
            return false;
        }
        finally
        {
            foreach (var display in displays)
            {
                if (display.Window != null) display.Window.Dispose();
                if (display.Host != IntPtr.Zero) DestroyWindow(display.Host);
            }
            Marshal.ReleaseComObject(wallpaper);
        }
    }
}





