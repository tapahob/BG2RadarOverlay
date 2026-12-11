using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BGOverlay;
using BGOverlay.Input;
using WPFFrontend.CombatText;

namespace WPFFrontend
{
    public partial class MainWindow
    {
        private const int FrameHeaderSize = 56;
        private int _maxFrameSide;
        private int _framePid, _revision;
        private IntPtr _gameWindow;
        private SpellPreview _spellPreview;
        private long _nextSpellPreview;
        private DispatcherTimer _frameTimer;
        private MemoryMappedFile _frameMap;
        private MemoryMappedViewAccessor _frameView;
        private Mutex _frameLock;
        private EventWaitHandle _frameReady;
        private EventWaitHandle _windowLayerAllowed;
        private EventWaitHandle _fullscreenLayerAllowed;
        private GameWindowLayer _windowLayer;
        private (IntPtr Window, int Width, int Height, bool Allowed, bool Popup) _displayMode;
        private long _resumeAfterPresent;
        private FullscreenResume _fullscreenResume;
        private long _nextLayerAttempt;
        private byte[] _frameBytes, _publishedBytes;
        private int _publishedWidth, _publishedHeight;
        private Rect _publishedArea;
        private Size _publishedViewport;
        private RenderTargetBitmap _frameBitmap;
        private bool _insideGame;
        private long _nextFrameProbe;
        private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
        private long _lastRenderTick;
        private volatile GameTarget[] _gameTargets = Array.Empty<GameTarget>();
        private GamePress _gamePress;
        private EnemyListRow _hoveredGameRow;
        private ActorOutline _actorOutline;
        private ListViewItem _desktopHover;
        private bool _gameIconHovered;
        private EnemyControl _hoveredCloseCard;
        private GameHandCursor _gameHand;
        private IntPtr _desktopCursorBeforeBuff;
        private CombatEventReader _combatEvents;
        private GameScreen _gameScreen;
        private volatile bool _hasCombatEvents;
        private readonly ActorProjection _combatProjection = new();
        private sealed class GamePress
        {
            public GameTarget Target;
            public Point Origin;
            public bool Left;
            // Updated only on the UI thread.
            public bool Dragging;
            public long DragStarted;
            public Matrix CardStart;
            public MatrixTransform CardTransform;
            public double PanelStartX;
        }

        private sealed record GameTarget(Rect Bounds, Action Click, Action RightClick, FrameworkElement DragElement, EnemyListRow Row = null,
            Action<double, double> ScrollTrack = null, EnemyControl CloseCard = null);

        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out ClientRect rect);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref System.Drawing.Point pt);
        [StructLayout(LayoutKind.Sequential)]
        private struct ClientRect { public int Left, Top, Right, Bottom; }

        private void startGameFrames(int pid, IntPtr hwnd)
        {
            stopGameFrames();
            _framePid = pid;
            _gameWindow = hwnd;
            _gameScreen = new GameScreen(_processHacker.Proc);
            BuffLayer.SetAreaArt(_processHacker.ResourceManager);
            _combatEvents = new CombatEventReader(pid);
            _combatEvents.Poll(Environment.TickCount64, CombatLayer.Add, BuffLayer.ReceiveCast);
            _hasCombatEvents = _combatEvents.Connected;
            CompositionTarget.Rendering += onGameRendering;
            _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _frameTimer.Tick += onFrameTimer;
            _frameTimer.Start();
        }

        private void stopGameFrames()
        {
            _gameScreen?.SpellIndicator?.SetHidden(false);
            _gameScreen?.Dispose();
            _gameScreen = null;
            _combatEvents?.Dispose();
            _combatEvents = null;
            _hasCombatEvents = false;
            _framePid = 0;
            _spellPreview = null;
            _nextSpellPreview = 0;
            CombatLayer.Clear();
            BuffLayer.Clear();
            updateDesktopBuffCursor(false);
            stopDesktopOutline();
            _actorOutline = null;
            closeGameOptions();
            CompositionTarget.Rendering -= onGameRendering;
            _lastRenderingTime = TimeSpan.MinValue;
            _lastRenderTick = 0;
            _frameTimer?.Stop();
            _frameTimer = null;
            closeWindowLayer();
            _windowLayerAllowed?.Dispose();
            _windowLayerAllowed = null;
            _fullscreenLayerAllowed?.Dispose();
            _fullscreenLayerAllowed = null;
            _nextLayerAttempt = 0;
            _displayMode = default;
            _resumeAfterPresent = 0;
            _fullscreenResume = default;
            _frameView?.Dispose();
            _frameMap?.Dispose();
            _frameLock?.Dispose();
            _frameReady?.Dispose();
            _frameReady = null;
            _frameView = null;
            _frameMap = null;
            _frameLock = null;
            _frameBitmap = null;
            _frameBytes = null;
            _publishedBytes = null;
            _publishedWidth = _publishedHeight = 0;
            _nextFrameProbe = 0;
            _gameTargets = Array.Empty<GameTarget>();
            updateGameHover(null);
            Interlocked.Exchange(ref _gamePress, null);
            _gameHand?.Dispose();
            _gameHand = null;
            if (_insideGame) { Opacity = 1; Topmost = true; }
            _insideGame = false;
        }

        private bool connectGameFrames()
        {
            if (_frameView != null) return true;
            if (Environment.TickCount64 < _nextFrameProbe) return false;
            _nextFrameProbe = Environment.TickCount64 + 2000;
            string name = $@"Local\BG2Radar.Frame.1.{_framePid}";
            try
            {
                _frameMap = MemoryMappedFile.OpenExisting(name);
                _frameLock = Mutex.OpenExisting(name + ".Lock");
                _frameView = _frameMap.CreateViewAccessor();
                // Both modules use a square BGRA buffer after the same header. Read
                // its capacity so an existing 2048-side installation still works.
                _maxFrameSide = (int)Math.Sqrt((_frameView.Capacity - FrameHeaderSize) / 4);
                EventWaitHandle.TryOpenExisting(name + ".Updated", out _frameReady);
                EventWaitHandle.TryOpenExisting(name + ".WindowLayer", out _windowLayerAllowed);
                EventWaitHandle.TryOpenExisting(name + ".FullscreenLayer", out _fullscreenLayerAllowed);
                _revision = _frameView.ReadInt32(16);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            finally
            {
                if (_frameView == null)
                {
                    _frameMap?.Dispose();
                    _frameLock?.Dispose();
                    _frameMap = null;
                    _frameLock = null;
                }
            }
        }

        // Sample after WPF has advanced its animation clocks and run layout. The
        // timer also keeps the companion alive when WPF throttles an occluded window.
        private void onGameRendering(object sender, EventArgs args)
        {
            var time = ((RenderingEventArgs)args).RenderingTime;
            if (time == _lastRenderingTime) return;
            _lastRenderingTime = time;
            _lastRenderTick = Stopwatch.GetTimestamp();
            publishGameFrame(sender, args);
        }

        private void onFrameTimer(object sender, EventArgs args)
        {
            // Occluded WPF windows may stop receiving Rendering altogether. While WPF
            // is presenting normally, avoid rasterizing the same scene a second time.
            if (Stopwatch.GetElapsedTime(_lastRenderTick).TotalMilliseconds >= 16)
                publishGameFrame(sender, args);
        }

        internal bool TryAnimateCardExit(EnemyControl card, Rect area, System.Windows.Media.Animation.BackEase ease, TimeSpan duration) =>
            _windowLayer?.TryAnimateExit(card, area, ease, duration) == true;

        private void closeWindowLayer()
        {
            if (_windowLayer == null) return;
            _windowLayer.Dispose();
            _windowLayer = null;
            DesktopActorOutline.Visibility = Visibility.Collapsed;
            DesktopActorOutline.Source = null;
        }

        private void prepareWindowLayer(bool allowed, bool popup)
        {
            if (_windowLayer != null && (!allowed || _windowLayer.Parent != _gameWindow ||
                _windowLayer.IsPopup != popup || _windowLayer.IsDisposed))
                closeWindowLayer();
            if (!allowed || Environment.TickCount64 < _nextLayerAttempt) return;
            try
            {
                if (_windowLayer == null)
                {
                    // Retire any bitmap from fallback mode or an earlier companion.
                    bool acquired;
                    try { acquired = _frameLock.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) return;
                    try
                    {
                        _frameView.Write(20, 0);
                        _frameView.Write(24, 0);
                        _frameView.Write(16, ++_revision);
                        _publishedWidth = _publishedHeight = 0;
                    }
                    finally { _frameLock.ReleaseMutex(); }
                    _frameReady?.Set();
                    _windowLayer = new GameWindowLayer(_gameWindow, MainCanvas, popup);
                }
                _windowLayer.Resize(bounds, MainCanvas.RenderSize);
            }
            catch (Exception ex)
            {
                closeWindowLayer();
                _nextLayerAttempt = Environment.TickCount64 + 5000;
                Logger.Error("Could not display the radar in a layered window", ex);
            }
        }

        private void publishGameFrame(object sender, EventArgs args)
        {
            try
            {
                if (_detachedOptions && _optionsHost != null)
                {
                    var foreground = WinApiBindings.WinAPIBindings.GetForegroundWindow();
                    WinApiBindings.WinAPIBindings.GetWindowThreadProcessId(foreground, out var pid);
                    if (foreground != _gameWindow && pid != Environment.ProcessId) closeGameOptions();
                }
                updateActorLayers();
                if (!connectGameFrames())
                {
                    if (GetClientRect(_gameWindow, out var desktopClient))
                        SizeRadarControls(desktopClient);
                    return;
                }
                long lastPresent = _frameView.ReadInt64(0);
                // Observe minimization even while the game has no client area or frames.
                if (Configuration.Borderless && _optionsHost == null &&
                    _windowLayerAllowed?.WaitOne(0) == false && _fullscreenLayerAllowed?.WaitOne(0) == false)
                {
                    var window = new IntPtr(_frameView.ReadInt64(48));
                    if (_fullscreenResume.NeedsRecovery(window, lastPresent, Environment.TickCount64, IsIconic(window),
                            WinApiBindings.WinAPIBindings.GetForegroundWindow() == window))
                    {
                        int pid = _framePid;
                        _ = System.Threading.Tasks.Task.Run(() => Configuration.RecoverBorderless(pid, window, lastPresent));
                    }
                }
                else _fullscreenResume = default;
                // A paused foreground game can keep the same visible surface indefinitely.
                // Its live overlay can continue animating even after the present heartbeat stops.
                bool stale = Environment.TickCount64 - lastPresent > 1500;
                if (lastPresent == 0 || (stale && (_windowLayer == null || _windowLayer.IsDisposed ||
                    WinApiBindings.WinAPIBindings.GetForegroundWindow() != _windowLayer.Parent)))
                {
                    // Windows hides the child's or popup's owner when minimized.
                    // Leave its window hierarchy alone while SDL resets the display.
                    if (_windowLayer != null && !IsIconic(_windowLayer.Parent)) closeWindowLayer();
                    clearGameInput();
                    // An exclusive fullscreen device can stop presenting during Alt+Tab.
                    return;
                }
                if (!_insideGame)
                {
                    updateDesktopBuffCursor(false);
                    stopDesktopOutline();
                    Topmost = false;
                    _insideGame = true;
                    _gameHand ??= new GameHandCursor(_framePid, _processHacker.ResourceManager);
                }
                Opacity = IsActive ? 1 : 0;
                _gameWindow = new IntPtr(_frameView.ReadInt64(48));
                Configuration.HWndPtr = _gameWindow;
                if (!GetClientRect(_gameWindow, out var client) || client.Right <= 0 || client.Bottom <= 0)
                {
                    _displayMode = default;
                    clearGameInput();
                    return;
                }
                var origin = new System.Drawing.Point();
                if (!ClientToScreen(_gameWindow, ref origin)) return;
                bool coversMonitor = _fullscreenLayerAllowed?.WaitOne(0) == true;
                bool allowed = coversMonitor || _windowLayerAllowed?.WaitOne(0) == true;
                bool popup = coversMonitor && GameWindowLayer.IsPopupWindow(_gameWindow);
                var mode = (_gameWindow, client.Right, client.Bottom, allowed, popup);
                if (_displayMode != mode)
                {
                    if (_displayMode.Window != _gameWindow || _displayMode.Allowed != allowed || _displayMode.Popup != popup)
                        closeGameOptions();
                    _displayMode = mode;
                    // SDL changes styles and dimensions in stages during Alt+Enter.
                    // Creating a cross-process child here can synchronously enter the
                    // game thread while it is still switching the graphics device.
                    _resumeAfterPresent = Environment.TickCount64 + 250;
                    clearGameInput();
                }
                if (lastPresent < _resumeAfterPresent) return;
                bounds = new System.Drawing.Rectangle(origin.X, origin.Y, client.Right, client.Bottom);
                var dpi = VisualTreeHelper.GetDpi(this);
                if (WindowState != WindowState.Normal) { closeWindowLayer(); return; }
                FitOverlayToBounds();
                SizeRadarControls(client);
                if (MainCanvas.ActualWidth < 1 || MainCanvas.ActualHeight < 1) return;
                prepareWindowLayer(allowed, popup);

                bool pointerInGame = WinApiBindings.WinAPIBindings.GetForegroundWindow() == _gameWindow;
                var mouse = System.Windows.Forms.Cursor.Position;
                var pointer = new Point(mouse.X, mouse.Y);
                if (!pointerInGame) cancelGamePress();
                var press = Volatile.Read(ref _gamePress);
                // The hook consumes button-down before Windows updates its async key state.
                // The matching hook button-up or loss of game focus ends the gesture.
                if (press?.Left == true && pointerInGame)
                    updateGameDrag(press, pointer);

                var layers = new List<(FrameworkElement Element, Rect Area)>();
                var targets = new List<GameTarget>();
                var viewport = new Rect(MainCanvas.RenderSize);
                Rect areaOf(FrameworkElement e) =>
                    e.TransformToAncestor(MainCanvas).TransformBounds(new Rect(e.RenderSize));
                void addLayer(FrameworkElement e)
                {
                    if (_windowLayer == null && e.IsVisible && e.ActualWidth > 0 && e.ActualHeight > 0)
                        layers.Add((e, areaOf(e)));
                }
                void addTarget(Rect rect, Action click, Action rightClick, FrameworkElement dragElement, EnemyListRow row = null, Action<double, double> scrollTrack = null, EnemyControl closeCard = null)
                {
                    rect.Intersect(viewport);
                    if (rect.IsEmpty) return;
                    var screen = new Rect(bounds.X + rect.X * bounds.Width / viewport.Width,
                        bounds.Y + rect.Y * bounds.Height / viewport.Height,
                        rect.Width * bounds.Width / viewport.Width, rect.Height * bounds.Height / viewport.Height);
                    targets.Add(new GameTarget(screen, click, rightClick, dragElement, row, scrollTrack, closeCard));
                }

                addLayer(ListView);
                if (ListView.IsVisible)
                {
                    addTarget(areaOf(ListView), null, null, StackPanel);
                    foreach (EnemyListRow row in EnemyTextEntries)
                    {
                        if (ListView.ItemContainerGenerator.ContainerFromItem(row) is not ListViewItem item) continue;
                        var rect = areaOf(item);
                        rect.Intersect(areaOf(ListView));
                        addTarget(rect, () => changeEnemyControlStateByEntity(
                            _processHacker.OnScreenActors.FirstOrDefault(e => e.tag == row.Tag)), null,
                            StackPanel, row);
                    }
                }
                addLayer(MinMaxBtn);
                addTarget(areaOf(MinMaxBtn), () => MinMaxBtn_Click(null, null), showGameOptions, MinMaxBtn);
                foreach (var card in MainCanvas.Children.OfType<EnemyControl>())
                {
                    addLayer(card);
                    if (!card.IsVisible || !card.IsHitTestVisible) continue;
                    var rect = areaOf(card);
                    addTarget(rect, null, () => card.Label_MouseDown(null, null), card);
                    var track = card.ScrollTrack();
                    if (track?.Thumb != null && track.ActualHeight > track.Thumb.ActualHeight)
                    {
                        var thumb = areaOf(track.Thumb);
                        double screenScale = bounds.Height / viewport.Height;
                        double thumbTop = bounds.Y + thumb.Top * screenScale;
                        double thumbHeight = thumb.Height * screenScale;
                        double travel = areaOf(track).Height * screenScale - thumbHeight;
                        double offset = card.CardScroll.VerticalOffset;
                        double maximum = card.CardScroll.ScrollableHeight;
                        double page = card.CardScroll.ViewportHeight;
                        addTarget(areaOf(track), null, () => card.Label_MouseDown(null, null), card, scrollTrack: (start, current) =>
                        {
                            double jump = start < thumbTop ? -page : start > thumbTop + thumbHeight ? page : 0;
                            card.CardScroll.ScrollToVerticalOffset(offset + jump + (current - start) * maximum / travel);
                        });
                    }
                    addTarget(areaOf(card.CloseTarget), () => card.Label_MouseDown(null, null),
                        () => card.Label_MouseDown(null, null), null, closeCard: card);
                }
                if (_optionsHost != null && positionGameOptions(client, out var panel))
                {
                    // Also draw the child in the composed frame so it stays above cards,
                    // including when the graphics backend uses exclusive fullscreen.
                    var rect = new Rect(panel.X * viewport.Width / client.Right, 0,
                        panel.Width * viewport.Width / client.Right, panel.Height * viewport.Height / client.Bottom);
                    if (_windowLayer == null) layers.Add((_options, rect));
                    else _windowLayer.ShowOptions(_options, rect);
                    addTarget(rect, null, null, null);
                    bool overOptions = pointerInGame && press == null && isGameOptionsInput(mouse.X, mouse.Y);
                    _options.UpdateGameTooltip(overOptions ? pointer : null);
                }
                else _windowLayer?.ShowOptions(null, Rect.Empty);
                var hit = pointerInGame ? targets.LastOrDefault(t => t.Bounds.Contains(pointer)) : null;
                var localPointer = new Point((mouse.X - bounds.X) * viewport.Width / bounds.Width,
                    (mouse.Y - bounds.Y) * viewport.Height / bounds.Height);
                DrawingGroup cardTooltip = null;
                if (press == null && hit?.DragElement is EnemyControl hoveredCard
                    && !isGameOptionsInput(mouse.X, mouse.Y))
                {
                    var cardPointer = MainCanvas.TranslatePoint(localPointer, hoveredCard);
                    string content = hoveredCard.TooltipAt(cardPointer);
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        cardTooltip = new DrawingGroup();
                        using var tooltip = cardTooltip.Open();
                        MiniBuffLayer.DrawTooltip(tooltip, viewport, localPointer, content, dpi.PixelsPerDip,
                            RadarPanelScale.ScaleX, abovePointer: true);
                    }
                }
                updateGameHover(press?.Target ?? hit);
                var outlineArea = locateOutline(press == null ? hit?.Row : null);
                // The child HWND owns its hardware cursor. Publishing another cursor
                // for the parent here made the two input threads replace each other's.
                bool hover = press != null || (hit != null && !isGameOptionsInput(mouse.X, mouse.Y));
                int cursorFrame = press == null ? 0 : 1;
                if (press?.Dragging == true)
                    cursorFrame = Environment.TickCount64 - press.DragStarted < 100 ? 44 : 45;
                bool buffHover = pointerInGame && !hover && BuffLayer.IsIconHovered;
                _gameHand.SetFrame(hover || buffHover ? cursorFrame : -1);
                var handArea = Rect.Empty;
                if ((hover || buffHover) && _gameHand.UseSoftwareCursor)
                {
                    handArea = _gameHand.AreaAt(localPointer, dpi);
                }
                if (_windowLayer != null)
                {
                    displayActorOutline(outlineArea);
                    _windowLayer.DrawPointer(handArea.IsEmpty ? null : _gameHand.Image, handArea, cardTooltip);
                    _gameTargets = targets.ToArray();
                    return;
                }
                var crop = handArea;
                crop.Union(outlineArea);
                crop.Union(CombatLayer.Frame.Bounds);
                crop.Union(BuffLayer.Frame.Bounds);
                if (cardTooltip != null) crop.Union(cardTooltip.Bounds);
                foreach (var layer in layers) crop.Union(layer.Area);
                crop.Intersect(viewport);
                if (crop.IsEmpty || crop.Width < 1 || crop.Height < 1) return;
                // Pick the pixel grid before cropping. On a wide display a hovered
                // actor can push the crop past the buffer limit; fitting that crop to
                // the buffer would resample even stationary text and options.
                int rasterWidth = Math.Min(client.Right, _maxFrameSide);
                int rasterHeight = Math.Min(client.Bottom, _maxFrameSide);
                double scaleX = rasterWidth / viewport.Width, scaleY = rasterHeight / viewport.Height;
                int left = (int)Math.Floor(crop.Left * scaleX);
                int top = (int)Math.Floor(crop.Top * scaleY);
                int right = Math.Min(rasterWidth, (int)Math.Ceiling(crop.Right * scaleX));
                int bottom = Math.Min(rasterHeight, (int)Math.Ceiling(crop.Bottom * scaleY));
                int w = right - left, h = bottom - top;
                var placement = new Rect((double)left / rasterWidth, (double)top / rasterHeight,
                    (double)w / rasterWidth, (double)h / rasterHeight);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.PushTransform(new MatrixTransform(scaleX, 0, 0, scaleY, -left, -top));
                    dc.DrawDrawing(BuffLayer.Frame);
                    dc.DrawDrawing(CombatLayer.Frame);
                    if (!outlineArea.IsEmpty) dc.DrawImage(_actorOutline.Image, outlineArea);
                    foreach (var (element, area) in layers)
                    {
                        var brush = new VisualBrush(element) { Stretch = Stretch.Fill };
                        dc.DrawRectangle(brush, null, area);
                    }
                    if (!handArea.IsEmpty) dc.DrawImage(_gameHand.Image, handArea);
                    if (cardTooltip != null) dc.DrawDrawing(cardTooltip);
                }
                // A sliding panel changes its clipped size by a few pixels every frame.
                // Reuse the bitmap and staging buffers throughout that animation.
                int bw = (w + 63) & ~63, bh = (h + 63) & ~63;
                if (_frameBitmap == null || _frameBitmap.PixelWidth != bw || _frameBitmap.PixelHeight != bh)
                    _frameBitmap = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
                int byteCount = w * h * 4;
                if (_frameBytes == null || _frameBytes.Length < byteCount)
                    _frameBytes = new byte[bw * bh * 4];
                _frameBitmap.Clear();
                _frameBitmap.Render(visual);
                _frameBitmap.CopyPixels(new Int32Rect(0, 0, w, h), _frameBytes, w * 4, 0);
                bool changed = _publishedArea != placement || _publishedViewport != viewport.Size
                    || _publishedWidth != w || _publishedHeight != h
                    || !_frameBytes.AsSpan(0, byteCount).SequenceEqual(_publishedBytes.AsSpan(0, byteCount));
                bool acquired;
                try { acquired = _frameLock.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return;
                try
                {
                    if (changed)
                    {
                        _frameView.WriteArray(FrameHeaderSize, _frameBytes, 0, byteCount);
                        _frameView.Write(16, ++_revision);
                        (_publishedBytes, _frameBytes) = (_frameBytes, _publishedBytes);
                        _publishedWidth = w;
                        _publishedHeight = h;
                        _publishedArea = placement;
                        _publishedViewport = viewport.Size;
                    }
                    _frameView.Write(20, w);
                    _frameView.Write(24, h);
                    _frameView.Write(28, (float)placement.Left);
                    _frameView.Write(32, (float)placement.Top);
                    _frameView.Write(36, (float)placement.Right);
                    _frameView.Write(40, (float)placement.Bottom);
                    _frameView.Write(8, Environment.TickCount64);
                }
                finally { _frameLock.ReleaseMutex(); }
                if (changed) _frameReady?.Set();
                _gameTargets = targets.ToArray();
            }
            catch (Exception ex)
            {
                Logger.Error("In-game frame publisher stopped", ex);
                stopGameFrames();
            }
        }

        private void onHealthLost(int pid, BGEntity actor, int amount)
        {
            if (!Configuration.ShowCombatText || _hasCombatEvents || Dispatcher.HasShutdownStarted) return;
            long detected = Environment.TickCount64;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!Configuration.ShowCombatText || _hasCombatEvents || pid != _framePid || Environment.TickCount64 - detected > 500) return;
                if (!_combatProjection.TryLocate(actor, out _, out int x, out int y, out int width, out int height)) return;
                var anchor = new Point((double)x / width, (double)(y - 55) / height);
                if (anchor.X is >= 0 and <= 1 && anchor.Y is >= 0 and <= 1)
                {
                    CombatLayer.Advance(Environment.TickCount64);
                    CombatLayer.Add(new CombatImpact(actor.Id, DamageKind.Normal, amount, anchor));
                }
            }));
        }

        private double _panelPixelScale = 1;

        private void SizeRadarControls(ClientRect client)
        {
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleY;
            double width = client.Right > 0 ? client.Right : MainCanvas.ActualWidth * dpi;
            double height = client.Bottom > 0 ? client.Bottom : MainCanvas.ActualHeight * dpi;
            if (width <= 0 || height <= 0) return;
            // Only shrink for small viewports. A 4K client must not double row height.
            _panelPixelScale = Math.Clamp(Math.Min(width / 1920, height / 1080), 0.8, 1) * Configuration.RadarScalePercent / 100.0;
            double pixelsPerDip = _insideGame && client.Bottom > 0 && MainCanvas.ActualHeight > 0
                ? client.Bottom / MainCanvas.ActualHeight : dpi;
            double scale = _panelPixelScale / pixelsPerDip;
            if (_optionsHost == null) UpdateOptionsScale(scale);
            double cardLimit = Math.Max(1, (MainCanvas.ActualHeight - 8) / scale);
            if (!Equals(MainCanvas.Resources["CardHeightLimit"], cardLimit))
                MainCanvas.Resources["CardHeightLimit"] = cardLimit;
            if (RadarPanelScale.ScaleX == scale) return;
            RadarPanelScale.ScaleX = RadarPanelScale.ScaleY = scale;
            MinMaxBtn.MaxHeight = RadarIconArt.Height * scale;
            MinMaxBtn.BeginAnimation(FrameworkElement.MarginProperty, null);
            var margin = MinMaxBtn.Margin;
            margin.Top = RadarIconTop(_gameIconHovered || MinMaxBtn.IsMouseOver);
            MinMaxBtn.Margin = margin;
        }

        private void updateActorLayers()
        {
            long now = Environment.TickCount64;
            if (_combatEvents == null) return;
            CombatLayer.Advance(now);
            _combatEvents.Poll(now, CombatLayer.Add, BuffLayer.ReceiveCast);
            _hasCombatEvents = _combatEvents.Connected;
            bool foreground = WinApiBindings.WinAPIBindings.GetForegroundWindow() == _gameWindow;
            bool showBuffs = foreground && GetAsyncKeyState(0x12) < 0; // VK_MENU covers either Alt key.
            // The in-game layer belongs to its game window even when another player window has focus.
            var world = foreground || (Configuration.ShowCastingSpell && _insideGame && !IsIconic(_gameWindow))
                ? _gameScreen.ActiveWorldGame() : IntPtr.Zero;
            bool showCasting = Configuration.ShowCastingSpell && world != IntPtr.Zero;
            if ((Configuration.HideSpellForecast && !Configuration.ShowSpellArea) || !foreground || world == IntPtr.Zero)
            {
                _spellPreview = null;
                _nextSpellPreview = 0;
            }
            else if (now >= _nextSpellPreview)
            {
                _spellPreview = _gameScreen.SpellTargetPreview(world, _processHacker);
                _nextSpellPreview = now + 40;
            }
            var viewport = Rect.Empty;
            bool showPreview = _spellPreview != null;
            bool needsViewport = CombatLayer.HasEffects || showBuffs || showCasting || showPreview;
            if (needsViewport && _insideGame)
                viewport = new Rect(MainCanvas.RenderSize);
            else if (needsViewport && _gameWindow == WinApiBindings.WinAPIBindings.GetForegroundWindow()
                && GetClientRect(_gameWindow, out var client) && client.Right > 0 && client.Bottom > 0)
            {
                var origin = new System.Drawing.Point();
                if (ClientToScreen(_gameWindow, ref origin))
                    viewport = new Rect(MainCanvas.PointFromScreen(new Point(origin.X, origin.Y)),
                        MainCanvas.PointFromScreen(new Point(origin.X + client.Right, origin.Y + client.Bottom)));
            }
            CombatLayer.Paint(viewport);
            if ((showCasting || showBuffs || showPreview) && !viewport.IsEmpty && viewport.Width > 0 && viewport.Height > 0)
            {
                Point? pointer = null;
                if (showBuffs || showPreview)
                {
                    var cursor = System.Windows.Forms.Cursor.Position;
                    var local = MainCanvas.PointFromScreen(new Point(cursor.X, cursor.Y));
                    if (viewport.Contains(local) && MainCanvas.InputHitTest(local) == null
                        && !isGameOptionsInput(cursor.X, cursor.Y)) pointer = local;
                }
                var actors = _spellPreview?.Overhead == null ? _processHacker.OnScreenActors : _processHacker.TargetingActors;
                BuffLayer.Paint(viewport, actors, showBuffs, showCasting, pointer,
                    RadarPanelScale.ScaleX, _spellPreview);
            }
            else
                BuffLayer.Clear();
            _gameScreen.SpellIndicator?.SetHidden(BuffLayer.IsSpellAreaShaded);
            if (!_insideGame) updateDesktopBuffCursor(BuffLayer.IsIconHovered);
        }

        private void updateDesktopBuffCursor(bool hovering)
        {
            if (!hovering && _desktopCursorBeforeBuff == IntPtr.Zero) return;
            if (hovering)
                _gameHand ??= new GameHandCursor(_framePid, _processHacker.ResourceManager);
            var hand = _gameHand?.PointingHandle ?? IntPtr.Zero;
            var current = GameHandCursor.VisibleCursor;
            if (hovering && hand != IntPtr.Zero && current != IntPtr.Zero && current != hand)
            {
                _desktopCursorBeforeBuff = current;
                SetCursor(hand);
            }
            else if (!hovering && _desktopCursorBeforeBuff != IntPtr.Zero)
            {
                if (current == hand) SetCursor(_desktopCursorBeforeBuff);
                _desktopCursorBeforeBuff = IntPtr.Zero;
            }
        }

        private void updateGameDrag(GamePress press, Point position)
        {
            if (press.Target.ScrollTrack != null)
            {
                press.Target.ScrollTrack(press.Origin.Y, position.Y);
                return;
            }
            var element = press.Target.DragElement;
            if (element == null || !element.IsDescendantOf(MainCanvas)) return;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            double dx = (position.X - press.Origin.X) * MainCanvas.ActualWidth / bounds.Width;
            double dy = (position.Y - press.Origin.Y) * MainCanvas.ActualHeight / bounds.Height;
            bool card = element is EnemyControl;
            if (!press.Dragging)
            {
                if (Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance &&
                    (!card || Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance)) return;
                press.Dragging = true;
                press.DragStarted = Environment.TickCount64;
                if (card)
                {
                    press.CardStart = element.RenderTransform.Value;
                    press.CardTransform = new MatrixTransform(press.CardStart);
                    element.RenderTransform = press.CardTransform;
                }
                else
                {
                    var transform = (TranslateTransform)element.RenderTransform;
                    press.PanelStartX = transform.X;
                }
            }
            if (card)
            {
                var positionTransform = press.CardStart;
                positionTransform.Translate(dx, dy);
                press.CardTransform.Matrix = positionTransform;
            }
            else
            {
                SetPanelOffset(element, press.PanelStartX + dx);
            }
        }

        private void saveGameDrag(GamePress press)
        {
            if (press?.Dragging != true) return;
            var element = press.Target.DragElement;
            if (element is EnemyControl) return;
            int x = (int)Math.Round(((TranslateTransform)element.RenderTransform).X);
            if (element == MinMaxBtn) Configuration.RadarIconXOffset = x;
            else Configuration.EnemyListXOffset = x;
            Configuration.SaveConfig();
        }

        private Rect locateOutline(EnemyListRow row)
        {
            if (row?.Entity == null || _processHacker?.ResourceManager == null) return Rect.Empty;
            _actorOutline ??= new ActorOutline(_processHacker.ResourceManager);
            return _actorOutline.Locate(row.Entity, MainCanvas.RenderSize);
        }

        private void ActorRow_Enter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_insideGame) return;
            stopDesktopOutline();
            _desktopHover = (ListViewItem)sender;
            CompositionTarget.Rendering += drawDesktopOutline;
        }

        private void ActorRow_Leave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_desktopHover == sender) stopDesktopOutline();
        }

        private void stopDesktopOutline()
        {
            CompositionTarget.Rendering -= drawDesktopOutline;
            _desktopHover = null;
            DesktopActorOutline.Visibility = Visibility.Collapsed;
            DesktopActorOutline.Source = null;
        }

        private void drawDesktopOutline(object sender, EventArgs args)
        {
            if (_desktopHover?.IsVisible != true || !_desktopHover.IsMouseOver)
            {
                stopDesktopOutline();
                return;
            }
            displayActorOutline(locateOutline(_desktopHover.DataContext as EnemyListRow));
        }

        private void displayActorOutline(Rect area)
        {
            if (area.IsEmpty)
            {
                DesktopActorOutline.Visibility = Visibility.Collapsed;
                return;
            }
            DesktopActorOutline.Source = _actorOutline.Image;
            DesktopActorOutline.Width = area.Width;
            DesktopActorOutline.Height = area.Height;
            Canvas.SetLeft(DesktopActorOutline, area.Left);
            Canvas.SetTop(DesktopActorOutline, area.Top);
            DesktopActorOutline.Visibility = Visibility.Visible;
        }

        private void updateGameHover(GameTarget hit)
        {
            if (_hoveredGameRow != hit?.Row)
            {
                if (_hoveredGameRow != null) _hoveredGameRow.IsGameHovered = false;
                _hoveredGameRow = hit?.Row;
                if (_hoveredGameRow != null) _hoveredGameRow.IsGameHovered = true;
            }
            if (_hoveredCloseCard != hit?.CloseCard)
            {
                _hoveredCloseCard?.CloseTarget.ClearValue(EnemyControl.CloseHoveredProperty);
                _hoveredCloseCard = hit?.CloseCard;
                _hoveredCloseCard?.CloseTarget.SetValue(EnemyControl.CloseHoveredProperty, true);
            }
            bool icon = hit != null && hit.DragElement == MinMaxBtn;
            if (icon == _gameIconHovered) return;
            _gameIconHovered = icon;
            UpdateRadarIconHover();
        }

        private void clearGameInput()
        {
            if (_optionsHost != null) _options.UpdateGameTooltip(null);
            _gameTargets = Array.Empty<GameTarget>();
            updateGameHover(null);
            cancelGamePress();
            _gameHand?.SetFrame(-1);
        }

        private void cancelGamePress() => saveGameDrag(Interlocked.Exchange(ref _gamePress, null));

        // Only button edges cross the hook thread. The presenter samples the latest
        // pointer position on each overlay update, even outside the original rectangle.
        private bool handleGameButton(MouseMessageEventArgs e)
        {
            var code = (MouseMessageCode)e.MessageCode;
            if (isGameOptionsInput(e.X, e.Y) && Volatile.Read(ref _gamePress) == null) return false;
            bool left = code == MouseMessageCode.LeftButtonDown || code == MouseMessageCode.LeftButtonUp;
            var point = new Point(e.X, e.Y);
            var hit = _gameTargets.LastOrDefault(t => t.Bounds.Contains(point));
            if (code == MouseMessageCode.MouseWheel && hit?.DragElement is EnemyControl scrollCard)
            {
                Dispatcher.BeginInvoke(new Action(() => scrollCard.ScrollWheel(e.WheelDelta)));
                return true;
            }
            if (!left && code != MouseMessageCode.RightButtonDown && code != MouseMessageCode.RightButtonUp)
                return hit != null || Volatile.Read(ref _gamePress) != null;
            if (code == MouseMessageCode.LeftButtonDown || code == MouseMessageCode.RightButtonDown)
            {
                if (hit == null) return Volatile.Read(ref _gamePress) != null;
                var next = new GamePress { Target = hit, Origin = point, Left = left };
                Interlocked.CompareExchange(ref _gamePress, next, null);
                return true;
            }
            var press = Volatile.Read(ref _gamePress);
            if (press == null || press.Left != left || Interlocked.CompareExchange(ref _gamePress, null, press) != press)
                return false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_insideGame) return;
                if (left) updateGameDrag(press, point);
                if (press.Dragging) saveGameDrag(press);
                else if (press.Target.Bounds.Contains(point)) (left ? press.Target.Click : press.Target.RightClick)?.Invoke();
            }));
            return true;
        }
    }
}
