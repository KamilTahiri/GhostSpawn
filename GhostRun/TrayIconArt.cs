namespace GhostRun;

/// <summary>
/// The tray glyph, drawn in code (no resource files): a small ghost, white with a dark outline and dark eyes, so it
/// reads on both light and dark taskbars. Rendered with 4x4 supersampling at the exact icon size Windows asks for.
/// </summary>
internal static class TrayIconArt
{
    private static readonly (double X, double Y)[] Scallops = [(0.29, 0.80), (0.50, 0.80), (0.71, 0.80)];
    private const double Left = 0.185, Right = 0.815, DomeY = 0.43, DomeR = 0.315, Bottom = 0.80, ScallopR = 0.105;

    /// <summary>Top-down rows of straight-alpha BGRA pixels, <paramref name="size"/> x <paramref name="size"/>.</summary>
    public static byte[] Render(int size)
    {
        var px = new byte[size * size * 4];
        double outline = Math.Max(1.0, size / 16.0) / size; // ~1 px at any size
        const int ss = 4;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int body = 0, ring = 0, eye = 0;
            for (int sy = 0; sy < ss; sy++)
            for (int sx = 0; sx < ss; sx++)
            {
                double u = (x + (sx + 0.5) / ss) / size, v = (y + (sy + 0.5) / ss) / size;
                if (Ghost(u, v, 0)) { if (Eye(u, v)) eye++; else body++; }
                else if (Ghost(u, v, outline)) ring++;
            }
            const double n = ss * ss;
            double aBody = body / n, aDark = (ring + eye) / n, a = aBody + aDark;
            int i = (y * size + x) * 4;
            if (a <= 0) continue;
            // Mix of white body (0xF7) and near-black outline/eyes (0x1E), straight alpha.
            double c = (aBody * 0xF7 + aDark * 0x1E) / a;
            byte v8 = (byte)Math.Round(c);
            px[i] = v8; px[i + 1] = v8; px[i + 2] = v8;
            px[i + 3] = (byte)Math.Round(Math.Min(1, a) * 255);
        }
        return px;
    }

    /// <summary>Inside the ghost's body, grown by <paramref name="g"/> (normalized units).</summary>
    private static bool Ghost(double u, double v, double g)
    {
        double dx = u - 0.5, dy = v - DomeY;
        if (v <= DomeY && dx * dx + dy * dy <= (DomeR + g) * (DomeR + g)) return true;   // dome
        if (u >= Left - g && u <= Right + g && v >= DomeY && v <= Bottom + g * 0.5) return true; // body
        foreach (var (cx, cy) in Scallops)                                                   // wavy hem
        {
            double ex = u - cx, ey = v - cy;
            if (v >= cy && ex * ex + ey * ey <= (ScallopR + g) * (ScallopR + g)) return true;
        }
        return false;
    }

    private static bool Eye(double u, double v)
    {
        foreach (double cx in (ReadOnlySpan<double>)[0.40, 0.60])
        {
            double ex = (u - cx) / 0.055, ey = (v - 0.44) / 0.085;
            if (ex * ex + ey * ey <= 1) return true;
        }
        return false;
    }
}
