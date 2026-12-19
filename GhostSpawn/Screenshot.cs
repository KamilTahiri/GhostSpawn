using System.Buffers.Binary;
using System.IO.Compression;
using GhostSpawn.Native;
using static GhostSpawn.Native.Win32Gdi;

namespace GhostSpawn;

/// <summary>
/// Captures the hidden desktop as it would look on screen: every visible top-level window
/// (main windows, owned dialogs, popups, message boxes) rendered bottom-to-top onto one canvas.
///
/// BitBlt from the screen DC of a desktop that is never shown gives black, so a worker thread joins
/// the desktop (SetThreadDesktop) and asks each window to render itself with
/// PrintWindow(PW_RENDERFULLCONTENT), which also covers DirectComposition/XAML/Chromium content.
/// </summary>
internal static unsafe class Screenshot
{
    public sealed record Result(int Width, int Height, int Windows, string TopTitle);

    private sealed record Layer(DesktopWindow Window, RECT WindowRect, RECT Visible, bool Layered, nint Owner);

    public static Result Capture(HiddenDesktop desktop, string path, Action<string>? log)
    {
        Result? result = null;
        Exception? error = null;
        // A fresh thread owns no windows or hooks, which SetThreadDesktop requires.
        var thread = new Thread(() =>
        {
            try { result = CaptureOnThisThread(desktop, path, log); }
            catch (Exception ex) { error = ex; }
        }, maxStackSize: 1 << 20) { IsBackground = true, Name = "ghostspawn-screenshot" };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20)))
            throw new TimeoutException("screenshot: a window did not respond to PrintWindow within 20 s");
        if (error is not null) throw error;
        return result!;
    }

    private static Result CaptureOnThisThread(HiddenDesktop desktop, string path, Action<string>? log)
    {
        Win32Error.ThrowIfFalse(SetThreadDesktop(desktop.DangerousHandle), "SetThreadDesktop");
        // Work in physical pixels; DPI-unaware windows are scaled up below, like DWM does on screen.
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        var screen = new RECT(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN), 0, 0);
        screen.Right = screen.Left + GetSystemMetrics(SM_CXVIRTUALSCREEN);
        screen.Bottom = screen.Top + GetSystemMetrics(SM_CYVIRTUALSCREEN);

        // EnumDesktopWindows walks top-level windows in Z-order, topmost first.
        var layers = new List<Layer>();
        foreach (var w in desktop.EnumerateWindows())
        {
            string? skip = Classify(w, screen, out Layer? layer);
            if (skip is null) layers.Add(layer!);
            if (w.Visible) // invisible windows (IME, GDI+ hooks, ...) are noise in the log
                log?.Invoke($"screenshot: {(skip is null ? "keep" : "skip")} hwnd 0x{w.Handle:X} class=\"{w.ClassName}\" " +
                            $"title=\"{w.Title}\"{(layer is { Owner: not 0 } ? $" owner=0x{layer.Owner:X}" : "")}" +
                            (layer is null ? "" : $" {layer.Visible}") + (skip is null ? "" : $" ({skip})"));
        }
        if (layers.Count == 0)
            throw new InvalidOperationException($"screenshot: no visible window on {desktop.FullName} to capture");

        // Render everything first: windows that draw nothing at all (e.g. the 63x63 "UAC Input Indicator"
        // helpers that text-input sessions park in the screen corner) must not stretch the canvas.
        var rendered = new List<(Layer L, byte[] Px)>();
        foreach (var l in layers)
        {
            try
            {
                byte[] px = Render(l.Window.Handle, l.WindowRect);
                if (KeyOutPopupMargin(l, px)) log?.Invoke($"screenshot: hwnd 0x{l.Window.Handle:X} frameless popup: opaque black margin treated as transparent");
                if (IsBlank(px)) { log?.Invoke($"screenshot: hwnd 0x{l.Window.Handle:X} \"{l.Window.ClassName}\" rendered nothing, left out"); continue; }
                rendered.Add((l, px));
                if (log is not null && FlatColour(px, l.WindowRect.Width, l.WindowRect.Height) is { } flat)
                    log($"screenshot: hwnd 0x{l.Window.Handle:X} \"{l.Window.ClassName}\" is one flat colour (#{flat:X6}) inside its frame. " +
                        "If it normally shows content, it probably draws with the GPU (Direct3D/OpenGL), whose frames do not reach " +
                        "a desktop that is never shown; WPF is switched to software rendering for --screenshot runs (unless --keep-gpu)");
                if (log is not null)
                {
                    int a0 = 0, aPart = 0, aFull = 0, black0 = 0;
                    for (int k = 0; k < px.Length; k += 4)
                    {
                        byte a = px[k + 3];
                        if (a == 0) { a0++; if ((px[k] | px[k + 1] | px[k + 2]) == 0) black0++; }
                        else if (a == 255) aFull++; else aPart++;
                    }
                    log($"screenshot: rendered hwnd 0x{l.Window.Handle:X} layered={l.Layered} alpha: 0={a0} (of which black {black0}) partial={aPart} 255={aFull}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"screenshot: hwnd 0x{l.Window.Handle:X} not drawn: {ex.Message}");
            }
        }
        if (rendered.Count == 0) throw new InvalidOperationException("screenshot: no window rendered any content");

        RECT box = rendered[0].L.Visible;
        foreach (var r in rendered) box = box.Union(r.L.Visible);
        int width = box.Width, height = box.Height;
        var canvas = new byte[checked(width * height * 4)]; // background: black

        for (int i = rendered.Count - 1; i >= 0; i--) // bottom of the Z-order first
            Blit(rendered[i].Px, rendered[i].L, box, canvas, width);
        int drawn = rendered.Count;
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        Png.WriteRgb(full, canvas, width, height);
        log?.Invoke($"screenshot: composited {drawn} window(s) into {width}x{height} at {box}");
        return new Result(width, height, drawn, rendered[0].L.Window.Title);
    }

    /// <summary>Returns null to keep the window, or the reason to skip it.</summary>
    private static string? Classify(DesktopWindow w, RECT screen, out Layer? layer)
    {
        layer = null;
        if (!w.Visible) return "invisible";
        // Windows' keyboard-layout indicator (the badge showing the input language): text-input services
        // create it inside the app's process at the screen corner of a desktop that has no taskbar. Matched
        // by window class, which is a fixed registered name on every Windows display language.
        if (w.ClassName is "UAC_InputIndicatorOverlayWnd" or "UAC Input Indicator") return "system input-language indicator";
        if (IsIconic(w.Handle)) return "minimized";
        if (!GetWindowRect(w.Handle, out var wr) || wr.IsEmpty) return "zero size";

        int cloaked = 0;
        if (DwmGetWindowAttribute(w.Handle, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0) return "cloaked";

        long ex = GetWindowLongPtr(w.Handle, GWL_EXSTYLE);
        bool layered = (ex & WS_EX_LAYERED) != 0;
        if (layered && GetLayeredWindowAttributes(w.Handle, out _, out byte alpha, out uint flags)
            && (flags & LWA_ALPHA) != 0 && alpha == 0)
            return "fully transparent";

        // The window rect includes the invisible resize borders (~7 px at 100%) that DWM never draws;
        // painting them would put a band over the window below. Crop to what is visible on screen.
        RECT frame;
        RECT visible = DwmGetWindowAttribute(w.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, (uint)sizeof(RECT)) == 0 && !frame.IsEmpty
            ? frame.Intersect(wr)
            : wr;
        visible = visible.Intersect(screen);
        if (visible.IsEmpty) return "off screen";

        layer = new Layer(w, wr, visible, layered, GetWindow(w.Handle, GW_OWNER));
        return null;
    }

    /// <summary>
    /// Copies the visible part of a rendered window onto the canvas.
    /// PrintWindow(PW_RENDERFULLCONTENT) returns premultiplied BGRA when DWM/DirectComposition drew the
    /// window (rounded Chromium/WinUI popups have transparent corners), but plain GDI windows come back
    /// with alpha 0 everywhere. So alpha is honoured only when the window returned any non-zero alpha, and
    /// then only fully transparent pixels (0,0,0,0) are skipped and valid premultiplied edge pixels are
    /// blended. Opaque pixels are copied byte for byte: colours are never scaled.
    /// </summary>
    private static void Blit(byte[] px, Layer l, RECT box, byte[] canvas, int canvasWidth)
    {
        int srcStride = l.WindowRect.Width * 4;
        int rowBytes = l.Visible.Width * 4;
        bool useAlpha = HasAlpha(px);

        for (int y = l.Visible.Top; y < l.Visible.Bottom; y++)
        {
            int src = (y - l.WindowRect.Top) * srcStride + (l.Visible.Left - l.WindowRect.Left) * 4;
            int dst = ((y - box.Top) * canvasWidth + (l.Visible.Left - box.Left)) * 4;
            if (!useAlpha)
            {
                Buffer.BlockCopy(px, src, canvas, dst, rowBytes);
                continue;
            }
            for (int x = 0; x < rowBytes; x += 4)
            {
                int s = src + x, d = dst + x;
                byte b = px[s], g = px[s + 1], r = px[s + 2], a = px[s + 3];
                if (a == 0 && (b | g | r) == 0) continue;                 // transparent: keep what is below
                if (a is > 0 and < 255 && b <= a && g <= a && r <= a)     // premultiplied edge pixel
                {
                    int inv = 255 - a;
                    canvas[d] = (byte)(b + (canvas[d] * inv + 127) / 255);
                    canvas[d + 1] = (byte)(g + (canvas[d + 1] * inv + 127) / 255);
                    canvas[d + 2] = (byte)(r + (canvas[d + 2] * inv + 127) / 255);
                    continue;
                }
                canvas[d] = b; canvas[d + 1] = g; canvas[d + 2] = r;      // opaque: exact copy
            }
        }
    }

    private static bool HasAlpha(byte[] px)
    {
        for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) return true;
        return false;
    }

    /// <summary>
    /// Frameless popups that are transparent through DirectComposition (Chromium/Edge dialogs, menus,
    /// WinUI flyouts) have a rounded card inside a larger window. PrintWindow fills the transparent margin
    /// with opaque black (alpha 255), so alpha cannot tell it apart. When most of such a window's border is
    /// pure black, flood-fill that edge-connected black and mark it transparent (0,0,0,0), so the
    /// window below shows through like on screen. Unowned windows with a caption (main windows) are never touched.
    /// </summary>
    private static bool KeyOutPopupMargin(Layer l, byte[] px)
    {
        long style = GetWindowLongPtr(l.Window.Handle, GWL_STYLE);
        // Chromium keeps WS_CAPTION even on frameless popups, so an owner (dialog/popup) also qualifies.
        if ((style & WS_CAPTION) == WS_CAPTION && l.Owner == 0) return false;
        int w = l.WindowRect.Width, h = l.WindowRect.Height;
        if (w < 3 || h < 3) return false;

        bool IsBlack(int i) => (px[i] | px[i + 1] | px[i + 2]) == 0;
        int border = 0, black = 0;
        for (int x = 0; x < w; x++) { border += 2; if (IsBlack(x * 4)) black++; if (IsBlack(((h - 1) * w + x) * 4)) black++; }
        for (int y = 1; y < h - 1; y++) { border += 2; if (IsBlack(y * w * 4)) black++; if (IsBlack((y * w + w - 1) * 4)) black++; }
        if (black * 2 < border) return false; // a popup that merely has some black at its edge: leave it

        // Every pixel is made opaque first, so the alpha channel becomes meaningful for Blit.
        for (int i = 3; i < px.Length; i += 4) px[i] = 255;
        var stack = new Stack<int>();
        void Seed(int p) { if (px[p * 4 + 3] == 255 && IsBlack(p * 4)) { px[p * 4 + 3] = 0; stack.Push(p); } }
        for (int x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        while (stack.Count > 0)
        {
            int p = stack.Pop(), x = p % w, y = p / w;
            if (x > 0) Seed(p - 1);
            if (x < w - 1) Seed(p + 1);
            if (y > 0) Seed(p - w);
            if (y < h - 1) Seed(p + w);
        }
        return true;
    }
    /// <summary>No pixel has any colour (alpha ignored): the window draws nothing visible.</summary>
    private static bool IsBlank(byte[] px)
    {
        for (int i = 0; i < px.Length; i += 4)
            if ((px[i] | px[i + 1] | px[i + 2]) != 0) return false;
        return true;
    }
    /// <summary>
    /// The colour of the window's inner area (the middle 80%, past any title bar) if every sampled pixel has it, else null.
    /// A legitimately plain window looks the same, so this only feeds a --verbose hint.
    /// </summary>
    private static int? FlatColour(byte[] px, int w, int h)
    {
        if (w < 40 || h < 80) return null;
        int first = -1;
        for (int y = h / 10 + 40; y < h - h / 10; y += 3)
            for (int x = w / 10; x < w - w / 10; x += 3)
            {
                int i = (y * w + x) * 4, c = px[i + 2] << 16 | px[i + 1] << 8 | px[i];
                if (first < 0) first = c; else if (c != first) return null;
            }
        return first < 0 ? null : first;
    }

    /// <summary>Renders a window to BGRA at the size of its physical window rect.</summary>
    private static byte[] Render(nint hwnd, RECT physical)
    {
        // Ask for the window rect in the window's own DPI context. For a DPI-unaware (or system-aware
        // at another DPI) window it is smaller than the physical rect: the window paints at its own DPI
        // and DWM stretches the bitmap on screen. Do the same, or the capture gets black bands.
        // (GetDpiForWindow cannot detect this: it reports 96 for unaware windows.)
        nint previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd));
        RECT logical;
        try { Win32Error.ThrowIfFalse(GetWindowRect(hwnd, out logical), "GetWindowRect"); }
        finally { SetThreadDpiAwarenessContext(previous); }

        if (!logical.IsEmpty && (logical.Width != physical.Width || logical.Height != physical.Height))
        {
            using var small = new DibCanvas(logical.Width, logical.Height);
            Win32Error.ThrowIfFalse(PrintWindow(hwnd, small.Dc, PW_RENDERFULLCONTENT), "PrintWindow(PW_RENDERFULLCONTENT)");
            using var big = new DibCanvas(physical.Width, physical.Height);
            SetStretchBltMode(big.Dc, HALFTONE);
            Win32Error.ThrowIfFalse(StretchBlt(big.Dc, 0, 0, physical.Width, physical.Height,
                small.Dc, 0, 0, logical.Width, logical.Height, SRCCOPY), "StretchBlt");
            return big.ToArray();
        }

        using var dib = new DibCanvas(physical.Width, physical.Height);
        Win32Error.ThrowIfFalse(PrintWindow(hwnd, dib.Dc, PW_RENDERFULLCONTENT), "PrintWindow(PW_RENDERFULLCONTENT)");
        return dib.ToArray();
    }
    /// <summary>A 32-bpp top-down DIB selected into a memory DC.</summary>
    private sealed class DibCanvas : IDisposable
    {
        private readonly nint _bitmap, _old;
        private readonly void* _bits;
        public nint Dc { get; }
        public int Width { get; }
        public int Height { get; }

        public DibCanvas(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                throw new ArgumentOutOfRangeException(nameof(width), $"unsupported window size {width}x{height}");
            Width = width;
            Height = height;
            Dc = CreateCompatibleDC(0);
            if (Dc == 0) throw Win32Error.Last("CreateCompatibleDC");
            var bih = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = width,
                biHeight = -height, // top-down rows
                biPlanes = 1,
                biBitCount = 32,
            };
            void* bits;
            _bitmap = CreateDIBSection(Dc, &bih, DIB_RGB_COLORS, &bits, 0, 0);
            if (_bitmap == 0)
            {
                var ex = Win32Error.Last($"CreateDIBSection({width}x{height})");
                DeleteDC(Dc);
                throw ex;
            }
            _bits = bits;
            _old = SelectObject(Dc, _bitmap);
        }

        public byte[] ToArray()
        {
            GdiFlush();
            var copy = new byte[Width * Height * 4];
            new ReadOnlySpan<byte>(_bits, copy.Length).CopyTo(copy);
            return copy;
        }

        public void Dispose()
        {
            SelectObject(Dc, _old);
            DeleteObject(_bitmap);
            DeleteDC(Dc);
        }
    }
}

/// <summary>Minimal PNG writer (8-bit RGB, no interlace). Alpha from PrintWindow is unreliable, so it is dropped.</summary>
internal static class Png
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void WriteRgb(string path, byte[] bgra, int width, int height)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // color type: truecolor
        ihdr[10] = ihdr[11] = ihdr[12] = 0; // deflate, adaptive filtering, no interlace
        WriteChunk(file, "IHDR"u8, ihdr);

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            for (int y = 0; y < height; y++)
            {
                row[0] = 1; // filter "Sub": compresses flat UI areas much better than "None"
                int src = y * width * 4;
                for (int x = 0; x < width; x++, src += 4)
                {
                    int dst = 1 + x * 3;
                    byte r = bgra[src + 2], g = bgra[src + 1], b = bgra[src];
                    if (x == 0) { row[dst] = r; row[dst + 1] = g; row[dst + 2] = b; }
                    else
                    {
                        row[dst] = (byte)(r - bgra[src - 2]);
                        row[dst + 1] = (byte)(g - bgra[src - 3]);
                        row[dst + 2] = (byte)(b - bgra[src - 4]);
                    }
                }
                z.Write(row);
            }
        }
        WriteChunk(file, "IDAT"u8, idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(file, "IEND"u8, ReadOnlySpan<byte>.Empty);
        file.Flush(flushToDisk: true);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        s.Write(buf);
        s.Write(type);
        s.Write(data);
        uint crc = Update(Update(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc);
        s.Write(buf);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
