// The notification-area ("hidden") icon and the Windows 11 style settings window.
// Language level: C# 5. Control styles live in SettingsStyles.xaml, embedded in the exe.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace TaskbarDrawer
{
    static class AppIcon
    {
        public const string Resource = "TaskbarDrawer.ico";

        public static Stream Open() { return Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource); }

        // The frame closest to the wanted size, never smaller when a larger one exists.
        public static BitmapFrame Frame(int px)
        {
            using (var s = Open())
            {
                var dec = new IconBitmapDecoder(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var ordered = dec.Frames.OrderBy(f => f.PixelWidth).ToList();
                return ordered.FirstOrDefault(f => f.PixelWidth >= px) ?? ordered.Last();
            }
        }
    }

    sealed class TrayIcon : IDisposable
    {
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();
        const int SM_CXSMICON = 49;

        readonly Forms.NotifyIcon icon;
        readonly System.Drawing.Icon image;

        public TrayIcon(Action clicked)
        {
            int px = 16;
            try { px = GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem()); } catch { }
            using (var s = AppIcon.Open()) image = new System.Drawing.Icon(s, new System.Drawing.Size(px, px));
            icon = new Forms.NotifyIcon { Icon = image, Text = "TaskbarDrawer", Visible = true };
            icon.MouseUp += (o, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left || e.Button == Forms.MouseButtons.Right) clicked();
            };
        }

        public string Text { set { icon.Text = value; } }

        public void Dispose()
        {
            icon.Visible = false; // otherwise it lingers in the tray until hovered
            icon.Dispose();
            image.Dispose();
        }
    }

    sealed class SettingsWindow : Window
    {
        const string Icons = "Segoe Fluent Icons, Segoe MDL2 Assets";

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Native.POINT p, uint flags);
        [DllImport("user32.dll", EntryPoint = "SetWindowPos")] static extern bool MoveTo(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        const uint MOVE_NOZORDER = 0x0004, MOVE_NOACTIVATE = 0x0010, MOVE_NOSIZE = 0x0001, NEAREST = 2;
        const double WantWidth = 1060, WantHeight = 760, RoomyWidth = 860;
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_SYSTEMBACKDROP_TYPE = 38, DWMSBT_MAINWINDOW = 2;
        const int SM_CXSIZEFRAME = 32, SM_CXPADDEDBORDER = 92;

        sealed class Page { public string Name, Glyph; public Action<StackPanel> Build; public RadioButton Nav; }

        readonly DrawerWindow host;
        readonly List<Page> pages = new List<Page>();
        readonly Dictionary<string, string> pending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly DispatcherTimer pendingTimer;
        readonly bool mica;
        readonly Grid root;
        readonly TextBlock pageTitle;
        readonly ScrollViewer scroller;
        readonly TextBox search;
        readonly ColumnDefinition navColumn;
        readonly StackPanel nav;
        Settings S;
        Page current;
        IntPtr h;
        string appsSignature;
        bool quiet;

        public SettingsWindow(DrawerWindow host)
        {
            this.host = host;
            S = Settings.Load();
            mica = BuildNumber() >= 22621;

            Title = "TaskbarDrawer Settings";
            Width = WantWidth; Height = WantHeight; MinWidth = 480; MinHeight = 400;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 14;
            UseLayoutRounding = true;
            Icon = AppIcon.Frame(256);

            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SettingsStyles.xaml"))
                Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(s));

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 40,
                GlassFrameThickness = new Thickness(-1),
                ResizeBorderThickness = new Thickness(6),
                UseAeroCaptionButtons = true,
            });

            pendingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            pendingTimer.Tick += (o, e) => Flush();

            DefinePages();

            root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            navColumn = new ColumnDefinition { Width = new GridLength(296) };
            root.ColumnDefinitions.Add(navColumn);
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Title bar: Windows draws the caption buttons over this row.
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new Image { Source = AppIcon.Frame(32), Width = 16, Height = 16, Margin = new Thickness(0, 0, 12, 0) });
            titleRow.Children.Add(Label("TaskbarDrawer", 12, "Text"));
            Grid.SetColumnSpan(titleRow, 2);
            root.Children.Add(titleRow);

            // Navigation
            nav = new StackPanel { Margin = new Thickness(16, 8, 16, 16) };
            search = new TextBox { Margin = new Thickness(0, 0, 0, 12) };
            search.SetResourceReference(StyleProperty, "Search");
            AutomationProperties.SetName(search, "Find a setting");
            search.TextChanged += (o, e) => ApplySearch();
            nav.Children.Add(search);
            foreach (var p in pages)
            {
                var page = p;
                var rb = new RadioButton { Content = p.Name, Tag = p.Glyph, GroupName = "nav", ToolTip = p.Name };
                rb.SetResourceReference(StyleProperty, "Nav");
                AutomationProperties.SetName(rb, p.Name);
                rb.Checked += (o, e) => { if (!quiet) Show(page); };
                rb.Click += (o, e) => { if (search.Text.Length > 0 || current != page) Show(page); };
                p.Nav = rb;
                nav.Children.Add(rb);
            }
            var navScroll = new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
            Grid.SetRow(navScroll, 1);
            root.Children.Add(navScroll);

            // Page
            var right = new Grid();
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            pageTitle = new TextBlock { FontSize = 28, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), Margin = new Thickness(16, 2, 0, 20) };
            pageTitle.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            right.Children.Add(pageTitle);
            scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
            Grid.SetRow(scroller, 1);
            right.Children.Add(scroller);
            Grid.SetRow(right, 1); Grid.SetColumn(right, 1);
            root.Children.Add(right);

            Content = root;
            ApplyColors();

            SourceInitialized += (o, e) =>
            {
                h = new WindowInteropHelper(this).Handle;
                if (mica)
                {
                    HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor = Colors.Transparent;
                    int backdrop = DWMSBT_MAINWINDOW;
                    DwmSetWindowAttribute(h, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, 4);
                }
                ApplyFrame();
                Place();
            };
            SizeChanged += (o, e) => FitNav();
            StateChanged += (o, e) => FitMaximized();
            SystemEvents.UserPreferenceChanged += OnSystemPreference;
            Closed += (o, e) => { SystemEvents.UserPreferenceChanged -= OnSystemPreference; Flush(); };

            Select(pages[0]);
        }

        void OnSystemPreference(object sender, UserPreferenceChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(ApplyColors));
        }

        // Centered on the cursor's monitor at the size it would like, or as much of that as the monitor has.
        void Place()
        {
            Native.POINT c;
            if (!Native.GetCursorPos(out c)) return;
            IntPtr mon = MonitorFromPoint(c, NEAREST);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(mon, ref mi)) return;
            var wa = mi.rcWork;
            double sc = Native.DpiOfMonitor(mon) / 96.0;
            int room = (int)(16 * sc);
            int w = Math.Min((int)(WantWidth * sc), wa.Right - wa.Left - 2 * room);
            int ht = Math.Min((int)(WantHeight * sc), wa.Bottom - wa.Top - 2 * room);
            // In two steps: arriving on the monitor rescales the window, then it can be sized for it.
            MoveTo(h, IntPtr.Zero, wa.Left + room, wa.Top + room, 0, 0, MOVE_NOZORDER | MOVE_NOACTIVATE | MOVE_NOSIZE);
            MoveTo(h, IntPtr.Zero, wa.Left + (wa.Right - wa.Left - w) / 2, wa.Top + (wa.Bottom - wa.Top - ht) / 2, w, ht, MOVE_NOZORDER | MOVE_NOACTIVATE);
        }

        // Too narrow for the full list, navigation shrinks to its icons, like Windows Settings.
        void FitNav()
        {
            bool compact = ActualWidth < RoomyWidth;
            if (compact == (search.Visibility != Visibility.Visible)) return;
            navColumn.Width = new GridLength(compact ? 64 : 296);
            nav.Margin = compact ? new Thickness(8, 8, 8, 16) : new Thickness(16, 8, 16, 16);
            search.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            foreach (var p in pages) p.Nav.Content = compact ? null : p.Name;
        }

        // A maximized window hangs its frame off the screen; keep the content on it.
        void FitMaximized()
        {
            double m = 0;
            if (WindowState == WindowState.Maximized && h != IntPtr.Zero)
            {
                uint dpi = (uint)Native.DpiOfWindow(h);
                m = (GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi)) * 96.0 / dpi;
            }
            root.Margin = new Thickness(m);
        }

        static int BuildNumber()
        {
            try
            {
                int n;
                object v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
                return int.TryParse(v as string, out n) ? n : 0;
            }
            catch { return 0; }
        }

        // -------------------------------------------------------------- colours

        bool IsLight()
        {
            if (S.Theme == "light") return true;
            if (S.Theme == "dark") return false;
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                return !(v is int) || (int)v != 0;
            }
            catch { return true; }
        }

        void Paint(string key, string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            Resources[key] = b;
        }

        void ApplyColors()
        {
            bool light = IsLight();
            Paint("Text", light ? "#E4000000" : "#FFFFFFFF");
            Paint("Secondary", light ? "#9E000000" : "#C5FFFFFF");
            Paint("Card", light ? "#B3FFFFFF" : "#0DFFFFFF");
            Paint("CardHover", light ? "#80F9F9F9" : "#14FFFFFF");
            Paint("CardStroke", light ? "#0F000000" : "#1A000000");
            Paint("Control", light ? "#B3FFFFFF" : "#0FFFFFFF");
            Paint("ControlHover", light ? "#80F9F9F9" : "#15FFFFFF");
            Paint("Stroke", light ? "#29000000" : "#18FFFFFF");
            Paint("Subtle", light ? "#09000000" : "#0FFFFFFF");
            Paint("Strong", light ? "#72000000" : "#9AFFFFFF");
            Paint("Popup", light ? "#F9F9F9" : "#2C2C2C");
            Paint("Thumb", light ? "#FFFFFF" : "#454545");
            Paint("OnAccent", light ? "#FFFFFF" : "#000000");
            Resources["Accent"] = Palette.For(light).Accent;
            Background = mica ? Brushes.Transparent : new SolidColorBrush(light ? Color.FromRgb(0xF3, 0xF3, 0xF3) : Color.FromRgb(0x20, 0x20, 0x20));
            ApplyFrame();
        }

        void ApplyFrame()
        {
            if (h == IntPtr.Zero) return;
            int dark = IsLight() ? 0 : 1;
            DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
        }

        // -------------------------------------------------------------- saving

        void Save(string key, string value)
        {
            try { Ini.Write(S.SettingsPath, key, value); } catch (Exception ex) { Log.Write(ex); }
            S = Settings.Load();
        }

        public void Flush()
        {
            pendingTimer.Stop();
            if (pending.Count == 0) return;
            var all = pending.ToList();
            pending.Clear();
            foreach (var kv in all)
            {
                try { if (kv.Key == PreviewDelay.Key) PreviewDelay.Set(S.SettingsPath, int.Parse(kv.Value)); }
                catch (Exception ex) { Log.Write(ex); }
                Save(kv.Key, kv.Value);
            }
        }

        // The drawer picked up a change to its settings or items.
        public void HostReloaded()
        {
            S = Settings.Load();
            ApplyColors();
            if (current != null && current.Name == "Apps & groups" && search.Text.Length == 0 && AppsSignature() != appsSignature) Refresh();
        }

        public void Refresh()
        {
            if (quiet || current == null || search.Text.Length > 0) return;
            double y = scroller.VerticalOffset;
            Show(current);
            scroller.ScrollToVerticalOffset(y);
        }

        // -------------------------------------------------------------- navigation & search

        void Select(Page p)
        {
            p.Nav.IsChecked = true;
            if (current != p) Show(p);
        }

        void Show(Page p)
        {
            Flush();
            current = p;
            if (search.Text.Length > 0) { quiet = true; search.Text = ""; quiet = false; }
            pageTitle.Text = p.Name;
            var panel = new StackPanel { Margin = new Thickness(16, 0, 28, 28), MaxWidth = 1000, HorizontalAlignment = HorizontalAlignment.Stretch };
            p.Build(panel);
            scroller.Content = panel;
            scroller.ScrollToTop();
        }

        void ApplySearch()
        {
            if (quiet) return;
            Flush();
            string q = search.Text.Trim().ToLowerInvariant();
            if (q.Length == 0) { if (current != null) Show(current); return; }
            pageTitle.Text = "Results for “" + search.Text.Trim() + "”";
            var results = new StackPanel { Margin = new Thickness(16, 0, 28, 28), MaxWidth = 1000 };
            var seen = new HashSet<string>(); // some rows are on more than one page
            foreach (var p in pages)
            {
                var src = new StackPanel();
                p.Build(src);
                var hits = src.Children.OfType<FrameworkElement>().Where(c => c.Tag is string && ((string)c.Tag).Contains(q) && seen.Add((string)c.Tag)).ToList();
                if (hits.Count == 0) continue;
                results.Children.Add(Section(p.Name));
                foreach (var c in hits) { src.Children.Remove(c); results.Children.Add(c); }
            }
            if (results.Children.Count == 0) results.Children.Add(Label("No settings found.", 14, "Secondary"));
            scroller.Content = results;
            scroller.ScrollToTop();
        }

        // -------------------------------------------------------------- building blocks

        TextBlock Label(string text, double size, string brush)
        {
            var t = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return t;
        }

        FrameworkElement Section(string text)
        {
            var t = Label(text, 14, "Text");
            t.FontWeight = FontWeights.SemiBold;
            t.Margin = new Thickness(2, 20, 0, 8);
            return t;
        }

        Grid Row(string glyph, ImageSource image, string title, string description, FrameworkElement control)
        {
            var g = new Grid { MinHeight = 36 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement ic;
            if (image != null)
            {
                var img = new Image { Source = image, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                ic = img;
            }
            else
            {
                var t = Label(glyph ?? "", 20, "Text");
                t.FontFamily = new FontFamily(Icons);
                ic = t;
            }
            g.Children.Add(ic);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            text.Children.Add(Label(title, 14, "Text"));
            if (!string.IsNullOrEmpty(description))
            {
                var d = Label(description, 12, "Secondary");
                d.TextWrapping = TextWrapping.Wrap;
                text.Children.Add(d);
            }
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            if (control != null) { Grid.SetColumn(control, 2); g.Children.Add(control); }
            return g;
        }

        Border Card(string glyph, string title, string description, FrameworkElement control, ImageSource image = null)
        {
            var b = new Border
            {
                Child = Row(glyph, image, title, description, control),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 4),
                Tag = (title + " " + description).ToLowerInvariant(),
            };
            b.SetResourceReference(Border.BackgroundProperty, "Card");
            b.SetResourceReference(Border.BorderBrushProperty, "CardStroke");
            return b;
        }

        // A whole card you click, with an arrow to say it leads elsewhere.
        Button LinkCard(string glyph, string title, string description, Action run)
        {
            var arrow = Label("", 14, "Secondary");
            arrow.FontFamily = new FontFamily(Icons);
            arrow.Margin = new Thickness(0, 0, 4, 0);
            var b = new Button { Content = Row(glyph, null, title, description, arrow), Tag = (title + " " + description).ToLowerInvariant() };
            b.SetResourceReference(StyleProperty, "CardBtn");
            AutomationProperties.SetName(b, title);
            b.Click += (o, e) => run();
            return b;
        }

        Button Btn(string text, Action run)
        {
            var b = new Button { Content = text };
            b.SetResourceReference(StyleProperty, "Btn");
            AutomationProperties.SetName(b, text);
            b.Click += (o, e) => run();
            return b;
        }

        CheckBox Switch(string title, bool value, Action<bool> set)
        {
            var c = new CheckBox { IsChecked = value };
            c.SetResourceReference(StyleProperty, "Toggle");
            AutomationProperties.SetName(c, title);
            c.Checked += (o, e) => set(true);
            c.Unchecked += (o, e) => set(false);
            return c;
        }

        void Toggle(StackPanel to, string glyph, string title, string description, string key, bool value, Action after = null)
        {
            to.Children.Add(Card(glyph, title, description, Switch(title, value, v =>
            {
                Save(key, v ? "true" : "false");
                if (after != null) after();
            })));
        }

        void Number(StackPanel to, string glyph, string title, string description, string key, int value, int min, int max, int step, string unit)
        {
            var read = Label("", 14, "Secondary");
            read.Margin = new Thickness(0, 0, 12, 0);
            read.Width = 64;
            read.TextAlignment = TextAlignment.Right;
            Func<int, string> show = n => n + " " + unit;
            read.Text = show(value);
            var sl = new Slider { Minimum = min, Maximum = Math.Max(max, value), Value = value, TickFrequency = step, SmallChange = step, LargeChange = step };
            sl.SetResourceReference(StyleProperty, "Slide");
            AutomationProperties.SetName(sl, title);
            sl.ValueChanged += (o, e) =>
            {
                int n = (int)Math.Round(e.NewValue);
                read.Text = show(n);
                pending[key] = n.ToString();
                pendingTimer.Stop();
                pendingTimer.Start();
            };
            var box = new StackPanel { Orientation = Orientation.Horizontal };
            box.Children.Add(read);
            box.Children.Add(sl);
            to.Children.Add(Card(glyph, title, description, box));
        }

        void Choice(StackPanel to, string glyph, string title, string description, string key, string value, string[][] options, Action after = null)
        {
            var c = new ComboBox();
            c.SetResourceReference(StyleProperty, "Combo");
            AutomationProperties.SetName(c, title);
            foreach (var o in options)
            {
                var item = new ComboBoxItem { Content = o[1], Tag = o[0] };
                c.Items.Add(item);
                if (string.Equals(o[0], value, StringComparison.OrdinalIgnoreCase)) c.SelectedItem = item;
            }
            c.SelectionChanged += (s, e) =>
            {
                var item = c.SelectedItem as ComboBoxItem;
                if (item == null) return;
                Save(key, (string)item.Tag);
                if (after != null) after();
            };
            to.Children.Add(Card(glyph, title, description, c));
        }

        static void Open(string file, string args = null)
        {
            try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write(ex); }
        }

        // -------------------------------------------------------------- start at sign-in

        static string StartupLink()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "TaskbarDrawer.lnk");
        }

        void SetStartup(bool on)
        {
            try
            {
                if (on) ShellOps.CreateShortcut(StartupLink(), Assembly.GetExecutingAssembly().Location);
                else if (File.Exists(StartupLink())) File.Delete(StartupLink());
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        // -------------------------------------------------------------- pages

        void DefinePages()
        {
            pages.Add(new Page { Name = "General", Glyph = "", Build = BuildGeneral });
            pages.Add(new Page { Name = "Appearance", Glyph = "", Build = BuildAppearance });
            pages.Add(new Page { Name = "Behavior", Glyph = "", Build = BuildBehavior });
            pages.Add(new Page { Name = "Apps & groups", Glyph = "", Build = BuildApps });
            pages.Add(new Page { Name = "Notifications", Glyph = "", Build = BuildNotifications });
            pages.Add(new Page { Name = "Advanced", Glyph = "", Build = BuildAdvanced });
            pages.Add(new Page { Name = "About", Glyph = "", Build = BuildAbout });
        }

        // What most people want, in one place. Most of it is on its own page too.
        void BuildGeneral(StackPanel p)
        {
            if (Program.Basic) p.Children.Add(Card("\uE7BA", "Running in basic mode", "TaskbarDrawer kept stopping, most likely because Windows was updated, so previews, pings, jump lists and dragging from the taskbar are off. Restart tries everything again; a newer TaskbarDrawer may fix it", Btn("Restart", host.RestartApp)));
            AddAppRow(p);
            p.Children.Add(Card("", "Start at sign-in", "Run TaskbarDrawer when you sign in to Windows", Switch("Start at sign-in", File.Exists(StartupLink()), SetStartup)));
            p.Children.Add(Section("Look"));
            ThemeRow(p);
            IconSizeRow(p);
            NamesRow(p);
            WallpaperRow(p);
            p.Children.Add(Section("Opening and closing"));
            OpenDelayRow(p);
            CloseDelayRow(p);
            PreviewDelayRow(p);
            p.Children.Add(Section("Notifications"));
            PingsRow(p);
            p.Children.Add(Section("App"));
            p.Children.Add(Card("", "Pause the drawer", "It won’t open until you turn this off or restart the app", Switch("Pause the drawer", host.Paused, v => { quiet = true; host.Paused = v; quiet = false; })));
            p.Children.Add(Card("", "Restart", "Close and reopen TaskbarDrawer", Btn("Restart", host.RestartApp)));
            p.Children.Add(Card("", "Quit", "Close TaskbarDrawer and remove its icon", Btn("Quit", host.QuitApp)));
        }

        // Rows that are on more than one page.
        void ThemeRow(StackPanel p)
        {
            Choice(p, "", "Theme", "Colors for the drawer, its menus and this window", "Theme", S.Theme, new[]
            {
                new[] { "auto", "Use system setting" }, new[] { "light", "Light" }, new[] { "dark", "Dark" },
            }, ApplyColors);
        }

        void IconSizeRow(StackPanel p)
        {
            Number(p, "", "Icon size", "Chosen for your screen until you change it. 24 matches the taskbar's own icons", "IconSize", S.IconSizeAuto ? host.IconSizeNow : S.IconSize, 16, 64, 2, "px");
        }

        void WallpaperRow(StackPanel p)
        {
            Toggle(p, "\uE771", "Show wallpaper through the drawer", "See your live desktop background behind the icons, even with apps in the way. Color and style follow TranslucentTB, and it turns off while TranslucentTB is closed", "WallpaperBackground", S.WallpaperBackground);
        }

        void NamesRow(StackPanel p)
        {
            Toggle(p, "", "Show names", "Put each name under its icon instead of in a tooltip", "ShowLabels", S.ShowLabels);
        }

        void OpenDelayRow(StackPanel p)
        {
            Number(p, "", "Open delay", "How long to rest on the taskbar's apps before the drawer opens", "HoverDelayMs", S.HoverDelayMs, 0, 1500, 50, "ms");
        }

        void CloseDelayRow(StackPanel p)
        {
            Number(p, "", "Close delay", "How long after the cursor leaves before the drawer closes", "HideDelayMs", S.HideDelayMs, 0, 2000, 50, "ms");
        }

        void PreviewDelayRow(StackPanel p)
        {
            Number(p, "", "Window preview delay", "How long to rest on an app before Windows shows its preview. Longer gives you time to reach the drawer. It’s a Windows-wide setting, so tooltips and menus in other apps may wait longer too. Windows normally uses 400", PreviewDelay.Key, PreviewDelay.Current, 100, 3000, 100, "ms");
        }

        void PingsRow(StackPanel p)
        {
            Toggle(p, "", "Pings on drawer icons", "Red counts on apps with notifications. A group adds up its apps", "Badges", S.Badges);
        }

        void AddAppRow(StackPanel p)
        {
            p.Children.Add(Card("\uE710", "Add an app", "Pick from the apps on this PC", Btn("Add app", ShowAddApp)));
        }

        void BuildAppearance(StackPanel p)
        {
            ThemeRow(p);
            Choice(p, "", "Alignment", "Where the drawer's icons sit along the taskbar", "Alignment", S.Alignment, new[]
            {
                new[] { "auto", "Match the taskbar" }, new[] { "left", "Left" }, new[] { "center", "Center" }, new[] { "right", "Right" },
            });
            IconSizeRow(p);
            WallpaperRow(p);
            Number(p, "", "Space above the taskbar", "The gap between the taskbar and the drawer", "Gap", S.Gap, 0, 48, 1, "px");
            NamesRow(p);
        }

        void BuildBehavior(StackPanel p)
        {
            OpenDelayRow(p);
            Number(p, "\uE962", "Hover area", "How far past the taskbar's first and last app the cursor can be and still open the drawer", "AppsPadding", S.AppsPadding, 0, 200, 4, "px");
            CloseDelayRow(p);
            Number(p, "", "Animation", "How long the drawer takes to slide. 0 turns it off", "AnimationMs", S.AnimationMs, 0, 600, 10, "ms");
            Toggle(p, "", "Close after opening something", "Hide the drawer once you launch an app from it", "HideAfterLaunch", S.HideAfterLaunch);
            p.Children.Add(Section("Window previews"));
            PreviewDelayRow(p);
            p.Children.Add(Section("Dragging"));
            Toggle(p, "", "Drag from the taskbar", "Drag an app up from the taskbar to add it to the drawer", "DragFromTaskbar", S.DragFromTaskbar);
            Toggle(p, "", "Unpin apps moved to the drawer", "Off keeps the app on the taskbar too, in its own place", "UnpinOnMove", S.UnpinOnMove);
            Toggle(p, "", "Remove from the drawer once pinned", "When a drawer icon is dropped on the taskbar", "RemoveAfterPin", S.RemoveAfterPin);
        }

        string AppsSignature()
        {
            var items = ItemSource.Enumerate(S).Where(i => !i.IsAppGroup).Select(i => i.Path);
            return string.Join("|", items) + "#" + string.Join("|", S.HideGroups.OrderBy(x => x)) + "#" + string.Join("|", host.AllGroups());
        }

        void BuildApps(StackPanel p)
        {
            appsSignature = AppsSignature();
            int px = (int)Math.Round(20 * (h != IntPtr.Zero ? Native.DpiOfWindow(h) : 96) / 96.0);

            AddAppRow(p);
            p.Children.Add(LinkCard("", "Open drawer folder", "Add shortcuts here, or drag an app up from the taskbar", () => Open("explorer.exe", "\"" + S.ItemsFolder + "\"")));
            Toggle(p, "", "Show AppGroup groups", "New groups appear in the drawer on their own", "IncludeAppGroupGroups", S.IncludeAppGroupGroups, Refresh);

            var groups = host.AllGroups();
            // On means it's in the drawer, whichever way it got there.
            var inDrawer = ItemSource.Enumerate(S).Where(i => i.IsAppGroup).Select(i => i.Name).ToList();
            if (groups.Count > 0)
            {
                p.Children.Add(Section("Groups"));
                foreach (string g in groups)
                {
                    string name = g;
                    string lnk = Path.Combine(S.AppGroupFolder, name, name + ".lnk");
                    var card = Card(null, name, null, Switch(name, inDrawer.Contains(name, StringComparer.OrdinalIgnoreCase), v => host.SetGroupShown(name, v)), ShellIcon.Cached(lnk, px));
                    if (!S.IncludeAppGroupGroups) { card.IsEnabled = false; card.Opacity = 0.45; }
                    p.Children.Add(card);
                }
            }

            var apps = ItemSource.Enumerate(S).Where(i => !i.IsAppGroup).ToList();
            p.Children.Add(Section("Apps"));
            if (apps.Count == 0) p.Children.Add(Card("", "Nothing here yet", "Add an app above, or drag one up from the taskbar into the drawer", null));
            foreach (var a in apps)
            {
                var item = a;
                p.Children.Add(Card(null, a.Name, null, Btn("Remove", () => host.RemoveFromDrawer(item)), ShellIcon.Cached(a.Path, px)));
            }
        }

        // -------------------------------------------------------------- adding an app

        // Reached from Apps & groups, not from the navigation.
        void ShowAddApp()
        {
            Show(new Page { Name = "Add an app", Build = BuildAddApp });
        }

        // Where the person's apps are: the desktop, or the Start menu's shortcuts when the desktop has none.
        static string AppsFolder()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string everyone = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory); // shown on the desktop too
            foreach (string dir in new[] { desktop, everyone })
                try { if (Directory.EnumerateFiles(dir).Any(f => new[] { ".lnk", ".url", ".exe", ".appref-ms" }.Contains(Path.GetExtension(f).ToLowerInvariant()))) return dir; }
                catch (Exception) { }
            return Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        }

        void BrowseForApp()
        {
            var d = new OpenFileDialog
            {
                Title = "Add to the drawer", Filter = "Apps and shortcuts|*.exe;*.lnk;*.url;*.appref-ms;*.bat;*.cmd|All files|*.*",
                DereferenceLinks = false, Multiselect = true,
                InitialDirectory = AppsFolder(),
            };
            if (d.ShowDialog(this) != true) return;
            bool ok = true;
            foreach (string f in d.FileNames) ok &= host.AddFile(f);
            if (!ok) MessageBox.Show(this, "Some of those couldn’t be added.", "TaskbarDrawer");
        }

        void BuildAddApp(StackPanel p)
        {
            var page = current;
            var back = Btn("Back", () => Show(pages.First(x => x.Name == "Apps & groups")));
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.Margin = new Thickness(0, 0, 0, 12);
            p.Children.Add(back);
            p.Children.Add(Card("\uE8E5", "Something not listed here", "Pick a program, shortcut or any other file", Btn("Browse", BrowseForApp)));
            p.Children.Add(Section("Your apps"));
            var find = new TextBox { Margin = new Thickness(0, 0, 0, 8), Tag = "Search your apps" };
            find.SetResourceReference(StyleProperty, "Search");
            AutomationProperties.SetName(find, "Search your apps");
            p.Children.Add(find);
            var list = new StackPanel();
            var status = Label("Finding your apps…", 14, "Secondary");
            list.Children.Add(status);
            p.Children.Add(list);

            find.TextChanged += (o, e) =>
            {
                string q = find.Text.Trim().ToLowerInvariant();
                bool any = false;
                foreach (var c in list.Children.OfType<Border>())
                {
                    bool hit = ((string)c.Tag).Contains(q);
                    c.Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
                    any |= hit;
                }
                status.Text = "No apps found.";
                status.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            };

            int px = (int)Math.Round(20 * (h != IntPtr.Zero ? Native.DpiOfWindow(h) : 96) / 96.0);
            var settings = S;
            // Listing apps and drawing their icons takes a second or two, so it happens behind the page.
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    var apps = ShellOps.ListedApps();
                    var have = new HashSet<string>(ItemSource.Enumerate(settings).Select(i => ItemSource.KeyOf(i.Path)), StringComparer.OrdinalIgnoreCase);
                    var images = new Dictionary<string, Image>();
                    Dispatcher.Invoke(new Action(() =>
                    {
                        if (current != page) return;
                        status.Visibility = Visibility.Collapsed;
                        foreach (var app in apps)
                        {
                            Image img;
                            list.Children.Add(AppCard(app.Key, app.Value, have.Contains("app:" + app.Value), out img));
                            images[app.Value] = img;
                        }
                        if (find.Text.Length == 0) return;
                        string typed = find.Text; // typed while the list was loading
                        find.Text = "";
                        find.Text = typed;
                        find.CaretIndex = typed.Length;
                    }));
                    foreach (var app in apps)
                    {
                        if (current != page) return;
                        var icon = ShellIcon.Get(@"shell:AppsFolder\" + app.Value, px);
                        Image img;
                        if (icon != null && images.TryGetValue(app.Value, out img)) Dispatcher.BeginInvoke(new Action(() => img.Source = icon));
                    }
                }
                catch (Exception ex)
                {
                    Log.Write(ex);
                    Dispatcher.BeginInvoke(new Action(() => status.Text = "Couldn’t list your apps. Use Browse instead."));
                }
            });
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        Border AppCard(string name, string id, bool added, out Image image)
        {
            Button add = null;
            Action done = () =>
            {
                add.Content = "Added";
                add.IsEnabled = false;
                add.Opacity = 0.45;
                AutomationProperties.SetName(add, name + " is in the drawer");
            };
            add = Btn("Add", () =>
            {
                if (host.AddListedApp(name, id)) done();
                else MessageBox.Show(this, name + " couldn’t be added.", "TaskbarDrawer");
            });
            AutomationProperties.SetName(add, "Add " + name);
            if (added) done();
            var card = Card(null, name, null, add, AppIcon.Frame(32));
            card.Tag = name.ToLowerInvariant();
            image = ((Grid)card.Child).Children.OfType<Image>().First();
            image.Source = null;
            return card;
        }

        void BuildNotifications(StackPanel p)
        {
            PingsRow(p);
            Toggle(p, "", "Total on the Start button", "See there's something waiting with the drawer closed", "StartBadge", S.StartBadge);
        }

        void BuildAdvanced(StackPanel p)
        {
            Toggle(p, "", "Make room for window previews", "Part the drawer around a taskbar app's preview while it's showing", "PreviewSplit", S.PreviewSplit);
            Number(p, "", "Parting speed", "How long the icons take to move aside. 0 moves them at once", "PreviewSplitMs", S.PreviewSplitMs, 0, 500, 10, "ms");
            p.Children.Add(Section("Troubleshooting"));
            Toggle(p, "", "Write a trace log", "Records what the drawer decides. Grows while it's on", "Trace", Trace.On);
            p.Children.Add(LinkCard("", "Open the error log", "TaskbarDrawer.log", () => OpenText(Path.Combine(S.BaseDir, "TaskbarDrawer.log"))));
            p.Children.Add(LinkCard("", "Edit settings.ini", "Everything on these pages, as text", () => OpenText(S.SettingsPath)));
        }

        static void OpenText(string file)
        {
            try { if (!File.Exists(file)) File.WriteAllText(file, ""); } catch (Exception ex) { Log.Write(ex); }
            Open("notepad.exe", "\"" + file + "\"");
        }

        void BuildAbout(StackPanel p)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 20) };
            head.Children.Add(new Image { Source = AppIcon.Frame(256), Width = 64, Height = 64, Margin = new Thickness(0, 0, 16, 0) });
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = Label("TaskbarDrawer", 20, "Text");
            name.FontWeight = FontWeights.SemiBold;
            words.Children.Add(name);
            words.Children.Add(Label("A second row of apps and groups above the Windows taskbar", 14, "Secondary"));
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            words.Children.Add(Label("Version " + v.Major + "." + v.Minor + "." + v.Build, 12, "Secondary"));
            head.Children.Add(words);
            p.Children.Add(head);
            p.Children.Add(LinkCard("", "Open install folder", S.BaseDir, () => Open("explorer.exe", "\"" + S.BaseDir.TrimEnd('\\') + "\"")));
            p.Children.Add(LinkCard("\uE8A7", "Project page", "Source code, releases and issues", () => Open("https://github.com/shawnm07/TaskbarDrawer")));
            p.Children.Add(Section("Works with"));
            p.Children.Add(LinkCard("\uE8A7", "AppGroup", "By IanDiv. Groups of apps on the taskbar, which the drawer shows and opens", () => Open("https://github.com/iandiv/AppGroup")));
            p.Children.Add(LinkCard("\uE8A7", "AppGroup fork", "Adds notification badges, sharper icons and popup placement. The build this is tested with", () => Open("https://github.com/shawnm07/AppGroup/tree/notification-badges")));
            p.Children.Add(LinkCard("\uE8A7", "TranslucentTB", "By Charles Milette. The drawer follows its colors and style when it's installed", () => Open("https://github.com/TranslucentTB/TranslucentTB")));
        }
    }
}
