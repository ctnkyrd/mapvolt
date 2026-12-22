using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Steps 9 and 10 of a GetFeature: the boxes, then a page or a count, then the answer.</summary>
internal sealed partial class WfsHandler
{
    private async Task SendFeaturesAsync(
        HttpContext context,
        Snapshot snapshot,
        string? client,
        WfsParameters parameters
    )
    {
        var request = _reader.Read(parameters, snapshot, client);
        var layer = request.Type.Layer!; // the reader refuses a layer that is away
        var limits = snapshot.Server.Limits;
        var features = featuresOf(snapshot); // one for the boxes, the page and the count
        var ct = context.RequestAborted;
        try
        {
            var (box, filter) = await ToTableAsync(features, request, layer, limits, ct);
            var address = options.PublicAddress(context, snapshot.Server);
            var (next, previous) = PageLinks.Of(address, context.Request.QueryString.Value, request);
            var layout = new PageLayout(
                layer,
                FeatureTypes.NamespaceOf(snapshot.Server),
                request.Columns,
                request.HasGeometry,
                request.Crs,
                request.StartIndex,
                DateTimeOffset.UtcNow,
                PageLinks.Schema(address, request.Type),
                next,
                previous
            );
            // Data can change at any time, and with rights an answer belongs to one client.
            context.Response.Headers.CacheControl = "no-store";
            if (request.IsHits)
            {
                var matched = await features.CountAsync(layer, box, filter, limits, ct);
                var hits = new ArrayBufferWriter<byte>();
                var type = request.IsJson ? OutputFormats.GeoJson : OutputFormats.Gml;
                if (request.IsJson)
                {
                    new GeoJsonWriter(layout).WriteHits(matched, hits);
                }
                else
                {
                    new GmlWriter(layout).WriteHits(matched, hits);
                }
                await SendAsync(context, type, [hits.WrittenMemory]);
                return;
            }
            IPageWriter writer = request.IsJson ? new GeoJsonWriter(layout) : new GmlWriter(layout);
            var page = new FeatureRequest(
                layer,
                box,
                filter,
                request.Count,
                request.StartIndex,
                [.. request.Columns.Select(column => column.Name)],
                request.Crs.Crs
            );
            using var answer = await features.ReadAsync(page, writer, limits, ct);
            // Before the check below: a page that was written and then refused did hold such values.
            ReportMisfits(snapshot, layer, layout.Columns, writer.Misfits);
            if (request.IsJson && !request.HasPaging && answer.More)
            {
                throw new WfsException(
                    WfsException.InvalidParameterValue,
                    "count",
                    $"Layer {layer.Definition.Name} has more than {request.Count} features here, and a GeoJSON map "
                        + "would not show that some are missing. Ask for a smaller BBOX, or send COUNT and read on "
                        + "with STARTINDEX."
                );
            }
            await SendAsync(context, answer.ContentType, answer.Length, answer.CopyToAsync);
        }
        catch (MapvoltException e) when (e.Kind == ErrorKind.LimitReached)
        {
            throw new WfsException(WfsException.InvalidParameterValue, "count", e.Message);
        }
        catch (MapvoltException e) when (e.Kind == ErrorKind.InvalidParameter && request.Filter is not null)
        {
            // A value of the filter does not fit its column. Without FILTER no value of the client reached the
            // source, so the error is ours and stays a 500.
            throw new WfsException(WfsException.InvalidParameterValue, "filter", e.Message);
        }
        catch (UnwritableFeatureException e)
        {
            var id = FeatureId.Of(layer, e.Key);
            throw e.HasNoPlace
                ? new WfsException(
                    WfsException.InvalidParameterValue,
                    "srsName",
                    $"Feature {id} has no place in {request.Crs.Crs.Id}. Use another SRSNAME, or a BBOX without it."
                )
                : new WfsException(
                    WfsException.OperationProcessingFailed,
                    "GetFeature",
                    $"Feature {id} cannot be written: its geometry is a surface such as a TIN, or has a coordinate "
                        + "that is not a number or is above 1,000,000,000. Ask the operator to correct it."
                );
        }
    }

    /// <summary>One Warning for a layer and column at the 1st, 10th, 100th page and so on. Never a value.</summary>
    private void ReportMisfits(
        Snapshot snapshot,
        CompiledLayer layer,
        ImmutableArray<AttributeColumn> columns,
        ReadOnlySpan<int> misfits
    )
    {
        if (!ReferenceEquals(snapshots.Current, snapshot))
        {
            // A page of a configuration that was replaced while it ran: its counts would start the notes of the old
            // configuration again and push those of the new one out.
            return;
        }
        for (var i = 0; i < misfits.Length; i++)
        {
            if (misfits[i] == 0)
            {
                continue;
            }
            var (pages, values, isDue) = _misfits.Get(snapshot).Add(layer.Definition.Name, columns[i].Name, misfits[i]);
            if (isDue)
            {
                ValuesDidNotFit(
                    layer.Definition.Name,
                    columns[i].Name,
                    ValueForms.NameOf(columns[i].Type),
                    Counted(values, "value"),
                    Counted(pages, "page"),
                    ValueForms.MaxDecimalDigits.ToString("N0", CultureInfo.InvariantCulture)
                );
            }
        }
    }

    /// <summary>"1 value", "3 values".</summary>
    private static string Counted(long number, string noun) =>
        $"{number.ToString("N0", CultureInfo.InvariantCulture)} {noun}{(number == 1 ? "" : "s")}";

    [LoggerMessage(
        LogLevel.Warning,
        "Layer {Layer}, column {Column}: {Values} in {Pages} since the configuration was loaded do not fit the type "
            + "{Type}, which the last inspection found. Clients got null (GeoJSON) or no element (GML) in their "
            + "place, or text for a JSON value that is not valid. If the type of the column changed, restart the "
            + "server to inspect the layer again. A numeric value with more than {Digits} digits before the point "
            + "never fits."
    )]
    private partial void ValuesDidNotFit(
        string layer,
        string column,
        string type,
        string values,
        string pages,
        string digits
    );

    /// <summary>
    /// The box of BBOX, and each box of the filter, in the units of the table. Nothing left of BBOX: the filter
    /// becomes an empty Or, which no row meets; nothing left of a box in the filter: that box becomes one.
    /// </summary>
    private async ValueTask<(Box? Box, RowFilter? Filter)> ToTableAsync(
        FeatureReader features,
        GetFeature request,
        CompiledLayer layer,
        LimitSettings limits,
        CancellationToken ct
    )
    {
        async ValueTask<Box?> MoveAsync(PlacedBox placed) =>
            await features.ToTableAsync(placed.Crs, placed.Box, layer, limits, ct) is not { } box ? null
            : double.IsFinite(box.MinX)
            && double.IsFinite(box.MinY)
            && double.IsFinite(box.MaxX)
            && double.IsFinite(box.MaxY)
            && box.MinX <= box.MaxX
            && box.MinY <= box.MaxY
                ? box
            : throw new InvalidOperationException(
                $"The box of layer {layer.Definition.Name} in {placed.Crs.Id} became {box} in its table."
            );

        if (request.Box is { } placed)
        {
            return await MoveAsync(placed) is { } box ? (box, null) : (null, new Or([]));
        }
        return (null, request.Filter is null ? null : await PlacedBox.ReplaceAllAsync(request.Filter, MoveAsync));
    }
}
