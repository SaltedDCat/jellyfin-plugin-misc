using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.MultiSource;

internal static partial class NstrmParser
{
    private static readonly Guid SourceNamespace = new("7a9e4c12-3d5f-4b88-a610-2c4d6e8f0a11");
    private static readonly char[] ExtensionSeparators = [',', ';', ' ', '\t', '\r', '\n'];
    private static readonly char[] Delimiters = ['.', '-', '_', ' ', '[', '('];

    [GeneratedRegex(@"^strm(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex StrmPrefixRegex();

    internal static IReadOnlyList<string> ParseExtensions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [".nstrm"];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in raw.Split(ExtensionSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ext = part.StartsWith('.') ? part.ToLowerInvariant() : "." + part.ToLowerInvariant();
            if (ext.Length < 2)
            {
                continue;
            }

            if (seen.Add(ext))
            {
                result.Add(ext);
            }
        }

        return result.Count > 0 ? result : [".nstrm"];
    }

    internal static string CreateDeterministicGuid(Guid versionId, string sourceKey, string fileName)
    {
        // RFC 4122 UUIDv5 (SHA-1) using a fixed namespace so virtual mirror IDs remain stable across rescans.
        var name = $"{versionId:N}|{sourceKey.ToLowerInvariant()}|{fileName.ToLowerInvariant()}";
        var namespaceBytes = SourceNamespace.ToByteArray();
        SwapGuidByteOrder(namespaceBytes);

        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(namespaceBytes, 0, input, 0, namespaceBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, input, namespaceBytes.Length, nameBytes.Length);

        var hash = SHA1.HashData(input);
        var guidBytes = new byte[16];
        Array.Copy(hash, 0, guidBytes, 0, 16);

        // Set version to 5 and variant to RFC 4122.
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);

        SwapGuidByteOrder(guidBytes);
        return new Guid(guidBytes).ToString("N");
    }

    private static void SwapGuidByteOrder(byte[] guid)
    {
        Array.Reverse(guid, 0, 4);
        Array.Reverse(guid, 4, 2);
        Array.Reverse(guid, 6, 2);
    }

    internal static ParsedNstrmContent? ParseContent(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return null;
        }

        var trimmed = rawContent.TrimStart('\uFEFF').Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed[0] == '{')
        {
            return ParseJsonContent(trimmed);
        }

        foreach (var line in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Trim();
            if (candidate.Length == 0 || candidate[0] == '#')
            {
                continue;
            }

            var (protocol, isRemote) = DetectProtocol(candidate);
            return new ParsedNstrmContent(
                Url: candidate,
                DisplayNameOverride: null,
                KeyOverride: null,
                PriorityOverride: null,
                Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Protocol: protocol,
                IsRemote: isRemote);
        }

        return null;
    }

    private static ParsedNstrmContent? ParseJsonContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? url = null;
            string? displayName = null;
            string? key = null;
            int? priority = null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("url", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                {
                    url = prop.Value.GetString()?.Trim();
                }
                else if ((prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase)
                    || prop.Name.Equals("label", StringComparison.OrdinalIgnoreCase))
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        displayName = val;
                    }
                }
                else if (prop.Name.Equals("key", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var val = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        key = val;
                    }
                }
                else if (prop.Name.Equals("priority", StringComparison.OrdinalIgnoreCase) && prop.Value.TryGetInt32(out var p))
                {
                    priority = p;
                }
                else if (prop.Name.Equals("headers", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var header in prop.Value.EnumerateObject())
                    {
                        if (header.Value.ValueKind == JsonValueKind.String)
                        {
                            var hv = header.Value.GetString();
                            if (hv is not null)
                            {
                                headers[header.Name] = hv;
                            }
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            var (protocol, isRemote) = DetectProtocol(url);
            return new ParsedNstrmContent(url, displayName, key, priority, headers, protocol, isRemote);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static (MediaProtocol Protocol, bool IsRemote) DetectProtocol(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return (MediaProtocol.Http, true);
        }

        if (url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            return (MediaProtocol.Rtsp, true);
        }

        if (url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase))
        {
            return (MediaProtocol.Rtmp, true);
        }

        return (MediaProtocol.File, false);
    }

    internal static bool IsMatchingExtension(string filePath, IReadOnlyCollection<string> extensions, out string matchedExtension)
    {
        var fileName = Path.GetFileName(filePath);
        foreach (var ext in extensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && fileName.Length > ext.Length)
            {
                matchedExtension = ext;
                return true;
            }
        }

        matchedExtension = "";
        return false;
    }

    internal static IReadOnlyList<MirrorSourceEntry> MatchDirectoryMirrors(
        IReadOnlyList<VideoFileDescriptor> videos,
        IReadOnlyList<string> mirrorFiles,
        IReadOnlyCollection<string> extensions,
        Configuration config,
        Func<string, ParsedNstrmContent?>? contentReader = null,
        Action<string, string>? report = null)
    {
        if (mirrorFiles.Count == 0 || extensions.Count == 0)
        {
            return [];
        }

        var candidates = BuildCandidatePrefixes(videos);
        var owners = videos.ToLookup(v => v.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var matched = new List<MirrorSourceEntry>();
        var usedKeysPerVersion = new Dictionary<Guid, HashSet<string>>();

        foreach (var mirrorPath in mirrorFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsMatchingExtension(mirrorPath, extensions, out var ext))
            {
                continue;
            }

            var fileName = Path.GetFileName(mirrorPath);
            var baseName = fileName[..^ext.Length];
            if (baseName.Length == 0)
            {
                report?.Invoke(mirrorPath, Plugin.T("Missing filename prefix", "缺少文件名前缀"));
                continue;
            }

            CandidatePrefix? hit = null;
            string remainder = "";
            foreach (var candidate in candidates)
            {
                if (MatchesPrefix(baseName, candidate.Prefix, out remainder))
                {
                    hit = candidate;
                    break;
                }
            }

            if (hit is null)
            {
                report?.Invoke(mirrorPath, Plugin.T("No matching video", "无匹配视频"));
                continue;
            }

            ParsedNstrmContent? parsed;
            if (contentReader is null)
            {
                try
                {
                    var content = File.ReadAllText(mirrorPath, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        report?.Invoke(mirrorPath, Plugin.T("Empty file", "空文件"));
                        continue;
                    }

                    parsed = ParseContent(content);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    report?.Invoke(mirrorPath, Plugin.T("Read failed · ", "读取失败 · ") + ex.GetType().Name);
                    continue;
                }
            }
            else
            {
                parsed = contentReader(mirrorPath);
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Url))
            {
                report?.Invoke(mirrorPath, Plugin.T("Failed to parse content", "内容解析失败"));
                continue;
            }

            var rawLabel = ExtractRawLabel(remainder);
            var normalizedKey = NormalizeSourceKey(parsed.KeyOverride ?? rawLabel);
            if (string.IsNullOrEmpty(normalizedKey))
            {
                normalizedKey = "mirror";
            }

            var (ruleName, rulePriority) = LookupRule(normalizedKey, rawLabel, config);
            var displayName = parsed.DisplayNameOverride ?? ruleName;
            var priority = parsed.PriorityOverride ?? rulePriority;

            if (!usedKeysPerVersion.TryGetValue(hit.Video.Id, out var usedKeys))
            {
                usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                usedKeysPerVersion[hit.Video.Id] = usedKeys;
            }

            var uniqueKey = normalizedKey;
            if (!usedKeys.Add(uniqueKey))
            {
                var suffix = 2;
                while (!usedKeys.Add($"{normalizedKey}-{suffix}"))
                {
                    suffix++;
                }

                uniqueKey = $"{normalizedKey}-{suffix}";
                if (parsed.DisplayNameOverride is null)
                {
                    displayName = $"{displayName} ({suffix})";
                }
            }

            var sourceId = CreateDeterministicGuid(hit.Video.Id, uniqueKey, fileName);
            matched.Add(new MirrorSourceEntry
            {
                SourceId = sourceId,
                OwnerVersionId = hit.Video.Id,
                SourceKey = uniqueKey,
                RawLabel = rawLabel,
                DisplayName = displayName,
                FilePath = mirrorPath,
                TargetUrl = parsed.Url,
                Protocol = parsed.Protocol,
                IsRemote = parsed.IsRemote,
                Headers = new Dictionary<string, string>(parsed.Headers, StringComparer.OrdinalIgnoreCase),
                Priority = priority
            });

            // Share only exact physical paths. Playback IDs remain scoped to each Jellyfin item.
            var entry = matched[^1];
            foreach (var owner in owners[hit.Video.Path].DistinctBy(v => v.Id))
            {
                if (owner.Id == hit.Video.Id) continue;
                matched.Add(entry with
                {
                    OwnerVersionId = owner.Id,
                    SourceId = CreateDeterministicGuid(owner.Id, uniqueKey, fileName)
                });
            }
        }

        return matched;
    }

    internal static (string Key, string Label, int Priority) ResolvePrimaryLabel(string? path, Configuration config)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var fallback = string.IsNullOrWhiteSpace(config.PrimaryLocalLabel) ? "本地" : config.PrimaryLocalLabel;
            var (_, prio) = LookupRule("local", fallback, config);
            return ("local", fallback, prio);
        }

        if (path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var dotIdx = stem.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx < stem.Length - 1)
            {
                var tag = stem[(dotIdx + 1)..];
                var key = NormalizeSourceKey(tag);
                if (!string.IsNullOrEmpty(key) && FindRule(key, config) is { } rule)
                {
                    var label = string.IsNullOrWhiteSpace(rule.DisplayName) ? tag : rule.DisplayName;
                    return (key, label, rule.Priority);
                }
            }

            var strmLabel = string.IsNullOrWhiteSpace(config.PrimaryStrmLabel) ? "主源" : config.PrimaryStrmLabel;
            return ("primary", strmLabel, 50);
        }

        var localLabel = string.IsNullOrWhiteSpace(config.PrimaryLocalLabel) ? "本地" : config.PrimaryLocalLabel;
        var (_, localPrio) = LookupRule("local", localLabel, config);
        return ("local", localLabel, localPrio);
    }

    internal static bool IsPrivateOrLocalIp(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal)
            {
                return true;
            }

            var b = address.GetAddressBytes();
            // Unique Local Address fc00::/7
            return (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private sealed record CandidatePrefix(VideoFileDescriptor Video, string Prefix, bool IsBaseFallback);

    private static List<CandidatePrefix> BuildCandidatePrefixes(IReadOnlyList<VideoFileDescriptor> videos)
    {
        var list = new List<CandidatePrefix>();
        foreach (var video in videos)
        {
            if (string.IsNullOrWhiteSpace(video.Path))
            {
                continue;
            }

            var fileName = Path.GetFileName(video.Path);
            if (string.IsNullOrEmpty(fileName))
            {
                continue;
            }

            list.Add(new CandidatePrefix(video, fileName, IsBaseFallback: false));

            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (!string.IsNullOrEmpty(stem) && !stem.Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new CandidatePrefix(video, stem, IsBaseFallback: false));
            }

            if (fileName.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(stem))
            {
                var dotIdx = stem.LastIndexOf('.');
                if (dotIdx > 0 && dotIdx < stem.Length - 1)
                {
                    var baseStem = stem[..dotIdx];
                    if (baseStem.Length > 0)
                    {
                        list.Add(new CandidatePrefix(video, baseStem, IsBaseFallback: true));
                    }
                }
            }
        }

        list.Sort((a, b) =>
        {
            var fb = a.IsBaseFallback.CompareTo(b.IsBaseFallback);
            if (fb != 0)
            {
                return fb;
            }

            var len = b.Prefix.Length.CompareTo(a.Prefix.Length);
            if (len != 0)
            {
                return len;
            }

            return string.Compare(a.Video.Id.ToString("N"), b.Video.Id.ToString("N"), StringComparison.Ordinal);
        });

        return list;
    }

    private static bool MatchesPrefix(string baseName, string prefix, out string remainder)
    {
        if (baseName.Equals(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = "";
            return true;
        }

        if (baseName.Length > prefix.Length
            && baseName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Delimiters.Contains(baseName[prefix.Length]))
        {
            remainder = baseName[prefix.Length..];
            return true;
        }

        remainder = "";
        return false;
    }

    private static string ExtractRawLabel(string remainder)
    {
        var s = remainder.Trim();
        while (s.Length > 0 && (s[0] is '.' or '-' or '_' or ' '))
        {
            s = s[1..];
        }

        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '[' && s[^1] == ']') || (s[0] == '(' && s[^1] == ')')))
        {
            s = s[1..^1].Trim();
        }

        return s;
    }

    internal static string NormalizeSourceKey(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return "";
        }

        var trimmed = rawLabel.Trim();
        var strmMatch = StrmPrefixRegex().Match(trimmed);
        if (strmMatch.Success)
        {
            trimmed = strmMatch.Groups[1].Value.Trim();
        }

        return trimmed.ToLowerInvariant();
    }

    private static SourceLabelRule? FindRule(string key, Configuration config)
    {
        foreach (var rule in config.SourceRules)
        {
            if (rule.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return rule;
            }
        }

        return null;
    }

    private static (string DisplayName, int Priority) LookupRule(string key, string rawLabel, Configuration config)
    {
        var rule = FindRule(key, config);
        if (rule is not null)
        {
            var name = string.IsNullOrWhiteSpace(rule.DisplayName) ? (string.IsNullOrWhiteSpace(rawLabel) ? key : rawLabel) : rule.DisplayName;
            return (name, rule.Priority);
        }

        var fallbackName = !string.IsNullOrWhiteSpace(rawLabel) ? rawLabel : "镜像";
        return (fallbackName, 100);
    }
}
