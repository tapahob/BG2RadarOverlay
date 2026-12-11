using BGOverlay;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WPFFrontend;

// A real presentation source drives Loaded/Unloaded and the same dispatcher clock as the game.
// Run with an output directory argument. PNG frames are recorded from the production control.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string output = Path.GetFullPath(args[0]);
        bool staticOnly = args.Skip(1).Contains("--static");
        Directory.CreateDirectory(output);
        Assembly.SetEntryAssembly(typeof(App).Assembly);
        var app = new App();
        Pump(10); // Process startup before loading the production resource dictionary.
        app.InitializeComponent();

        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Configuration.Locale = "en_US";
        Directory.SetCurrentDirectory(output);
        Logger.Init();
        MainWindow.ApplyLocalization();
        app.Resources["FontSize1"] = 12.0;
        string fixtures = Directory.CreateTempSubdirectory("RadarWinter-").FullName;
        Directory.SetCurrentDirectory(fixtures);
        Configuration.GameFolder = fixtures;
        Directory.CreateDirectory(Path.Combine(fixtures, "lang", "en_US"));
        var reload = typeof(Configuration).GetMethod("loadConfig", BindingFlags.Static | BindingFlags.NonPublic);
        File.WriteAllText("config.cfg", "Locale=en_US");
        reload.Invoke(null, null);
        Check(Configuration.WinterDecoration == WinterTheme.Frost, "A card without a saved theme must open in Frost");
        var options = new OptionsControl();
        options.Init();
        var decorations = (CheckBox)options.FindName("WinterDecorations");
        Check(decorations.IsChecked == true && ((CheckBox)options.FindName("BuffInkFilter")).IsChecked == false,
            "Expected winter decorations on and ink filter off by default");
        var canvas = new Canvas { Width = 1100, Height = 1080 };
        using var source = new HwndSource(new HwndSourceParameters("Winter preview")
        {
            Width = 1100, Height = 1080, WindowStyle = unchecked((int)0x80000000)
        });
        source.RootVisual = canvas;
        var full = Card(canvas, 0, 0, 570, 1050, true);
        var small = Card(canvas, 582, 0, 435, 580, false);
        var shortCard = Card(canvas, 582, 600, 490, 355, true);
        Pump(120);
        canvas.UpdateLayout();
        var cards = new[] { full, small, shortCard };
        var baseline = cards.Select(c => c.RenderSize).ToArray();
        var ordinary = Layers(full).First(l => l.Part == WinterPart.Divider && l.IsVisible);
        Grid ordinaryInk = (Grid)((Grid)ordinary.Parent).Children[0];
        Check(!ordinaryInk.IsVisible && Layers(full).Any(l => l.Part == WinterPart.Card && VisualTreeHelper.GetChildrenCount(l) > 0),
            "Default decoration missing on the newly opened card");
        decorations.IsChecked = false;
        decorations.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Pump(65);
        Check(ordinaryInk.IsVisible, "Off must restore the ordinary divider");
        Configuration.SaveConfig();
        reload.Invoke(null, null);
        Check(Configuration.WinterDecoration == WinterTheme.Off, "Explicit Off must survive reload");
        Check(small.FindName("WeaponPanel") is FrameworkElement { IsVisible: false }, "Compact fixture has weapon");
        Check(Named<FrameworkElement>(full, "WeaponPanel").IsVisible, "Full fixture lacks weapon");
        const WinterTheme theme = WinterTheme.Frost;
        decorations.IsChecked = true;
        decorations.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Configuration.WinterDecoration == theme, "Winter theme was not applied");
        Configuration.SaveConfig();
        Check(File.ReadAllLines("config.cfg").Contains("WinterDecoration=" + theme), "Theme missing from config");
        Configuration.WinterDecoration = WinterTheme.Off;
        reload.Invoke(null, null);
        Check(Configuration.WinterDecoration == theme, "Theme did not round-trip");
        Pump(100);
        Check(cards.Select(c => c.RenderSize).SequenceEqual(baseline), "Theme changed layout");
        Check(!ordinaryInk.IsVisible && VisualTreeHelper.GetChildrenCount(ordinary) == 1, "Themed divider missing");
        var scroll = Named<ScrollViewer>(shortCard, "CardScroll");
        scroll.ScrollToEnd();
        Pump(60);
        Check(scroll.VerticalOffset > 0, "Restricted card must scroll");
        var shortBody = Named<Grid>(shortCard, "CardContent");
        shortBody.MaxHeight = 325;
        shortCard.UpdateLayout();
        Check(shortBody.ActualHeight == 325, "Vertical resize failed");
        shortBody.MaxHeight = 355;
        foreach (var card in cards)
        {
            var layer = Layers(card).First(l => l.Part == WinterPart.Card);
            Check(!layer.IsHitTestVisible && VisualTreeHelper.GetChildrenCount(layer) >= 5, "Inactive decoration");
        }
        var pockets = Named<FrameworkElement>(full, "pocketsSection");
        pockets.Visibility = Visibility.Collapsed;
        Pump(60);
        Check(Layers(full).Count(l => l.Part == WinterPart.Divider && l.IsVisible) <
              Layers(shortCard).Count(l => l.Part == WinterPart.Divider && l.IsVisible),
              "Pocket divider still visible");
        pockets.Visibility = Visibility.Visible;
        small.Visibility = Visibility.Collapsed;
        Pump(60);
        Check(Layers(small).All(l => VisualTreeHelper.GetChildrenCount(l) == 0), "Hidden card retains sprites");
        small.Visibility = Visibility.Visible;
        var grid = Named<Grid>(small, "CardContent");
        grid.Width = 385;
        Pump(50);
        Check(grid.ActualWidth == 385, "Resize failed");
        grid.Width = 435;
        Pump(50);
        Capture(canvas, 1100, Math.Max(980, baseline[0].Height), 96, Path.Combine(output, theme + "-matrix.png"));
        Capture(full, baseline[0].Width, baseline[0].Height, 144, Path.Combine(output, theme + "-144.png"));
        WinterLayer.SetMotionEnabled(full, false);
        Pump(65);
        Capture(full, baseline[0].Width, baseline[0].Height, 96, Path.Combine(output, theme + "-static.png"));
        var close = Named<Label>(full, "CloseTarget");
        Check(close.ActualWidth == 44 && close.ActualHeight == 44, "Close target size changed");
        foreach (var corner in new[] { new Point(1,1), new Point(43,1), new Point(1,43), new Point(43,43) })
        {
            var hit = full.InputHitTest(close.TranslatePoint(corner, full)) as DependencyObject;
            while (hit != null && hit != close) hit = VisualTreeHelper.GetParent(hit);
            Check(hit == close, "Transparent close target corner lost input");
        }
        var light = (UIElement)close.Template.FindName("WarmLight", close);
        var scale = (ScaleTransform)close.Template.FindName("TwigScale", close);
        EnemyControl.SetCloseHovered(close, true);
        Pump(220);
        Check(scale.ScaleX > 1.4 && scale.ScaleY > 1.4 && light.Opacity > .85, "Close target did not brighten on hover");
        Capture(full, baseline[0].Width, baseline[0].Height, 96, Path.Combine(output, "Frost-hover.png"));
        close.ClearValue(EnemyControl.CloseHoveredProperty);
        Pump(250);
        Check(Math.Abs(scale.ScaleX - 1) < .01 && light.Opacity < .01, "Close target did not return to rest");
        WinterLayer.SetMotionEnabled(full, true);
        string dir = Path.Combine(output, theme.ToString());
        Directory.CreateDirectory(dir);
        for (int i = 0; i < (staticOnly ? 0 : 50); i++)
        {
            Pump(54);
            Capture(full, baseline[0].Width, baseline[0].Height, 96, Path.Combine(dir, i.ToString("D3") + ".png"));
        }
        scroll.ScrollToTop();
        Console.WriteLine($"{theme}: full {baseline[0]}, compact {baseline[1]}, scroll {baseline[2]}.");
        Configuration.WinterDecoration = WinterTheme.Off;
        Pump(60);
        Check(ordinaryInk.IsVisible, "Ordinary divider not restored");
        Check(cards.SelectMany(Layers).All(l => VisualTreeHelper.GetChildrenCount(l) == 0), "Off retains sprites");
        Configuration.WinterDecoration = WinterTheme.Frost;
        var detached = Layers(full).ToArray();
        canvas.Children.Remove(full);
        Pump(60);
        Check(detached.All(l => VisualTreeHelper.GetChildrenCount(l) == 0), "Unloaded card retains sprites");
        File.WriteAllText("config.cfg", "WinterDecoration=Unknown");
        reload.Invoke(null, null);
        Check(Configuration.WinterDecoration == WinterTheme.Off, "Invalid theme must default to Off");
        Directory.SetCurrentDirectory(output);
        Directory.Delete(fixtures, recursive: true);
    }

    private static T Named<T>(EnemyControl card, string name) where T : FrameworkElement => (T)card.FindName(name);
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static IEnumerable<WinterLayer> Layers(DependencyObject node)
    {
        if (node is WinterLayer layer) yield return layer;
        else for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Layers(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static EnemyControl Card(Canvas canvas, double x, double y, double width, double limit, bool full)
    {
        // Only omit the constructor that reads live game memory and changes game focus.
        var card = (EnemyControl)Activator.CreateInstance(typeof(EnemyControl), nonPublic: true);
        var grid = Named<Grid>(card, "CardContent");
        grid.Width = width;
        grid.MaxHeight = limit;
        Named<Label>(card, "EnemyName").Content = full ? "Presio" : "Duerger Captain";
        Named<Label>(card, "Level").Content = full ? "Lv23/19" : "Lv12";
        Named<Label>(card, "Race").Content = full ? "Race: Human" : "Race: Dwarf";
        Named<Label>(card, "ClassesAndLevels").Content = full ? "Cleric/Necromancer" : "Fighter";
        string[] fields = "STR DEX CON INT WIS CHA Health APR AC THAC0 XP Alignment SaveDeath SaveWands SavePolymorph SaveBreath SaveSpells ResFire ResCold ResElectro ResAcid ResMagic ResMagicDamage ResPoison ResSlashing ResCrushing ResPiercing ResMissile".Split();
        string[] values = ("STR: 18|DEX: 23|CON: 18|INT: 24|WIS: 24|CHR: 17|Health: 191/191|Attacks: 1|Armor Class: -3|THAC0: 8|Experience: 30000|Alignment: Chaotic evil|Save vs Death: -14|Save vs Wands: -5|Save vs Polymorph: -6|Save vs Breath: -3|Save vs Spells: -4|Resist Fire: 75|Resist Cold: 75|Resist Electricity: 75|Resist Acid: 75|Resist Magic: 10|Resist Magic Dmg: 75|Resist Poison: 100|Resist Slashing: 0|Resist Crushing: 0|Resist Piercing: 0|Resist Missile: 0").Split('|');
        for (int i = 0; i < fields.Length; i++) Named<RollingLabel>(card, fields[i]).Text = values[i];
        if (full)
        {
            foreach (string part in new[] { "BuffStack", "protectionsPanel", "WeaponPanel", "pocketsSection" })
                Named<FrameworkElement>(card, part).Visibility = Visibility.Visible;
            foreach (string name in new[] { "resist_fire", "health", "resist_cold", "resist_magic", "resist_acid", "resist_poison", "resist_electricity" })
            {
                var buff = new BuffControl { Icon = new BitmapImage(new Uri("pack://application:,,,/icons/character/" + name + ".png")) };
                ((Label)buff.FindName("Label1")).Content = "3.2";
                ((Label)buff.FindName("Label2")).Content = "3.2";
                Named<Panel>(card, "BuffStack").Children.Add(buff);
            }
            card.DataContext = new
            {
                Name2 = "Presio",
                Protections = new object[]
                {
                    "Immune to spells up to level 3", "Crit Immune",
                    new SpellImmunityLine { Label = "Immune to spells:", Spells =
                        new[] { "Cloudkill", "Cause Disease", "Cloud of Pestilence", "Poison", "Contagion", "Dolorous Decay" }.Select(s => new SpellIconEntry { Name = s }).ToList() },
                    new EffectImmunityLine("Proficiency:", new List<string> { "Sling +1", "Dart +1", "Crossbow +1", "Dagger +1", "Short Sword +1" }),
                    new EffectImmunityLine("Effect immunities:", new List<string> { "Charm", "Confusion", "Disease", "Dispel Magic", "Entangle", "Feeblemindedness", "Grease", "Hold", "Hold II", "Maze", "Movement Rate", "Paralyze", "Poison", "Slow", "Stun", "Web", "Unconsciousness", "Sleep" })
                },
                Pockets = new[] { "Necromancer's Robe", "Deep Red Ioun Stone", "Potion of Aura Enhancement" }.Select(s => new PocketItemEntry { Name = s, Count = 1 }).ToList()
            };
            Named<TextBlock>(card, "WeaponDescription").Text = "Weapon: Quarterstaff +1";
            Named<ContentPresenter>(card, "Damage").Content = new
            {
                Range = "4-9", AccessibleName = "Damage 4 to 9",
                Slashing = false, Piercing = false, Blunt = true, Missile = false
            };
            Named<Label>(card, "PocketsHeader").Content = "Pockets";
        }
        canvas.Children.Add(card);
        Canvas.SetLeft(card, x); Canvas.SetTop(card, y);
        return card;
    }

    private static void Capture(Visual visual, double width, double height, double dpi, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi / 96),
            (int)Math.Ceiling(height * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
