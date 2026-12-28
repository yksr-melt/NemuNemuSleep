using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NemuNemu;

sealed record Settings(string Time = "23:30", bool Sleep = false, int Minutes = 10, bool SteamVr = false)
{
    static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
        catch { /* 書けない場所に置かれていても、今回の設定では動く */ }
    }
}

/// <summary>待っている間は最小化していて、閉じれば終わる。</summary>
sealed class SettingsWindow : Window
{
    readonly TextBox _time = new() { Width = 90, FontSize = 22, TextAlignment = TextAlignment.Center };
    readonly ComboBox _minutes = new() { Width = 90, FontSize = 18, ItemsSource = new[] { 1, 5, 10, 30 }, HorizontalContentAlignment = HorizontalAlignment.Center };
    readonly CheckBox _sleep = new() { Content = "最後に、PCも本当にスリープする", Margin = new(0, 16, 0, 0) };
    readonly CheckBox _steamVr = new() { Content = "VRでもまぶたを表示する", Margin = new(0, 8, 0, 0) };
    readonly TextBlock _status = new() { Margin = new(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly string? _logDir;
    DateTime? _next;
    bool _playing;

    public SettingsWindow(string? logDir)
    {
        _logDir = logDir;
        var s = Settings.Load();
        _time.Text = s.Time;
        _sleep.IsChecked = s.Sleep;
        _steamVr.IsChecked = s.SteamVr;
        _minutes.SelectedItem = s.Minutes;
        if (_minutes.SelectedItem == null) _minutes.SelectedItem = 10;
        AutomationProperties.SetAutomationId(_minutes, "minutes");
        AutomationProperties.SetAutomationId(_time, "time");
        AutomationProperties.SetAutomationId(_sleep, "sleep");

        Title = "NemuNemuSleep";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new("Yu Gothic UI");
        FontSize = 15;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_time);
        row.Children.Add(new TextBlock { Text = "に眠くなって", Margin = new(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 10, 0, 0) };
        row2.Children.Add(_minutes);
        row2.Children.Add(new TextBlock { Text = "分ねばる", Margin = new(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var wait = new Button { Content = "この時間まで待つ", Padding = new(14, 6, 14, 6), IsDefault = true };
        var now = new Button { Content = "もう眠い", Padding = new(14, 6, 14, 6), Margin = new(10, 0, 0, 0) };
        AutomationProperties.SetAutomationId(wait, "wait");
        AutomationProperties.SetAutomationId(now, "now");
        wait.Click += (_, _) => Wait();
        now.Click += (_, _) => { if (Read() != null) Play(1); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 18, 0, 0) };
        buttons.Children.Add(wait);
        buttons.Children.Add(now);

        _status.Text = "途中で起こすのをあきらめるときは Ctrl+Alt+Q";
        var root = new StackPanel { Margin = new(24) };
        root.Children.Add(row);
        root.Children.Add(row2);
        root.Children.Add(_sleep);
        root.Children.Add(_steamVr);
        root.Children.Add(buttons);
        root.Children.Add(_status);
        Content = root;

        _timer.Tick += (_, _) => Check();
        _timer.Start();
    }

    /// <summary>入力を読んで保存する。時刻がおかしければ null。</summary>
    TimeOnly? Read()
    {
        if (!TimeOnly.TryParseExact(_time.Text.Trim(), ["H:mm", "HH:mm"], out var t))
        {
            _status.Text = "時刻は 23:30 のように入れてください";
            return null;
        }
        new Settings(t.ToString("HH:mm"), _sleep.IsChecked == true, (int)_minutes.SelectedItem, _steamVr.IsChecked == true).Save();
        return t;
    }

    void Wait()
    {
        if (Read() is not { } t) return;
        Schedule(t);
        WindowState = WindowState.Minimized;
    }

    void Schedule(TimeOnly t)
    {
        var next = DateTime.Today + t.ToTimeSpan();
        if (next <= DateTime.Now) next = next.AddDays(1);
        _next = next;
        Title = $"{t:HH:mm}に眠くなる";
        _status.Text = $"{next:M月d日 HH:mm} に眠くなります。このウィンドウを閉じると取り消し";
    }

    void Check()
    {
        if (_next is not { } next || _playing || DateTime.Now < next) return;
        // PCがスリープしていて過ぎた分は、朝に眠くならないよう見送る
        bool late = DateTime.Now - next > TimeSpan.FromMinutes(30);
        Schedule(TimeOnly.FromDateTime(next));
        if (!late) Play((int)_minutes.SelectedItem);
    }

    void Play(int minutes)
    {
        if (_playing) return;
        _playing = true;
        WindowState = WindowState.Minimized;
        bool sleep = _sleep.IsChecked == true;
        var lids = new Eyelids(_logDir, minutes, useSteamVr: _steamVr.IsChecked == true);
        lids.Closed += (_, _) =>
        {
            _playing = false;
            if (_next == null) WindowState = WindowState.Normal;
            if (sleep && lids.FellAsleep) Suspend();
        };
        lids.Show();
    }

    void Suspend()
    {
        // 動作確認中は、本当には眠らせない
        if (_logDir != null) File.AppendAllText(Path.Combine(_logDir, "log.txt"), "SUSPEND\n");
        else SetSuspendState(false, false, false);
    }

    [DllImport("powrprof.dll")]
    static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);
}
