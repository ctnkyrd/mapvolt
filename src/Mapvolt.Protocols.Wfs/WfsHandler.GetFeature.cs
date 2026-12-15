using System.Buffers;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;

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
        var ct = context.RequestAborted;
        try
        {
            var (box, filter) = await ToTableAsync(request, layer, limits, ct);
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
            IFeatureWriter writer = request.IsJson ? new GeoJsonWriter(layout) : new GmlWriter(layout);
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

    /// <summary>
    /// The box of BBOX, and each box of the filter, in the units of the table. Nothing left of BBOX: the filter
    /// becomes an empty Or, which no row meets; nothing left of a box in the filter: that box becomes one.
    /// </summary>
    private async ValueTask<(Box? Box, RowFilter? Filter)> ToTableAsync(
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
