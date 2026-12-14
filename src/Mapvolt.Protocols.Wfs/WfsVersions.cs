using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Mapvolt speaks 2.0.0 only. Negotiation as in OGC 06-121r3, 7.3.2 and D.11.</summary>
internal static class WfsVersions
{
    public const string Served = "2.0.0";

    /// <summary>2.0.2 only corrects the text of 2.0.0, so it is served as 2.0.0 but never announced.</summary>
    private static bool IsServed(string version) => version is Served or "2.0.2";

    /// <summary>
    /// A list wins over VERSION. A version that is none is treated as 1.x: the client cannot know better, and
    /// the advice is the same.
    /// </summary>
    public static void Check(WfsParameters parameters)
    {
        if (parameters.Optional(WfsParameter.AcceptVersions) is { } list)
        {
            if (!list.Split(',').Any(item => IsServed(item.Trim())))
            {
                throw new WfsException(
                    WfsException.VersionNegotiationFailed,
                    null,
                    $"ACCEPTVERSIONS {RequestText.Quote(list)} has no version that this server speaks. "
                        + $"Mapvolt serves WFS {Served}. Add {Served} to the list."
                );
            }
        }
        else if (parameters.Optional(WfsParameter.Version) is { } version && !IsServed(version))
        {
            throw new WfsException(
                WfsException.InvalidParameterValue,
                "version",
                $"Mapvolt serves WFS {Served}. Use version={Served}, typenames= and count=."
            );
        }
    }
}
