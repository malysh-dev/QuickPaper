using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal sealed class Carousel : Window
{
    private const int StripHeight = 540;
    private readonly Strip strip;

    internal Carousel(string[] images, System.Drawing.Rectangle monitor, Action<string> apply, Action chooseFolder)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "QuickPaper";
        Width = monitor.Width;
        Height = monitor.Height;
        var shade = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0));
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        foreach (int row in new[] { 0, 2 })
        {
            var margin = new Border { Background = shade };
            margin.MouseLeftButtonDown += delegate { Close(); };
            Grid.SetRow(margin, row);
            layout.Children.Add(margin);
        }
        strip = new Strip(images, apply, shade) { Height = StripHeight };
        Grid.SetRow(strip, 1);
        layout.Children.Add(strip);
        var choose = new Button {
            Content = "Выбрать свои обои…", Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(230, 40, 40, 40)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(145, 180, 180, 180)), Margin = new Thickness(0, 8, 0, 0)
        };
        choose.Click += delegate { chooseFolder(); };
        Grid.SetRow(choose, 2);
        layout.Children.Add(choose);
        Content = layout;

        SourceInitialized += delegate {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowPos(hwnd, new IntPtr(-1), monitor.X, monitor.Y, monitor.Width, monitor.Height, 0x0010);
        };
        if (SystemParameters.ClientAreaAnimation)
        {
            Loaded += delegate { shade.BeginAnimation(Brush.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(175)) { FillBehavior = FillBehavior.Stop }); };
        }
        ContentRendered += delegate { Keyboard.Focus(strip); };
        Deactivated += delegate {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (IsVisible && !IsActive) Close();
            }));
        };
        Closed += delegate { strip.Stop(); };
        PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private sealed class Strip : FrameworkElement
    {
        private const double Spacing = 8;
        private const int Page = 9;
        private static readonly Pen Selection = new Pen(new SolidColorBrush(Color.FromArgb(128, 255, 255, 255)), 2);
        private readonly string[] paths;
        private readonly ImageBrush[] thumbnails;
        private sealed class CachedTile
        {
            internal DateTime Modified;
            internal ImageBrush Brush;
            internal long Bytes;
            internal long Used;
        }
        private static readonly Dictionary<string, CachedTile> cache = new Dictionary<string, CachedTile>(StringComparer.OrdinalIgnoreCase);
        private static long cacheBytes, usage;
        private readonly double[] revealStart;
        private readonly Stopwatch opening = new Stopwatch();
        private const double RevealDuration = 285;
        private double revealEnd;
        private bool revealing;
        private double velocity;
        private double lastFrame;
        private readonly Rect[] tiles;
        private readonly VisualCollection visuals;
        private readonly DrawingVisual[] pictures;
        private readonly MatrixTransform[] placement;
        private readonly DrawingVisual outline = new DrawingVisual();
        private readonly Action<string> apply;
        private readonly Brush shade;
        private readonly CancellationTokenSource decoding = new CancellationTokenSource();
        private readonly Stopwatch animation = new Stopwatch();
        private int selected;
        private double offset;
        private readonly double[] centerOffsets;
        private double Minimum { get { return centerOffsets[0]; } }
        private double Maximum { get { return centerOffsets[centerOffsets.Length - 1]; } }
        private double origin;
        private double destination;
        private double duration;
        private bool moving;
        private bool flick;
        private bool dragging;
        private int pressed = -1;
        private double mouseStart;
        private double dragStart;

        internal Strip(string[] paths, Action<string> apply, Brush shade)
        {
            this.shade = shade;
            this.paths = paths;
            selected = (paths.Length - 1) / 2;
            this.apply = apply;
            thumbnails = new ImageBrush[paths.Length];
            revealStart = new double[paths.Length];
            tiles = new Rect[paths.Length];
            centerOffsets = new double[paths.Length];
            visuals = new VisualCollection(this);
            pictures = new DrawingVisual[paths.Length];
            placement = new MatrixTransform[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                placement[i] = new MatrixTransform();
                pictures[i] = new DrawingVisual { Transform = placement[i] };
                visuals.Add(pictures[i]);
            }
            visuals.Add(outline);
            Focusable = true;
            ClipToBounds = true;
            Loaded += async delegate {

                // Load the central preview first, then its neighbours on alternating sides.
                int middle = (paths.Length - 1) / 2;
                for (int step = 0; step < paths.Length && !decoding.IsCancellationRequested; step++)
                {
                    int i = step % 2 == 0 ? middle - step / 2 : middle + (step + 1) / 2;
                    string path = paths[i];
                    DateTime modified = File.GetLastWriteTimeUtc(path);
                    CachedTile cached;
                    if (cache.TryGetValue(path, out cached) && cached.Modified == modified)
                    {
                        cached.Used = ++usage;
                        thumbnails[i] = cached.Brush;
                        ShowTile(i);
                        continue;
                    }
                    var image = await Task.Run(() => Decode(path));
                    if (decoding.IsCancellationRequested) break;
                    if (image == null) continue;
                    var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill, Opacity = 0.88 };
                    brush.Freeze();
                    if (cached != null) cacheBytes -= cached.Bytes;
                    cached = new CachedTile { Brush = brush, Modified = modified, Used = ++usage,
                        Bytes = (long)image.PixelWidth * image.PixelHeight * 4 };
                    cache[path] = cached;
                    cacheBytes += cached.Bytes;
                    while (cacheBytes > 64L * 1024 * 1024 && cache.Count > 0)
                    {
                        string oldest = null;
                        foreach (var item in cache)
                            if (oldest == null || item.Value.Used < cache[oldest].Used) oldest = item.Key;
                        cacheBytes -= cache[oldest].Bytes;
                        cache.Remove(oldest);
                    }
                    thumbnails[i] = brush;
                    ShowTile(i);
                    if (!decoding.IsCancellationRequested) InvalidateVisual();
                }
                if (!decoding.IsCancellationRequested) InvalidateVisual();
            };
            SizeChanged += delegate {
                for (int i = 0; i < pictures.Length; i++) DrawTile(i);
                MeasureScroll();
            };
        }

        protected override int VisualChildrenCount { get { return visuals == null ? 0 : visuals.Count; } }
        protected override Visual GetVisualChild(int index) { return visuals[index]; }

        private void ShowTile(int index)
        {
            DrawTile(index);
            if (!SystemParameters.ClientAreaAnimation) return;
            if (!opening.IsRunning) opening.Start();
            int distance = Math.Abs(index - (paths.Length - 1) / 2);
            revealStart[index] = Math.Max(opening.Elapsed.TotalMilliseconds, 48 * Math.Min(distance, 8));
            revealEnd = Math.Max(revealEnd, revealStart[index] + RevealDuration);
            if (!revealing) CompositionTarget.Rendering += RevealFrame;
            revealing = true;
        }

        private void RevealFrame(object sender, EventArgs e)
        {
            InvalidateVisual();
            if (opening.Elapsed.TotalMilliseconds < revealEnd) return;
            CompositionTarget.Rendering -= RevealFrame;
            revealing = false;
        }

        private void DrawTile(int index)
        {
            using (var dc = pictures[index].RenderOpen())
                if (thumbnails[index] != null)
                    dc.DrawRectangle(thumbnails[index], null, new Rect(0, 0, BaseWidth, ActualHeight));
        }

        private static BitmapSource Decode(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.StreamSource = stream;
                    image.DecodePixelHeight = 500;
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
            }
            catch (IOException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (FormatException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private double BaseWidth { get { return Math.Max(1, ActualWidth / Page - 10); } }

        private double Scale(double x)
        {
            double center = ActualWidth / 2;
            double distance = Math.Min(1, Math.Abs(x + BaseWidth * 0.4 - center) / Math.Max(1, center));
            return 0.3 + 0.5 * (1 - distance * distance * (3 - 2 * distance));
        }

        private void Layout(double scroll)
        {
            double x = -scroll;
            double width = BaseWidth;
            for (int i = 0; i < tiles.Length; i++)
            {
                double scale = Scale(x);
                double height = ActualHeight * scale;
                tiles[i] = new Rect(x, (ActualHeight - height) / 2, width * scale, height);
                x += width * scale + Spacing;
            }

        }

        private void MeasureScroll()
        {
            EndScroll();
            double width = BaseWidth;
            // A card at peak magnification is 0.8 times its base width.
            double left = ActualWidth / 2 - width * 0.4;
            centerOffsets[0] = -left;
            for (int i = 1; i < centerOffsets.Length; i++)
            {
                // Invert the layout step to find the start position that puts
                // the next card at exactly the same screen center.
                double low = left - Spacing - width * 0.8;
                double high = left - Spacing - width * 0.3;
                for (int j = 0; j < 24 && high - low > 0.00001; j++)
                {
                    double guess = (low + high) / 2;
                    if (guess + width * Scale(guess) + Spacing < left) low = guess;
                    else high = guess;
                }
                left = (low + high) / 2;
                centerOffsets[i] = -left;
            }
            offset = centerOffsets[selected];
            InvalidateVisual();
        }

        private int NearestCard()
        {
            int index = Array.BinarySearch(centerOffsets, offset);
            if (index >= 0) return index;
            int right = ~index;
            if (right == 0) return 0;
            if (right == centerOffsets.Length) return right - 1;
            return offset - centerOffsets[right - 1] < centerOffsets[right] - offset ? right - 1 : right;
        }

        private void Settle()
        {
            selected = NearestCard();
            ScrollTo(centerOffsets[selected], 145);
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            Layout(offset);
            double right = 0;
            double now = opening.Elapsed.TotalMilliseconds;
            Rect active = Rect.Empty;
            for (int i = 0; i < tiles.Length; i++)
            {
                Rect rect = tiles[i];
                double progress = thumbnails[i] == null ? 0 : 1;
                if (revealing && progress > 0)
                {
                    double t = Math.Max(0, Math.Min(1, (now - revealStart[i]) / RevealDuration));
                    progress = 1 - (1 - t) * (1 - t) * (1 - t);
                }
                double remaining = 1 - progress;
                if (remaining > 0)
                {
                    double shrink = 0.06 * remaining;
                    rect = new Rect(rect.X + rect.Width * shrink / 2,
                        rect.Y + rect.Height * shrink / 2 + 22 * remaining,
                        rect.Width * (1 - shrink), rect.Height * (1 - shrink));
                }
                pictures[i].Opacity = progress;
                if (i == selected) { active = rect; outline.Opacity = progress; }
                double scale = rect.Width / BaseWidth;
                placement[i].Matrix = new Matrix(scale, 0, 0, scale, rect.X, rect.Y);
                if (rect.Right <= 0 || rect.Left >= ActualWidth) continue;
                double left = Math.Max(0, rect.Left);
                if (left > right) dc.DrawRectangle(shade, null, new Rect(right, 0, left - right, ActualHeight));
                right = Math.Min(ActualWidth, rect.Right);
                if (remaining > 0)
                {
                    dc.PushOpacity(remaining);
                    dc.DrawRectangle(shade, null, rect);
                    dc.Pop();
                }
                dc.DrawRectangle(shade, null, new Rect(left, 0, right - left, rect.Top));
                dc.DrawRectangle(shade, null, new Rect(left, rect.Bottom, right - left, ActualHeight - rect.Bottom));
            }
            if (right < ActualWidth) dc.DrawRectangle(shade, null, new Rect(right, 0, ActualWidth - right, ActualHeight));

            using (var border = outline.RenderOpen())
                if (active.Width > 2 && active.Height > 2)
                    border.DrawRectangle(null, Selection, new Rect(active.X + 1, active.Y + 1, active.Width - 2, active.Height - 2));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int step;
            switch (e.Key)
            {
                case Key.Right:
                case Key.J: step = 1; break;
                case Key.Left:
                case Key.K: step = -1; break;
                case Key.PageDown:
                case Key.D: step = Page; break;
                case Key.PageUp:
                case Key.U: step = -Page; break;
                case Key.Enter:
                case Key.Space:
                    e.Handled = true;
                    apply(paths[selected]);
                    return;
                default: return;
            }
            e.Handled = true;
            selected = Math.Max(0, Math.Min(paths.Length - 1, selected + step));
            ScrollTo(centerOffsets[selected], 145);
        }

        private int Hit(double x)
        {
            Layout(offset);
            for (int i = 0; i < tiles.Length; i++)
                if (x >= tiles[i].Left && x < tiles[i].Right) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            double x = e.GetPosition(this).X;
            if (pressed >= 0 && e.LeftButton == MouseButtonState.Pressed)
            {
                dragging |= Math.Abs(x - mouseStart) > 5;
                if (dragging)
                    offset = Math.Max(Minimum, Math.Min(Maximum, dragStart + mouseStart - x));
            }
            int tile = Hit(x);
            if (!dragging && (tile < 0 || tile == selected)) return;
            if (tile >= 0) selected = tile;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            mouseStart = e.GetPosition(this).X;
            pressed = Hit(mouseStart);
            if (pressed < 0) return;
            EndScroll();
            dragging = false;
            dragStart = offset;
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            int clicked = Hit(e.GetPosition(this).X);
            bool activate = !dragging && pressed >= 0 && pressed == clicked;
            pressed = -1;
            ReleaseMouseCapture();
            if (dragging) Settle();
            dragging = false;
            if (activate) apply(paths[clicked]);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            double impulse = -e.Delta * 8.0;
            if (!moving || !flick || Math.Sign(velocity) != Math.Sign(impulse)) velocity = 0;
            velocity = Math.Max(-6000, Math.Min(6000, velocity + impulse));
            flick = true;
            if (!moving) CompositionTarget.Rendering += RenderFrame;
            moving = true;
            lastFrame = 0;
            animation.Restart();
            e.Handled = true;
        }

        private void ScrollTo(double target, double milliseconds)
        {
            destination = Math.Max(Minimum, Math.Min(Maximum, target));
            origin = offset;
            duration = milliseconds;
            flick = false;
            if (Math.Abs(destination - origin) < 0.1) { offset = destination; EndScroll(); InvalidateVisual(); return; }
            if (!moving) CompositionTarget.Rendering += RenderFrame;
            moving = true;
            animation.Restart();
        }

        private void RenderFrame(object sender, EventArgs e)
        {
            if (flick)
            {
                double now = animation.Elapsed.TotalSeconds;
                double decay = Math.Exp(-5.0 * (now - lastFrame));
                lastFrame = now;
                offset = Math.Max(Minimum, Math.Min(Maximum, offset + velocity * (1 - decay) / 5.0));
                velocity *= decay;
                InvalidateVisual();
                selected = NearestCard();
                if (Math.Abs(velocity) < 45 || offset <= Minimum || offset >= Maximum) Settle();
                return;
            }
            double time = Math.Min(1, animation.Elapsed.TotalMilliseconds / duration);
            double progress = time * time * (3 - 2 * time);
            offset = origin + (destination - origin) * progress;
            InvalidateVisual();
            if (time >= 1) EndScroll();
        }

        private void EndScroll()
        {
            if (moving) CompositionTarget.Rendering -= RenderFrame;
            animation.Stop();
            moving = false;
        }

        internal void Stop()
        {
            decoding.Cancel();
            if (revealing) CompositionTarget.Rendering -= RevealFrame;
            opening.Stop();
            EndScroll();
        }
    }
}






