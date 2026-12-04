using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel.LockScreen;
using Windows.Devices.Input;
using Windows.Devices.Power;
using Windows.Foundation;
using Windows.Networking.Connectivity;
using Windows.Storage;
using Windows.System;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace MotionLockscreen
{
    /// <summary>
    /// Andromeda-style lock screen: stacked clock and date on the right, live status icons
    /// on the top right, fixed wallpaper, swipe up to unlock.
    /// </summary>
    public sealed partial class MainPage : Page
    {
        private static readonly CultureInfo LockCulture = CultureInfo.GetCultureInfo("en-US");
        private static readonly Dictionary<string, BitmapImage> IconCache = new();

        private const double DragSlop = 8;
        private const double MinimumFlickDistance = 200;
        private const double MinimumFlickVelocity = 900;
        private const double DistanceRatio = 0.65;

        private const int StatusRefreshEveryTicks = 5;

        private readonly DispatcherTimer _clock = new DispatcherTimer();
        private int _tick;

        private Pointer? _pointer;
        private Point _pressPosition;
        private double _pressTimestamp;
        private bool _isDraggingUp;
        private bool _inkMode;
        private double _hintFactor = 1.5;
        private bool _use24Hour = true;
        private string _lastBatteryState = string.Empty;

        public MainPage()
        {
            this.InitializeComponent();
            this.Loaded += OnLoaded;
            this.Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            App.Log("MainPage.OnLoaded");

            _use24Hour = Detect24HourClock();
            UpdateClock();
            UpdateStatusIcons();
            UpdateMoon();
            _ = BuildStarFieldAsync();

            _clock.Interval = TimeSpan.FromSeconds(1);
            _clock.Tick += OnClockTick;
            _clock.Start();

            RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
            RootGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
            RootGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
            RootGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);
            RootGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerCanceled), true);

            ConfigureInk();
            // InkCanvas marks pointer events as handled, so subscribe with handledEventsToo.
            InkSurface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnInkPointerPressed), true);
            // Belt and braces: if the pointer handler is still bypassed, a finished stroke
            // also puts the page into ink mode.
            InkSurface.InkPresenter.StrokesCollected += (s, args) => EnsureInkMode();

            RootGrid.SizeChanged += (s, args) => UpdateSceneLayout();
            ClockPanel.SizeChanged += OnClockPanelSizeChanged;
            UpdateSceneLayout();

            var coreWindow = Window.Current.CoreWindow;
            if (coreWindow != null)
            {
                coreWindow.KeyDown += OnKeyDown;
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _clock.Stop();
            _clock.Tick -= OnClockTick;
        }

        private void OnClockTick(object? sender, object args)
        {
            UpdateClock();
            UpdateMoon();
            UpdateHintFactor();

            if (++_tick >= StatusRefreshEveryTicks)
            {
                _tick = 0;
                _use24Hour = Detect24HourClock();
                UpdateStatusIcons();
            }
        }

        // ---------- clock ----------

        private void UpdateClock()
        {
            var now = DateTime.Now;

            string minute = now.ToString("mm", LockCulture);
            MinuteTens.Text = minute.Substring(0, 1);
            MinuteOnes.Text = minute.Substring(1, 1);

            // Always two digits so the 2x2 digit grid stays aligned. The clock preference
            // only changes the hour value: 13 in 24-hour mode, 01 in 12-hour mode.
            int hour = _use24Hour ? now.Hour : (now.Hour % 12 == 0 ? 12 : now.Hour % 12);
            string hourText = hour.ToString("00", CultureInfo.InvariantCulture);

            HourTens.Text = hourText.Substring(0, 1);
            HourOnes.Text = hourText.Substring(1, 1);

            WeekdayText.Text = now.ToString("dddd", LockCulture) + ",";
            DateText.Text = now.ToString("MMMM d", LockCulture);
        }

        /// <summary>
        /// Reads the user's clock preference. Windows publishes it through
        /// GlobalizationPreferences.Clocks (".../clock/24hour" or ".../12hour"); if that is
        /// unavailable, fall back to the culture's short time pattern.
        /// </summary>
        private static bool Detect24HourClock()
        {
            try
            {
                foreach (var clock in Windows.System.UserProfile.GlobalizationPreferences.Clocks)
                {
                    if (clock.IndexOf("24", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }

                    if (clock.IndexOf("12", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("Detect24HourClock THREW " + ex.GetType().Name + ": " + ex.Message);
            }

            return !CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("h");
        }

        // ---------- animated scene (Surface Duo tattoo) ----------

        private const double SceneWidth = 2700;
        private const double SceneHeight = 1800;
        private const double OrbitCenterY = 2670;
        private const double OrbitRadius = 2400;
        private const double OrbitStartDeg = 38;    // 00:00, moon at the right edge
        private const double OrbitEndDeg = -38;     // 24:00, moon at the left edge

        private const double MoonDiameter = 302;    // design pixels
        private const double MoonNaturalWidth = 124;
        private const double MoonNaturalHeight = 120;

        private static readonly Random StarRandom = new(20241202);
        private static BitmapImage? _starBitmap;

        private const double TreeNaturalWidth = 1108;
        private const double TreeNaturalHeight = 180;
        private const double TreeHeightRatio = 0.26;

        // Font size the clock/date geometry was designed at (see MainPage.xaml).
        private const double DesignFont = 205.0;

        // Share of the screen height the clock/date stack panel should occupy.
        private const double ClockPanelHeightRatio = 0.5;

        // Font size used for the one-off measurement of height per unit font.
        private const double ReferenceFont = 100;

        private double _clockHeightPerFont;

        /// <summary>
        /// Keeps the treeline bottom-flush and undistorted.
        /// The scale is the larger of "cover the width" and "reach the target height":
        /// on a wide screen the height rule wins, so the image grows and its left side
        /// runs off the screen edge (the image is right-aligned); on a narrow screen the
        /// width rule wins, so it still spans the screen without distortion.
        /// </summary>
        private void UpdateSceneLayout()
        {
            double screenWidth = RootGrid.ActualWidth;
            double screenHeight = RootGrid.ActualHeight;
            if (screenWidth <= 0 || screenHeight <= 0)
            {
                return;
            }

            double treeScale = Math.Max(
                screenHeight * TreeHeightRatio / TreeNaturalHeight,
                screenWidth / TreeNaturalWidth);
            TreeImage.Height = TreeNaturalHeight * treeScale;

            UpdateHintLayout(screenHeight);
            UpdateHintFactor();
            UpdateClockLayout(screenHeight);
            UpdateMoon();
        }

        /// <summary>
        /// Scales the clock/date stack panel so its total height is half the screen.
        /// Height is linear in the font size, so the ratio is measured once (see
        /// OnClockPanelSizeChanged) and cached; afterwards every resize is pure arithmetic.
        /// Measuring inside this method is unsafe: ActualHeight would still reflect the
        /// previous font size, and the error feeds back into the next pass.
        /// </summary>
        private void UpdateClockLayout(double screenHeight)
        {
            if (_clockHeightPerFont <= 0)
            {
                // Ask for the reference size; the size-changed handler does the measuring.
                ApplyClockScale(ReferenceFont);
                return;
            }

            double target = screenHeight * ClockPanelHeightRatio / _clockHeightPerFont;
            if (Math.Abs(target - HourTens.FontSize) < 0.5)
            {
                return;
            }

            ApplyClockScale(target);

            App.Log($"ClockLayout: screen={screenHeight:F0} perUnit={_clockHeightPerFont:F3} "
                + $"font={target:F1} ratio={(ClockPanel.ActualHeight > 0 ? ClockPanel.ActualHeight / screenHeight : 0):F3}");
        }

        private void OnClockPanelSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_clockHeightPerFont > 0 || e.NewSize.Height <= 1)
            {
                return;
            }

            // Only trust a measurement taken at the reference font size.
            if (Math.Abs(HourTens.FontSize - ReferenceFont) > 0.5)
            {
                return;
            }

            _clockHeightPerFont = e.NewSize.Height / ReferenceFont;
            UpdateClockLayout(RootGrid.ActualHeight);
        }

        /// <summary>
        /// Applies one font size to every part of the clock/date panel, with the cell widths
        /// and margins derived from the original 205 px design so nothing drifts.
        /// </summary>
        private void ApplyClockScale(double font)
        {
            HourTens.FontSize = font;
            HourOnes.FontSize = font;
            MinuteTens.FontSize = font;
            MinuteOnes.FontSize = font;

            double s = font / DesignFont;

            TensColumn.Width = new GridLength(118 * s);
            OnesColumn.Width = new GridLength(118 * s);

            var minuteMargin = new Thickness(0, -70 * s, 0, 0);
            MinuteTens.Margin = minuteMargin;
            MinuteOnes.Margin = minuteMargin;

            double dateFont = 34 * s;
            WeekdayText.FontSize = dateFont;
            DateText.FontSize = dateFont;

            DatePanel.Margin = new Thickness(10 * s, -10 * s, 0, 0);
        }

        /// <summary>
        /// Hint typography and handle size, taken as fractions of the screen height so the
        /// proportions match the reference capture.
        /// </summary>
        private void UpdateHintLayout(double screenHeight)
        {
            HintText.FontSize = 0.023 * screenHeight;
            HintText.Margin = new Thickness(0, 50, 0, 0.030 * screenHeight);

            double barHeight = Math.Max(3.0, 0.0048 * screenHeight);
            HintBar.Width = 0.048 * screenHeight;
            HintBar.Height = barHeight;
            HintBar.CornerRadius = new CornerRadius(barHeight / 2.0);

            HintPanel.Margin = new Thickness(0, 0, 0, 0.035 * screenHeight);
        }

        /// <summary>
        /// The hint sits lower than the date block, so it has farther to travel. Scaling its
        /// offset by hintTop / dateBottom makes both leave the top edge on the same drag.
        /// </summary>
        private void UpdateHintFactor()
        {
            if (DatePanel.ActualHeight <= 0 || HintPanel.ActualHeight <= 0)
            {
                return;
            }

            double dateBottom = DatePanel.TransformToVisual(RootGrid)
                .TransformPoint(new Point(0, DatePanel.ActualHeight)).Y - ContentOffset.Y;
            double hintTop = HintPanel.TransformToVisual(RootGrid)
                .TransformPoint(new Point(0, 0)).Y - HintOffset.Y;

            if (dateBottom > 1 && hintTop > 1)
            {
                _hintFactor = Math.Max(1.0, hintTop / dateBottom);
            }
        }

        /// <summary>
        /// Brightness rule from BRIGHTNESS.md. The reference capture shows the sky is
        /// darkened by roughly gamma 1.6 when the moon sits at the right-hand end, and
        /// gamma 1.0 at the middle of the arc:
        ///     gamma(t) = 1 + (1.6 - 1) * (0.5 + 0.5 * cos(2*pi*t))
        /// UWP has no built-in gamma effect, but the background sits on near-black, so
        /// fading the layer towards black is equivalent in the dark range. The measured
        /// anchor (sky ~1/5 of undimmed at t=0) sets the minimum opacity.
        /// The moon is excluded: it is self-lit and must keep its brightness.
        /// </summary>
        private void UpdateBrightness(double dayFraction)
        {
            double wave = 0.5 + 0.5 * Math.Cos(2 * Math.PI * dayFraction);   // 1 at t=0, 0 at t=0.5

            const double MinOpacity = 0.20;   // anchor: gamma 1.6 on a near-black sky
            double opacity = 1 - (1 - MinOpacity) * wave;

            // Only the sky is darkened. The treeline is a black silhouette: fading it
            // would make it translucent and wash it into the sky. The stars are bright
            // points that must stay visible against a near-black sky.
            SkyImage.Opacity = opacity;
        }

        /// <summary>
        /// The moon runs the calibrated arc across the whole day: at 00:00 it sits at the
        /// right-hand starting pose, at 24:00 it reaches the left end.
        /// </summary>
        private void UpdateMoon()
        {
            var now = DateTime.Now;
            double dayFraction = (now - now.Date).TotalSeconds / 86400.0;

            UpdateBrightness(dayFraction);

            double screenWidth = RootGrid.ActualWidth;
            double screenHeight = RootGrid.ActualHeight;
            if (screenWidth <= 0 || screenHeight <= 0)
            {
                return;
            }

            // Uniform scale from the design canvas: the sprite keeps its aspect ratio and
            // is never stretched.
            double scale = screenHeight / SceneHeight;
            double diameter = MoonDiameter * scale;
            double spriteHeight = diameter * MoonNaturalHeight / MoonNaturalWidth;

            MoonImage.Width = diameter;
            MoonImage.Height = spriteHeight;

            double rad = (OrbitStartDeg + (OrbitEndDeg - OrbitStartDeg) * dayFraction) * Math.PI / 180.0;

            // Design-space orbit centre and the horizontal span the arc covers.
            double designCx = SceneWidth / 2 + OrbitRadius * Math.Sin(rad);
            double designCy = OrbitCenterY - OrbitRadius * Math.Cos(rad);

            double maxSin = Math.Sin(OrbitStartDeg * Math.PI / 180.0);
            double designLeft = SceneWidth / 2 - OrbitRadius * maxSin;    // 24:00 end
            double designRight = SceneWidth / 2 + OrbitRadius * maxSin;   // 00:00 end

            double progress = (designCx - designLeft) / (designRight - designLeft);   // 0..1

            // Remap that span onto the screen so the moon never leaves it, then convert the
            // vertical position with the same uniform scale.
            double radius = diameter / 2.0;
            double left = radius + progress * (screenWidth - diameter);
            double top = designCy * scale - spriteHeight / 2.0;

            MoonImage.Margin = new Thickness(left, top, 0, 0);
        }

        private async Task BuildStarFieldAsync()
        {
            try
            {
                var file = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/Scene/stars.csv"));
                var lines = await FileIO.ReadLinesAsync(file);

                _starBitmap ??= new BitmapImage(new Uri("ms-appx:///Assets/Scene/star_core.png"));

                var storyboard = new Storyboard();

                for (int i = 1; i < lines.Count; i++)
                {
                    var parts = lines[i].Split(',');
                    if (parts.Length < 3)
                    {
                        continue;
                    }

                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                        !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                        !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
                    {
                        continue;
                    }

                    // visible dot diameter in design pixels
                    double size = Math.Max(1.0, Math.Round(4 * scale * 2.44));

                    var star = new Image
                    {
                        Source = _starBitmap,
                        Width = size,
                        Height = size,
                        Opacity = 0.15
                    };
                    Canvas.SetLeft(star, x);
                    Canvas.SetTop(star, y);
                    StarCanvas.Children.Add(star);

                    // Slow twinkle: each star gets its own 14-42 s cycle and a staggered start.
                    var animation = new DoubleAnimation
                    {
                        From = 0.08,
                        To = 1.0,
                        Duration = new Duration(TimeSpan.FromSeconds(14 + StarRandom.NextDouble() * 28)),
                        BeginTime = TimeSpan.FromSeconds(StarRandom.NextDouble() * 30),
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };

                    Storyboard.SetTarget(animation, star);
                    Storyboard.SetTargetProperty(animation, "Opacity");
                    storyboard.Children.Add(animation);
                }

                storyboard.Begin();
                App.Log($"StarField: {StarCanvas.Children.Count} stars");
            }
            catch (Exception ex)
            {
                App.Log("BuildStarField THREW " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---------- status icons ----------

        /// <summary>Win32 battery state, see GetSystemPowerStatus.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;        // 0 offline, 1 online, 255 unknown
            public byte BatteryFlag;         // bit 3 = charging, bit 7 = no battery
            public byte BatteryLifePercent;  // 0..100, 255 unknown
            public byte SystemStatusFlag;    // unused, kept for struct layout
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        private void UpdateStatusIcons()
        {
            UpdateSimIcon();
            UpdateNetworkIcon();
            UpdateBatteryIcon();
        }

        /// <summary>
        /// No supported API reports "SIM present but idle" without extra capabilities,
        /// so treat "no WWAN connection profile" as "no SIM" and show the missing icon.
        /// </summary>
        private void UpdateSimIcon()
        {
            try
            {
                bool hasWwan = false;
                foreach (var profile in NetworkInformation.GetConnectionProfiles())
                {
                    if (profile.IsWwanConnectionProfile)
                    {
                        hasWwan = true;
                        break;
                    }
                }

                if (hasWwan)
                {
                    SimImage.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ShowIcon(SimImage, "sim_missing.png");
                }
            }
            catch (Exception ex)
            {
                App.Log("UpdateSimIcon THREW " + ex.GetType().Name + ": " + ex.Message);
                ShowIcon(SimImage, "sim_missing.png");
            }
        }

        private void UpdateNetworkIcon()
        {
            try
            {
                var profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null)
                {
                    ShowIcon(NetworkImage, "net_offline.png");
                    return;
                }

                if (profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.None)
                {
                    ShowIcon(NetworkImage, "net_offline.png");
                    return;
                }

                // IANA ifType: 6 = ethernetCsmacd, 71 = ieee80211 (Wi-Fi)
                uint ifType = profile.NetworkAdapter?.IanaInterfaceType ?? 0;
                ShowIcon(NetworkImage, ifType == 71 ? "net_wifi.png" : "net_ethernet.png");
            }
            catch (Exception ex)
            {
                App.Log("UpdateNetworkIcon THREW " + ex.GetType().Name + ": " + ex.Message);
                ShowIcon(NetworkImage, "net_offline.png");
            }
        }

        private void UpdateBatteryIcon()
        {
            try
            {
                var report = Battery.AggregateBattery?.GetReport();

                int? full = report?.FullChargeCapacityInMilliwattHours;
                int? remaining = report?.RemainingCapacityInMilliwattHours;

                int? percent = null;
                if (full is > 0 && remaining is >= 0)
                {
                    percent = (int)Math.Round(remaining.Value * 100.0 / full.Value);
                }

                // Win32 view of the same information, and a second source for charging.
                bool acOnline = false;
                byte batteryFlag = 0;
                try
                {
                    if (GetSystemPowerStatus(out var sps))
                    {
                        acOnline = sps.ACLineStatus == 1;
                        batteryFlag = sps.BatteryFlag;
                    }
                }
                catch (Exception ex)
                {
                    App.Log("GetSystemPowerStatus THREW " + ex.GetType().Name + ": " + ex.Message);
                }

                // Diagnostic first, so the raw values are logged even when the code below
                // bails out early. Only logged when the state actually changes.
                string state = report == null
                    ? "report=null"
                    : $"status={report.Status} pct={percent} full={full} rem={remaining} "
                      + $"supply={PowerManager.PowerSupplyStatus} ac={acOnline} battFlag={batteryFlag}";
                if (state != _lastBatteryState)
                {
                    _lastBatteryState = state;
                    App.Log("Battery: " + state);
                }

                if (report == null || report.Status == BatteryStatus.NotPresent)
                {
                    BatteryImage.Visibility = Visibility.Collapsed;
                    return;
                }

                if (percent is null)
                {
                    ShowIcon(BatteryImage, "batt_unknown.png");
                    return;
                }

                // 0..100 -> 0..10 bucket
                int level = Math.Clamp((int)Math.Round(percent.Value / 10.0, MidpointRounding.AwayFromZero), 0, 10);

                // Charging covers the case where the battery is full and therefore reports
                // Idle even though the device is on mains power.
                bool charging = report.Status == BatteryStatus.Charging
                    || (batteryFlag & 0x08) != 0
                    || (acOnline && report.Status == BatteryStatus.Idle);

                ShowIcon(BatteryImage, charging ? $"batt_charge_{level}.png" : $"batt_{level}.png");
            }
            catch (Exception ex)
            {
                App.Log("UpdateBatteryIcon THREW " + ex.GetType().Name + ": " + ex.Message);
                BatteryImage.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowIcon(Image target, string file)
        {
            target.Source = LoadIcon(file);
            target.Visibility = Visibility.Visible;
        }

        private static BitmapImage LoadIcon(string file)
        {
            if (IconCache.TryGetValue(file, out var cached))
            {
                return cached;
            }

            var bitmap = new BitmapImage(new Uri($"ms-appx:///Assets/Status/{file}"));
            IconCache[file] = bitmap;
            return bitmap;
        }

        // ---------- pen ink ----------

        private void ConfigureInk()
        {
            var presenter = InkSurface.InkPresenter;

            // Only a pen draws; touch and mouse must keep driving the swipe gesture.
            presenter.InputDeviceTypes = CoreInputDeviceTypes.Pen;
            presenter.InputProcessingConfiguration.Mode = InkInputProcessingMode.Inking;

            presenter.UpdateDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = Colors.White,
                PenTip = PenTipShape.Circle,
                Size = new Size(2, 2),
                FitToCurve = true,
                IgnorePressure = false
            });
        }

        private void OnInkPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Pen)
            {
                return;
            }

            // Pen tip draws, pen tail (eraser) erases.
            bool erasing = e.GetCurrentPoint(InkSurface).Properties.IsEraser;
            InkSurface.InkPresenter.InputProcessingConfiguration.Mode =
                erasing ? InkInputProcessingMode.Erasing : InkInputProcessingMode.Inking;

            if (!_inkMode)
            {
                EnsureInkMode();
                App.Log("Ink mode on, eraser=" + erasing);
            }
        }

        private void EnsureInkMode()
        {
            if (_inkMode)
            {
                return;
            }

            _inkMode = true;
            ClearInkButton.Visibility = Visibility.Visible;
        }

        private void OnClearInkClick(object sender, RoutedEventArgs e)
        {
            InkSurface.InkPresenter.StrokeContainer.Clear();
            _inkMode = false;
            ClearInkButton.Visibility = Visibility.Collapsed;
            App.Log("Ink cleared, ink mode off");
        }

        // ---------- swipe ----------

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // Pen input belongs to the ink layer, and ink mode suspends the swipe gesture.
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Pen || _inkMode)
            {
                return;
            }

            if (_pointer != null || e.Handled)
            {
                return;
            }

            var point = e.GetCurrentPoint(RootGrid);
            if (!RootGrid.CapturePointer(e.Pointer))
            {
                return;
            }

            _pointer = e.Pointer;
            _pressPosition = point.Position;
            _pressTimestamp = point.Timestamp;
            _isDraggingUp = false;
            e.Handled = true;
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_pointer?.PointerId != e.Pointer.PointerId)
            {
                return;
            }

            var point = e.GetCurrentPoint(RootGrid);
            double dx = point.Position.X - _pressPosition.X;
            double up = _pressPosition.Y - point.Position.Y;

            if (up > DragSlop && up > Math.Abs(dx))
            {
                _isDraggingUp = true;
            }

            if (_isDraggingUp)
            {
                ContentOffset.Y = -up;
                HintOffset.Y = -up * _hintFactor;
            }

            e.Handled = true;
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_pointer?.PointerId != e.Pointer.PointerId)
            {
                return;
            }

            var point = e.GetCurrentPoint(RootGrid);
            double up = _pressPosition.Y - point.Position.Y;
            double height = RootGrid.ActualHeight;
            double elapsed = point.Timestamp - _pressTimestamp;
            double velocity = elapsed > 0 ? up * 1_000_000 / elapsed : 0;

            bool shouldUnlock = _isDraggingUp &&
                (up >= height * DistanceRatio ||
                 (up >= MinimumFlickDistance && velocity >= MinimumFlickVelocity));

            ReleasePointer();
            e.Handled = true;

            App.Log($"Release: up={up:F0}/{height * DistanceRatio:F0} vel={velocity:F0} unlock={shouldUnlock}");

            if (shouldUnlock)
            {
                Unlock();
            }
            else
            {
                PlayReturnAnimation();
            }
        }

        private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (_pointer?.PointerId != e.Pointer.PointerId)
            {
                return;
            }

            ReleasePointer();
            PlayReturnAnimation();
        }

        private void ReleasePointer()
        {
            var pointer = _pointer;
            if (pointer != null)
            {
                _pointer = null;
                RootGrid.ReleasePointerCapture(pointer);
            }
        }

        private void PlayReturnAnimation()
        {
            var content = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(content, ContentOffset);
            Storyboard.SetTargetProperty(content, "Y");

            var hint = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(hint, HintOffset);
            Storyboard.SetTargetProperty(hint, "Y");

            var storyboard = new Storyboard();
            storyboard.Children.Add(content);
            storyboard.Children.Add(hint);
            storyboard.Begin();
        }

        // ---------- keyboard fallback ----------

        private void OnKeyDown(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.KeyEventArgs e)
        {
            if (e.VirtualKey == VirtualKey.Up ||
                e.VirtualKey == VirtualKey.Escape ||
                e.VirtualKey == VirtualKey.Enter ||
                e.VirtualKey == VirtualKey.Space)
            {
                App.Log("KeyDown unlock: " + e.VirtualKey);
                Unlock();
            }
        }

        // ---------- unlock ----------

        private static void Unlock()
        {
            try
            {
                var host = LockApplicationHost.GetForCurrentView();
                if (host != null)
                {
                    host.RequestUnlock();
                    App.Log("Unlock: RequestUnlock() returned");
                    return;
                }
            }
            catch (Exception ex)
            {
                App.Log("Unlock THREW " + ex.GetType().Name + ": " + ex.Message);
            }

            App.Log("Unlock: falling back to Application.Exit()");
            try
            {
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                App.Log("Exit THREW " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
