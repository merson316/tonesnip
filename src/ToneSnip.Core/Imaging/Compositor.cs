using ToneSnip.Core.Geometry;

namespace ToneSnip.Core.Imaging;

/// <summary>One output's SDR image placed at its desktop bounds.</summary>
public sealed record OutputLayer(IntRect Bounds, BgraImage Image);

public static class Compositor
{
    /// <summary>Copies the parts of every layer that fall inside <paramref name="region"/> into one image. Uncovered pixels are transparent black.</summary>
    public static BgraImage Compose(IReadOnlyList<OutputLayer> layers, IntRect region)
    {
        if (region.IsEmpty) throw new ArgumentException("empty region", nameof(region));
        // Every pixel is written below, by a layer or as an uncovered one, so the buffer is not zeroed first.
        BgraImage result = BgraImage.Uninitialized(region.Width, region.Height);
        ComposeInto(layers, region, result);
        return result;
    }

    /// <summary><see cref="Compose"/> into <paramref name="result"/>, a region-sized image whose every pixel is
    /// overwritten.</summary>
    public static void ComposeInto(IReadOnlyList<OutputLayer> layers, IntRect region, BgraImage result)
    {
        if (region.IsEmpty) throw new ArgumentException("empty region", nameof(region));
        if (result.Width != region.Width || result.Height != region.Height) throw new ArgumentException($"result {result.Width}x{result.Height} is not the region's {region}", nameof(result));
        var hits = new List<(IntRect Hit, OutputLayer Layer)>(layers.Count);
        foreach (OutputLayer layer in layers)
        {
            IntRect hit = layer.Bounds.Intersect(region);
            if (hit.IsEmpty) continue;
            if (layer.Image.Width != layer.Bounds.Width || layer.Image.Height != layer.Bounds.Height)
                throw new ArgumentException($"layer image {layer.Image.Width}x{layer.Image.Height} does not match bounds {layer.Bounds}");
            hits.Add((hit, layer));
        }
        ClearUncovered(result, region, hits);
        foreach ((IntRect hit, OutputLayer layer) in hits)
        {
            int srcX = hit.Left - layer.Bounds.Left, srcY = hit.Top - layer.Bounds.Top;
            int dstX = hit.Left - region.Left, dstY = hit.Top - region.Top;
            for (int y = 0; y < hit.Height; y++)
                Buffer.BlockCopy(layer.Image.Data, ((srcY + y) * layer.Image.Width + srcX) * 4, result.Data, ((dstY + y) * result.Width + dstX) * 4, hit.Width * 4);
        }
    }

    /// <summary>Clears the pixels of each row that no hit covers (the gaps between monitors, or past their edges): the
    /// row's hits in order of their left edge, each gap between the right-most edge so far and the next left edge.</summary>
    private static void ClearUncovered(BgraImage result, IntRect region, List<(IntRect Hit, OutputLayer Layer)> hits)
    {
        IntRect[] byLeft = hits.Select(h => h.Hit).OrderBy(h => h.Left).ToArray();
        for (int y = region.Top; y < region.Bottom; y++)
        {
            int row = (y - region.Top) * result.Width, x = region.Left;
            foreach (IntRect h in byLeft)
            {
                if (y < h.Top || y >= h.Bottom) continue;
                if (h.Left > x) result.Data.AsSpan((row + x - region.Left) * 4, (h.Left - x) * 4).Clear();
                x = Math.Max(x, h.Right);
            }
            if (x < region.Right) result.Data.AsSpan((row + x - region.Left) * 4, (region.Right - x) * 4).Clear();
        }
    }
}
