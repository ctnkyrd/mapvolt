using System.Collections.Immutable;
using System.Net;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed partial class Binder
{
    public static readonly LimitSettings DefaultLimits = new(
        Deadline: TimeSpan.FromSeconds(10),
        LiveRows: 2_000_000,
        WaitingBytes: 128L << 20,
        PageFeatures: 10_000,
        PictureSide: null
    );

    private (ServerSettings Server, ImmutableArray<Position> CrsPositions) BindServer(Section section)
    {
        var title = "Mapvolt";
        Uri? publicUrl = null;
        var proxies = ImmutableArray<IPNetwork>.Empty;
        var cors = ImmutableArray<string>.Empty;
        var crs = ImmutableArray<string>.Empty;
        var crsPositions = ImmutableArray<Position>.Empty;

        if (section.Get("title") is { } titleNode)
        {
            title = ReadText(titleNode, "server.title", "the title of the service") ?? title;
        }

        if (section.Get("public_url") is { } urlNode)
        {
            publicUrl = ReadAbsoluteUrl(urlNode, "server.public_url");
        }

        if (section.Get("trusted_proxies") is { } proxiesNode)
        {
            proxies = ReadNetworks(proxiesNode, "server.trusted_proxies");
        }

        if (section.Get("cors") is { } corsNode)
        {
            cors = ReadOrigins(corsNode, "server.cors");
        }

        if (section.Get("crs") is { } crsNode)
        {
            (crs, crsPositions) = ReadCrsList(crsNode, "server.crs");
        }

        return (new ServerSettings(title, publicUrl, proxies, cors, crs, null, DefaultLimits), crsPositions);
    }

    private ImmutableArray<IPNetwork> ReadNetworks(Node node, string path)
    {
        var items = ReadList(node, path, "addresses or ranges", 0, 1000);
        var result = ImmutableArray.CreateBuilder<IPNetwork>();
        for (var i = 0; items is not null && i < items.Count; i++)
        {
            var itemPath = $"{path}[{i}]";
            if (ReadText(items[i], itemPath, "an address or range such as 10.0.0.0/8") is not { } text)
            {
                continue;
            }

            if (text.Contains('/') && IPNetwork.TryParse(text, out var network))
            {
                result.Add(network);
            }
            else if (!text.Contains('/') && IPAddress.TryParse(text, out var address))
            {
                result.Add(
                    new IPNetwork(
                        address,
                        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128
                    )
                );
            }
            else
            {
                Bad(
                    items[i],
                    itemPath,
                    "is not an address range",
                    "Write an address or a range with the network address first, such as 10.0.0.0/8 or fd00::/8."
                );
            }
        }

        return result.ToImmutable();
    }

    private ImmutableArray<string> ReadOrigins(Node node, string path)
    {
        var items = ReadList(node, path, "origins", 0, 1000);
        var result = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; items is not null && i < items.Count; i++)
        {
            var itemPath = $"{path}[{i}]";
            if (ReadText(items[i], itemPath, "an origin such as \"https://app.example.org\", or \"*\"") is not { } text)
            {
                continue;
            }

            if (text != "*" && !OriginPattern().IsMatch(text))
            {
                Bad(
                    items[i],
                    itemPath,
                    "is not an origin",
                    "Write scheme and host, with the port if there is one, and no path or final slash, for example \"https://app.example.org\". Or write \"*\" for every origin."
                );
            }
            else if (result.Contains(text))
            {
                Bad(items[i], itemPath, "appears twice", "Name each origin once.");
            }
            else
            {
                result.Add(text);
            }
        }

        if (result.Contains("*") && result.Count > 1)
        {
            errors.Add(
                node.At,
                path,
                $"{path}: \"*\" allows every origin, so other entries have no meaning. Keep only \"*\" or only the origins."
            );
        }

        return result.ToImmutable();
    }

    private (ImmutableArray<string>, ImmutableArray<Position>) ReadCrsList(Node node, string path)
    {
        var items = ReadList(node, path, "coordinate systems", 0, 100);
        var result = ImmutableArray.CreateBuilder<string>();
        var positions = ImmutableArray.CreateBuilder<Position>();
        for (var i = 0; items is not null && i < items.Count; i++)
        {
            var itemPath = $"{path}[{i}]";
            if (ReadText(items[i], itemPath, "a coordinate system such as \"EPSG:5254\"") is not { } text)
            {
                continue;
            }

            if (!CrsPattern().IsMatch(text))
            {
                Bad(
                    items[i],
                    itemPath,
                    "is not a coordinate system",
                    "Write EPSG: and the code, for example \"EPSG:5254\"."
                );
            }
            else if (result.Contains(text))
            {
                Bad(items[i], itemPath, "appears twice", "Name each coordinate system once.");
            }
            else
            {
                result.Add(text);
                positions.Add(items[i].At);
            }
        }

        return (result.ToImmutable(), positions.ToImmutable());
    }

    [GeneratedRegex(@"^https?://[^\s/?#@]+\z")]
    private static partial Regex OriginPattern();

    [GeneratedRegex(@"^EPSG:[1-9][0-9]{0,5}\z")]
    private static partial Regex CrsPattern();

    // ---- limits ----

    private LimitSettings BindLimits(Section section)
    {
        var limits = DefaultLimits;
        if (section.Get("deadline") is { } deadline)
        {
            limits = limits with
            {
                Deadline = ReadDuration(
                    deadline,
                    "limits.deadline",
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMinutes(10),
                    "10s"
                ) ?? limits.Deadline,
            };
        }

        if (section.Get("live_rows") is { } liveRows)
        {
            limits = limits with
            {
                LiveRows = (int)(
                    ReadInt(liveRows, "limits.live_rows", 1, 100_000_000, "a number of rows") ?? limits.LiveRows
                ),
            };
        }

        if (section.Get("waiting_bytes") is { } waiting)
        {
            limits = limits with
            {
                WaitingBytes = ReadSize(waiting, "limits.waiting_bytes", 1L << 10, 64L << 30) ?? limits.WaitingBytes,
            };
        }

        if (section.Get("page_features") is { } page)
        {
            limits = limits with
            {
                PageFeatures = (int)(
                    ReadInt(page, "limits.page_features", 1, 1_000_000, "a number of features") ?? limits.PageFeatures
                ),
            };
        }

        if (
            section.Get("picture_side") is { } side
            && ReadInt(side, "limits.picture_side", 16, 4096, "a number of pixels") is { } pixels
        )
        {
            limits = limits with { PictureSide = (int)pixels };
        }

        return limits;
    }
}
