using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.NoPersonAvatar;

public sealed record ArtworkProfile(int Width, int Height, double Dpr, bool Resize, int Scale)
{
    internal bool IsValid => Width is >= 1 and <= 8192 && Height is >= 1 and <= 8192 &&
        Dpr is >= 0.5 and <= 8 && Scale is >= 10 and <= 100;

    // Keep the dimensions and rounding aligned with Android ArtworkRequests.
    internal IEnumerable<ImagePrewarmRequest> Variants(ImageEntry item, Artwork image)
    {
        if (!Enum.TryParse<ImageType>(image.Type, out var type)) yield break;
        var id = Guid.ParseExact(item.Id, "N");
        var screen = Resize && Width >= 100 ? Width / 100 * 100 : Width;
        var landscape = Width > Height * 1.3;
        var episode = item.Kind == "Episode";
        var primary = type == ImageType.Primary;
        var shape = type == ImageType.Banner ? "banner"
            : !primary || episode || item.Kind == "MusicVideo" ? "wide"
            : item.Kind is "MusicArtist" or "MusicAlbum" or "Audio" or "AudioBook" ? "square" : "portrait";

        static int Round(double value) => (int)Math.Floor(value + 0.5);
        int Size(int value) => Math.Min(Math.Max(1, value), Math.Max(16, Round(Math.Max(1, value) * Scale / 100.0)));
        ImagePrewarmRequest Request(int quality, int? w = null, int? h = null, int? max = null, int? height = null)
            => new(id, type, image.Index, image.Tag, Scale < 100 ? Math.Min(75, quality) : quality,
                w.HasValue ? Size(w.Value) : null, h.HasValue ? Size(h.Value) : null,
                max.HasValue ? Size(max.Value) : null, height.HasValue ? Size(height.Value) : null);

        if (type == ImageType.Logo)
        {
            yield return Request(90, height: Round(40 * Dpr));
            yield break;
        }

        if (type == ImageType.Backdrop)
        {
            var target = Height > Width ? Height * 16.0 / 9 : Width;
            int[] widths = [480, 720, 1280, 1440, 1920, 2560, 3840, 5120, 7680];
            var closest = widths.MinBy(candidate => Math.Abs(candidate - target));
            yield return Request(80, max: Round(closest * Dpr));
            if (image.Index != 0) yield break;
        }

        var aspect = primary && image.Width > 0 && image.Height > 0 ? (double)image.Width / image.Height
            : shape switch { "wide" => 16.0 / 9, "banner" => 1000.0 / 185, "square" => 1, _ => 2.0 / 3 };
        int Columns(int baseCount, params int[] breakpoints) => baseCount + breakpoints.Count(value => screen >= value);
        var columns = shape switch
        {
            "banner" => Columns(1, 800, 1200, 2200),
            "wide" => Columns(1, 420, 770, 1200, 1600, 2500),
            "square" when screen < 500 => 2,
            _ => Columns(3, 700, 800, 1200, 1400, 1600, 1920, 2200),
        };
        ImagePrewarmRequest Fill(double width) =>
            Request(96, (int)Math.Ceiling(width * Dpr), (int)Math.Ceiling(width / aspect * Dpr));

        yield return Fill(Round((double)screen / columns));
        if (shape != "banner")
        {
            var fraction = shape == "wide"
                ? landscape ? (screen >= 1700 ? 0.185 : 0.233)
                    : screen >= 1800 ? 0.235 : screen >= 1400 ? 0.3 : screen >= 760 ? 0.4 : screen >= 640 ? 0.56 : 0.72
                : landscape ? (screen >= 1700 ? 0.116 : 0.155)
                    : screen >= 1400 ? 0.15 : screen >= 1200 ? 0.18 : screen >= 760 ? 0.23
                    : screen >= (shape == "square" ? 540 : 400) ? 0.315 : 0.42;
            yield return Fill(Round(screen * fraction));
        }

        if (primary)
        {
            yield return Fill(Width * 0.25);
            yield return Request(90, Round((episode ? 224 : 80) * Dpr), Round((episode ? 126 : 80) * Dpr));
        }

        if (episode && (primary || type == ImageType.Thumb))
            yield return Request(85, max: Round(320 * Dpr));
    }
}

internal sealed record RegisteredArtworkProfile(Guid User, string Key, ArtworkProfile Profile, long Version, string Epoch);
