namespace FlashView.Services;

/// <summary>
/// Zero-dependency cross-platform natural sort comparer (e.g. img2.jpg &lt; img10.jpg).
/// Works identically on Windows, macOS, and Linux.
/// </summary>
public sealed class NaturalSortComparer : IComparer<string>
{
    public static readonly NaturalSortComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int ix = 0, iy = 0;
        int lx = x.Length, ly = y.Length;

        while (ix < lx && iy < ly)
        {
            char cx = x[ix];
            char cy = y[iy];

            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                int startX = ix;
                while (ix < lx && char.IsDigit(x[ix])) ix++;
                int startY = iy;
                while (iy < ly && char.IsDigit(y[iy])) iy++;

                var spanX = x.AsSpan(startX, ix - startX).TrimStart('0');
                var spanY = y.AsSpan(startY, iy - startY).TrimStart('0');

                if (spanX.Length != spanY.Length)
                    return spanX.Length.CompareTo(spanY.Length);

                int numCmp = spanX.CompareTo(spanY, StringComparison.Ordinal);
                if (numCmp != 0) return numCmp;

                int rawLenCmp = (ix - startX).CompareTo(iy - startY);
                if (rawLenCmp != 0) return rawLenCmp;
            }
            else
            {
                char ux = char.ToUpperInvariant(cx);
                char uy = char.ToUpperInvariant(cy);
                if (ux != uy) return ux.CompareTo(uy);
                ix++;
                iy++;
            }
        }

        return (lx - ix).CompareTo(ly - iy);
    }
}
