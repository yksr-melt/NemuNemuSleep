using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Valve.VR;

namespace NemuNemu;

sealed class SteamVrEyelids : IDisposable
{
    const int Width = 2560, Height = 1920;
    const int CaptionWidth = 768, CaptionHeight = 192;
    readonly ulong _caption;
    readonly SteamVrTexture _captionTexture;
    readonly RenderTargetBitmap _captionFrame = new(CaptionWidth, CaptionHeight, 96, 96, PixelFormats.Pbgra32);
    readonly byte[] _captionPixels = new byte[CaptionWidth * CaptionHeight * 4];
    const uint Headset = OpenVR.k_unTrackedDeviceIndex_Hmd;
    readonly CVRSystem _system;
    readonly CVROverlay _overlay;
    readonly ulong _handle;
    readonly SteamVrTexture _texture;
    readonly Action<string> _log;
    readonly byte[] _pixels = new byte[Width * Height * 4];
    const ulong TriggerButton = 1UL << (int)EVRButtonId.k_EButton_SteamVR_Trigger;
    bool _dashboardWasOpen, _visible, _captionVisible, _leftTriggerDown, _rightTriggerDown;
    double _lastClosed;
    string? _lastLine;

    static SteamVrEyelids()
    {
        NativeLibrary.SetDllImportResolver(typeof(OpenVR).Assembly, ResolveOpenVr);
    }

    SteamVrEyelids(CVRSystem system, CVROverlay overlay, ulong handle, ulong caption, Action<string> log)
    {
        _system = system;
        _overlay = overlay;
        _handle = handle;
        _caption = caption;
        _log = log;
        _dashboardWasOpen = overlay.IsDashboardVisible();
        _texture = new SteamVrTexture(system, Width, Height);
        try { _captionTexture = new SteamVrTexture(system, CaptionWidth, CaptionHeight); }
        catch
        {
            _texture.Dispose();
            throw;
        }
    }

    public static SteamVrEyelids? TryCreate(Action<string> log, out bool busy)
    {
        busy = false;
        var servers = Process.GetProcessesByName("vrserver");
        foreach (var server in servers) server.Dispose();
        if (servers.Length == 0)
        {
            log("SteamVR unavailable: vrserver is not running");
            return null;
        }

        bool initialized = false;
        bool ready = false;
        try
        {
            if (!OpenVR.IsHmdPresent())
            {
                log("SteamVR unavailable: no headset detected");
                return null;
            }
            var error = EVRInitError.None;
            var system = OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
            initialized = error == EVRInitError.None;
            if (!initialized || system == null)
                throw new InvalidOperationException($"OpenVR initialization: {error}");

            var overlay = OpenVR.Overlay ?? throw new InvalidOperationException("OpenVR overlay interface unavailable");
            ulong handle = 0, caption = 0;
            var resultCode = overlay.CreateOverlay("NemuNemuSleep.eyelids", "NemuNemuSleep", ref handle);
            if (resultCode == EVROverlayError.KeyInUse)
            {
                busy = true;
                log("SteamVR overlay already active, cancelling duplicate playback");
                return null;
            }
            Check(resultCode);
            try
            {
                var transform = new HmdMatrix34_t { m0 = 1, m5 = 1, m10 = 1, m11 = -0.55f };
                Check(overlay.SetOverlayTransformTrackedDeviceRelative(handle, Headset, ref transform));
                Check(overlay.SetOverlayWidthInMeters(handle, 2.4f));
                Check(overlay.SetOverlayFlag(handle, VROverlayFlags.IsPremultiplied, true));
                Check(overlay.SetOverlaySortOrder(handle, 100));
                Check(overlay.CreateOverlay("NemuNemuSleep.caption", "NemuNemuSleep Caption", ref caption));
                // まぶたと同じ平面に重ならないよう、セリフを 1 cm 手前に置く。
                transform.m11 = -0.54f;
                Check(overlay.SetOverlayTransformTrackedDeviceRelative(caption, Headset, ref transform));
                Check(overlay.SetOverlayWidthInMeters(caption, 0.27f * 0.54f / 0.55f));
                Check(overlay.SetOverlayFlag(caption, VROverlayFlags.IsPremultiplied, true));
                Check(overlay.SetOverlaySortOrder(caption, 101));
                var result = new SteamVrEyelids(system, overlay, handle, caption, log);
                ready = true;
                log("SteamVR overlay ready");
                return result;
            }
            finally
            {
                if (!ready && caption != 0) overlay.DestroyOverlay(caption);
                if (!ready) overlay.DestroyOverlay(handle);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
            or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or SharpGen.Runtime.SharpGenException)
        {
            log($"SteamVR unavailable: {e.Message}");
            return null;
        }
        finally
        {
            if (initialized && !ready) OpenVR.Shutdown();
        }
    }

    public bool Poll(out bool touched)
    {
        touched = false;
        var vrEvent = new VREvent_t();
        while (_system.PollNextEvent(ref vrEvent, (uint)Marshal.SizeOf<VREvent_t>()))
        {
            if (vrEvent.eventType == (uint)EVREventType.VREvent_Quit)
            {
                _system.AcknowledgeQuit_Exiting();
                return false;
            }
        }

        bool dashboardOpen = _overlay.IsDashboardVisible();
        bool cancelled = dashboardOpen && !_dashboardWasOpen;
        _dashboardWasOpen = dashboardOpen;
        if (cancelled) return false;
        if (dashboardOpen) return true;

        bool left = TriggerDown(ETrackedControllerRole.LeftHand);
        bool right = TriggerDown(ETrackedControllerRole.RightHand);
        touched = TriggerPressed(_leftTriggerDown, _rightTriggerDown, left, right);
        _leftTriggerDown = left;
        _rightTriggerDown = right;
        return true;
    }

    static bool TriggerPressed(bool previousLeft, bool previousRight, bool left, bool right)
        => (left && !previousLeft) || (right && !previousRight);

    bool TriggerDown(ETrackedControllerRole role)
    {
        uint index = _system.GetTrackedDeviceIndexForControllerRole(role);
        if (index == OpenVR.k_unTrackedDeviceIndexInvalid) return false;
        var state = new VRControllerState_t();
        return _system.GetControllerState(index, ref state, (uint)Marshal.SizeOf<VRControllerState_t>())
            && (state.ulButtonPressed & TriggerButton) != 0;
    }


    // WPF と同じ放物線の交点を行ごとに求め、GPU に渡す BGRA バッファへ直接描く。
    static void DrawLids(byte[] pixels, LidOpening opening, double height)
    {
        const double meet = 0.55;
        double soft = opening.Soft / height;
        double scale = opening.Scale;
        var colors = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        const uint opaque = 0xff0e0b12, middle = 0x9408060a, faint = 0x5a050406;
        for (int y = 0; y < Height; y++)
        {
            double position = (y + 0.5) / Height;
            double distance = Math.Abs(position - meet);
            double extent = position < meet ? meet : 1 - meet;
            double center = extent * opening.VerticalGap;
            double edge = extent * scale * Math.Max(0, opening.Open - 0.5);
            int Inset(double d)
            {
                if (d >= center) return Width / 2;
                if (d < edge) return 0;
                double fraction = Math.Sqrt((center - d) / (center - edge));
                return (int)Math.Round(Width * (1 - scale * fraction) / 2);
            }

            int solid = Inset(distance);
            int inner = Inset(distance + soft);
            int outer = Inset(distance + 2 * soft);
            var row = colors.Slice(y * Width, Width);
            row[..solid].Fill(opaque);
            row[solid..inner].Fill(middle);
            row[inner..outer].Fill(faint);
            row[outer..(Width - outer)].Clear();
            row[(Width - outer)..(Width - inner)].Fill(faint);
            row[(Width - inner)..(Width - solid)].Fill(middle);
            row[(Width - solid)..].Fill(opaque);
        }
    }

    public bool Present(LidOpening opening, double height, string? line)
    {
        double closed = opening.Closed;
        if (_dashboardWasOpen)
        {
            if (_lastLine != null && !PresentCaption(null)) return false;
            _lastLine = null;
            if (!_visible) return true;
            _visible = false;
            return _overlay.HideOverlay(_handle) == EVROverlayError.None;
        }

        // まぶたが開いている間は透明な画像を送り、表示の切り替えによるちらつきを避ける。
        if (!_visible && closed == 0 && line == null) return true;
        if (line != _lastLine)
        {
            if (!PresentCaption(line)) return false;
            _lastLine = line;
        }
        if (_visible && closed == _lastClosed) return true;
        DrawLids(_pixels, opening, height);
        var frame = _texture.Upload(_pixels);
        var error = _overlay.SetOverlayTexture(_handle, ref frame);
        if (error != EVROverlayError.None)
        {
            _log($"SteamVR SetOverlayTexture: {error}");
            return false;
        }


        _lastClosed = closed;
        if (!_visible) _visible = _overlay.ShowOverlay(_handle) == EVROverlayError.None;
        return _visible;
    }

    internal static DrawingVisual DrawCaption(string line)
    {
        var visual = new DrawingVisual();
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        using var drawing = visual.RenderOpen();
        var text = new FormattedText(line, System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
            FlowDirection.LeftToRight, new Typeface("Yu Gothic UI"), 64, Brushes.White, 1);
        var origin = new Point((CaptionWidth - text.Width) / 2, (CaptionHeight - text.Height) / 2);
        var bounds = new Rect(origin, new Size(text.Width, text.Height));
        bounds.Inflate(48, 24);
        drawing.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(225, 14, 11, 18)), null, bounds, 32, 32);
        drawing.DrawText(text, origin);
        return visual;
    }

    bool PresentCaption(string? line)
    {
        // 表示状態を切り替えず、セリフが消えるときは透明な画像に戻す。
        _captionFrame.Clear();
        if (line != null) _captionFrame.Render(DrawCaption(line));
        _captionFrame.CopyPixels(_captionPixels, CaptionWidth * 4, 0);
        var frame = _captionTexture.Upload(_captionPixels);
        var error = _overlay.SetOverlayTexture(_caption, ref frame);
        if (error != EVROverlayError.None)
        {
            _log($"SteamVR caption SetOverlayTexture: {error}");
            return false;
        }
        if (_captionVisible) return true;
        _captionVisible = _overlay.ShowOverlay(_caption) == EVROverlayError.None;
        return _captionVisible;
    }

    public void Dispose()
    {
        _overlay.DestroyOverlay(_caption);
        _overlay.DestroyOverlay(_handle);
        OpenVR.Shutdown();
        _captionTexture.Dispose();
        _texture.Dispose();
    }

    static void Check(EVROverlayError error)
    {
        if (error != EVROverlayError.None) throw new InvalidOperationException($"OpenVR overlay: {error}");
    }

    static IntPtr ResolveOpenVr(string name, Assembly _, DllImportSearchPath? __)
    {
        if (name != "openvr_api") return IntPtr.Zero;
        string paths = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");
        using var config = JsonDocument.Parse(File.ReadAllText(paths));
        if (config.RootElement.TryGetProperty("runtime", out var runtimes) && runtimes.ValueKind == JsonValueKind.Array)
        {
            foreach (var runtime in runtimes.EnumerateArray())
            {
                if (runtime.ValueKind != JsonValueKind.String || runtime.GetString() is not { } folder
                    || !Path.IsPathFullyQualified(folder)) continue;
                if (NativeLibrary.TryLoad(Path.Combine(folder, "bin", "win64", "openvr_api.dll"), out var library))
                    return library;
            }
        }
        throw new DllNotFoundException("SteamVR openvr_api.dll");
    }
}
