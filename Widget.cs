using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Path = System.IO.Path;

[assembly: AssemblyTitle("CodexTraffic")]
[assembly: AssemblyProduct("CodexTraffic")]
[assembly: AssemblyDescription("ChatGPT 和 Codex 桌面流量统计")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

internal sealed class Widget : IDisposable
{
    private const string Title = "Codex 和 ChatGPT 流量";
    private readonly string folder, preferences, startup;
    private readonly Window view;
    private readonly TrafficMeter meter;
    private readonly NetworkTrace trace;
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
    private readonly Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
    private readonly System.Drawing.Icon icon;
    private readonly double[] downSamples = new double[60], upSamples = new double[60];
    private readonly Brush green = MakeBrush("#56E5B4"), amber = MakeBrush("#FFBE67");
    private readonly EventWaitHandle reopen;
    private long previousDown, previousUp, previousTime;
    private double downSpeed, upSpeed;
    private int tickCount;
    private bool expanded, dragging, hiddenAtLogin;
    private bool christmas = true;
    private ResourceDictionary christmasTheme;
    private Point press;
    private Forms.ToolStripMenuItem pin, autostart, visibility;
    private readonly Grid compact, details;
    private readonly RadioButton today, yesterday, month;
    private readonly Polyline downChart, upChart;

    private static Brush MakeBrush(string color)
    {
        Brush brush = (Brush)new BrushConverter().ConvertFromString(color);
        brush.Freeze();
        return brush;
    }

    private T Element<T>(string name) where T : FrameworkElement
    {
        return (T)view.FindName(name);
    }

    private void Label(string name, string text)
    {
        var block = Element<TextBlock>(name);
        if (block.Text != text) block.Text = text;
    }

    public Widget(string dir, EventWaitHandle signal, string instance)
    {
        folder = dir;
        preferences = Path.Combine(folder, "widget.ini");
        startup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Codex 流量.lnk");
        reopen = signal;
        meter = new TrafficMeter(folder);
        trace = new NetworkTrace("CodexTraffic-7BDA1893-" + instance, meter.Count);
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Widget.xaml"))
            view = (Window)XamlReader.Load(stream);
        compact = Element<Grid>("Compact");
        details = Element<Grid>("Details");
        today = Element<RadioButton>("Today");
        yesterday = Element<RadioButton>("Yesterday");
        month = Element<RadioButton>("Month");
        downChart = Element<Polyline>("DownGraph");
        upChart = Element<Polyline>("UpGraph");
        icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        view.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        Element<Image>("Mark").Source = view.Icon;
        LoadPreferences();
        ApplySkin();
        AttachDrag(compact);
        AttachDrag(Element<Grid>("Handle"));
        Element<Border>("Minimize").MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
            e.Handled = true;
            ToggleDetails();
        };
        today.Checked += delegate { Refresh(); };
        yesterday.Checked += delegate { Refresh(); };
        month.Checked += delegate { Refresh(); };
        CreateMenu();
        compact.ToolTip = "单击查看 ChatGPT 和 Codex 明细，拖动调整位置，右键打开菜单";
        view.MouseRightButtonUp += delegate { menu.Show(Forms.Cursor.Position); };
        view.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.Key == Key.Escape && expanded) ToggleDetails();
        };
        view.Closing += delegate { Remember(); };
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
        timer.Tick += OnTick;
    }

    private void LoadPreferences()
    {
        Rect screen = SystemParameters.WorkArea;
        view.Left = screen.Right - view.Width - 14;
        view.Top = screen.Bottom - view.Height - 14;
        try
        {
            if (File.Exists(preferences))
            {
                var fields = File.ReadAllLines(preferences);
                double right = double.Parse(fields[0], CultureInfo.InvariantCulture);
                double bottom = double.Parse(fields[1], CultureInfo.InvariantCulture);
                if (Math.Abs(right) < 100000 && Math.Abs(bottom) < 100000)
                {
                    view.Left = right - view.Width;
                    view.Top = bottom - view.Height;
                }
                view.Topmost = bool.Parse(fields[2]);
                hiddenAtLogin = bool.Parse(fields[3]);
                // Earlier builds wrote just four lines. Preserve their placement and startup settings.
                if (fields.Length > 4) christmas = fields[4] != "classic";
            }
        }
        catch (Exception) { /* Use the default placement if the settings were reset. */ }
        Constrain();
    }

    private void Remember()
    {
        try
        {
            File.WriteAllLines(preferences, new[] {
                (view.Left + view.Width).ToString(CultureInfo.InvariantCulture),
                (view.Top + view.Height).ToString(CultureInfo.InvariantCulture),
                view.Topmost.ToString(), hiddenAtLogin.ToString(), christmas ? "christmas" : "classic"
            });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void DisplayChanged(object sender, EventArgs args)
    {
        view.Dispatcher.BeginInvoke((Action)Constrain);
    }

    private void Constrain()
    {
        Rect area = SystemParameters.WorkArea;
        var source = PresentationSource.FromVisual(view);
        if (source != null && source.CompositionTarget != null)
        {
            var transform = source.CompositionTarget.TransformToDevice;
            var anchor = transform.Transform(new Point(view.Left + view.Width / 2, view.Top + view.Height / 2));
            var screen = Forms.Screen.FromPoint(new System.Drawing.Point((int)anchor.X, (int)anchor.Y)).WorkingArea;
            area = new Rect(screen.X / transform.M11, screen.Y / transform.M22,
                            screen.Width / transform.M11, screen.Height / transform.M22);
        }
        view.Left = Math.Max(area.Left, Math.Min(area.Right - view.Width, view.Left));
        view.Top = Math.Max(area.Top, Math.Min(area.Bottom - view.Height, view.Top));
    }

    private void AttachDrag(Grid surface)
    {
        surface.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
            press = e.GetPosition(view);
            dragging = false;
            surface.CaptureMouse();
        };
        surface.MouseMove += delegate(object sender, MouseEventArgs e) {
            if (!surface.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed || dragging) return;
            if ((e.GetPosition(view) - press).Length < 4) return;
            dragging = true;
            surface.ReleaseMouseCapture();
            if (Mouse.LeftButton == MouseButtonState.Pressed) view.DragMove();
            Constrain();
            Remember();
        };
        surface.MouseLeftButtonUp += delegate {
            bool click = surface.IsMouseCaptured && !dragging;
            surface.ReleaseMouseCapture();
            if (click && surface == compact) ToggleDetails();
        };
    }

    private void ApplySkin()
    {
        if (christmas && christmasTheme == null)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Christmas.xaml"))
                christmasTheme = (ResourceDictionary)XamlReader.Load(stream);
        }
        // Classic colors live on the Window. The skin overrides only its visual subtree.
        Element<Grid>("Shell").Resources = christmas ? christmasTheme : new ResourceDictionary();
        Element<Image>("Mark").Visibility = christmas ? Visibility.Collapsed : Visibility.Visible;
        ResizeAtAnchor();
    }

    private void ResizeAtAnchor()
    {
        double right = view.Left + view.Width;
        double bottom = view.Top + view.Height;
        view.Width = expanded ? 332 : (christmas ? 264 : 204);
        view.Height = expanded ? (christmas ? 322 : 292) : (christmas ? 100 : 82);
        view.Left = right - view.Width;
        view.Top = bottom - view.Height;
        Constrain();
    }

    private void ToggleDetails()
    {
        expanded = !expanded;
        ResizeAtAnchor();
        compact.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded) today.IsChecked = true;
        Refresh();
    }

    private void ShowWidget()
    {
        hiddenAtLogin = false;
        view.Show();
        Constrain();
        Remember();
        Refresh();
    }

    private void ChangeVisibility()
    {
        if (!view.IsVisible) { ShowWidget(); return; }
        if (expanded) ToggleDetails();
        hiddenAtLogin = true;
        Remember();
        view.Hide();
    }

    private void ToggleStartup()
    {
        try
        {
            if (File.Exists(startup)) File.Delete(startup);
            else
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic link = shell.CreateShortcut(startup);
                link.TargetPath = Assembly.GetExecutingAssembly().Location;
                link.Arguments = "--login";
                link.WorkingDirectory = folder;
                link.Description = Title;
                link.Save();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("登录启动设置失败\n" + ex.Message, Title);
        }
    }

    private void CreateMenu()
    {
        menu.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
        var open = menu.Items.Add("查看流量明细");
        open.Click += delegate { ShowWidget(); if (!expanded) ToggleDetails(); };
        visibility = new Forms.ToolStripMenuItem();
        visibility.Click += delegate { ChangeVisibility(); };
        menu.Items.Add(visibility);
        menu.Items.Add(new Forms.ToolStripSeparator());
        pin = new Forms.ToolStripMenuItem("总在最前");
        pin.Click += delegate { view.Topmost = !view.Topmost; Remember(); };
        menu.Items.Add(pin);
        var skin = new Forms.ToolStripMenuItem("圣诞树皮肤") { Checked = christmas, CheckOnClick = true };
        skin.Click += delegate {
            christmas = skin.Checked;
            ApplySkin();
            Remember();
        };
        menu.Items.Add(skin);
        autostart = new Forms.ToolStripMenuItem("登录时启动");
        autostart.Click += delegate { ToggleStartup(); };
        menu.Items.Add(autostart);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出统计").Click += delegate { Application.Current.Shutdown(); };
        menu.Opening += delegate {
            pin.Checked = view.Topmost;
            autostart.Checked = File.Exists(startup);
            visibility.Text = view.IsVisible ? "隐藏浮窗，继续统计" : "显示浮窗";
        };
        tray.Icon = icon;
        tray.Text = Title;
        tray.ContextMenuStrip = menu;
        tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e) {
            if (e.Button != Forms.MouseButtons.Left) return;
            if (!view.IsVisible) ShowWidget();
            else ToggleDetails();
        };
        tray.Visible = true;
    }

    private static string DisplayBytes(double amount, bool speed)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { unit++; amount /= 1024; }
        string format = unit == 0 || amount >= 100 ? "0" : (speed || amount >= 10 ? "0.#" : "0.##");
        return amount.ToString(format, CultureInfo.InvariantCulture) + " " + units[unit] + (speed ? "/s" : "");
    }

    private static string Size(long value) { return DisplayBytes(value, false); }

    private void Refresh()
    {
        DateTime now = DateTime.Now;
        Totals current = meter.Read(now, false);
        string issue = trace.Error ?? meter.SaveError;
        string caption = issue == null ? "AI 今日流量" : "统计异常";
        string tooltip = issue ?? ("今日 " + Size(current.Sum) + "\nChatGPT " + Size(current.ChatDown + current.ChatUp)
                            + "  /  Codex " + Size(current.CodeDown + current.CodeUp));
        if (tray.Text != tooltip) tray.Text = tooltip;
        if (!view.IsVisible) return;
        if (!expanded)
        {
            Label("SmallLabel", caption);
            Label("SmallTotal", Size(current.Sum));
            Label("DownRate", DisplayBytes(downSpeed, true));
            Label("UpRate", DisplayBytes(upSpeed, true));
            Element<Ellipse>("Dot").Fill = issue == null ? green : amber;
            return;
        }
        bool isToday = today.IsChecked == true;
        bool isMonth = month.IsChecked == true;
        Totals selected = isToday ? current : meter.Read(isMonth ? now : now.AddDays(-1), isMonth);
        Label("Total", Size(selected.Sum));
        Label("Period", isToday ? "今日合计" : isMonth ? "本月合计" : "昨日合计");
        Label("TotalDown", "↓ " + Size(selected.Down));
        Label("TotalUp", "↑ " + Size(selected.Up));
        Label("ChatDown", Size(selected.ChatDown));
        Label("ChatUp", Size(selected.ChatUp));
        Label("CodeDown", Size(selected.CodeDown));
        Label("CodeUp", Size(selected.CodeUp));
        Label("Status", issue ?? (meter.HasProxy ? "统计中 · 含本机代理" : "统计中 · 直连流量"));
        Element<Ellipse>("StatusDot").Fill = issue == null ? green : amber;
        bool chart = isToday && issue == null;
        Element<TextBlock>("ChartNote").Visibility = chart ? Visibility.Visible : Visibility.Collapsed;
        downChart.Visibility = upChart.Visibility = chart ? Visibility.Visible : Visibility.Collapsed;
        if (chart) DrawGraph();
    }

    private void DrawGraph()
    {
        double scale = 1024;
        for (int i = 0; i < 60; i++) scale = Math.Max(scale, Math.Max(upSamples[i], downSamples[i]));
        var up = new PointCollection(60);
        var down = new PointCollection(60);
        for (int i = 0; i < 60; i++)
        {
            double x = 1 + i * 100.0 / 59;
            down.Add(new Point(x, 27 - 25 * downSamples[i] / scale));
            up.Add(new Point(x, 27 - 25 * upSamples[i] / scale));
        }
        downChart.Points = down;
        upChart.Points = up;
    }

    private void OnTick(object sender, EventArgs args)
    {
        if (reopen.WaitOne(0))
        {
            ShowWidget();
            if (!expanded) ToggleDetails();
            view.Activate();
        }
        long down, up;
        meter.Session(out down, out up);
        long now = clock.ElapsedMilliseconds;
        double elapsed = Math.Max(0.1, (now - previousTime) / 1000.0);
        downSpeed = (down - previousDown) / elapsed;
        upSpeed = (up - previousUp) / elapsed;
        previousTime = now;
        previousDown = down;
        previousUp = up;
        Array.Copy(downSamples, 1, downSamples, 0, 59);
        Array.Copy(upSamples, 1, upSamples, 0, 59);
        downSamples[59] = downSpeed;
        upSamples[59] = upSpeed;
        if (++tickCount % 10 == 0) { meter.Save(); meter.ReadProxy(); }
        Refresh();
    }

    public void Start(bool login)
    {
        trace.Start();
        timer.Start();
        if (!login || !hiddenAtLogin) ShowWidget();
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        timer.Stop();
        trace.Dispose();
        meter.Save();
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
        icon.Dispose();
    }

    private static bool CanStartTrace()
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            var user = new WindowsPrincipal(identity);
            return user.IsInRole(WindowsBuiltInRole.Administrator) ||
                   user.IsInRole(new SecurityIdentifier("S-1-5-32-559"));
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        string instance = Process.GetCurrentProcess().SessionId.ToString(CultureInfo.InvariantCulture);
        bool first;
        bool login = Array.IndexOf(args, "--login") >= 0;
        using (var mutex = new Mutex(true, @"Local\CodexTraffic_7BDA1893", out first))
        using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexTraffic_7BDA1893_Show"))
        {
            if (!first) { if (!login) signal.Set(); return; }
            if (!CanStartTrace())
            {
                // Release the instance lock before the elevated process starts.
                mutex.ReleaseMutex();
                mutex.Close();
                try
                {
                    Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                        login ? "--login" : "") { Verb = "runas", UseShellExecute = true });
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    if (ex.NativeErrorCode != 1223)
                        MessageBox.Show("无法启动网络统计\n" + ex.Message, Title);
                }
                return;
            }
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTraffic");
                Directory.CreateDirectory(dir);
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var window = new Widget(dir, signal, instance))
                {
                    app.SessionEnding += delegate { window.meter.Save(); };
                    window.view.Closed += delegate {
                        if (!app.Dispatcher.HasShutdownStarted) app.Dispatcher.BeginInvoke((Action)app.Shutdown);
                    };
                    window.Start(login);
                    app.Run();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法启动流量统计\n" + ex.GetBaseException().Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
