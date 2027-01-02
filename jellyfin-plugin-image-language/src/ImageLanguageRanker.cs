using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.ImageLanguage;

internal static class ImageLanguageRanker
{
    private static readonly char[] TokenSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    private static readonly HashSet<string> NoneAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "none",
        "null",
        "blank",
        "textless",
        "empty",
        "xx"
    };

    private static readonly HashSet<string> OriginalAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "original",
        "orig"
    };

    private static readonly HashSet<string> PreferredAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "preferred",
        "metadata"
    };

    internal readonly record struct LanguageToken(string Value, bool IsNone, bool MatchBaseSubtagIfRegional)
    {
        public bool Matches(string? imageLanguage)
        {
            if (IsNone)
            {
                return string.IsNullOrWhiteSpace(imageLanguage);
            }

            if (string.IsNullOrWhiteSpace(imageLanguage))
            {
                return false;
            }

            var candidate = imageLanguage.Trim();
            if (string.Equals(Value, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var tokenDash = Value.IndexOf('-');
            if (tokenDash < 0)
            {
                // Primary language token without region (e.g. "zh") matches regional variants (e.g. "zh-CN", "zh-TW").
                var candidatePrimary = GetPrimarySubtag(candidate);
                return string.Equals(Value, candidatePrimary, StringComparison.OrdinalIgnoreCase);
            }

            if (MatchBaseSubtagIfRegional)
            {
                // Resolved original language with region (e.g. "ja-JP") also matches base code (e.g. "ja").
                var tokenPrimary = Value[..tokenDash];
                if (string.Equals(tokenPrimary, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public static bool HasAnyRule(LibraryImageLanguageRule? rule)
    {
        if (rule is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.DefaultLanguages))
        {
            return true;
        }

        if (rule.ImageTypeOverrides is null)
        {
            return false;
        }

        foreach (var ov in rule.ImageTypeOverrides)
        {
            if (!string.IsNullOrWhiteSpace(ov?.ImageType) && !string.IsNullOrWhiteSpace(ov.Languages))
            {
                return true;
            }
        }

        return false;
    }

    public static string? ResolveOriginalLanguage(BaseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.OriginalLanguage))
        {
            return item.OriginalLanguage.Trim();
        }

        try
        {
            var inherited = item.GetInheritedOriginalLanguage();
            if (!string.IsNullOrWhiteSpace(inherited))
            {
                return inherited.Trim();
            }
        }
        catch (NullReferenceException)
        {
            // BaseItem.LibraryManager may be unset in isolated contexts.
        }

        try
        {
            var fromParent = item.GetParents()
                .Select(p => p.OriginalLanguage)
                .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
            return string.IsNullOrWhiteSpace(fromParent) ? null : fromParent.Trim();
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    public static string? ResolvePreferredLanguage(BaseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage))
        {
            return item.PreferredMetadataLanguage.Trim();
        }

        try
        {
            var resolved = item.GetPreferredMetadataLanguage();
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved.Trim();
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    public static IReadOnlyList<LanguageToken> ParseTokens(
        string? raw,
        string? originalLanguage,
        string? preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var parts = raw.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<LanguageToken>(parts.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddToken(LanguageToken token, string dedupKey)
        {
            if (seen.Add(dedupKey))
            {
                tokens.Add(token);
            }
        }

        foreach (var part in parts)
        {
            if (NoneAliases.Contains(part))
            {
                AddToken(new LanguageToken(string.Empty, IsNone: true, MatchBaseSubtagIfRegional: false), "\0none");
                continue;
            }

            if (OriginalAliases.Contains(part))
            {
                if (!string.IsNullOrWhiteSpace(originalLanguage))
                {
                    var norm = NormalizeLanguageTag(originalLanguage);
                    AddToken(new LanguageToken(norm, IsNone: false, MatchBaseSubtagIfRegional: true), norm);
                }

                continue;
            }

            if (PreferredAliases.Contains(part))
            {
                if (!string.IsNullOrWhiteSpace(preferredLanguage))
                {
                    var norm = NormalizeLanguageTag(preferredLanguage);
                    AddToken(new LanguageToken(norm, IsNone: false, MatchBaseSubtagIfRegional: false), norm);
                }

                continue;
            }

            var normalized = NormalizeLanguageTag(part);
            if (normalized.Length > 0)
            {
                AddToken(new LanguageToken(normalized, IsNone: false, MatchBaseSubtagIfRegional: false), normalized);
            }
        }

        return tokens;
    }

    public static IReadOnlyList<RemoteImageInfo> Apply(
        IEnumerable<RemoteImageInfo> images,
        LibraryImageLanguageRule rule,
        BaseItem item,
        bool includeAllLanguages)
    {
        return Apply(
            images,
            rule,
            ResolveOriginalLanguage(item),
            ResolvePreferredLanguage(item),
            includeAllLanguages);
    }

    public static IReadOnlyList<RemoteImageInfo> Apply(
        IEnumerable<RemoteImageInfo> images,
        LibraryImageLanguageRule rule,
        string? originalLanguage,
        string? preferredLanguage,
        bool includeAllLanguages)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(rule);

        var defaultTokens = ParseTokens(rule.DefaultLanguages, originalLanguage, preferredLanguage);
        var overrideRawByType = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (rule.ImageTypeOverrides is not null)
        {
            foreach (var ov in rule.ImageTypeOverrides)
            {
                if (!string.IsNullOrWhiteSpace(ov?.ImageType) && !string.IsNullOrWhiteSpace(ov.Languages))
                {
                    overrideRawByType[ov.ImageType.Trim()] = ov.Languages;
                }
            }
        }

        var tokenCache = new Dictionary<ImageType, IReadOnlyList<LanguageToken>>();
        IReadOnlyList<LanguageToken> GetTokensForType(ImageType type)
        {
            if (tokenCache.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var resolved = overrideRawByType.TryGetValue(type.ToString(), out var overrideRaw)
                ? ParseTokens(overrideRaw, originalLanguage, preferredLanguage)
                : defaultTokens;
            tokenCache[type] = resolved;
            return resolved;
        }

        // Preserve provider order based on first appearance in the source sequence.
        var providerOrder = new List<string>();
        var groups = new Dictionary<string, List<RemoteImageInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var image in images)
        {
            if (image is null)
            {
                continue;
            }

            var key = image.ProviderName ?? string.Empty;
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                providerOrder.Add(key);
            }

            list.Add(image);
        }

        var output = new List<RemoteImageInfo>();
        var hasPreferredLanguage = !string.IsNullOrWhiteSpace(preferredLanguage);

        foreach (var providerKey in providerOrder)
        {
            var group = groups[providerKey];
            var scored = new List<(RemoteImageInfo Image, int Rank)>(group.Count);

            foreach (var image in group)
            {
                var tokens = GetTokensForType(image.Type);
                if (tokens.Count > 0)
                {
                    var rank = FindRank(tokens, image.Language);
                    if (!includeAllLanguages && rank == int.MaxValue)
                    {
                        continue;
                    }

                    scored.Add((image, rank));
                }
                else
                {
                    if (!includeAllLanguages && hasPreferredLanguage && !MatchesNativeFilter(image.Language, preferredLanguage!))
                    {
                        continue;
                    }

                    scored.Add((image, GetNativeRank(image.Language, preferredLanguage)));
                }
            }

            foreach (var entry in scored
                .OrderBy(e => e.Rank)
                .ThenByDescending(e => Math.Round(e.Image.CommunityRating ?? 0, 1))
                .ThenByDescending(e => e.Image.VoteCount ?? 0))
            {
                output.Add(entry.Image);
            }
        }

        return output;
    }

    private static int FindRank(IReadOnlyList<LanguageToken> tokens, string? imageLanguage)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Matches(imageLanguage))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static bool MatchesNativeFilter(string? imageLanguage, string preferredLanguage)
    {
        return string.IsNullOrWhiteSpace(imageLanguage) ||
               string.Equals(preferredLanguage, imageLanguage, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(imageLanguage, "en", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetNativeRank(string? imageLanguage, string? preferredLanguage)
    {
        var requested = string.IsNullOrWhiteSpace(preferredLanguage) ? "en" : preferredLanguage;
        if (string.Equals(requested, imageLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(imageLanguage, "en", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (string.IsNullOrEmpty(imageLanguage))
        {
            return 2;
        }

        return 3;
    }

    private static string GetPrimarySubtag(string tag)
    {
        var dash = tag.IndexOf('-');
        return dash >= 0 ? tag[..dash] : tag;
    }

    private static string NormalizeLanguageTag(string raw)
    {
        return raw.Trim().Replace('_', '-').ToLowerInvariant();
    }
}
