using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>The sentences of section 8 of the specification. Clients show them to people.</summary>
internal static class Texts
{
    /// <summary>The client reads the same sentence whatever the cause. <see cref="ServerLoad"/> counts it.</summary>
    public static MapvoltException Busy(string cause) =>
        new(ErrorKind.Busy, "The server is busy.") { Data = { ["cause"] = cause } };

    public static MapvoltException Deadline(TimeSpan limit) =>
        new(
            ErrorKind.Busy,
            Invariant($"The map was not finished within {limit.TotalSeconds:0.###} seconds. Try again, or zoom in.")
        );

    public static MapvoltException DeadlineWithRows(TimeSpan limit, long rows) =>
        new(
            ErrorKind.LimitReached,
            Invariant(
                $"{rows:N0} features read, then the time limit of one map ({limit.TotalSeconds:0.###} seconds) was reached. Zoom in, or ask the operator for a scale range."
            )
        );

    public static MapvoltException WaitingRows(string layer, long rows, long limit) =>
        new(
            ErrorKind.LimitReached,
            Invariant(
                $"Layer {layer}: {rows:N0} features read, then the memory limit of one map ({Size(limit)}) was reached. Zoom in, or ask the operator for a scale range."
            )
        );

    /// <summary>
    /// The projection gives only the reason. The advice here is about poles, so another cause of this kind needs a
    /// text of its own. The reason stays the inner error: that gives the map a line in the log and the client an id.
    /// </summary>
    public static MapvoltException Incomplete(string layer, Crs map, MapvoltException reason)
    {
        var offer =
            map.Id == "EPSG:3857" ? "" : " A map in EPSG:3857 helps only if the whole shape is that close to the pole.";
        return new(
            ErrorKind.InvalidParameter,
            $"Layer {layer} cannot be drawn completely: {reason.Message}.{offer} Leave this layer out or look at an "
                + "area away from the pole. Ask the operator to check the log.",
            reason
        );
    }

    public static MapvoltException Rows(string layer, long limit) =>
        new(
            ErrorKind.LimitReached,
            Invariant(
                $"This map contains more than {limit:N0} features, most of them in layer {layer}. Zoom in, or ask the operator for a scale range."
            )
        );

    public static MapvoltException Picture(PixelSize size, int side) =>
        new(
            ErrorKind.LimitReached,
            Invariant(
                $"A picture of {size.Width} x {size.Height} pixels needs more memory than this server has for maps. Ask for at most {side} x {side} pixels."
            )
        );

    public static MapvoltException Memory(long limit) =>
        new(ErrorKind.LimitReached, $"The request needs more memory than the limit of {Size(limit)}. Ask for less.");

    public static MapvoltException Page(long limit) =>
        new(
            ErrorKind.LimitReached,
            $"This page needs more than {Size(limit)}. Ask for fewer features with COUNT, or ask the operator to lower limits.page_features."
        );

    public static MapvoltException PageDeadline(TimeSpan limit) =>
        new(
            ErrorKind.Busy,
            Invariant(
                $"The page was not finished within {limit.TotalSeconds:0.###} seconds. Try again, or ask for fewer features with COUNT."
            )
        );

    public static MapvoltException CountDeadline(TimeSpan limit) =>
        new(
            ErrorKind.Busy,
            Invariant(
                $"The features were not counted within {limit.TotalSeconds:0.###} seconds. Try again, or ask for a smaller BBOX."
            )
        );

    /// <summary>The configuration counts 1 MB as 1,048,576 bytes, the shares are decimal. Both read as MB.</summary>
    public static string Size(long bytes)
    {
        foreach (var unit in (ReadOnlySpan<long>)[1L << 20, 1_000_000])
        {
            if (bytes >= unit && bytes % unit == 0)
            {
                return Invariant($"{bytes / unit:N0} MB");
            }
        }
        return bytes >= 100_000 ? Invariant($"{bytes / 1e6:N1} MB") : Invariant($"{bytes:N0} bytes");
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
