using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Screen = System.Windows.Forms.Screen;

namespace ScreenStream;

/// <summary>
/// Захватывает экран, кодирует кадры в JPEG и хранит самый свежий кадр
/// для раздачи клиентам MJPEG-потока.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScreenStreamer
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private byte[]? _latestFrame;
    private long _frameVersion;          // инкремент при каждом новом кадре
    private long _framesCaptured;        // всего захвачено кадров
    private long _bytesEncoded;          // размер закодированных JPEG, байт
    private int _clients;
    private DateTime _startedAt;

    // Настройки трансляции
    public int Fps { get; set; } = 10;
    public int JpegQuality { get; set; } = 60;   // 1..100
    public int MonitorIndex { get; set; } = -1;  // -1 = весь экран
    public bool ShowCursor { get; set; } = true;

    public bool IsRunning { get; private set; }
    public int Clients => _clients;
    public long TotalBytesSent => _bytesEncoded;
    public long FramesCaptured => _framesCaptured;
    public DateTime StartedAt => _startedAt;

    public static IReadOnlyList<string> ListMonitors()
    {
        var list = new List<string>();
        foreach (var s in Screen.AllScreens)
        {
            var b = s.Bounds;
            list.Add($"{b.Width}x{b.Height} @({b.Left},{b.Top}) {(s.Primary ? "[основной]" : "")}");
        }
        return list;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (IsRunning) return;
            IsRunning = true;
            _startedAt = DateTime.Now;
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => CaptureLoop(_cts.Token));
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!IsRunning) return;
            IsRunning = false;
            _cts?.Cancel();
        }
    }

    public void ApplyConfig(int fps, int quality, int monitor, bool cursor)
    {
        Fps = Math.Clamp(fps, 1, 30);
        JpegQuality = Math.Clamp(quality, 5, 95);
        MonitorIndex = monitor;
        ShowCursor = cursor;
    }

    /// <summary>Возвращает (версию, байты) последнего кадра.</summary>
    public (long version, byte[]? frame) GetLatest()
    {
        lock (_lock) return (_frameVersion, _latestFrame);
    }

    public void AddClient() { lock (_lock) _clients++; }
    public void RemoveClient() { lock (_lock) if (_clients > 0) _clients--; }

    private async Task CaptureLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                CaptureAndEncode();
            }
            catch
            {
                // Ошибка захвата (например, монитор отключился) — пропускаем кадр
            }

            int delay = 1000 / Math.Max(1, Fps);
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void CaptureAndEncode()
    {
        Rectangle bounds;
        var screens = Screen.AllScreens;
        if (MonitorIndex >= 0 && MonitorIndex < screens.Length)
            bounds = screens[MonitorIndex].Bounds;
        else
            // объединённая область всех мониторов (виртуальный экран)
            bounds = screens.Select(s => s.Bounds).Aggregate(screens[0].Bounds, Rectangle.Union);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            if (ShowCursor) DrawCursor(g, bounds.Location);
        }

        byte[] jpeg = EncodeJpeg(bmp, JpegQuality);

        lock (_lock)
        {
            _latestFrame = jpeg;
            _frameVersion++;
            _framesCaptured++;
            _bytesEncoded += jpeg.Length;
        }
    }

    private static byte[] EncodeJpeg(Bitmap bmp, long quality)
    {
        ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders()
            .First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        using var ms = new MemoryStream();
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    // ---------- Рисуем курсор мыши поверх кадра ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public int screenX, screenY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(out CURSORINFO ci);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int cx, int cy, uint step, IntPtr brush, uint flags);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO ii);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);

    private static void DrawCursor(Graphics g, Point screenOffset)
    {
        try
        {
            if (!GetCursorInfo(out var ci) || ci.hCursor == IntPtr.Zero) return;

            GetIconInfo(ci.hCursor, out var ii);
            int w = ii.hbmColor != IntPtr.Zero ? 32 : 32;
            int h = 32;

            IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, bmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero, oldMask = IntPtr.Zero;
            try
            {
                screenDc = CreateCompatibleDC(IntPtr.Zero);
                bmp = CreateCompatibleBitmap(IntPtr.Zero, w, h);
                memDc = CreateCompatibleDC(IntPtr.Zero);
                oldBmp = SelectObject(memDc, bmp);
                if (ii.hbmMask != IntPtr.Zero) oldMask = SelectObject(memDc, ii.hbmMask);

                DrawIconEx(memDc, 0, 0, ci.hCursor, w, h, 0, IntPtr.Zero, 0x0003 /* DI_NORMAL */);

                using var cursorBmp = Image.FromHbitmap(bmp);
                int dx = ci.screenX - screenOffset.X - 2;
                int dy = ci.screenY - screenOffset.Y - 2;
                g.DrawImage(cursorBmp, dx, dy, w, h);
            }
            finally
            {
                if (oldMask != IntPtr.Zero) SelectObject(memDc, oldMask);
                if (oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp);
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                if (bmp != IntPtr.Zero) DeleteObject(bmp);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) DeleteDC(screenDc);
            }
        }
        catch { /* курсор — необязательная деталь, падаем молча */ }
    }
}