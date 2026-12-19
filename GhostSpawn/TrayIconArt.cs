namespace GhostSpawn;

/// <summary>
/// The tray glyph, drawn in code (no resource files): a one-colour ghost silhouette with see-through eyes, in the style
/// of Windows 11's own notification-area icons: white on a dark taskbar, near-black on a light one.
///
/// Crispness at 16-48 px: the geometry is laid out in whole pixels of the requested size (body edges, dome radius,
/// hem line and eye boxes fall on pixel boundaries, mirror-symmetric), so straight edges are fully opaque and only the
/// curves are anti-aliased, from 8x8 supersampling. Output is straight (non-premultiplied) alpha, as icons expect.
/// </summary>
internal static class TrayIconArt
{
    private const int SuperSample = 8;

    /// <summary>Top-down rows of straight-alpha BGRA pixels, <paramref name="width"/> x <paramref name="height"/>.</summary>
    public static byte[] Render(int width, int height, bool lightTaskbar)
    {
        var px = new byte[width * height * 4];
        int s = Math.Min(width, height);
        if (s < 8) return px;
        var g = new Geometry(s);
        int ox = (width - s) / 2, oy = (height - s) / 2;
        byte ink = lightTaskbar ? (byte)0x1A : (byte)0xFF;
        const int n = SuperSample * SuperSample;
        for (int y = 0; y < s; y++)
        for (int x = 0; x < s; x++)
        {
            int hits = 0;
            for (int sy = 0; sy < SuperSample; sy++)
            for (int sx = 0; sx < SuperSample; sx++)
            {
                double u = x + (sx + 0.5) / SuperSample, v = y + (sy + 0.5) / SuperSample;
                if (g.Body(u, v) && !g.Eye(u, v)) hits++;
            }
            if (hits == 0) continue;
            int i = ((y + oy) * width + x + ox) * 4;
            px[i] = ink; px[i + 1] = ink; px[i + 2] = ink;
            px[i + 3] = (byte)((hits * 255 + n / 2) / n);
        }
        return px;
    }

    /// <summary>The ghost in pixel units of an <c>s</c> x <c>s</c> square.</summary>
    private readonly struct Geometry
    {
        private readonly double _left, _right, _cx, _r, _domeY, _hemY, _scallopR, _scallopH;
        private readonly double _eyeL0, _eyeR0, _eyeY0, _eyeW, _eyeH;

        public Geometry(int s)
        {
            double margin = Math.Round(s * 0.1875, MidpointRounding.AwayFromZero); // 16 px -> 3, 24 -> 5, 32 -> 6
            _left = margin;
            _right = s - margin;
            _cx = s / 2.0;
            _r = (_right - _left) / 2;
            double top = Math.Max(1, Math.Round(s * 0.0625, MidpointRounding.AwayFromZero));
            _domeY = top + _r;
            _scallopR = (_right - _left) / 6;
            _scallopH = _scallopR * 1.5; // taller than wide: the notches stay visible at 16 px
            _hemY = Math.Min(s - _scallopH, Math.Round(s * 0.74, MidpointRounding.AwayFromZero));
            _eyeW = Math.Max(1, Math.Round(s * 0.09, MidpointRounding.AwayFromZero));
            _eyeH = Math.Max(2, Math.Round(s * 0.16, MidpointRounding.AwayFromZero));
            _eyeL0 = Math.Round(_cx - s * 0.125 - _eyeW / 2, MidpointRounding.AwayFromZero);
            _eyeR0 = s - _eyeL0 - _eyeW; // mirror image
            _eyeY0 = Math.Round(_domeY - _eyeH * 0.4, MidpointRounding.AwayFromZero);
        }

        /// <summary>Dome on top, straight sides, three scalloped bumps along the hem.</summary>
        public bool Body(double u, double v)
        {
            if (v < _domeY) { double dx = u - _cx, dy = v - _domeY; return dx * dx + dy * dy <= _r * _r; }
            if (u < _left || u > _right) return false;
            if (v <= _hemY) return true;
            double cx = _left + _scallopR * (1 + 2 * Math.Min(2, (int)((u - _left) / (2 * _scallopR))));
            double ex = (u - cx) / _scallopR, ey = (v - _hemY) / _scallopH;
            return ex * ex + ey * ey <= 1;
        }

        /// <summary>Eyes: superellipses (nearly rectangles with soft corners) on whole-pixel boxes, so they stay crisp.</summary>
        public bool Eye(double u, double v) => InBox(u, v, _eyeL0) || InBox(u, v, _eyeR0);

        private bool InBox(double u, double v, double x0)
        {
            double ex = (u - (x0 + _eyeW / 2)) / (_eyeW / 2), ey = (v - (_eyeY0 + _eyeH / 2)) / (_eyeH / 2);
            double ex2 = ex * ex, ey2 = ey * ey;
            return ex2 * ex2 + ey2 * ey2 <= 1;
        }
    }
}
