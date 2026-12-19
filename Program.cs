using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Screen = System.Windows.Forms.Screen;
using Path = System.Windows.Shapes.Path;

namespace NemuNemu;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // --now: 設定を出さずにすぐ眠くなる
        // --log <dir>: 動作確認用に、状態の記録とまぶただけの画像を残す（PCは眠らせない）
        int i = Array.IndexOf(args, "--log");
        // --minutes <n> / --fast <倍率>: --now と一緒に使う、動作確認用
        double Num(string name, double fallback)
        {
            int k = Array.IndexOf(args, name);
            return k >= 0 && k + 1 < args.Length && double.TryParse(args[k + 1], out var v) ? v : fallback;
        }
        string? log = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        Window first = args.Contains("--now") ? new Eyelids(log, Num("--minutes", 1), Num("--fast", 1), args.Contains("--steamvr")) : new SettingsWindow(log);
        new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(first);
    }
}

/// <summary>画面にかぶさるまぶた。クリックもキーも素通りする。</summary>
sealed class Eyelids : Window
{
    static readonly string[] WakeLines =
        ["はっ", "ねてないよ", "…ねてない", "おきてるってば", "…ん", "あと5ふん…", "……"];

    const double WakeThreshold = 0.5; // これより閉じているときに触られたら起きる
    const double GoodNightSeconds = 7;
    const double LeftAloneSeconds = 60; // 寝たまま放っておかれたら、そのまま本当に寝る
    // 触り続けたときの内訳（実測・計算）。延ばすのは起きている時間だけ
    const double DroopTotal = 28, AwakeTotal = 24;

    readonly LidSurface _lids = new();
    readonly List<(Window Window, LidSurface Lids)> _secondary = [];
    readonly TextBlock _text = new() { Foreground = Brushes.White, FontSize = 40, FontFamily = new("Yu Gothic UI") };
    readonly Border _bubble;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly string? _logDir;
    readonly double _stretch, _fast;
    readonly bool _useSteamVr;
    SteamVrEyelids? _steamVr;

    double _phaseStart, _openedFrom, _bubbleUntil, _lastFrame, _lastLog = -1;
    double _closed;       // 0 = 開いている, 1 = 閉じている
    int _wakes;
    bool _goodNight;
    uint _lastInput = LastInput();

    /// <summary>途中でやめず、最後まで寝たか。</summary>
    public bool FellAsleep { get; private set; }

    public Eyelids(string? logDir, double minutes = 1, double fast = 1, bool useSteamVr = false)
    {
        _stretch = minutes <= 1 ? 1 : (minutes * 60 - DroopTotal) / AwakeTotal;
        _fast = fast;
        _logDir = logDir;
        _useSteamVr = useSteamVr;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Left = Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        var root = new Grid { IsHitTestVisible = false };
        root.Children.Add(_lids);
        _bubble = new Border
        {
            Child = _text,
            Background = new SolidColorBrush(Color.FromArgb(225, 14, 11, 18)),
            CornerRadius = new(24),
            Padding = new(32, 14, 32, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Hidden,
        };
        root.Children.Add(_bubble);
        Content = root;
        EventHandler tick = (_, _) => Tick();
        CompositionTarget.Rendering += tick;
        Loaded += (_, _) =>
        {
            ShowSecondaryLids();
            if (!_useSteamVr) return;
            _steamVr = SteamVrEyelids.TryCreate(Log, out bool busy);
            if (busy) Close();
        };
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= tick;
            _steamVr?.Dispose();
            foreach (var display in _secondary) display.Window.Close();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        MakeClickThrough(h);
        // Ctrl+Alt+Q でいつでも終了
        if (!RegisterHotKey(h, 1, 0x1 | 0x2, 0x51)) Log("hotkey unavailable");
        HwndSource.FromHwnd(h)!.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
        {
            if (msg == 0x0312) { handled = true; Log("hotkey exit"); Close(); }
            return IntPtr.Zero;
        });
    }

    void Tick()
    {
        double now = _clock.Elapsed.TotalSeconds * _fast;
        if (now - _lastFrame < _fast / 40.0) return;
        _lastFrame = now;

        uint input = LastInput();
        bool touched = input != _lastInput;
        _lastInput = input;
        if (_steamVr != null)
        {
            if (!_steamVr.Poll(out bool vrTouched))
            {
                Log("SteamVR exit");
                Close();
                return;
            }
            touched |= vrTouched;
        }
        double t = now - _phaseStart;

        if (_goodNight)
        {
            _closed = _openedFrom + (1 - _openedFrom) * Smooth(t / 2.5);
            if (t > 3.5) Say("おやすみ", now + 1);
            if (t > GoodNightSeconds) { Log("exit"); FellAsleep = true; Close(); return; }
        }
        else
        {
            // 起こされるほど、開きが悪くなり、次に寝るのも早くなる
            double tired = (double)_wakes / WakeLines.Length;
            double rest = 0.4 * tired;
            // 長くねばるときは、最初は油断させて、最後は十数秒おきに落ちる
            double awake = _stretch == 1 ? 5 - 4 * tired : _stretch * (5.5 - 5 * tired);
            double droop = 9 - 5.5 * tired;
            if (t < 0.18 && _wakes > 0)
                _closed = _openedFrom + (rest - _openedFrom) * Smooth(t / 0.18);
            else
            {
                double p = Math.Clamp((t - awake) / droop, 0, 1);
                double nod = _steamVr == null ? 0.05 * Math.Sin(t * 2.6) * Math.Sin(p * Math.PI) : 0;
                _closed = Math.Clamp(rest + (1 - rest) * Math.Pow(p, 1.4) + nod, 0, 1);
                if (p >= 1) Say("すぴー…", now + 0.2);
                if (touched && _closed > WakeThreshold) Wake(now);
                else if (t > awake + droop + LeftAloneSeconds) GoodNight(now);
            }
        }

        if (now > _bubbleUntil) _bubble.Visibility = Visibility.Hidden;
        var opening = LidOpening.Create(_closed, _steamVr != null);
        Draw(opening);
        if (_steamVr != null && !_steamVr.Present(opening, Height, _bubble.Visibility == Visibility.Visible ? _text.Text : null))
        {
            Log("SteamVR overlay lost");
            Close();
            return;
        }
        if (now - _lastLog > 0.5) { _lastLog = now; Log($"t={now:F1} closed={_closed:F2} wakes={_wakes}"); }
    }

    void Wake(double now)
    {
        if (_wakes == WakeLines.Length)
        {
            Say("もうむり…", now + 2.5);
            GoodNight(now);
        }
        else
        {
            Say(WakeLines[_wakes++], now + 1.3);
            _openedFrom = _closed;
            _phaseStart = now;
        }
        Log($"WAKE {_wakes} {_text.Text} t={now:F0}");
        if (_steamVr == null) Snap($"wake{_wakes}{(_goodNight ? "-end" : "")}");
    }

    void GoodNight(double now)
    {
        _goodNight = true;
        _openedFrom = _closed;
        _phaseStart = now;
        Log($"GOODNIGHT t={now:F0}");
    }

    void Say(string line, double until)
    {
        _text.Text = line;
        _bubbleUntil = until;
        _bubble.Visibility = Visibility.Visible;
    }

    void ShowSecondaryLids()
    {
        foreach (var screen in Screen.AllScreens)
        {
            if (screen.Primary) continue;
            var lids = new LidSurface();
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                Content = lids,
            };
            var bounds = screen.Bounds;
            var handle = new WindowInteropHelper(window).EnsureHandle();
            MakeClickThrough(handle);
            // Screen.Bounds と SetWindowPos は同じ画面座標系を使う。
            const uint NoZOrder = 0x0004, NoActivate = 0x0010;
            if (!SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, NoZOrder | NoActivate))
            {
                Log($"could not position secondary overlay: {screen.DeviceName}");
                window.Close();
                continue;
            }

            _secondary.Add((window, lids));
            window.Show();
        }
    }

    static void MakeClickThrough(IntPtr handle)
    {
        // TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE
        SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x20 | 0x80 | 0x80000 | 0x8000000);
    }

    void Draw(LidOpening opening)
    {
        _lids.Draw(opening);
        foreach (var display in _secondary) display.Lids.Draw(opening);
    }

    static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }

    void Log(string line)
    {
        if (_logDir != null) File.AppendAllText(System.IO.Path.Combine(_logDir, "log.txt"), line + "\n");
    }

    void Snap(string name)
    {
        if (_logDir == null) return;
        UpdateLayout();
        var bmp = new RenderTargetBitmap((int)Width, (int)Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render((Visual)Content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(System.IO.Path.Combine(_logDir, name + ".png"));
        png.Save(f);
    }

    // 「最後に触った時刻」だけを見る。何を打ったかは取らない。
    static uint LastInput()
    {
        var i = new LASTINPUTINFO { cbSize = 8 };
        GetLastInputInfo(ref i);
        return i.dwTime;
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
}

readonly record struct LidOpening(double Closed, double Open, double Scale, double Soft)
{
    public double VerticalGap => Open * Scale;

    public static LidOpening Create(double closed, bool vr)
    {
        double vertical = vr ? closed + 0.2 * closed * (1 - closed) : closed;
        double t = Math.Clamp(closed / 0.8, 0, 1);
        double scale = vr ? 1 - 0.72 * t * t * (3 - 2 * t) : 1;
        return new(closed, (1 - vertical) * 1.5, scale, 9 * Math.Min(1, vertical * 8) * scale);
    }
}

sealed class LidSurface : Grid
{
    readonly Path[] _top = new Path[3], _bottom = new Path[3];

    public LidSurface()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        // 少しずつずらして重ね、ふちをやわらかく見せる
        for (int n = 0; n < 3; n++)
        {
            var brush = new SolidColorBrush(Color.FromArgb((byte)(n == 2 ? 255 : 90), 14, 11, 18));
            brush.Freeze();
            Children.Add(_top[n] = new Path { Fill = brush });
            Children.Add(_bottom[n] = new Path { Fill = brush });
        }
    }

    public void Draw(LidOpening opening)
    {
        double w = ActualWidth, h = ActualHeight, meet = h * 0.6, open = opening.VerticalGap;
        for (int n = 0; n < 3; n++)
        {
            // 開ききったときは、ふちも画面の外に出す
            // 閉じきったときは、境界のアンチエイリアスで下の画面が透けないようにする。
            double soft = (2 - n) * opening.Soft + (opening.Closed == 1 ? 1 : 0);
            _top[n].Data = Lid(w, -2, meet - open * meet + soft, meet - Math.Max(0, open - 0.5) * meet + soft);
            double low = h - meet;
            _bottom[n].Data = Lid(w, h + 2, meet + open * low - soft, meet + Math.Max(0, open - 0.5) * low - soft);
        }
    }

    static Geometry Lid(double w, double outer, double center, double corner)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new(0, outer), true, true);
            c.LineTo(new(0, corner), false, false);
            c.QuadraticBezierTo(new(w / 2, 2 * center - corner), new(w, corner), false, false);
            c.LineTo(new(w, outer), false, false);
        }
        g.Freeze();
        return g;
    }
}
