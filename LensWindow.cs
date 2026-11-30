using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ScreenLens
{
    internal sealed class LensWindow : Form
    {
        private const string ImagesPage = "https://www.google.com/imghp?hl=en";
        private const string LensFileInput = "input[type=file][accept*=image], input[type=file][name=encoded_image]";
        internal const int FrameRadius = LensButton.ControlSize / 2;
        internal static readonly Color FrameColor = Color.FromArgb(58, 58, 58);
        private const int ContentInset = 12;
        private const int ScreenMargin = 12;
        private const int ToolbarHeight = LensButton.ControlSize + ContentInset;
        private const int ToolbarButtonGap = 7;
        private const int CollapsedHeight = ToolbarHeight + 2 * ContentInset + 8;
        private static readonly Size MinimumPopupSize = new Size(300, 280);
        internal const int ContentRadius = 16;
        private static Task<CoreWebView2Environment> environmentTask;
        private readonly WebView2 browser = new WebView2 { Dock = DockStyle.Fill, Visible = false };
        private readonly LoadingGhost ghost = new LoadingGhost();
        private readonly FrameEdge frameEdge = new FrameEdge();
        private byte[] image;
        private Task entrance;
        private int loadingVersion;
        private bool revealing;
        private bool captureExcluded;
        private bool submitOnLoad = true;
        private int navigationVersion;
        private ulong navigationId;
        private int probeVersion = -1;
        private bool frameReady;
        private int revealHeight;
        private bool closing;
        private bool allowClose;
        internal event EventHandler LoadingStarted;
        internal bool IsPinned { get; private set; }

        internal LensWindow(byte[] image, Rectangle selection)
        {
            this.image = image;
            Text = Program.DisplayName;
            Icon = LensIcon.Value;
            FormBorderStyle = FormBorderStyle.None;
            var workArea = Screen.FromRectangle(selection).WorkingArea;
            var size = new Size(Math.Min(520, workArea.Width), Math.Min(800, workArea.Height));
            StartPosition = FormStartPosition.Manual;
            var preferred = new Rectangle(selection.Left + (selection.Width - size.Width) / 2,
                selection.Top + (selection.Height - size.Height) / 2, size.Width, size.Height);
            var position = FindPlacement(selection, preferred, WorkingAreas());
            revealHeight = Math.Min(CollapsedHeight, position.Height);
            Bounds = position;
            Opacity = 0;
            BackColor = Color.FromArgb(30, 30, 30);
            Padding = new Padding(ContentInset);
            browser.DefaultBackgroundColor = BackColor;
            var toolbar = new Panel { Dock = DockStyle.Top, Height = ToolbarHeight };
            var handle = new Panel { Bounds = new Rectangle(4, 0, 70, LensButton.ControlSize), Cursor = Cursors.SizeAll,
                AccessibleName = "Move window" };
            handle.Paint += PaintHandle;
            handle.MouseDown += DragWindow;
            toolbar.Controls.Add(handle);
            var close = new LensButton("Close", LensButton.Glyph.Close) { Left = toolbar.Width - LensButton.ControlSize };
            var retry = new LensButton("Retry Lens", LensButton.Glyph.Refresh) { Left = close.Left - LensButton.ControlSize - ToolbarButtonGap };
            var pin = new LensButton("Pin window", LensButton.Glyph.Pin) { Left = retry.Left - LensButton.ControlSize - ToolbarButtonGap };
            close.Click += (sender, args) => Close();
            retry.Click += (sender, args) => NavigateToImages(true);
            toolbar.Controls.Add(close);
            toolbar.Controls.Add(retry);
            toolbar.Controls.Add(pin);
            var tips = new ToolTip();
            tips.SetToolTip(close, "Close");
            tips.SetToolTip(retry, "Retry Lens");
            tips.SetToolTip(pin, "Pin window");
            pin.Click += (sender, args) =>
            {
                IsPinned = !IsPinned;
                TopMost = captureExcluded || IsPinned;
                pin.Highlighted = IsPinned;
                pin.AccessibleName = IsPinned ? "Unpin window" : "Pin window";
                tips.SetToolTip(pin, pin.AccessibleName);
                pin.Invalidate();
            };
            Disposed += (sender, args) => { tips.Dispose(); ghost.Dispose(); frameEdge.Dispose(); };
            Controls.Add(browser);
            Controls.Add(toolbar);
            browser.Resize += (sender, args) => { RoundControl(browser, ContentRadius); PositionGhost(); };
            RoundControl(browser, ContentRadius);
            Move += (sender, args) =>
            {
                PositionGhost();
                if (frameEdge.Visible)
                    frameEdge.Location = Location;
            };
            Shown += async (sender, args) =>
            {
                entrance = AnimateEntrance();
                await entrance;
                if (IsDisposed || closing)
                    return;
                browser.Visible = true;
                CoverBrowser();
                await InitializeBrowser();
            };
        }

        internal void Search(byte[] selection, Rectangle selectedArea)
        {
            image = selection;
            if (closing)
                return;
            if (entrance != null && !entrance.IsCompleted)
            {
                SearchAfterEntrance(selection, selectedArea);
                return;
            }
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            if (Bounds.IntersectsWith(selectedArea))
                Bounds = FindPlacement(selectedArea, Bounds, WorkingAreas());
            Activate();
            if (browser.CoreWebView2 == null)
                CoverBrowser();
            else
                NavigateToImages(true);
        }

        private async void SearchAfterEntrance(byte[] selection, Rectangle selectedArea)
        {
            await entrance;
            if (!IsDisposed && ReferenceEquals(selection, image))
                Search(selection, selectedArea);
        }

        internal bool IsLoading
        {
            get { return ghost.Visible || (entrance != null && !entrance.IsCompleted); }
        }

        private static Rectangle[] WorkingAreas()
        {
            return Array.ConvertAll(Screen.AllScreens, screen => screen.WorkingArea);
        }

        internal static Rectangle FindPlacement(Rectangle selection, Rectangle preferred, Rectangle[] workAreas)
        {
            workAreas = Array.ConvertAll(workAreas, area =>
            {
                int spareWidth = area.Width - Math.Min(preferred.Width, MinimumPopupSize.Width);
                int spareHeight = area.Height - Math.Min(preferred.Height, MinimumPopupSize.Height);
                int margin = Math.Min(ScreenMargin, Math.Max(0, Math.Min(spareWidth, spareHeight) / 2));
                return Rectangle.Inflate(area, -margin, -margin);
            });
            var padded = Rectangle.Inflate(selection, 12, 12);
            Rectangle candidate = FindClearPlacement(padded, preferred, workAreas);
            if (candidate.IsEmpty)
                candidate = FindClearPlacement(selection, preferred, workAreas);
            if (!candidate.IsEmpty)
                return candidate;

            // A selection can fill every screen. Use the placement with the smallest overlap.
            Rectangle best = preferred;
            long bestOverlap = long.MaxValue;
            double nearest = double.MaxValue;
            foreach (var area in workAreas)
            {
                int width = Math.Min(preferred.Width, area.Width);
                int height = Math.Min(preferred.Height, area.Height);
                foreach (int x in new[] { area.Left, area.Right - width, preferred.Left })
                foreach (int y in new[] { area.Top, area.Bottom - height, preferred.Top })
                {
                    var placed = FitToArea(new Rectangle(x, y, width, height), area);
                    var intersection = Rectangle.Intersect(selection, placed);
                    long overlap = (long)intersection.Width * intersection.Height;
                    double distance = PlacementDistance(preferred, placed);
                    if (overlap < bestOverlap || (overlap == bestOverlap && distance < nearest))
                    {
                        best = placed;
                        bestOverlap = overlap;
                        nearest = distance;
                    }
                }
            }
            return best;
        }

        private static Rectangle FindClearPlacement(Rectangle selection, Rectangle preferred, Rectangle[] workAreas)
        {
            Rectangle best = Rectangle.Empty;
            long largest = 0;
            double nearest = double.MaxValue;
            foreach (var area in workAreas)
            {
                var blocked = Rectangle.Intersect(selection, area);
                var spaces = selection.IntersectsWith(area)
                    ? new[]
                    {
                        Rectangle.FromLTRB(blocked.Right, area.Top, area.Right, area.Bottom),
                        Rectangle.FromLTRB(area.Left, area.Top, blocked.Left, area.Bottom),
                        Rectangle.FromLTRB(area.Left, blocked.Bottom, area.Right, area.Bottom),
                        Rectangle.FromLTRB(area.Left, area.Top, area.Right, blocked.Top)
                    }
                    : new[] { area };
                foreach (var space in spaces)
                {
                    if (space.Width < Math.Min(preferred.Width, MinimumPopupSize.Width) ||
                        space.Height < Math.Min(preferred.Height, MinimumPopupSize.Height))
                        continue;
                    var placed = FitToArea(preferred, space);
                    long size = (long)placed.Width * placed.Height;
                    double distance = PlacementDistance(preferred, placed);
                    if (size > largest || (size == largest && distance < nearest))
                    {
                        best = placed;
                        largest = size;
                        nearest = distance;
                    }
                }
            }
            return best;
        }

        private static Rectangle FitToArea(Rectangle preferred, Rectangle area)
        {
            int width = Math.Min(preferred.Width, area.Width);
            int height = Math.Min(preferred.Height, area.Height);
            return new Rectangle(Math.Max(area.Left, Math.Min(preferred.Left, area.Right - width)),
                Math.Max(area.Top, Math.Min(preferred.Top, area.Bottom - height)), width, height);
        }

        private static double PlacementDistance(Rectangle preferred, Rectangle placement)
        {
            double dx = placement.Left + placement.Width / 2.0 - (preferred.Left + preferred.Width / 2.0);
            double dy = placement.Top + placement.Height / 2.0 - (preferred.Top + preferred.Height / 2.0);
            return dx * dx + dy * dy;
        }

        internal void AdvanceLoadingFrame()
        {
            if (ghost.Visible)
                ghost.Invalidate();
        }

        internal void SetSelectionActive(bool active)
        {
            captureExcluded = active;
            TopMost = active || IsPinned;
            if (IsHandleCreated)
                Native.SetWindowDisplayAffinity(Handle, active ? 0x11u : 0u);
            ghost.SetCaptureExcluded(active);
            ghost.DriveFromSelection(active);
            if (frameEdge.IsHandleCreated)
                Native.SetWindowDisplayAffinity(frameEdge.Handle, active ? 0x11u : 0u);
        }

        protected override void OnHandleCreated(EventArgs args)
        {
            base.OnHandleCreated(args);
            if (captureExcluded)
                Native.SetWindowDisplayAffinity(Handle, 0x11);
        }

        private static void PaintHandle(object sender, PaintEventArgs args)
        {
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pill = RoundedShape.Path(new Rectangle(0, 0, 69, LensButton.ControlSize), FrameRadius))
            using (var brush = new SolidBrush(Color.FromArgb(50, 50, 50)))
                args.Graphics.FillPath(brush, pill);
        }

        private async Task AnimateEntrance()
        {
            await AnimationTicker.Run(this, 275, progress =>
            {
                Opacity = Math.Min(1, progress * 4);
                RevealTo(CollapsedHeight, ClientSize.Height, progress);
            });
            if (!IsDisposed)
            {
                revealHeight = 0;
                frameReady = true;
                UpdateFrameRegion();
                MinimumSize = MinimumPopupSize;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            if (args.CloseReason == CloseReason.UserClosing && Visible && !allowClose)
            {
                args.Cancel = true;
                if (!closing)
                {
                    closing = true;
                    navigationVersion++;
                    BeginInvoke(new Action(CloseAnimated));
                }
            }
            base.OnFormClosing(args);
        }

        private async void CloseAnimated()
        {
            if (entrance != null)
                await entrance;
            if (IsDisposed)
                return;

            if (ghost.Visible)
            {
                browser.Visible = false;
                ghost.Hide();
            }
            frameReady = false;
            frameEdge.Hide();
            UpdateFrameRegion();
            int fullHeight = ClientSize.Height;
            const int collapseTime = 220;
            const int fadeTime = 100;
            await AnimationTicker.Run(this, collapseTime + fadeTime, progress =>
            {
                double elapsed = progress * (collapseTime + fadeTime);
                RevealTo(fullHeight, CollapsedHeight, Math.Min(1, elapsed / collapseTime));
                if (elapsed >= collapseTime)
                    Opacity = 1 - (elapsed - collapseTime) / fadeTime;
            });
            if (IsDisposed)
                return;
            allowClose = true;
            Close();
        }

        private void RevealTo(int from, int to, double progress)
        {
            double eased = progress * progress * (3 - 2 * progress);
            int next = Math.Min(ClientSize.Height, from + (int)Math.Round((to - from) * eased));
            int previous = revealHeight == 0 ? ClientSize.Height : revealHeight;
            if (next == previous)
                return;
            revealHeight = next;
            int repaintTop = Math.Max(0, Math.Min(previous, next) - FrameRadius - 3);
            var clip = CreateRoundRectRgn(0, 0, ClientSize.Width, next, FrameRadius * 2, FrameRadius * 2);
            if (clip == IntPtr.Zero || SetWindowRgn(Handle, clip, false) == 0)
            {
                if (clip != IntPtr.Zero)
                    DeleteObject(clip);
                UpdateFrameRegion();
            }
            else
                Invalidate(Rectangle.FromLTRB(0, repaintTop, ClientSize.Width, Math.Max(previous, next)));
        }

        private void PositionGhost()
        {
            if (ghost.Visible)
                ghost.Bounds = browser.RectangleToScreen(browser.ClientRectangle);
        }

        private void CoverBrowser()
        {
            if (closing)
                return;
            int version = ++loadingVersion;
            revealing = false;
            ghost.Opacity = Opacity;
            ghost.Bounds = browser.RectangleToScreen(browser.ClientRectangle);
            if (!ghost.Visible)
                ghost.Show(this);
            ghost.RestartShine();
            var started = LoadingStarted;
            if (started != null)
                started(this, EventArgs.Empty);
            RevealAfter(version, 16000);
        }

        private async void RevealAfter(int version, int milliseconds)
        {
            await Task.Delay(milliseconds);
            if (!IsDisposed && version == loadingVersion)
                await RevealBrowser();
        }

        private async Task RevealBrowser()
        {
            if (revealing || !ghost.Visible)
                return;
            revealing = true;
            int version = loadingVersion;
            if (entrance != null)
                await entrance;
            if (IsDisposed || version != loadingVersion)
                return;
            await AnimationTicker.Run(this, 150, progress =>
            {
                if (version == loadingVersion)
                    ghost.Opacity = 1 - progress;
            });
            if (!IsDisposed && version == loadingVersion)
                ghost.Hide();
        }

        internal static async void WarmBrowser()
        {
            try { await BrowserEnvironment(); }
            catch { /* InitializeBrowser reports any runtime error when the window opens. */ }
        }

        private static Task<CoreWebView2Environment> BrowserEnvironment()
        {
            if (environmentTask == null || environmentTask.IsFaulted || environmentTask.IsCanceled)
            {
                string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ScreenLens", "WebView2");
                environmentTask = CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            }
            return environmentTask;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateFrameRegion();
        }

        private Rectangle VisibleFrame
        {
            get { return new Rectangle(0, 0, ClientSize.Width, revealHeight == 0 ? ClientSize.Height : Math.Min(revealHeight, ClientSize.Height)); }
        }

        private void UpdateFrameRegion()
        {
            var bounds = VisibleFrame;
            bool useEdge = frameReady && Visible && WindowState == FormWindowState.Normal;
            if (useEdge)
                bounds.Inflate(-2, -2);
            SetRoundedRegion(this, bounds, useEdge ? FrameRadius - 2 : FrameRadius);
            if (useEdge)
                frameEdge.Fit(this, captureExcluded);
            else if (frameEdge != null && frameEdge.Visible)
                frameEdge.Hide();
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs args)
        {
            if (ClientSize.Width < 4 || ClientSize.Height < 4)
            {
                base.OnPaintBackground(args);
                return;
            }
            using (var border = new SolidBrush(FrameColor))
                args.Graphics.FillRectangle(border, args.ClipRectangle);
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var frame = VisibleFrame;
            var bounds = RectangleF.Inflate(frame, -1.5f, -1.5f);
            using (var outline = RoundedShape.Path(bounds, FrameRadius - 1.5f))
            using (var fill = new SolidBrush(BackColor))
                args.Graphics.FillPath(fill, outline);
            if (!browser.Visible)
            {
                var placeholder = new Rectangle(Padding.Left, Padding.Top + ToolbarHeight,
                    frame.Width - Padding.Horizontal, frame.Height - Padding.Vertical - ToolbarHeight);
                if (placeholder.Width > 0 && placeholder.Height > 0)
                {
                    using (var panel = RoundedShape.Path(placeholder, ContentRadius))
                    using (var fill = new SolidBrush(Color.FromArgb(39, 39, 39)))
                        args.Graphics.FillPath(fill, panel);
                }
            }
        }

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg != 0x84 || message.Result != new IntPtr(1) || MinimumSize.IsEmpty)
                return;
            long coordinates = message.LParam.ToInt64();
            var point = PointToClient(new Point((short)coordinates, (short)(coordinates >> 16)));
            const int edge = 8;
            bool left = point.X < edge;
            bool right = point.X >= ClientSize.Width - edge;
            bool top = point.Y < edge;
            bool bottom = point.Y >= ClientSize.Height - edge;
            if (top)
                message.Result = new IntPtr(left ? 13 : right ? 14 : 12);
            else if (bottom)
                message.Result = new IntPtr(left ? 16 : right ? 17 : 15);
            else if (left || right)
                message.Result = new IntPtr(left ? 10 : 11);
        }

        private static void RoundControl(Control control, int radius)
        {
            SetRoundedRegion(control, control.ClientRectangle, radius);
        }

        private static void SetRoundedRegion(Control control, Rectangle bounds, int radius)
        {
            if (bounds.Width < 2 || bounds.Height < 2)
                return;
            using (var outline = RoundedShape.Path(bounds, radius))
            {
                var previous = control.Region;
                control.Region = new Region(outline);
                if (previous != null)
                    previous.Dispose();
            }
        }

        private async Task InitializeBrowser()
        {
            string failure;
            try
            {
                var environment = await BrowserEnvironment();
                if (IsDisposed)
                    return;
                await browser.EnsureCoreWebView2Async(environment);
                if (IsDisposed)
                    return;
                browser.CoreWebView2.NavigationStarting += (sender, args) =>
                {
                    navigationId = args.NavigationId;
                    navigationVersion++;
                };
                browser.CoreWebView2.DOMContentLoaded += async (sender, args) =>
                {
                    if (args.NavigationId == navigationId)
                        await TryAttachCrop();
                };
                browser.CoreWebView2.NavigationCompleted += async (sender, args) => await PageLoaded(args);
                NavigateToImages(false);
                return;
            }
            catch (Exception error) { failure = error.Message; }
            if (!IsDisposed)
                await RevealBrowser();
            if (!IsDisposed)
                MessageBox.Show(this, failure, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void NavigateToImages(bool cover)
        {
            if (browser.CoreWebView2 == null)
                return;
            navigationVersion++;
            submitOnLoad = true;
            if (cover)
                CoverBrowser();
            browser.CoreWebView2.Navigate(ImagesPage);
        }

        private async Task PageLoaded(CoreWebView2NavigationCompletedEventArgs args)
        {
            if (IsDisposed || closing || args.NavigationId != navigationId)
                return;
            if (!args.IsSuccess)
            {
                if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    await RevealBrowser();
                return;
            }
            if (browser.Source == null)
                return;
            if (!submitOnLoad)
            {
                if (!IsImagesPage())
                    await RevealBrowser();
                return;
            }
            if (!IsImagesPage())
            {
                await RevealBrowser();
                return;
            }
            await TryAttachCrop();
        }

        private bool IsImagesPage()
        {
            var source = browser.Source;
            return source != null && source.Scheme == "https" && source.Host == "www.google.com" &&
                source.AbsolutePath == "/imghp";
        }

        private async Task TryAttachCrop()
        {
            if (IsDisposed || closing || !submitOnLoad || !IsImagesPage() || probeVersion == navigationVersion)
                return;
            int version = navigationVersion;
            probeVersion = version;
            if (!ghost.Visible || revealing)
                CoverBrowser();
            try
            {
                for (int attempt = 0; attempt < 28 && !IsDisposed && navigationVersion == version; attempt++)
                {
                    string state = await browser.CoreWebView2.ExecuteScriptAsync(
                        "(function(){ if (location.origin !== 'https://www.google.com' || location.pathname !== '/imghp') return 'wrong';" +
                        "const input = document.querySelector('" + LensFileInput + "'); if (input && !input.disabled) return 'ready';" +
                        (attempt % 8 == 0 ?
                            "const button = document.querySelector('[aria-label=\"Search by image\" i], [title=\"Search by image\" i], " +
                            "[aria-label=\"Google Lens\" i], .nDcEnd, [jsname=\"R5mgy\"]');" +
                            "if (button && button.getAttribute('aria-expanded') !== 'true') button.click();" : "") +
                        "return 'waiting'; })()");
                    if (IsDisposed || navigationVersion != version)
                        return;
                    if (state == "\"ready\"")
                    {
                        submitOnLoad = false;
                        var crop = image;
                        string script = await Task.Run(() => AttachImageScript(crop));
                        if (IsDisposed || navigationVersion != version)
                            return;
                        string result = await browser.CoreWebView2.ExecuteScriptAsync(script);
                        if (!IsDisposed && navigationVersion == version)
                        {
                            if (result == "\"attached\"")
                                RevealAfter(loadingVersion, 9000);
                            else
                                await RevealBrowser();
                        }
                        return;
                    }
                    await Task.Delay(125);
                }
            }
            catch (Exception) { /* Reveal the page so the user can interact with it or retry. */ }
            if (!IsDisposed && navigationVersion == version)
                await RevealBrowser();
        }

        private static string AttachImageScript(byte[] image)
        {
            bool png = image[0] == 0x89;
            return "(function(){ if(location.origin !== 'https://www.google.com' || location.pathname !== '/imghp') return 'wrong';" +
                "const input = document.querySelector('" + LensFileInput + "'); if(!input) return 'missing';" +
                "const bytes = Uint8Array.from(atob('" + Convert.ToBase64String(image) + "'), c => c.charCodeAt(0));" +
                "const transfer = new DataTransfer();" +
                "transfer.items.add(new File([bytes], 'selection." + (png ? "png" : "jpg") +
                "', {type:'" + (png ? "image/png" : "image/jpeg") + "'}));" +
                "input.files = transfer.files; input.dispatchEvent(new Event('change', {bubbles:true})); return 'attached'; })()";
        }

        private void DragWindow(object sender, MouseEventArgs args)
        {
            if (args.Button != MouseButtons.Left)
                return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
        }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom,
            int ellipseWidth, int ellipseHeight);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    }

    internal sealed class FrameEdge : Form
    {
        private LayeredSurface surface;

        internal FrameEdge()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var options = base.CreateParams;
                // The antialiased outline is mouse-transparent and never takes focus.
                options.ExStyle |= 0x080800A0;
                return options;
            }
        }

        internal void Fit(Form owner, bool excluded)
        {
            Bounds = owner.Bounds;
            if (surface == null || surface.Bitmap.Size != Size)
            {
                if (surface != null)
                    surface.Dispose();
                surface = new LayeredSurface(Size);
                using (var graphics = Graphics.FromImage(surface.Bitmap))
                using (var ring = RoundedShape.Path(ClientRectangle, LensWindow.FrameRadius))
                using (var hole = RoundedShape.Path(RectangleF.Inflate(ClientRectangle, -3, -3), LensWindow.FrameRadius - 3))
                using (var fill = new SolidBrush(LensWindow.FrameColor))
                {
                    graphics.Clear(Color.Transparent);
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    ring.AddPath(hole, false);
                    graphics.FillPath(fill, ring);
                }
            }
            if (!Visible)
            {
                Show(owner);
                if (excluded)
                    Native.SetWindowDisplayAffinity(Handle, 0x11);
            }
            surface.Present(Handle, Location, 255);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && surface != null)
                surface.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class LoadingGhost : Form
    {
        private readonly AnimationTicker shimmer;
        private readonly Stopwatch shineClock = new Stopwatch();
        private bool captureExcluded;
        private bool drivenBySelection;

        internal LoadingGhost()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(39, 39, 39);
            DoubleBuffered = true;
            shimmer = new AnimationTicker(this, Invalidate);
        }

        internal void RestartShine()
        {
            shineClock.Restart();
            if (!drivenBySelection)
                shimmer.Start();
            Invalidate();
        }

        internal void DriveFromSelection(bool active)
        {
            drivenBySelection = active;
            if (!active && Visible)
                shimmer.Start();
            else
                shimmer.Stop();
        }

        internal void SetCaptureExcluded(bool excluded)
        {
            captureExcluded = excluded;
            if (IsHandleCreated)
                Native.SetWindowDisplayAffinity(Handle, excluded ? 0x11u : 0u);
        }

        protected override void OnHandleCreated(EventArgs args)
        {
            base.OnHandleCreated(args);
            if (captureExcluded)
                Native.SetWindowDisplayAffinity(Handle, 0x11);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
                shimmer.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                shimmer.Dispose();
            base.Dispose(disposing);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var options = base.CreateParams;
                options.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return options;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width < 1 || Height < 1)
                return;
            using (var path = RoundedShape.Path(ClientRectangle, LensWindow.ContentRadius))
            {
                var previous = Region;
                Region = new Region(path);
                if (previous != null)
                    previous.Dispose();
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2)
                return;
            const float angle = 28;
            double radians = angle * Math.PI / 180;
            float reach = (float)(Width * Math.Cos(radians) + Height * Math.Sin(radians)) / 2;
            float height = (float)Math.Sqrt((double)Width * Width + (double)Height * Height);
            float band = Math.Max(80, Width * .55f);
            float progress = (float)(shineClock.Elapsed.TotalSeconds % 1.65 / 1.65);
            float left = -reach - band + progress * (2 * reach + band);
            var streak = new RectangleF(left, -height / 2, band, height);
            var state = e.Graphics.Save();
            e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
            e.Graphics.RotateTransform(angle);
            using (var shine = new LinearGradientBrush(streak,
                Color.Transparent, Color.Transparent, LinearGradientMode.Horizontal))
            {
                shine.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(26, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255) },
                    Positions = new[] { 0f, .5f, 1f }
                };
                e.Graphics.FillRectangle(shine, streak);
            }
            e.Graphics.Restore(state);
        }
    }

    internal sealed class LensButton : Button
    {
        internal const int ControlSize = 36;
        internal enum Glyph { Close, Refresh, Pin }

        private readonly Glyph glyph;
        private bool hovered;
        internal bool Highlighted { get; set; }

        internal LensButton(string name, Glyph glyph)
        {
            this.glyph = glyph;
            AccessibleName = name;
            Size = new Size(ControlSize, ControlSize);
            Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(Parent.BackColor);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int shade = Highlighted ? 100 : (hovered || Focused ? 73 : 50);
            using (var fill = new SolidBrush(Color.FromArgb(shade, shade, shade)))
                graphics.FillEllipse(fill, 0, 0, Width - 1, Height - 1);
            if (glyph == Glyph.Pin)
            {
                using (var head = new GraphicsPath())
                using (var pen = new Pen(Color.WhiteSmoke, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    head.AddPolygon(new[]
                    {
                        new PointF(14, 11), new PointF(22, 11), new PointF(21, 16), new PointF(24, 20),
                        new PointF(12, 20), new PointF(15, 16)
                    });
                    if (Highlighted)
                        graphics.FillPath(Brushes.WhiteSmoke, head);
                    graphics.DrawPath(pen, head);
                    graphics.DrawLine(pen, 18, 20, 18, 26);
                }
            }
            else if (glyph == Glyph.Refresh)
            {
                using (var pen = new Pen(Color.WhiteSmoke, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    graphics.DrawArc(pen, 11, 11, 14, 14, 0, 332);
                    graphics.DrawLines(pen, new[] { new PointF(24.8f, 10.5f), new PointF(24.8f, 14.9f), new PointF(20.4f, 14.9f) });
                }
            }
            else
            {
                using (var pen = new Pen(Color.WhiteSmoke, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    graphics.DrawLine(pen, 13, 13, 23, 23);
                    graphics.DrawLine(pen, 23, 13, 13, 23);
                }
            }
        }
    }

    internal sealed class StartupBackdrop : Form
    {
        internal const double DimOpacity = .28;

        internal StartupBackdrop()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Bounds = SystemInformation.VirtualScreen;
            BackColor = Color.Black;
            Opacity = 0;
        }

        protected override bool ShowWithoutActivation { get { return true; } }
    }

    internal sealed class StartupPrompt : Form
    {
        private readonly Label title;
        private readonly Label description;
        private readonly StartupOption choice;
        private readonly Button confirm;
        private readonly StartupBackdrop backdrop;
        private bool acknowledged;
        private bool dismissing;
        private bool canClose;

        internal StartupPrompt(Action enableStartup, StartupBackdrop backdrop)
        {
            this.backdrop = backdrop;
            Text = Program.DisplayName + " startup";
            Icon = LensIcon.Value;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 30, 30);
            Opacity = 0;
            ForeColor = Color.WhiteSmoke;
            ClientSize = new Size(420, 218);
            StartPosition = FormStartPosition.Manual;
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            var bodyFont = new Font("Segoe UI", 10, FontStyle.Regular);
            var titleFont = new Font("Segoe UI Semibold", 14, FontStyle.Regular);
            Disposed += (sender, args) => { bodyFont.Dispose(); titleFont.Dispose(); };

            title = new PromptLabel { Text = "Start with Windows?", Bounds = new Rectangle(24, 22, 320, 31), Font = titleFont };
            description = new PromptLabel
            {
                Text = "It's recommended to enable this so you don't have to start it manually on reboot.",
                Bounds = new Rectangle(24, 62, 365, 54),
                Font = bodyFont,
                ForeColor = Color.FromArgb(205, 205, 205)
            };
            choice = new StartupOption { Bounds = new Rectangle(24, 120, 240, 34), Font = bodyFont,
                Text = "Start with Windows", Checked = true, TabIndex = 0 };
            confirm = new StartupConfirmButton { Text = "Confirm", Bounds = new Rectangle(286, 158, 110, 37),
                Font = bodyFont, TabIndex = 1, ForeColor = BackColor, Cursor = Cursors.Hand };
            var close = new LensButton("Close", LensButton.Glyph.Close) { Location = new Point(372, 12), TabIndex = 2 };
            close.Click += (sender, args) => Close();
            confirm.Click += (sender, args) => Confirm(enableStartup);
            Controls.AddRange(new Control[] { title, description, choice, confirm, close });
            ActiveControl = choice;
            using (var shape = RoundedShape.Path(ClientRectangle, LensWindow.FrameRadius))
                Region = new Region(shape);
        }

        private void Confirm(Action enableStartup)
        {
            if (dismissing)
                return;
            if (acknowledged)
            {
                Close();
                return;
            }
            if (!choice.Checked)
            {
                title.Text = "That's alright";
                description.Text = "You can change this later from the " + Program.DisplayName + " icon in the Windows system tray.";
                choice.Hide();
                confirm.Text = "Done";
                acknowledged = true;
                return;
            }
            try
            {
                enableStartup();
                Close();
            }
            catch (Exception)
            {
                description.Text = "Windows couldn’t save the startup setting. You can try again or close this window.";
            }
        }

        protected override async void OnShown(EventArgs args)
        {
            base.OnShown(args);
            int targetTop = Top;
            await AnimationTicker.Run(this, 190, progress =>
            {
                if (dismissing)
                    return;
                double eased = 1 - Math.Pow(1 - progress, 3);
                Top = targetTop - (int)Math.Round((1 - eased) * 12);
                Opacity = eased;
                backdrop.Opacity = StartupBackdrop.DimOpacity * eased;
            });
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            if (args.CloseReason == CloseReason.UserClosing && Visible && !canClose)
            {
                args.Cancel = true;
                if (!dismissing)
                {
                    dismissing = true;
                    BeginInvoke(new Action(Dismiss));
                }
            }
            base.OnFormClosing(args);
        }

        private async void Dismiss()
        {
            int fromTop = Top;
            double fromOpacity = Opacity;
            double fromDim = backdrop.Opacity;
            await AnimationTicker.Run(this, 140, progress =>
            {
                double eased = progress * progress * (3 - 2 * progress);
                Top = fromTop - (int)Math.Round(eased * 10);
                Opacity = fromOpacity * (1 - eased);
                backdrop.Opacity = fromDim * (1 - eased);
            });
            if (!IsDisposed)
            {
                canClose = true;
                Close();
            }
        }

        protected override void OnPaintBackground(PaintEventArgs args)
        {
            using (var border = new SolidBrush(LensWindow.FrameColor))
                args.Graphics.FillRectangle(border, args.ClipRectangle);
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var inside = RoundedShape.Path(RectangleF.Inflate(ClientRectangle, -1.5f, -1.5f),
                LensWindow.FrameRadius - 1.5f))
            using (var fill = new SolidBrush(BackColor))
                args.Graphics.FillPath(fill, inside);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData != Keys.Escape)
                return base.ProcessCmdKey(ref message, keyData);
            Close();
            return true;
        }

        private static void PaintPromptText(Graphics graphics, string value, Font font, Color color,
            Rectangle bounds, StringAlignment horizontal, StringAlignment vertical)
        {
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using (var brush = new SolidBrush(color))
            using (var format = new StringFormat { Alignment = horizontal, LineAlignment = vertical })
                graphics.DrawString(value, font, brush, bounds, format);
        }

        private sealed class PromptLabel : Label
        {
            protected override void OnPaint(PaintEventArgs args)
            {
                PaintPromptText(args.Graphics, Text, Font, ForeColor, ClientRectangle,
                    StringAlignment.Near, StringAlignment.Near);
            }
        }

        private sealed class StartupOption : CheckBox
        {
            protected override void OnPaint(PaintEventArgs args)
            {
                args.Graphics.Clear(Parent.BackColor);
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                StartupMenuItem.DrawBox(args.Graphics, new Rectangle(0, (Height - 17) / 2, 17, 17), Checked);
                var textArea = new Rectangle(26, 0, Width - 26, Height);
                PaintPromptText(args.Graphics, Text, Font, ForeColor, textArea,
                    StringAlignment.Near, StringAlignment.Center);
                if (Focused && ShowFocusCues)
                    ControlPaint.DrawFocusRectangle(args.Graphics, textArea);
            }
        }

        private sealed class StartupConfirmButton : Button
        {
            internal StartupConfirmButton()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }

            protected override void OnMouseEnter(EventArgs args) { base.OnMouseEnter(args); Invalidate(); }
            protected override void OnMouseLeave(EventArgs args) { base.OnMouseLeave(args); Invalidate(); }

            protected override void OnPaint(PaintEventArgs args)
            {
                args.Graphics.Clear(Parent.BackColor);
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var bounds = RectangleF.Inflate(ClientRectangle, -.5f, -.5f);
                var hovered = ClientRectangle.Contains(PointToClient(Cursor.Position));
                using (var pill = RoundedShape.Path(bounds, bounds.Height / 2))
                using (var fill = new SolidBrush(hovered ? Color.White : Color.WhiteSmoke))
                {
                    args.Graphics.FillPath(fill, pill);
                    if (Focused && ShowFocusCues)
                    {
                        using (var stroke = new Pen(Color.FromArgb(135, 135, 135)))
                            args.Graphics.DrawPath(stroke, pill);
                    }
                }
                PaintPromptText(args.Graphics, Text, Font, ForeColor, ClientRectangle,
                    StringAlignment.Center, StringAlignment.Center);
            }
        }
    }

    internal class TrayMenuItem : ToolStripMenuItem
    {
        internal TrayMenuItem(string text, EventHandler click = null) : base(text, null, click) { }

        protected override void SetBounds(Rectangle bounds)
        {
            var menu = Owner as LensTrayMenu;
            int position = menu == null ? -1 : menu.Items.IndexOf(this);
            base.SetBounds(position < 0 ? bounds : new Rectangle(0,
                LensTrayMenu.Inset + position * (LensTrayMenu.RowHeight + LensTrayMenu.RowGap),
                menu.ClientSize.Width, LensTrayMenu.RowHeight));
        }
    }

    internal sealed class StartupMenuItem : TrayMenuItem
    {
        internal StartupMenuItem() : base("Start with Windows") { }

        internal static void DrawBox(Graphics graphics, Rectangle box, bool isChecked)
        {
            using (var shape = RoundedShape.Path(box, 5))
            using (var fill = new SolidBrush(isChecked ? Color.WhiteSmoke : Color.FromArgb(39, 39, 39)))
            using (var edge = new Pen(isChecked ? Color.WhiteSmoke : Color.FromArgb(120, 120, 120)))
            {
                graphics.FillPath(fill, shape);
                graphics.DrawPath(edge, shape);
            }
            if (!isChecked)
                return;
            using (var check = new Pen(Color.FromArgb(36, 36, 36), 1.6f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                graphics.DrawLines(check, new[]
                {
                    new PointF(box.X + 4.5f, box.Y + 8.5f),
                    new PointF(box.X + 7.5f, box.Y + 11.5f),
                    new PointF(box.X + 12.5f, box.Y + 5.5f)
                });
        }
    }

    internal sealed class LensTrayMenu : ContextMenuStrip
    {
        internal const int Inset = 8;
        internal const int RowHeight = 34;
        internal const int RowGap = 2;
        private const int MenuWidth = 220;
        private readonly Font menuFont = new Font("Segoe UI Variable Text", 10, FontStyle.Regular);
        private bool clickedStartup;

        internal LensTrayMenu()
        {
            Font = menuFont;
            ForeColor = Color.WhiteSmoke;
            BackColor = Color.FromArgb(30, 30, 30);
            AutoSize = false;
            Padding = new Padding(Inset);
            Size = new Size(MenuWidth, 2 * Inset);
            ShowImageMargin = false;
            ShowCheckMargin = false;
            DropShadowEnabled = false;
            Renderer = new MenuRenderer();
        }

        protected override void OnItemAdded(ToolStripItemEventArgs args)
        {
            args.Item.Padding = new Padding(12, 6, 12, 6);
            base.OnItemAdded(args);
            FitRows();
        }

        protected override void OnItemRemoved(ToolStripItemEventArgs args)
        {
            base.OnItemRemoved(args);
            if (!Disposing && !IsDisposed)
                FitRows();
        }

        private void FitRows()
        {
            Size = new Size(MenuWidth, 2 * Inset + Items.Count * RowHeight + Math.Max(0, Items.Count - 1) * RowGap);
            PerformLayout();
        }

        protected override void OnItemClicked(ToolStripItemClickedEventArgs args)
        {
            clickedStartup = args.ClickedItem is StartupMenuItem;
            base.OnItemClicked(args);
        }

        protected override void OnClosing(ToolStripDropDownClosingEventArgs args)
        {
            base.OnClosing(args);
            if (args.CloseReason == ToolStripDropDownCloseReason.ItemClicked && clickedStartup)
                args.Cancel = true;
            clickedStartup = false;
        }

        protected override void OnSizeChanged(EventArgs args)
        {
            base.OnSizeChanged(args);
            if (ClientSize.Width < 2 || ClientSize.Height < 2)
                return;
            using (var outline = RoundedShape.Path(ClientRectangle, LensWindow.FrameRadius))
            {
                var previous = Region;
                Region = new Region(outline);
                if (previous != null)
                    previous.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                menuFont.Dispose();
        }

        private sealed class MenuRenderer : ToolStripProfessionalRenderer
        {
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs args)
            {
                using (var border = new SolidBrush(LensWindow.FrameColor))
                    args.Graphics.FillRectangle(border, args.AffectedBounds);
                var bounds = RectangleF.Inflate(args.ToolStrip.ClientRectangle, -1.5f, -1.5f);
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return;
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var inside = RoundedShape.Path(bounds, LensWindow.FrameRadius - 1.5f))
                using (var fill = new SolidBrush(args.ToolStrip.BackColor))
                    args.Graphics.FillPath(fill, inside);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs args) { }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs args)
            {
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                if (args.Item.Selected || args.Item.Pressed)
                {
                    var bounds = new Rectangle(Inset, 0, args.Item.Width - 2 * Inset, args.Item.Height);
                    using (var highlight = RoundedShape.Path(bounds, 9))
                    using (var fill = new SolidBrush(Color.FromArgb(51, 51, 51)))
                        args.Graphics.FillPath(fill, highlight);
                }

                var item = args.Item as StartupMenuItem;
                if (item != null)
                {
                    var box = new Rectangle(item.Width - Inset - 29, (item.Height - 17) / 2, 17, 17);
                    StartupMenuItem.DrawBox(args.Graphics, box, item.Checked);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs args)
            {
                int leftPadding = Inset + 12;
                int rightPadding = Inset + (args.Item is StartupMenuItem ? 36 : 12);
                var bounds = new Rectangle(leftPadding, 0, args.Item.Width - leftPadding - rightPadding, args.Item.Height);
                TextRenderer.DrawText(args.Graphics, args.Text, args.TextFont, bounds,
                    args.Item.Enabled ? Color.WhiteSmoke : Color.FromArgb(150, 150, 150),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
    }

    internal static class RoundedShape
    {
        internal static GraphicsPath Path(RectangleF area, float radius)
        {
            float diameter = Math.Min(radius * 2, Math.Min(area.Width, area.Height));
            var path = new GraphicsPath();
            path.AddArc(area.Left, area.Top, diameter, diameter, 180, 90);
            path.AddArc(area.Right - diameter, area.Top, diameter, diameter, 270, 90);
            path.AddArc(area.Right - diameter, area.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(area.Left, area.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
