using BGOverlay;
using BGOverlay.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using ContentControl = System.Windows.Controls.ContentControl;
using UserControl = System.Windows.Controls.UserControl;

namespace WPFFrontend
{
    /// <summary>
    /// Interaction logic for OptionsControl.xaml
    /// </summary>
    public partial class OptionsControl : UserControl
    {
        internal event Func<GameInstallation, System.Threading.Tasks.Task> NativeInstallationToggleRequested;

        private async void ToggleNativeInstallation_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (button.DataContext is not GameInstallation game || NativeInstallationToggleRequested == null) return;
            button.IsEnabled = false;
            try { await NativeInstallationToggleRequested(game); }
            finally { button.IsEnabled = true; }
        }

        private bool hidden = true;
        private readonly DrawingGroup gameTooltipDrawing = new();
        internal event Action WindowCloseRequested;

        internal void SetWindowHosted(bool open)
        {
            BeginAnimation(MarginProperty, null);
            Margin = new Thickness();
            Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            hidden = !open;
            if (open) updateEEexModStatus();
            else UpdateGameTooltip(null);
        }

        private void OptionTooltip_Opening(object sender, System.Windows.Controls.ToolTipEventArgs e)
        {
            if (WindowCloseRequested != null) e.Handled = true;
            else if (sender is FrameworkElement { ToolTip: System.Windows.Controls.ToolTip tooltip })
                tooltip.LayoutTransform = LayoutTransform;
        }

        internal void UpdateGameTooltip(Point? screenPointer)
        {
            if (screenPointer is Point pointer)
            {
                var position = PointFromScreen(pointer);
                var viewport = new Rect(RenderSize);
                var element = viewport.Contains(position) ? InputHitTest(position) as Visual : null;
                while (element != null && element != this)
                {
                    if (element is FrameworkElement { IsEnabled: true, ToolTip: System.Windows.Controls.ToolTip } option
                        && AutomationProperties.GetHelpText(option) is { Length: > 0 } content)
                    {
                        // This visual is displayed both in the Options HWND and in the game frame.
                        using var drawing = gameTooltipDrawing.Open();
                        drawing.DrawRectangle(Brushes.Transparent, null, viewport);
                        MiniBuffLayer.DrawTooltip(drawing, viewport, position, content,
                            VisualTreeHelper.GetDpi(this).PixelsPerDip * LayoutTransform.Value.M22, 1, abovePointer: true);
                        return;
                    }
                    element = VisualTreeHelper.GetParent(element) as Visual;
                }
            }
            if (gameTooltipDrawing.Children.Count > 0) gameTooltipDrawing.Children.Clear();
        }

        /// <summary>
        /// Raised right after the Debug Mode checkbox is toggled (Configuration.DebugMode is
        /// already updated by then) - MainWindow uses this to invalidate the pooled BGEntity
        /// cache and pick up debug-only display rules (e.g. the "[CRE filename]" name suffix)
        /// that are otherwise only computed once, when an entity is first cached.
        /// </summary>
        public event Action DebugModeChanged;

        /// <summary>
        /// Raised after the game string table and radar UI resources have been updated.
        /// </summary>
        public event Action LocaleChanged;

        public OptionsControl()
        {
            InitializeComponent();
            GameTooltip.Background = new DrawingBrush(gameTooltipDrawing)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            };
            this.Version.Content             = $"Ver. {Configuration.Version}";
            this.HidePartyMembers.Click     += updateConfig;
            this.HideNeutrals.Click         += updateConfig;
            this.HideAllies.Click           += updateConfig;
            this.EnableBorderlessMode.Click += updateConfig;
            this.RefreshRate.TextChanged    += updateConfig;
            this.BigBuffIcons.Click         += updateConfig;
            this.CenterBuffIcons.Click      += updateConfig;
            MiniBuffZoom.Maximum = Configuration.MaxMiniBuffScale;
            MiniBuffZoom.Minimum = Configuration.MinMiniBuffScale;
            MiniBuffZoom.Value = Configuration.MiniBuffScalePercent;
            MiniBuffZoom.ValueChanged += updateConfig;
            ShowPartyMiniBuffs.Click += updateConfig;
            RadarZoom.Maximum = Configuration.MaxRadarScale;
            RadarZoom.Minimum = Configuration.MinRadarScale;
            RadarZoom.Value = Configuration.RadarScalePercent;
            RadarZoom.ValueChanged += updateConfig;
            this.BuffInkFilter.Click        += updateConfig;
            this.AnimateEnemyListNumbers.Click += updateConfig;
            this.AnimateCharacterCardNumbers.Click += updateConfig;
            WinterDecorations.IsChecked = Configuration.WinterDecoration != WinterTheme.Off;
            WinterDecorations.Click += (_, _) => Configuration.WinterDecoration =
                WinterDecorations.IsChecked == true ? WinterTheme.Frost : WinterTheme.Off;
            AddCombatChoices<CombatTrajectory>(CombatPath);
            AddCombatChoices<SpellFontStyle>(SpellStylePicker);
            AddCombatChoices<SpellAreaStyle>(AreaStylePicker);
            AddCombatChoices<CombatEasing>(CombatEasingPicker);
            ShowCombatText.Click += updateConfig;
            HideSpellForecast.Click += updateConfig;
            ShowSpellArea.Click += updateConfig;
            OutlineSpellTargets.Click += updateConfig;
            NerdMode.Click += updateConfig;
            ShowCastingSpell.Click += updateConfig;
            HideEnemyCastingSpells.Click += updateConfig;
            CombatScale.ValueChanged += updateConfig;
            CombatBackstabScaleBonus.ValueChanged += updateConfig;
            CombatCritBackstabScaleBonus.ValueChanged += updateConfig;
            CombatCriticalScaleBonus.ValueChanged += updateConfig;
            CombatWeaponIneffectiveScaleBonus.ValueChanged += updateConfig;
            CombatSpeed.ValueChanged += updateConfig;
            CombatPush.ValueChanged += updateConfig;
            CombatPath.SelectionChanged += updateConfig;
            SpellStylePicker.SelectionChanged += updateConfig;
            AreaStylePicker.SelectionChanged += updateConfig;
            CombatEasingPicker.SelectionChanged += updateConfig;
            this.UseShiftClick.Click        += updateConfig;
            this.ShowPockets.Click          += updateConfig;
            this.DebugMode.Click            += updateConfig;
            this.DebugMode.Click            += (s, e) => DebugModeChanged?.Invoke();
            this.DebugMode.Click            += (s, e) => updateControlKeyVisibility();
            // Registered before updateConfig, so a refusal has already put the box back before
            // anything reads it.
            this.TwitchIntegrationEnabled.Click += (s, e) => refuseTwitchWithoutEEex();
            this.TwitchIntegrationEnabled.Click += updateConfig;
            this.TwitchIntegrationEnabled.Click += (s, e) => updateTwitchControlsEnabled();
            this.TwitchRelayUrl.TextChanged += updateConfig;
            this.TwitchBroadcasterLogin.TextChanged += updateConfig;
            this.TwitchBroadcasterLogin.TextChanged += (s, e) => updateChannelLoginWarning();
            this.MouseUp                    += OptionsControl_MouseUp;
            this.CloseBtn.MouseUp           += Label_MouseDown;
            var app                          = System.Windows.Application.Current;
            this.Font1.Content               = $"{Configuration.Font1}, {Configuration.FontSize1}";
            this.Font2.Content               = $"{Configuration.Font2}, {Configuration.FontSize2}";
            this.Font3.Content               = Configuration.BigBuffIcons
                ? $"{Configuration.Font3}, {Configuration.FontSize3Big}"
                : $"{Configuration.Font3}, {Configuration.FontSize3Small}";
            initLocale();
            initTwitchStatusPolling();
            initDiagnosticsPolling();
        }

        /// <summary>
        /// TwitchRelayClient's connection loop runs on its own background task (see
        /// ProcessHacker.MainLoop -> TwitchRelayClient.UpdateConfig), so the status label can't
        /// just be set once - it polls TwitchRelayClient.Instance.Status on the UI thread every
        /// second for as long as this control exists (created once and kept alive for the whole
        /// app lifetime, same as OptionsControl itself), instead of wiring a cross-thread event.
        /// </summary>
        private void initTwitchStatusPolling()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, e) => updateTwitchStatusLabel();
            timer.Start();
            updateTwitchStatusLabel();
            updateStreamKeyButtons();
        }

        /// <summary>
        /// Refreshes the Diagnostics tab from CycleProfiler. Twice a second rather than once,
        /// because this is the tab someone opens while changing the refresh rate and the numbers
        /// should visibly answer them; and only while the options are actually on screen, so a
        /// closed panel costs nothing but the timer tick itself.
        /// </summary>
        private void initDiagnosticsPolling()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (s, e) =>
            {
                if (this.Visibility == Visibility.Visible)
                    updateDiagnostics();
            };
            timer.Start();
        }

        private void updateDiagnostics()
        {
            var stats = CycleProfiler.Instance.Snapshot();

            if (stats.Samples == 0)
            {
                // Before the first cycle completes - the game may not be hooked yet.
                this.DiagWindow.Content = RadarLocalization.Get("Str_DiagNoData");
                return;
            }

            this.DiagCycleLast.Content = ms(stats.CycleLast);
            this.DiagCycleAvg.Content  = ms(stats.CycleAvg);
            this.DiagCycleP95.Content  = ms(stats.CycleP95);
            this.DiagCycleMax.Content  = ms(stats.CycleMax);

            this.DiagWorkLast.Content = ms(stats.WorkLast);
            this.DiagWorkAvg.Content  = ms(stats.WorkAvg);
            this.DiagWorkP95.Content  = ms(stats.WorkP95);
            this.DiagWorkMax.Content  = ms(stats.WorkMax);

            this.DiagScan.Content   = ms(stats.ScanAvg);
            this.DiagPrune.Content  = ms(stats.PruneAvg);
            this.DiagFilter.Content = ms(stats.FilterAvg);
            this.DiagTwitch.Content = ms(stats.TwitchAvg);
            this.DiagUi.Content     = ms(stats.UiAvg);
            this.DiagSleep.Content  = ms(stats.SleepAvg);

            this.DiagSlotRead.Content = ms(stats.SlotReadAvg);
            this.DiagRefresh.Content  = ms(stats.RefreshAvg);
            this.DiagBuild.Content    = ms(stats.BuildAvg);

            this.DiagBusy.Content = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F1}% " + RadarLocalization.Get("Str_DiagOfOneCore"),
                stats.BusyPercent);

            // The requested rate is what the refresh-rate box implies if the work were free.
            // Showing both is the point: MainLoop sleeps *after* working, so the real period is
            // always the sleep plus the tick's own cost, and the gap between the two numbers is
            // exactly how much the radar costs in wall-clock terms.
            var requestedHz = Configuration.RefreshTimeMS > 0
                ? 1000.0 / Configuration.RefreshTimeMS
                : 0.0;
            this.DiagRate.Content = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F2} Hz ({1} {2:F2})",
                stats.EffectiveHz,
                RadarLocalization.Get("Str_DiagRateSet"),
                requestedHz);

            this.DiagEntities.Content = string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1}, {2} {3}, {4} {5}",
                stats.Slots,  RadarLocalization.Get("Str_DiagSlots"),
                stats.Built,  RadarLocalization.Get("Str_DiagNew"),
                stats.Reused, RadarLocalization.Get("Str_DiagKept"));

            this.DiagWindow.Content = string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1}",
                stats.Samples,
                RadarLocalization.Get("Str_DiagCycles"));
        }

        private static string ms(double value)
        {
            return value.ToString(value < 10 ? "F2" : "F1", CultureInfo.InvariantCulture);
        }

        private void DiagReset_Click(object sender, RoutedEventArgs e)
        {
            CycleProfiler.Instance.Reset();
            updateDiagnostics();
        }

        /// <summary>
        /// Refuses to switch Twitch integration on while EEex is missing, and says why. EEex is a
        /// separate mod with its own installer - the one prerequisite the Install game files
        /// button cannot provide - and without it the spawn bridge errors out as the game loads
        /// it, so every summon a viewer pays for silently does nothing.
        ///
        /// Only turning it *on* is refused. Turning it off always works, and a configuration
        /// that is already enabled is left alone: disabling someone's working setup because a
        /// file could not be found would be worse than the problem being guarded against.
        /// </summary>
        private void refuseTwitchWithoutEEex()
        {
            if (this.TwitchIntegrationEnabled.IsChecked != true)
            {
                updateEEexPresenceWarning();
                return;
            }

            if (EEexModInstaller.IsEEexInstalled())
            {
                updateEEexPresenceWarning();
                return;
            }

            this.TwitchIntegrationEnabled.IsChecked = false;
            updateEEexPresenceWarning();
        }

        /// <summary>
        /// Shown whenever EEex is missing, not only when switching on, so an install that lost it
        /// says so the next time these options are opened rather than at the first failed summon.
        /// </summary>
        private void updateEEexPresenceWarning()
        {
            this.EEexMissingWarning.Visibility = EEexModInstaller.IsEEexInstalled()
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        /// <summary>
        /// Twitch logins are 4-25 characters of letters, digits and underscores, and never
        /// contain a space - they are the twitch.tv/&lt;this&gt; part, not a display name. Typing
        /// a display name here resolves to no Twitch account, so the relay refuses every summon
        /// for this stream; before this warning the only trace of that was a failure on the
        /// viewer's side, with nothing on this screen suggesting the cause.
        ///
        /// Flagged rather than silently corrected: stripping the spaces out of "Yuna Maxwell"
        /// happens to give the right answer, and would be a guess in general.
        /// </summary>
        private void updateChannelLoginWarning()
        {
            var login = (this.TwitchBroadcasterLogin.Text ?? "").Trim();
            var looksLikeALogin = login.Length == 0
                || Regex.IsMatch(login, "^[A-Za-z0-9_]{4,25}$");

            this.TwitchChannelWarning.Visibility = looksLikeALogin
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        /// <summary>
        /// Shows whether the game-side half of the spawn bridge is in place. Read from disk
        /// rather than remembered, since the override folder belongs to the game and anything
        /// could have changed it - a game update, a mod manager, the streamer.
        /// </summary>
        private void updateEEexModStatus()
        {
            string key;
            switch (EEexModInstaller.GetStatus())
            {
                case EEexModStatus.NoGameFolder: key = "Str_TwitchModNoGame";    break;
                case EEexModStatus.NotInstalled: key = "Str_TwitchModMissing";   break;
                case EEexModStatus.Outdated:     key = "Str_TwitchModOutdated";  break;
                default:                         key = "Str_TwitchModInstalled"; break;
            }

            this.EEexModStatusLabel.SetResourceReference(ContentControl.ContentProperty, key);
        }

        private (string Key, object[] Arguments)? modInstallResult;

        private void InstallEEexMod_Click(object sender, RoutedEventArgs e)
        {
            modInstallResult = EEexModInstaller.TryInstall(out var error)
                ? ("Str_TwitchModInstallOk", new object[] { EEexModInstaller.FileNames.Length, EEexModInstaller.OverrideFolder })
                : ("Str_TwitchModInstallFailed", new object[] { error });
            updateModInstallResult();
            updateEEexModStatus();
        }

        private void updateModInstallResult()
        {
            if (modInstallResult is { } result)
                EEexModResult.Text = string.Format(CultureInfo.InvariantCulture, RadarLocalization.Get(result.Key), result.Arguments);
        }

        /// <summary>
        /// The Control Key authorizes spawning creatures directly in-game, bypassing any
        /// token/Bits/Channel Points check - it's for local mock testing only (see the hint next
        /// to it in the extension's config.html), so it stays out of sight unless Debug Mode is
        /// on, rather than being something a streamer could show on their own broadcast by
        /// accident while this tab is open.
        /// </summary>
        private void updateControlKeyVisibility()
        {
            this.TwitchControlKeyRow.Visibility = (bool)this.DebugMode.IsChecked
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>
        /// Every other control on this tab only means anything once integration is on - greyed
        /// out as a group the instant the checkbox above is unchecked, rather than staying live
        /// and implying they still do something.
        /// </summary>
        private void updateTwitchControlsEnabled()
        {
            this.TwitchControlsPanel.IsEnabled = (bool)this.TwitchIntegrationEnabled.IsChecked;
        }

        private void updateTwitchStatusLabel()
        {
            var key = TwitchRelayClient.Instance.Status switch
            {
                TwitchRelayStatus.Connecting => "Str_TwitchStatusConnecting",
                TwitchRelayStatus.Connected  => "Str_TwitchStatusConnected",
                TwitchRelayStatus.Error      => "Str_TwitchStatusError",
                _                            => "Str_TwitchStatusDisabled",
            };
            // "Disabled" is also what an enabled-but-unconfigured integration reports, and after
            // pressing Connect that reads as though the button switched the whole thing off.
            // Name the missing piece instead - the relay URL is the one setting with no default
            // and nothing else to hint at it.
            if (Configuration.TwitchIntegrationEnabled
                && TwitchRelayClient.Instance.Status == TwitchRelayStatus.Disabled
                && string.IsNullOrWhiteSpace(Configuration.TwitchRelayUrl))
            {
                key = "Str_TwitchStatusNoRelayUrl";
            }

            this.TwitchStatus.Content = RadarLocalization.Get(key);

            // A queue that isn't draining means the game isn't consuming requests - almost
            // always because it's paused. Without this the summon just appears to do nothing.
            var queued = GameSpawnBridge.Instance.QueueLength;
            if (queued > 0 && GameSpawnBridge.Instance.IsStalled)
                showSummonResult(false, "Str_TwitchSummonStalled", queued);
        }

        private Task pendingLocaleChange = Task.CompletedTask;

        private void initLocale()
        {
            var folder = new DirectoryInfo(Path.Combine(Configuration.GameFolder, "lang"));
            var locales = folder.EnumerateDirectories().Select(x => x.Name.ToLowerInvariant()).ToArray();
            this.Locale.ItemsSource = locales;
            this.Locale.SelectedItem = Configuration.Locale.ToLowerInvariant();
            this.Locale.SelectionChanged += (s, e) =>
            {
                if (this.Locale.SelectedItem is string locale
                    && !string.Equals(locale, Configuration.Locale, StringComparison.OrdinalIgnoreCase))
                    pendingLocaleChange = applySelectedLocale(locale);
            };
        }

        private async Task applySelectedLocale(string locale)
        {
            this.Locale.IsEnabled = false;
            try
            {
                if (!await ResourceManager.Instance.ReloadGameStringsAsync(locale))
                    return;
                Configuration.Locale = locale;
                MainWindow.ApplyLocalization(this);
                LocaleChanged?.Invoke();
                updateDiagnostics();
                updateModInstallResult();
                updateSummonResult();
                updateTwitchStatusLabel();
            }
            catch (Exception ex)
            {
                Logger.Error($"Could not apply locale '{locale}'", ex);
            }
            finally
            {
                this.Locale.SelectedItem = Configuration.Locale.ToLowerInvariant();
                this.Locale.IsEnabled = true;
            }
        }

        private void OptionsControl_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (this.hidden || e != null && e.ChangedButton != MouseButton.Right)
                return;
            if (WindowCloseRequested != null)
            {
                WindowCloseRequested();
                return;
            }
            
            ThicknessAnimation anim = new ThicknessAnimation();
            anim.From               = this.Margin;
            var newMargin           = this.Margin;
            newMargin.Top           = -LayoutTransform.TransformBounds(new Rect(RenderSize)).Height;
            anim.To                 = newMargin;
            anim.EasingFunction     = new BackEase() { Amplitude = .3, EasingMode = EasingMode.EaseIn };
            anim.Duration           = TimeSpan.FromSeconds(.45);
            anim.Completed         += (o, e) => 
            {
                this.hidden = true;
                this.Margin = new Thickness(0, -LayoutTransform.TransformBounds(new Rect(RenderSize)).Height, 0, 0);
            };
            anim.FillBehavior = FillBehavior.HoldEnd;
            this.BeginAnimation(UserControl.MarginProperty, anim, HandoffBehavior.SnapshotAndReplace);
            WinApiBindings.WinAPIBindings.SetForegroundWindow(Configuration.HWndPtr);
            WinApiBindings.WinAPIBindings.SetFocus(Configuration.HWndPtr);
        }

        private void TextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            Regex regex = new Regex("[^0-9]+");
            e.Handled = regex.IsMatch(e.Text);
        }

        private async void ForceBorderless_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            ForceBorderless.IsEnabled = false;
            try
            {
                // Release the hosted settings HWND and its keyboard focus before
                // SDL tears down and recreates its fullscreen graphics resources.
                if (WindowCloseRequested != null)
                    await Dispatcher.InvokeAsync(() => WindowCloseRequested?.Invoke());
                await System.Threading.Tasks.Task.Run(Configuration.ForceBorderless);
            }
            finally
            {
                ForceBorderless.IsEnabled = true;
            }
        }

        private async void Save_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            await pendingLocaleChange;
            // Pull the tab's current values across first rather than trusting that each field's
            // own TextChanged has already run - the stream key and control key in particular have
            // no such handler, being read-only and only ever set by newStreamKey().
            updateConfig(null, null);
            Configuration.SaveConfig();
            this.Label_MouseDown(null, null);
        }

        /// <summary>
        /// Guards against a reentrancy bug: several TextChanged/Click handlers below sync a
        /// single field into Configuration live, but Init() sets every field from Configuration
        /// in one go. Setting an earlier field (e.g. TwitchBroadcasterLogin.Text) whose new value
        /// differs from what's currently displayed fires its handler immediately, mid-Init() -
        /// which then reads every *other* field's Text, including ones Init() hasn't gotten to
        /// yet, so it reads their stale pre-Init value and writes that back into Configuration.
        /// For TwitchStreamKey/TwitchControlKey (no live handler of their own, only ever synced
        /// via this shared updateConfig) that stale value can be "", silently blanking a real key
        /// the moment the Options panel is opened - and a Save from there persists the blank.
        /// </summary>
        private bool suppressConfigSync = false;

        private static void AddCombatChoices<T>(ComboBox box) where T : struct, Enum
        {
            foreach (var value in Enum.GetValues<T>())
            {
                var item = new ComboBoxItem { Tag = value };
                item.SetResourceReference(ContentControl.ContentProperty, "Str_Combat" + value);
                box.Items.Add(item);
            }
        }

        private void updateConfig(object sender, object args)
        {
            if (suppressConfigSync)
                return;

            Configuration.HidePartyMembers    = (bool)this.HidePartyMembers.IsChecked;
            Configuration.HideNeutrals        = (bool)this.HideNeutrals.IsChecked;
            Configuration.HideAllies          = (bool)this.HideAllies.IsChecked;
            Configuration.Borderless          = (bool)this.EnableBorderlessMode.IsChecked;
            // This runs on every keystroke, so the box is routinely mid-edit: empty while a
            // value is being retyped, or briefly "5" on the way to "50". int.Parse threw
            // FormatException on the empty box and took the overlay down with it - there is no
            // DispatcherUnhandledException handler - so an unparseable box now leaves the last
            // good value alone instead. Out-of-range values are clamped by the setter, and the
            // box itself is rewritten from Configuration the next time Init() populates it.
            int refreshMs;
            if (int.TryParse(this.RefreshRate.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out refreshMs))
                Configuration.RefreshTimeMS   = refreshMs;
            Configuration.BigBuffIcons        = (bool)this.BigBuffIcons.IsChecked;
            Configuration.CenterBuffIcons     = this.CenterBuffIcons.IsChecked == true;
            Configuration.ShowPartyMiniBuffs = ShowPartyMiniBuffs.IsChecked == true;
            Configuration.MiniBuffScalePercent = (int)MiniBuffZoom.Value;
            Configuration.RadarScalePercent   = (int)RadarZoom.Value;
            Configuration.BuffInkFilter       = this.BuffInkFilter.IsChecked == true;
            Configuration.AnimateEnemyListNumbers = this.AnimateEnemyListNumbers.IsChecked == true;
            Configuration.AnimateCharacterCardNumbers = this.AnimateCharacterCardNumbers.IsChecked == true;
            Configuration.ShowCombatText = ShowCombatText.IsChecked == true;
            Configuration.HideSpellForecast = HideSpellForecast.IsChecked == true;
            Configuration.ShowSpellArea = ShowSpellArea.IsChecked == true;
            if (AreaStylePicker.SelectedValue is SpellAreaStyle areaStyle) Configuration.AreaStyle = areaStyle;
            Configuration.OutlineSpellTargets = OutlineSpellTargets.IsChecked == true;
            Configuration.NerdMode = NerdMode.IsChecked == true;
            Configuration.ShowCastingSpell = ShowCastingSpell.IsChecked == true;
            Configuration.HideEnemyCastingSpells = HideEnemyCastingSpells.IsChecked == true;
            Configuration.CombatTextScale = (int)CombatScale.Value;
            Configuration.CombatTextBackstabScaleBonus = (int)CombatBackstabScaleBonus.Value;
            Configuration.CombatTextCritBackstabScaleBonus = (int)CombatCritBackstabScaleBonus.Value;
            Configuration.CombatTextCriticalScaleBonus = (int)CombatCriticalScaleBonus.Value;
            Configuration.CombatTextWeaponIneffectiveScaleBonus = (int)CombatWeaponIneffectiveScaleBonus.Value;
            Configuration.CombatTextSpeed = (int)CombatSpeed.Value;
            Configuration.CombatTextPush = (int)CombatPush.Value;
            if (CombatPath.SelectedValue is CombatTrajectory path) Configuration.CombatTextPath = path;
            if (SpellStylePicker.SelectedValue is SpellFontStyle style) Configuration.SpellLabelStyle = style;
            if (CombatEasingPicker.SelectedValue is CombatEasing easing) Configuration.CombatTextEasing = easing;
            Configuration.UseShiftClick       = (bool)this.UseShiftClick.IsChecked;
            Configuration.ShowPockets         = this.ShowPockets.IsChecked == true;
            Configuration.DebugMode           = (bool)this.DebugMode.IsChecked;
            Configuration.TwitchIntegrationEnabled = (bool)this.TwitchIntegrationEnabled.IsChecked;
            Configuration.TwitchRelayUrl       = this.TwitchRelayUrl.Text;
            Configuration.TwitchStreamKey      = this.TwitchStreamKey.Text;
            Configuration.TwitchControlKey     = this.TwitchControlKey.Text;
            // Twitch logins are canonically lowercase and case-insensitive - normalizing here
            // means what's persisted always matches what the relay resolves via Helix, rather
            // than depending on Twitch's lookup happening to tolerate whatever case she typed.
            Configuration.TwitchBroadcasterLogin = this.TwitchBroadcasterLogin.Text.Trim().ToLowerInvariant();

            this.Font3.Content = Configuration.BigBuffIcons
                ? $"{Configuration.Font3}, {Configuration.FontSize3Big}"
                : $"{Configuration.Font3}, {Configuration.FontSize3Small}";
        }

        private List<SpawnPack> spawnPacks = new List<SpawnPack>();

        /// <summary>
        /// Queues the pack matching the protagonist's current level - the same path a viewer
        /// redemption takes - so the whole chain can be exercised before anything Twitch-facing
        /// is wired up.
        /// </summary>
        /// <summary>
        /// Queues the pack currently selected in the list, so a pack can be tried out directly
        /// while authoring it. Note this deliberately bypasses level matching - a real viewer
        /// summon still resolves the pack from the protagonist's level (see
        /// TwitchRelayClient.handleCommand).
        /// </summary>
        private void TestSummon_Click(object sender, RoutedEventArgs e)
        {
            var pack = selectedPack();
            if (pack == null)
                return;

            // Sent with a sample message so the test exercises the viewer-text path too. Plain
            // ASCII and deliberately not localised: GameSpawnBridge drops anything outside
            // printable ASCII, since the engine's message log renders from a single-byte
            // codepage, so a translated string would show up in game as an empty line.
            GameSpawnBridge.Instance.Enqueue(pack.Entries, "Test summon from the radar overlay");
            showSummonResult(true, "Str_TwitchPackQueued", pack.ToString());
        }

        private SpawnPack selectedPack()
        {
            var index = this.PackList.SelectedIndex;
            return index >= 0 && index < spawnPacks.Count ? spawnPacks[index] : null;
        }

        /// <summary>
        /// Save/Delete/Test all act on the selected pack, so they stay disabled until there is
        /// one. New creates and selects a pack rather than just clearing the selection -
        /// otherwise a disabled Save would leave no way to ever add one.
        /// </summary>
        /// <summary>
        /// Switches the editor on only while there is a pack for it to edit.
        ///
        /// The fields used to stay live with nothing selected, which reads as a blank pack
        /// waiting to be filled in - and it is not one. Save does nothing without a selection, so
        /// everything typed into it was quietly thrown away; the fix is for it not to invite the
        /// typing. New stays enabled throughout, since it is the way out of this state.
        ///
        /// The fields are emptied as well as disabled. A greyed-out form still holding the last
        /// pack's values reads as "this is the pack", which is exactly the confusion being
        /// removed.
        /// </summary>
        private void updatePackEditorState()
        {
            var hasSelection = selectedPack() != null;

            this.PackSave.IsEnabled   = hasSelection;
            this.PackDelete.IsEnabled = hasSelection;
            this.TestSummon.IsEnabled = hasSelection;

            this.PackName.IsEnabled      = hasSelection;
            this.PackLevelFrom.IsEnabled = hasSelection;
            this.PackLevelTo.IsEnabled   = hasSelection;
            this.PackCost.IsEnabled      = hasSelection;
            this.PackTags.IsEnabled      = hasSelection;
            this.PackEntries.IsEnabled   = hasSelection;

            // Callers populate the fields right after this when there *is* a selection, so
            // clearing here would undo their work.
            if (hasSelection)
                return;

            this.PackName.Text      = "";
            this.PackLevelFrom.Text = "";
            this.PackLevelTo.Text   = "";
            this.PackCost.Text      = "";
            this.PackTags.Text      = "";
            this.PackEntries.Text   = "";
        }

        private (string Key, object[] Arguments)? summonResult;

        private void showSummonResult(bool ok, string key, params object[] arguments)
        {
            this.SummonResult.Foreground = ok
                ? System.Windows.Media.Brushes.DarkGreen
                : System.Windows.Media.Brushes.DarkRed;
            summonResult = (key, arguments);
            updateSummonResult();
        }

        private void updateSummonResult()
        {
            if (summonResult is { } result)
            {
                var text = RadarLocalization.Get(result.Key);
                this.SummonResult.Text = result.Arguments.Length == 0
                    ? text
                    : string.Format(text, result.Arguments);
            }
        }

        /// <summary>
        /// Rebuilds the list, restoring the given selection - clearing Items resets
        /// SelectedIndex, which would otherwise drop the selection (and disable the buttons)
        /// every time a pack is saved.
        /// </summary>
        private void refreshPackList(int selectIndex = -1)
        {
            this.PackList.Items.Clear();
            foreach (var pack in spawnPacks)
                this.PackList.Items.Add(pack.ToString());

            if (selectIndex >= 0 && selectIndex < this.PackList.Items.Count)
                this.PackList.SelectedIndex = selectIndex;

            updatePackEditorState();
        }

        private void PackList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            updatePackEditorState();

            var pack = selectedPack();
            if (pack == null)
                return;

            this.PackName.Text      = pack.Name ?? "";
            this.PackLevelFrom.Text = pack.LevelFrom.ToString();
            this.PackLevelTo.Text   = pack.LevelTo.ToString();
            this.PackCost.Text      = pack.Cost.ToString();
            this.PackTags.Text      = string.Join("; ", pack.Tags.ToArray());
            this.PackEntries.Text   = SpawnPack.ToEntryLines(pack.Entries);
        }

        /// <summary>
        /// Saves the editor contents over the selected pack. Packs are matched to a level band
        /// at summon time, so overlapping bands are allowed - the narrowest match wins.
        /// </summary>
        private void PackSave_Click(object sender, RoutedEventArgs e)
        {
            var index = this.PackList.SelectedIndex;
            if (index < 0 || index >= spawnPacks.Count)
                return;

            if (!int.TryParse(this.PackLevelFrom.Text.Trim(), out var from) ||
                !int.TryParse(this.PackLevelTo.Text.Trim(), out var to) ||
                from < 1 || to < from)
            {
                showSummonResult(false, "Str_TwitchPackBadRange");
                return;
            }

            // Blank reads as free rather than as an error - a streamer who doesn't care about
            // prices shouldn't have to type a zero into every pack.
            var costText = this.PackCost.Text.Trim();
            var cost = 0;
            if (costText.Length > 0 && (!int.TryParse(costText, out cost) || cost < 0))
            {
                showSummonResult(false, "Str_TwitchPackBadCost");
                return;
            }

            var entries = SpawnPack.ParseEntryLines(this.PackEntries.Text, out var rejected);
            if (entries.Count == 0)
            {
                showSummonResult(false, "Str_TwitchPackNoCreatures");
                return;
            }

            // Sanitised rather than validated: the name carries the pack's identity for viewers,
            // and rejecting a save because someone typed a colon would be a worse trade than
            // quietly dropping the character. The editor shows what was kept straight after.
            var name = SpawnPack.SanitizeName(this.PackName.Text);
            this.PackName.Text = name;

            var tags = SpawnPack.ParseTags(this.PackTags.Text);

            spawnPacks[index] = new SpawnPack
            {
                Name = name,
                LevelFrom = from,
                LevelTo = to,
                Cost = cost,
                Entries = entries,
                Tags = tags
            };

            // Echoed back cleaned up - lowercased, de-duplicated, separators stripped - so what
            // is on screen is what a reward's tag list will actually be matched against.
            this.PackTags.Text = string.Join("; ", tags.ToArray());

            persistPacks();
            refreshPackList(index);

            // Surfaced rather than silently dropped, so a typo'd ResRef doesn't vanish without
            // the user noticing it never made it into the pack.
            if (rejected.Count == 0)
                showSummonResult(true, "Str_TwitchPackSaved");
            else
                showSummonResult(false, "Str_TwitchPackSavedWithErrors", string.Join(", ", rejected));
        }

        private void PackDelete_Click(object sender, RoutedEventArgs e)
        {
            var index = this.PackList.SelectedIndex;
            if (index < 0 || index >= spawnPacks.Count)
                return;

            spawnPacks.RemoveAt(index);
            persistPacks();

            // Keep a neighbour selected so the buttons don't go dead after every delete.
            refreshPackList(Math.Min(index, spawnPacks.Count - 1));
            showSummonResult(true, "Str_TwitchPackDeleted");
        }

        /// <summary>
        /// Adds an empty pack and selects it. It only reaches config.cfg once it has creatures -
        /// SpawnPack.Serialize skips empty packs - so abandoning a new pack costs nothing.
        /// </summary>
        private void PackNew_Click(object sender, RoutedEventArgs e)
        {
            spawnPacks.Add(new SpawnPack { LevelFrom = 1, LevelTo = 1 });
            refreshPackList(spawnPacks.Count - 1);

            this.PackName.Text      = "";
            this.PackLevelFrom.Text = "1";
            this.PackLevelTo.Text   = "1";
            this.PackCost.Text      = "0";
            this.PackTags.Text      = "";
            this.PackEntries.Text   = "";
            this.PackName.Focus();
        }

        private void persistPacks()
        {
            Configuration.SpawnPacks = SpawnPack.Serialize(spawnPacks);
            Configuration.SaveConfig();
        }

        /// <summary>
        /// One button with two jobs, depending on whether there is a key yet: with none, it mints
        /// one and connects; with one already saved, it is a plain Connect that reuses it.
        ///
        /// Reusing the existing key is the important half. The key is copied into the Twitch
        /// Extension's config, which Twitch serves to viewers' browsers - so a key that changed
        /// every time someone wanted to reconnect would silently break every viewer's panel until
        /// the streamer remembered to go and paste the new one in. Rotating it is still possible,
        /// but it is now a deliberate act (see RegenerateStreamKey_Click) rather than the side
        /// effect of pressing the only button on the row.
        /// </summary>
        private void GenerateStreamKey_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(this.TwitchStreamKey.Text))
                newStreamKey();

            connectToRelay();
        }

        /// <summary>
        /// Deliberately throws the current stream key away and starts over - for a key that has
        /// leaked, or one being moved to a different channel. Every viewer's extension panel goes
        /// dark until the streamer pastes the new key into config.html, which is why it is not
        /// what the main button does.
        /// </summary>
        private void RegenerateStreamKey_Click(object sender, RoutedEventArgs e)
        {
            newStreamKey();
            connectToRelay();
        }

        private void newStreamKey()
        {
            // Lowercase hex only (no dashes) - Configuration.getProperty() lowercases every
            // persisted value on load, so anything with uppercase characters would get mangled
            // by a config.cfg round-trip.
            //
            // The control key is regenerated alongside it. The stream key goes into the Twitch
            // Extension config (and so reaches viewers' browsers), while this one authorizes
            // summons coming back down - it is shown here for the streamer to paste into the
            // local extension mock, and must go nowhere else.
            this.TwitchStreamKey.Text = Guid.NewGuid().ToString("N");
            Configuration.TwitchControlKey = Guid.NewGuid().ToString("N");
            this.TwitchControlKey.Text = Configuration.TwitchControlKey;
            updateConfig(null, null);

            // Written out now rather than left for the Save button. A key only lives in the
            // config file: it is already in the streamer's extension config and in the relay's
            // routing table by the time they think to press Save, and losing it on exit would
            // leave viewers pointed at a stream key this overlay no longer claims.
            Configuration.SaveConfig();
            updateStreamKeyButtons();
        }

        /// <summary>
        /// Brings the relay connection up against whatever is configured right now, without
        /// waiting for the next ProcessHacker.MainLoop tick to notice - that loop only runs while
        /// the game is attached, and a streamer setting this up beforehand should still see the
        /// status move.
        /// </summary>
        private void connectToRelay()
        {
            // Pull the tab's current values across first rather than trusting that each field's
            // own TextChanged has already run - the stream key in particular has no such handler,
            // being read-only and only ever set by newStreamKey().
            updateConfig(null, null);
            Configuration.SaveConfig();

            TwitchRelayClient.Instance.Reconnect();
            TwitchRelayClient.Instance.UpdateConfig(
                Configuration.TwitchIntegrationEnabled,
                Configuration.TwitchRelayUrl,
                Configuration.TwitchStreamKey,
                Configuration.TwitchControlKey,
                Configuration.TwitchBroadcasterLogin);

            updateTwitchStatusLabel();
            updateStreamKeyButtons();
        }

        /// <summary>
        /// Generate with no key yet, Connect once there is one - plus the separate rotate button,
        /// which only makes sense in the second state.
        /// </summary>
        private void updateStreamKeyButtons()
        {
            var hasKey = !string.IsNullOrWhiteSpace(this.TwitchStreamKey.Text);

            this.GenerateStreamKey.SetResourceReference(ContentControl.ContentProperty,
                hasKey ? "Str_TwitchConnect" : "Str_TwitchGenerateKey");
            this.RegenerateStreamKey.SetResourceReference(ContentControl.ContentProperty, "Str_TwitchNewKey");
            this.RegenerateStreamKey.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        }

        public void Init()
        {
            // See suppressConfigSync above - without this, populating these fields from
            // Configuration can itself fire their live TextChanged/Click sync handlers
            // mid-populate and write other, not-yet-populated fields' stale Text back into
            // Configuration before this method gets to them.
            suppressConfigSync = true;
            try
            {
                this.HidePartyMembers.IsChecked     = Configuration.HidePartyMembers;
                this.HideNeutrals.IsChecked         = Configuration.HideNeutrals;
                this.HideAllies.IsChecked           = Configuration.HideAllies;
                this.EnableBorderlessMode.IsChecked = Configuration.Borderless;
                this.RefreshRate.Text               = Configuration.RefreshTimeMS.ToString();
                this.BigBuffIcons.IsChecked         = Configuration.BigBuffIcons;
                this.CenterBuffIcons.IsChecked      = Configuration.CenterBuffIcons;
                ShowPartyMiniBuffs.IsChecked = Configuration.ShowPartyMiniBuffs;
                MiniBuffZoom.Value = Configuration.MiniBuffScalePercent;
                RadarZoom.Value = Configuration.RadarScalePercent;
                this.BuffInkFilter.IsChecked        = Configuration.BuffInkFilter;
                this.AnimateEnemyListNumbers.IsChecked = Configuration.AnimateEnemyListNumbers;
                this.AnimateCharacterCardNumbers.IsChecked = Configuration.AnimateCharacterCardNumbers;
                ShowCombatText.IsChecked = Configuration.ShowCombatText;
                HideSpellForecast.IsChecked = Configuration.HideSpellForecast;
                ShowSpellArea.IsChecked = Configuration.ShowSpellArea;
                AreaStylePicker.SelectedValue = Configuration.AreaStyle;
                OutlineSpellTargets.IsChecked = Configuration.OutlineSpellTargets;
                NerdMode.IsChecked = Configuration.NerdMode;
                ShowCastingSpell.IsChecked = Configuration.ShowCastingSpell;
                HideEnemyCastingSpells.IsChecked = Configuration.HideEnemyCastingSpells;
                CombatScale.Value = Configuration.CombatTextScale;
                CombatBackstabScaleBonus.Value = Configuration.CombatTextBackstabScaleBonus;
                CombatCritBackstabScaleBonus.Value = Configuration.CombatTextCritBackstabScaleBonus;
                CombatCriticalScaleBonus.Value = Configuration.CombatTextCriticalScaleBonus;
                CombatWeaponIneffectiveScaleBonus.Value = Configuration.CombatTextWeaponIneffectiveScaleBonus;
                CombatSpeed.Value = Configuration.CombatTextSpeed;
                CombatPush.Value = Configuration.CombatTextPush;
                WinterDecorations.IsChecked = Configuration.WinterDecoration != WinterTheme.Off;
                CombatPath.SelectedValue = Configuration.CombatTextPath;
                SpellStylePicker.SelectedValue = Configuration.SpellLabelStyle;
                CombatEasingPicker.SelectedValue = Configuration.CombatTextEasing;
                this.UseShiftClick.IsChecked        = Configuration.UseShiftClick;
                this.ShowPockets.IsChecked          = Configuration.ShowPockets;
                this.DebugMode.IsChecked            = Configuration.DebugMode;
                this.TwitchIntegrationEnabled.IsChecked = Configuration.TwitchIntegrationEnabled;
                this.TwitchRelayUrl.Text            = Configuration.TwitchRelayUrl;
                this.TwitchBroadcasterLogin.Text    = Configuration.TwitchBroadcasterLogin;
                this.TwitchStreamKey.Text           = Configuration.TwitchStreamKey;
                this.TwitchControlKey.Text          = Configuration.TwitchControlKey;
            }
            finally
            {
                suppressConfigSync = false;
            }
            updateControlKeyVisibility();
            updateStreamKeyButtons();
            updateTwitchControlsEnabled();
            updateEEexModStatus();
            updateChannelLoginWarning();
            updateEEexPresenceWarning();

            spawnPacks = SpawnPack.Deserialize(Configuration.SpawnPacks);

            // Select the first pack rather than opening on an empty selection: with none
            // selected, Save/Delete/Test summon all sit disabled and the editor fields are
            // blank, which reads as "the packs are gone" rather than "pick one".
            refreshPackList(spawnPacks.Count > 0 ? 0 : -1);
        }

        public void Show()
        {
            // Cheap, and the answer can have changed since the panel was last open - the game
            // may have been modded, updated, or detected for the first time in between.
            updateEEexModStatus();

            if (this.hidden == false)
            {                
                OptionsControl_MouseUp(null, null);
                return;
            }
            
            this.Margin = new Thickness(0, -LayoutTransform.TransformBounds(new Rect(RenderSize)).Height, 0, 0);
            this.Visibility         = System.Windows.Visibility.Visible;            
            ThicknessAnimation anim = new ThicknessAnimation();
            var margin1             = this.Margin;
            margin1.Top            /= 2;
            anim.From               = margin1;            
            var newMargin           = this.Margin;
            newMargin.Top           = 0;
            anim.To                 = newMargin;
            anim.EasingFunction     = new PowerEase() { Power = 10, EasingMode = EasingMode.EaseOut };
            anim.Duration           = TimeSpan.FromSeconds(.85);
            //anim.FillBehavior       = FillBehavior.HoldEnd;
            anim.Completed += (o,e) => this.hidden = false;
            this.BeginAnimation(UserControl.MarginProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }

        private void Label_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // Closing a child HWND on down would deliver the matching up to the game.
            if (WindowCloseRequested != null && e?.ButtonState == MouseButtonState.Pressed) return;
            OptionsControl_MouseUp(null, null);
        }

        private void SelectFont(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var dialog = new FontDialog();
            var split = button.Content.ToString().Split(",");
            dialog.Font = new System.Drawing.Font(split[0].Trim(), float.Parse(split[1].Trim()));

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                var str = $"{dialog.Font.Name}, {Convert.ToInt32(dialog.Font.Size)}";
                button.Content = str;
                var app = System.Windows.Application.Current;
                switch (button.Name)
                {
                    case "Font1":
                        app.Resources["FontFamily1"] = new FontFamily(dialog.Font.Name);
                        app.Resources["FontSize1"] = Convert.ToDouble(dialog.Font.Size);
                        Configuration.Font1 = dialog.Font.Name;
                        Configuration.FontSize1 = Convert.ToInt32(dialog.Font.Size).ToString();
                        break;
                    case "Font2":
                        app.Resources["FontFamily2"] = new FontFamily(dialog.Font.Name);
                        app.Resources["FontSize2"] = Convert.ToDouble(dialog.Font.Size);
                        Configuration.Font2 = dialog.Font.Name;
                        Configuration.FontSize2 = Convert.ToInt32(dialog.Font.Size).ToString();
                        break;
                    case "Font3":
                        app.Resources["FontFamilyBuff"] = new FontFamily(dialog.Font.Name);
                        Configuration.Font3 = dialog.Font.Name;
                        var key = Configuration.BigBuffIcons 
                            ? "FontSize3Big"
                            : "FontSize3Small";
                        app.Resources[key] = Convert.ToDouble(dialog.Font.Size);
                        if (key.EndsWith("Big"))
                            Configuration.FontSize3Big = Convert.ToInt32(dialog.Font.Size).ToString();
                        else 
                            Configuration.FontSize3Small = Convert.ToInt32(dialog.Font.Size).ToString();
                        break;
                }                
            };
        }        
    }
}
