using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenLens
{
    public static class Program
    {
        internal const string DisplayName = "WindowsSTS";
        internal const string AppUserModelId = "ScreenLens.Desktop";

        public static void Run(string scriptPath)
        {
            using (var instance = new System.Threading.Mutex(false, @"Local\ScreenLens"))
            {
                if (!instance.WaitOne(0))
                    return;
                try
                {
                    Native.SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
                    var perMonitorV2 = new IntPtr(-4);
                    Native.SetProcessDpiAwarenessContext(perMonitorV2);
                    Native.SetThreadDpiAwarenessContext(perMonitorV2);
                    Application.EnableVisualStyles();
                    using (var app = new LensApplication(scriptPath))
                        Application.Run(app);
                }
                finally { instance.ReleaseMutex(); }
            }
        }

        public static void SelfTest()
        {
            using (var source = new Bitmap(20, 15))
            {
                source.SetPixel(3, 4, Color.Red);
                source.SetPixel(10, 9, Color.Blue);
                var selection = SelectionOverlay.Between(new Point(11, 10), new Point(3, 4));
                using (var crop = source.Clone(selection, PixelFormat.Format32bppArgb))
                using (var stream = new MemoryStream())
                {
                    crop.Save(stream, ImageFormat.Png);
                    stream.Position = 0;
                    using (var image = new Bitmap(stream))
                    {
                        if (image.Size != new Size(8, 6) ||
                            image.GetPixel(0, 0).ToArgb() != Color.Red.ToArgb() ||
                            image.GetPixel(7, 5).ToArgb() != Color.Blue.ToArgb())
                            throw new InvalidOperationException("Selection crop failed.");
                    }
                }
            }
            Console.WriteLine("Reverse drag, crop coordinates, and PNG round trip passed.");
        }
    }

    internal sealed class LensApplication : ApplicationContext
    {
        private readonly Control dispatcher = new Control();
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu = new LensTrayMenu();
        private readonly StartupMenuItem startup;
        private readonly string scriptPath;
        private readonly Native.KeyboardCallback keyboardCallback;
        private readonly IntPtr hook;
        private bool swallowSpace;
        private bool swallowEscape;
        private LensWindow results;
        private SelectionOverlay selector;
        private int searchVersion;
        private bool startupPromptOpen;

        private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupName = "ScreenLens";

        public LensApplication(string scriptPath)
        {
            this.scriptPath = scriptPath;
            // Create a window handle before the keyboard callback can dispatch work.
            var handle = dispatcher.Handle;
            menu.Items.Add(new TrayMenuItem("Select an area", (sender, args) => Select()));
            startup = new StartupMenuItem { Checked = StartsWithWindows() };
            startup.Click += (sender, args) => ToggleStartup();
            menu.Items.Add(startup);
            menu.Items.Add(new TrayMenuItem("Exit", (sender, args) => ExitThread()));
            tray = new NotifyIcon { Icon = LensIcon.Value, Text = Program.DisplayName, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (sender, args) => Select();
            keyboardCallback = OnKeyboard;
            hook = Native.SetWindowsHookEx(13, keyboardCallback, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                tray.ShowBalloonTip(4000, Program.DisplayName, "Win + Space is unavailable. Use the tray menu to select an area.", ToolTipIcon.Warning);
            dispatcher.BeginInvoke(new Action(LensWindow.WarmBrowser));
        }

        private static bool StartsWithWindows()
        {
            try
            {
                using (var run = Registry.CurrentUser.OpenSubKey(StartupKey))
                    return run != null && run.GetValue(StartupName) != null;
            }
            catch (System.Security.SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private void SetStartup(bool enabled)
        {
            using (var run = Registry.CurrentUser.CreateSubKey(StartupKey))
            {
                if (enabled)
                {
                    string host = Path.Combine(Environment.SystemDirectory, "wscript.exe");
                    string launcher = Path.Combine(Path.GetDirectoryName(scriptPath), "Start-WindowsSTS.vbs");
                    string command = "\"" + host + "\" \"" + launcher + "\"";
                    run.SetValue(StartupName, command, RegistryValueKind.String);
                }
                else
                    run.DeleteValue(StartupName, false);
            }
            startup.Checked = enabled;
        }

        private void ToggleStartup()
        {
            try
            {
                SetStartup(!startup.Checked);
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, Program.DisplayName + " startup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && Marshal.ReadInt32(data) == 0x1B)
            {
                int action = message.ToInt32();
                if (action == 0x101 || action == 0x105)
                {
                    if (swallowEscape)
                    {
                        swallowEscape = false;
                        return new IntPtr(1);
                    }
                }
                else if ((action == 0x100 || action == 0x104) && (selector != null || swallowEscape))
                {
                    if (!swallowEscape)
                    {
                        swallowEscape = true;
                        dispatcher.BeginInvoke(new Action(ClearSelection));
                    }
                    return new IntPtr(1);
                }
            }
            if (code >= 0 && Marshal.ReadInt32(data) == 0x20)
            {
                int action = message.ToInt32();
                if (action == 0x101 || action == 0x105)
                {
                    if (swallowSpace)
                    {
                        swallowSpace = false;
                        return new IntPtr(1);
                    }
                }
                else if (action == 0x100 || action == 0x104)
                {
                    bool windows = Native.IsDown(0x5B) || Native.IsDown(0x5C);
                    bool modifier = Native.IsDown(0x10) || Native.IsDown(0x11) || Native.IsDown(0x12);
                    if (swallowSpace || (windows && !modifier))
                    {
                        if (!swallowSpace)
                        {
                            swallowSpace = true;
                            Native.MaskWindowsKeyRelease();
                            dispatcher.BeginInvoke(new Action(SelectFromHotkey));
                        }
                        return new IntPtr(1);
                    }
                }
            }
            return Native.CallNextHookEx(hook, code, message, data);
        }

        private void SelectFromHotkey()
        {
            if (startupPromptOpen)
                return;
            if (selector == null)
            {
                startup.Checked = StartsWithWindows();
                if (!startup.Checked)
                {
                    startupPromptOpen = true;
                    try
                    {
                        using (var backdrop = new StartupBackdrop())
                        using (var prompt = new StartupPrompt(() => SetStartup(true), backdrop))
                        {
                            backdrop.Show();
                            prompt.ShowDialog(backdrop);
                        }
                    }
                    finally { startupPromptOpen = false; }
                }
            }
            Select();
        }

        private void Select()
        {
            if (startupPromptOpen)
                return;
            if (selector != null)
            {
                ClearSelection();
                return;
            }
            try
            {
                selector = new SelectionOverlay(SystemInformation.VirtualScreen);
                selector.IsSearchLoading = () => results != null && !results.IsDisposed && results.IsLoading;
                selector.AdvanceLoadingFrame = () =>
                {
                    if (results != null && !results.IsDisposed)
                        results.AdvanceLoadingFrame();
                };
                selector.SelectionCommitted += (sender, args) => SearchSelection((SelectionOverlay)sender);
                selector.CancelRequested += (sender, args) => ClearSelection();
                selector.FormClosed += (sender, args) =>
                {
                    selector = null;
                    if (results != null && results.Visible)
                        results.Activate();
                };
                selector.Show();
                if (!Native.SetWindowDisplayAffinity(selector.Handle, 0x11))
                    throw new InvalidOperationException("Windows could not exclude the selection overlay from capture.");
                if (results != null)
                {
                    AttachResults();
                    selector.Activate();
                }
            }
            catch (Exception error)
            {
                ClearSelection();
                MessageBox.Show(error.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private async void SearchSelection(SelectionOverlay overlay)
        {
            int version = ++searchVersion;
            try
            {
                var selectedArea = overlay.Selection;
                selectedArea.Offset(overlay.Location);
                byte[] image;
                using (var crop = CaptureSelection(overlay))
                    image = await Task.Run(() => EncodeCrop(crop));
                if (selector != overlay || version != searchVersion)
                    return;
                if (results == null || results.IsDisposed)
                {
                    results = new LensWindow(image, selectedArea);
                    results.LoadingStarted += (sender, args) =>
                    {
                        if (selector != null)
                            selector.StartLoadingFrames();
                    };
                    results.FormClosed += (sender, args) =>
                    {
                        results = null;
                        if (selector != null)
                            ClearSelection();
                    };
                    AttachResults();
                    results.Show();
                }
                else
                    results.Search(image, selectedArea);
            }
            catch (Exception error)
            {
                if (selector == overlay && version == searchVersion)
                    MessageBox.Show(overlay, error.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static Bitmap CaptureSelection(SelectionOverlay overlay)
        {
            var area = overlay.Selection;
            area.Offset(overlay.Location);
            var crop = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
            try
            {
                using (var graphics = Graphics.FromImage(crop))
                    graphics.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
                return crop;
            }
            catch
            {
                crop.Dispose();
                throw;
            }
        }

        private static byte[] EncodeCrop(Bitmap crop)
        {
            using (var stream = new MemoryStream())
            {
                crop.Save(stream, ImageFormat.Png);
                if (stream.Length > 20 * 1024 * 1024)
                {
                    stream.SetLength(0);
                    crop.Save(stream, ImageFormat.Jpeg);
                }
                return stream.ToArray();
            }
        }

        private void ClearSelection()
        {
            ClearSelection(true);
        }

        private void ClearSelection(bool fade)
        {
            if (selector == null)
                return;
            searchVersion++;
            if (fade)
            {
                selector.FadeOut(() => ClearSelection(false));
                return;
            }
            DetachResults();
            var overlay = selector;
            selector = null;
            overlay.Close();
        }

        private void AttachResults()
        {
            results.Owner = selector;
            results.SetSelectionActive(true);
        }

        private void DetachResults()
        {
            if (results == null || results.IsDisposed)
                return;
            results.Owner = null;
            results.SetSelectionActive(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (hook != IntPtr.Zero)
                    Native.UnhookWindowsHookEx(hook);
                ClearSelection(false);
                if (results != null)
                    results.Dispose();
                tray.Dispose();
                menu.Dispose();
                dispatcher.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SelectionOverlay : Form
    {
        private readonly LayeredSurface surface;
        private Point start;
        private bool dragging;
        private Rectangle committed;
        private Rectangle paintedSelection;
        private bool refreshWholeLayer;
        private Point resizeOffset;
        private readonly AnimationTicker animation;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double lastFrame;
        private double borderPhase;
        private double loadingBoost;
        private const double IdleBorderSpeed = .17;
        private const double LoadingBorderSpeed = .82;
        private double releaseStart = -1;
        private double fadeStart = -1;
        private byte layerOpacity;
        private byte fadeFrom;
        private byte fadeTo;
        private double fadeProgress;
        private Action afterFade;
        private static readonly Color[] borderColors =
        {
            Color.FromArgb(66, 133, 244), Color.FromArgb(234, 67, 53),
            Color.FromArgb(251, 188, 4), Color.FromArgb(52, 168, 83)
        };
        public Rectangle Selection { get; private set; }
        internal Func<bool> IsSearchLoading { get; set; }
        internal Action AdvanceLoadingFrame { get; set; }
        public event EventHandler SelectionCommitted;
        public event EventHandler CancelRequested;

        internal void StartLoadingFrames()
        {
            if (afterFade == null && !animation.Enabled)
            {
                animation.Start();
            }
        }

        public SelectionOverlay(Rectangle bounds)
        {
            surface = new LayeredSurface(bounds.Size);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = bounds;
            TopMost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            animation = new AnimationTicker(this, AdvanceBorder);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x80000; // WS_EX_LAYERED
                return parameters;
            }
        }

        protected override void OnVisibleChanged(EventArgs args)
        {
            base.OnVisibleChanged(args);
            if (Visible && surface != null)
                PaintLayer();
        }

        protected override void OnShown(EventArgs args)
        {
            base.OnShown(args);
            StartFade(255, null);
        }

        internal void FadeOut(Action completed)
        {
            if (afterFade != null)
                return;
            dragging = false;
            Capture = false;
            releaseStart = -1;
            StartFade(0, completed);
        }

        private void StartFade(byte opacity, Action completed)
        {
            fadeFrom = layerOpacity;
            fadeTo = opacity;
            fadeStart = clock.Elapsed.TotalSeconds;
            fadeProgress = 0;
            afterFade = completed;
            animation.Start();
        }

        private void AdvanceBorder()
        {
            double now = clock.Elapsed.TotalSeconds;
            bool moving = afterFade == null && (dragging || releaseStart >= 0 ||
                (committed.Width > 4 && committed.Height > 4));
            bool loading = IsSearchLoading != null && IsSearchLoading();
            if (moving)
            {
                double elapsed = Math.Min(.09, now - lastFrame);
                double targetBoost = loading ? LoadingBorderSpeed - IdleBorderSpeed : 0;
                loadingBoost += (targetBoost - loadingBoost) * (1 - Math.Exp(-elapsed * 12));
                double release = now - releaseStart;
                double releaseBoost = releaseStart < 0 ? 0 : 1.85 * Math.Max(0, 1 - release / .24);
                double speed = IdleBorderSpeed + releaseBoost;
                borderPhase = (borderPhase + (speed + loadingBoost) * elapsed) % 1;
                if (releaseStart >= 0 && release >= .24)
                    releaseStart = -1;
            }
            lastFrame = now;
            bool fading = fadeStart >= 0;
            if (fading)
            {
                fadeProgress = Math.Min(1, Math.Min(fadeProgress + .25, (now - fadeStart) / .19));
                double progress = fadeProgress;
                double eased = progress * progress * (3 - 2 * progress);
                layerOpacity = (byte)Math.Round(fadeFrom + (fadeTo - fadeFrom) * eased);
                if (progress >= 1)
                    fadeStart = -1;
            }
            bool steady = moving && !dragging && releaseStart < 0 && !fading && !committed.IsEmpty;
            if (moving)
            {
                var changed = paintedSelection.IsEmpty ? Selection : Rectangle.Union(paintedSelection, Selection);
                var dirty = Rectangle.Intersect(ClientRectangle, Rectangle.Inflate(changed, 5, 5));
                PaintLayer(fading || refreshWholeLayer || dirty.IsEmpty ? (Rectangle?)null : dirty,
                    steady && paintedSelection == committed);
            }
            else if (Visible && IsHandleCreated)
                surface.Present(Handle, Location, layerOpacity);
            if (loading && AdvanceLoadingFrame != null)
                AdvanceLoadingFrame();
            if (fadeStart < 0 && afterFade != null)
            {
                var completed = afterFade;
                afterFade = null;
                animation.Stop();
                completed();
                return;
            }
            if (!moving && !loading && fadeStart < 0)
                animation.Stop();
        }

        internal static Rectangle Between(Point first, Point second)
        {
            return Rectangle.FromLTRB(Math.Min(first.X, second.X), Math.Min(first.Y, second.Y),
                Math.Max(first.X, second.X), Math.Max(first.Y, second.Y));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintLayer();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // The compositor draws the per-pixel overlay supplied by PaintLayer.
        }

        private void PaintLayer(Rectangle? dirty = null, bool borderOnly = false)
        {
            if (!Visible || !IsHandleCreated || IsDisposed)
                return;
            using (var graphics = Graphics.FromImage(surface.Bitmap))
            using (var dim = new SolidBrush(Color.FromArgb(155, 0, 0, 0)))
            {
                if (dirty.HasValue)
                    graphics.SetClip(dirty.Value);
                if (borderOnly && committed.Width > 48 && committed.Height > 48)
                    graphics.ExcludeClip(Rectangle.Inflate(committed, -24, -24));
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.FillRectangle(dim, dirty ?? ClientRectangle);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                if (Selection.Width > 0 && Selection.Height > 0)
                {
                    using (var cutout = RoundedShape.Path(Selection, 16))
                    using (var nearlyClear = new SolidBrush(Color.FromArgb(2, 0, 0, 0)))
                    {
                        // Keep the cutout hit-testable while the live desktop shows through.
                        graphics.FillPath(nearlyClear, cutout);
                    }
                }
                graphics.CompositingMode = CompositingMode.SourceOver;
                PaintSelection(graphics);
            }
            if (!dirty.HasValue || !surface.PresentRegion(Handle, Location, dirty.Value))
                surface.Present(Handle, Location, layerOpacity);
            paintedSelection = Selection;
            refreshWholeLayer = false;
        }

        private Rectangle CancelHint()
        {
            var screen = Screen.FromPoint(Cursor.Position).Bounds;
            return new Rectangle(screen.Left - Left + (screen.Width - 170) / 2, screen.Top - Top + 30, 170, 44);
        }

        private void PaintSelection(Graphics graphics)
        {
            if (Selection.Width > 4 && Selection.Height > 4)
            {
                var inset = RectangleF.Inflate(Selection, -2, -2);
                using (var outline = RoundedShape.Path(inset, 14))
                    DrawTravelingColors(graphics, outline);
                if (!committed.IsEmpty || releaseStart >= 0)
                    DrawHandles(graphics, inset);
            }
            if (!dragging && releaseStart < 0 && committed.IsEmpty)
            {
                var hint = CancelHint();
                using (var pill = RoundedShape.Path(hint, 22))
                using (var background = new SolidBrush(Color.FromArgb(33, 33, 33)))
                    graphics.FillPath(background, pill);
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var label = new Font("Segoe UI Variable Text", 10, FontStyle.Regular))
                using (var text = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
                {
                    const string before = "Press";
                    const string after = "to cancel";
                    const int gap = 8;
                    const int keyWidth = 38;
                    int beforeWidth = (int)Math.Ceiling(graphics.MeasureString(before, label, PointF.Empty, text).Width);
                    int afterWidth = (int)Math.Ceiling(graphics.MeasureString(after, label, PointF.Empty, text).Width);
                    int start = hint.X + (hint.Width - beforeWidth - afterWidth - keyWidth - 2 * gap) / 2;
                    var key = new Rectangle(start + beforeWidth + gap, hint.Y + 8, keyWidth, 28);
                    using (var cap = RoundedShape.Path(key, 7))
                    using (var fill = new SolidBrush(Color.FromArgb(41, 41, 41)))
                    using (var edge = new Pen(Color.FromArgb(120, 120, 120)))
                    {
                        graphics.FillPath(fill, cap);
                        graphics.DrawPath(edge, cap);
                    }
                    graphics.DrawString(before, label, Brushes.WhiteSmoke,
                        new Rectangle(start, hint.Y, beforeWidth + 1, hint.Height), text);
                    graphics.DrawString(after, label, Brushes.WhiteSmoke,
                        new Rectangle(key.Right + gap, hint.Y, afterWidth + 1, hint.Height), text);
                    text.Alignment = StringAlignment.Center;
                    graphics.DrawString("Esc", label, Brushes.WhiteSmoke, key, text);
                }
            }
        }

        private static void DrawHandles(Graphics graphics, RectangleF bounds)
        {
            float radius = Math.Min(14, Math.Min(bounds.Width, bounds.Height) / 2);
            float length = Math.Min(radius + 7, Math.Min(bounds.Width, bounds.Height) / 2);
            using (var stroke = new Pen(Color.White, 5) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var edge = new Pen(Color.FromArgb(205, 105, 105, 105), 7) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var corner = new GraphicsPath())
            {
                corner.AddLine(0, length, 0, radius);
                corner.AddArc(0, 0, radius * 2, radius * 2, 180, 90);
                corner.AddLine(radius, 0, length, 0);
                for (int x = 0; x < 2; x++)
                for (int y = 0; y < 2; y++)
                {
                    var previous = graphics.Save();
                    graphics.TranslateTransform(x == 0 ? bounds.Left : bounds.Right, y == 0 ? bounds.Top : bounds.Bottom);
                    graphics.ScaleTransform(x == 0 ? 1 : -1, y == 0 ? 1 : -1);
                    graphics.DrawPath(edge, corner);
                    graphics.DrawPath(stroke, corner);
                    graphics.Restore(previous);
                }
            }
        }

        private void DrawTravelingColors(Graphics graphics, GraphicsPath path)
        {
            path.Flatten(null, .45f);
            var points = path.PathPoints;
            var lengths = new double[points.Length];
            double perimeter = 0;
            for (int i = 0; i < points.Length; i++)
            {
                var next = points[(i + 1) % points.Length];
                double x = next.X - points[i].X;
                double y = next.Y - points[i].Y;
                lengths[i] = Math.Sqrt(x * x + y * y);
                perimeter += lengths[i];
            }
            using (var stroke = new Pen(Color.White, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                double distance = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    var current = points[i];
                    var next = points[(i + 1) % points.Length];
                    int steps = Math.Max(1, (int)Math.Ceiling(lengths[i] / Math.Max(2, perimeter / 160)));
                    for (int step = 0; step < steps; step++)
                    {
                        float start = (float)step / steps;
                        float end = (float)(step + 1) / steps;
                        double color = ((distance + (start + end) / 2 * lengths[i]) / perimeter - borderPhase + 1) % 1;
                        stroke.Color = BorderColor(color);
                        graphics.DrawLine(stroke, current.X + (next.X - current.X) * start, current.Y + (next.Y - current.Y) * start,
                            current.X + (next.X - current.X) * end, current.Y + (next.Y - current.Y) * end);
                    }
                    distance += lengths[i];
                }
            }
        }

        private static Color BorderColor(double position)
        {
            double index = position * borderColors.Length;
            int left = (int)index;
            var from = borderColors[left];
            var to = borderColors[(left + 1) % borderColors.Length];
            double mix = index - left;
            double shine = .55 * Math.Max(0, 1 - Math.Abs(position - .32) / .09);
            return Color.FromArgb(
                (int)((from.R + (to.R - from.R) * mix) * (1 - shine) + 255 * shine),
                (int)((from.G + (to.G - from.G) * mix) * (1 - shine) + 255 * shine),
                (int)((from.B + (to.B - from.B) * mix) * (1 - shine) + 255 * shine));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || afterFade != null)
                return;
            if (committed.IsEmpty)
            {
                if (CancelHint().Contains(e.Location))
                {
                    Cancel();
                    return;
                }
                start = e.Location;
                resizeOffset = Point.Empty;
                refreshWholeLayer = true;
            }
            else
            {
                Point corner;
                if (!TryCorner(e.Location, out corner))
                    return;
                start = new Point(corner.X == committed.Left ? committed.Right : committed.Left,
                    corner.Y == committed.Top ? committed.Bottom : committed.Top);
                resizeOffset = new Point(corner.X - e.X, corner.Y - e.Y);
            }
            dragging = true;
            releaseStart = -1;
            Capture = true;
            lastFrame = clock.Elapsed.TotalSeconds;
            animation.Start();
            Invalidate();
        }

        private void UpdateSelection(Point point)
        {
            point.Offset(resizeOffset);
            point.X = Math.Max(0, Math.Min(ClientSize.Width, point.X));
            point.Y = Math.Max(0, Math.Min(ClientSize.Height, point.Y));
            Selection = Between(start, point);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging)
            {
                Point corner;
                if (TryCorner(e.Location, out corner))
                    Cursor = (corner.X == committed.Left) == (corner.Y == committed.Top) ? Cursors.SizeNWSE : Cursors.SizeNESW;
                else
                    Cursor = committed.IsEmpty
                        ? (CancelHint().Contains(e.Location) ? Cursors.Hand : Cursors.Cross)
                        : Cursors.Default;
                return;
            }
            UpdateSelection(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging || e.Button != MouseButtons.Left)
                return;
            UpdateSelection(e.Location);
            dragging = false;
            Capture = false;
            if (Selection.Width >= 3 && Selection.Height >= 3 && Selection != committed)
            {
                committed = Selection;
                releaseStart = clock.Elapsed.TotalSeconds;
                var handler = SelectionCommitted;
                if (handler != null)
                    handler(this, EventArgs.Empty);
            }
            else
            {
                if (committed.IsEmpty && fadeStart < 0)
                    animation.Stop();
                Selection = committed;
                Invalidate();
            }
        }

        private bool TryCorner(Point point, out Point corner)
        {
            corner = new Point(point.X < committed.Left + committed.Width / 2 ? committed.Left : committed.Right,
                point.Y < committed.Top + committed.Height / 2 ? committed.Top : committed.Bottom);
            return !committed.IsEmpty && Math.Abs(point.X - corner.X) <= 23 && Math.Abs(point.Y - corner.Y) <= 23;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture || !dragging)
                return;
            dragging = false;
            Selection = committed;
            if (committed.IsEmpty && fadeStart < 0)
                animation.Stop();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                animation.Dispose();
                surface.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData != Keys.Escape)
                return base.ProcessCmdKey(ref message, keyData);
            Cancel();
            return true;
        }

        private void Cancel()
        {
            var handler = CancelRequested;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }
    }

    internal sealed class AnimationTicker : IDisposable
    {
        private const int FrameInterval = 16;
        private readonly Control owner;
        private readonly Action draw;
        private readonly FrameWait timer;
        private System.Threading.RegisteredWaitHandle registeredWait;
        private volatile bool enabled;
        private int pending;

        internal AnimationTicker(Control owner, Action draw)
        {
            this.owner = owner;
            this.draw = draw;
            const uint access = 0x100002; // SYNCHRONIZE | TIMER_MODIFY_STATE
            IntPtr handle = CreateWaitableTimerEx(IntPtr.Zero, null, 2, access);
            if (handle == IntPtr.Zero)
                handle = CreateWaitableTimerEx(IntPtr.Zero, null, 0, access);
            if (handle == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            timer = new FrameWait(handle);
        }

        internal bool Enabled { get { return enabled; } }

        internal static async Task Run(Control owner, int duration, Action<double> draw)
        {
            if (owner.IsDisposed)
                return;
            var completion = new TaskCompletionSource<bool>();
            var elapsed = Stopwatch.StartNew();
            EventHandler disposed = (sender, args) => completion.TrySetResult(false);
            using (var frames = new AnimationTicker(owner, () =>
            {
                try
                {
                    double progress = Math.Min(1, elapsed.Elapsed.TotalMilliseconds / duration);
                    draw(progress);
                    if (progress >= 1)
                        completion.TrySetResult(true);
                }
                catch (Exception error) { completion.TrySetException(error); }
            }))
            {
                owner.Disposed += disposed;
                try
                {
                    draw(0);
                    frames.Start();
                    await completion.Task;
                }
                finally { owner.Disposed -= disposed; }
            }
        }

        internal void Start()
        {
            if (enabled)
                return;
            long due = -FrameInterval * 10000L;
            if (!SetWaitableTimer(timer.SafeWaitHandle, ref due, FrameInterval, IntPtr.Zero, IntPtr.Zero, false))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            enabled = true;
            registeredWait = System.Threading.ThreadPool.RegisterWaitForSingleObject(timer, QueueFrame, null, -1, false);
        }

        internal void Stop()
        {
            if (!enabled)
                return;
            enabled = false;
            CancelWaitableTimer(timer.SafeWaitHandle);
            registeredWait.Unregister(null);
            registeredWait = null;
        }

        private void QueueFrame(object state, bool timedOut)
        {
            if (!enabled || System.Threading.Interlocked.Exchange(ref pending, 1) != 0)
                return;
            try
            {
                owner.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (enabled && !owner.IsDisposed)
                            draw();
                    }
                    finally { System.Threading.Interlocked.Exchange(ref pending, 0); }
                }));
            }
            catch (InvalidOperationException)
            {
                System.Threading.Interlocked.Exchange(ref pending, 0);
            }
        }

        public void Dispose()
        {
            Stop();
            timer.Dispose();
        }

        private sealed class FrameWait : System.Threading.WaitHandle
        {
            internal FrameWait(IntPtr handle)
            {
                SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, true);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle timer, ref long due,
            int period, IntPtr callback, IntPtr context, bool resume);
        [DllImport("kernel32.dll")]
        private static extern bool CancelWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle timer);
    }

    internal sealed class LayeredSurface : IDisposable
    {
        private readonly Size size;
        private readonly int[] regionUpdate = new int[11];
        private IntPtr dc;
        private IntPtr dib;
        private IntPtr previous;
        internal Bitmap Bitmap { get; private set; }

        internal LayeredSurface(Size size)
        {
            this.size = size;
            try
            {
                dc = CreateCompatibleDC(IntPtr.Zero);
                var header = new BitmapHeader { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32 };
                IntPtr pixels;
                dib = CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
                if (dc == IntPtr.Zero || dib == IntPtr.Zero || pixels == IntPtr.Zero)
                    throw new InvalidOperationException("Windows could not allocate the selection overlay.");
                previous = SelectObject(dc, dib);
                Bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Present(IntPtr window, Point location, byte opacity)
        {
            var dimensions = size;
            var origin = Point.Empty;
            var blend = new Blend { Opacity = opacity, Alpha = 1 };
            UpdateLayeredWindow(window, IntPtr.Zero, ref location, ref dimensions, dc, ref origin, 0, ref blend, 2);
        }

        internal bool PresentRegion(IntPtr window, Point location, Rectangle dirty)
        {
            regionUpdate[0] = location.X;
            regionUpdate[1] = location.Y;
            regionUpdate[2] = size.Width;
            regionUpdate[3] = size.Height;
            regionUpdate[6] = dirty.Left;
            regionUpdate[7] = dirty.Top;
            regionUpdate[8] = dirty.Right;
            regionUpdate[9] = dirty.Bottom;
            regionUpdate[10] = 0x01FF0000; // AC_SRC_OVER, full opacity, AC_SRC_ALPHA
            var pinned = GCHandle.Alloc(regionUpdate, GCHandleType.Pinned);
            try
            {
                var data = pinned.AddrOfPinnedObject();
                var update = new LayerUpdate
                {
                    Size = Marshal.SizeOf(typeof(LayerUpdate)),
                    Position = data,
                    Dimensions = IntPtr.Add(data, 8),
                    Source = dc,
                    SourcePoint = IntPtr.Add(data, 16),
                    Dirty = IntPtr.Add(data, 24),
                    Blend = IntPtr.Add(data, 40),
                    Flags = 2
                };
                return UpdateLayeredWindowIndirect(window, ref update);
            }
            finally { pinned.Free(); }
        }

        public void Dispose()
        {
            if (Bitmap != null)
            {
                Bitmap.Dispose();
                Bitmap = null;
            }
            if (previous != IntPtr.Zero)
                SelectObject(dc, previous);
            if (dib != IntPtr.Zero)
                DeleteObject(dib);
            if (dc != IntPtr.Zero)
                DeleteDC(dc);
            dc = dib = previous = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            public int Size, Width, Height;
            public short Planes, Bits;
            public int Compression, ImageSize, XResolution, YResolution, ColorsUsed, ImportantColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Blend { public byte Operation, Flags, Opacity, Alpha; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LayerUpdate
        {
            public int Size;
            public IntPtr Target, Position, Dimensions, Source, SourcePoint;
            public uint ColorKey;
            public IntPtr Blend;
            public int Flags;
            public IntPtr Dirty;
        }

        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage, out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target, ref Point location,
            ref Size size, IntPtr source, ref Point origin, uint color, ref Blend blend, uint flags);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindowIndirect(IntPtr window, ref LayerUpdate update);
    }

    internal static class LensIcon
    {
        internal static readonly Icon Value = Draw();

        private static Icon Draw()
        {
            using (var bitmap = RenderLogo(32))
            {
                IntPtr handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle))
                        return (Icon)icon.Clone();
                }
                finally { DestroyIcon(handle); }
            }
        }

        internal static Bitmap RenderLogo(int size)
        {
            var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.ScaleTransform(size / 32f, size / 32f);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var blue = Color.FromArgb(45, 126, 255);
                using (var handleGradient = new LinearGradientBrush(new PointF(20, 20), new PointF(29, 29),
                    blue, Color.FromArgb(18, 187, 250)))
                using (var handlePen = new Pen(handleGradient, 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    graphics.DrawLine(handlePen, 20, 20, 28, 28);
                using (var pen = new Pen(blue, 4.5f)
                    { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    int[] angles = { 0, 42, 92, 134, 176, 222, 266, 312, 360 };
                    Color[] colors =
                    {
                        blue, Color.FromArgb(24, 173, 236), Color.FromArgb(0, 175, 99),
                        Color.FromArgb(154, 218, 20), Color.FromArgb(255, 208, 0),
                        Color.FromArgb(255, 124, 25), Color.FromArgb(246, 54, 71),
                        Color.FromArgb(177, 75, 239), blue
                    };
                    for (int segment = 0; segment < angles.Length - 1; segment++)
                    {
                        int end = angles[segment + 1];
                        for (int angle = angles[segment]; angle < end; angle += 2)
                        {
                            double mix = (angle + 1.0 - angles[segment]) / (end - angles[segment]);
                            Color from = colors[segment];
                            Color to = colors[segment + 1];
                            pen.Color = Color.FromArgb((int)Math.Round(from.R + (to.R - from.R) * mix),
                                (int)Math.Round(from.G + (to.G - from.G) * mix),
                                (int)Math.Round(from.B + (to.B - from.B) * mix));
                            graphics.DrawArc(pen, 4, 4, 19, 19, angle, 2);
                        }
                    }
                }
            }
            return bitmap;
        }

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    }

    internal static class Native
    {
        internal static void MaskWindowsKeyRelease()
        {
            // Space is consumed by the hook, so give the shell an intervening
            // key event before Win is released. VK_E8 has no assigned action.
            const byte mask = 0xE8;
            keybd_event(mask, 0, 0, UIntPtr.Zero);
            keybd_event(mask, 0, 2, UIntPtr.Zero);
        }

        [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
        internal delegate IntPtr KeyboardCallback(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int id, KeyboardCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string name);
        internal static bool IsDown(int key) { return GetAsyncKeyState(key) < 0; }
    }
}
