using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed partial class Binder
{
    private static readonly string[] LayerKeys =
    [
        "title",
        "abstract",
        "source",
        "table",
        "geometry",
        "srid",
        "key",
        "filter",
        "extent",
        "services",
        "properties",
        "refresh",
        "overview",
        "access",
        "styles",
    ];

    /// <summary>
    /// What every layer has until the document can say more: public, with everything. Frozen, so all layers share it.
    /// </summary>
    private static readonly FrozenDictionary<string, LayerRights> EveryoneMayDoAll =
        FrozenDictionary.ToFrozenDictionary(
            [KeyValuePair.Create(LayerDefinition.Public, LayerRights.All)],
            StringComparer.Ordinal
        );

    private ImmutableArray<LayerModel> BindLayers(Section section, HashSet<string> sourceNames, Clients? clients)
    {
        var result = ImmutableArray.CreateBuilder<LayerModel>();
        foreach (var entry in section.Entries)
        {
            var name = entry.Key.Value;
            var path = $"layers.{Display.Clip(name)}";
            var nameOk = CheckName(entry.Key, path, "layer");
            if (BindLayer(name, entry.Key.At, entry.Value, path, sourceNames, clients) is { } layer && nameOk)
            {
                result.Add(layer);
            }
        }

        return result.ToImmutable();
    }

    private LayerModel? BindLayer(
        string name,
        Position at,
        Node node,
        string path,
        HashSet<string> sourceNames,
        Clients? clients
    )
    {
        if (Open(node, path, LayerKeys) is not { } section)
        {
            return null;
        }

        var uses = new List<ColumnUse>();

        var title = name;
        if (section.Get("title") is { } titleNode)
        {
            title = ReadText(titleNode, section.PathOf("title"), "the title of the layer") ?? title;
        }

        var layerAbstract = "";
        if (section.Get("abstract") is { } abstractNode)
        {
            layerAbstract = ReadText(
                abstractNode,
                section.PathOf("abstract"),
                "a description of the layer",
                allowLineBreaks: true
            ) ?? layerAbstract;
        }

        var source = ReadSourceName(section, sourceNames);
        var table = Required(section, "table", "the table as name or schema.name", ReadTable);

        string? geometry = null;
        if (section.Get("geometry") is { } geometryNode)
        {
            geometry = ReadColumn(geometryNode, section.PathOf("geometry"));
        }

        int? srid = null;
        if (section.Get("srid") is { } sridNode)
        {
            srid = (int?)ReadInt(sridNode, section.PathOf("srid"), 1, 999_999, "an EPSG code");
        }

        var key = ImmutableArray<string>.Empty;
        if (section.Get("key") is { } keyNode)
        {
            ReadUniqueColumns(keyNode, section.PathOf("key"), out key, uses, "one column or a list of columns", 1);
        }

        RowFilter? filter = null;
        if (section.Get("filter") is { } filterNode)
        {
            filter = BindFilter(filterNode, section.PathOf("filter"), uses);
        }

        Box? extent = null;
        if (section.Get("extent") is { } extentNode)
        {
            extent = ReadExtent(extentNode, section.PathOf("extent"));
        }

        var services = LayerServices.Wms | LayerServices.Wfs;
        if (section.Get("services") is { } servicesNode)
        {
            services = ReadServices(servicesNode, section.PathOf("services")) ?? services;
        }

        ImmutableArray<string>? properties = null;
        if (section.Get("properties") is { } propertiesNode)
        {
            ReadUniqueColumns(
                propertiesNode,
                section.PathOf("properties"),
                out var columns,
                uses,
                "a list of columns",
                0
            );
            properties = columns;
        }

        TimeSpan? refresh = null;
        if (section.Get("refresh") is { } refreshNode)
        {
            refresh = ReadDuration(
                refreshNode,
                section.PathOf("refresh"),
                TimeSpan.FromMinutes(1),
                TimeSpan.FromDays(366),
                "6h"
            );
        }

        var overview = OverviewMode.Auto;
        int? finest = null;
        if (section.Get("overview") is { } overviewNode)
        {
            (overview, finest) = ReadOverview(overviewNode, section.PathOf("overview"));
        }

        var access = BindAccess(section, clients, services);

        var styles = section.Get("styles") is { } stylesNode
            ? BindStyles(stylesNode, section.PathOf("styles"), uses)
            : [];

        var definition = new LayerDefinition(
            name,
            title,
            layerAbstract,
            source ?? "",
            table ?? "",
            geometry,
            srid,
            key,
            filter,
            extent,
            services,
            properties,
            refresh,
            overview,
            finest,
            access
        )
        {
            StyleConditions = ConditionsOf(styles),
        };
        return new LayerModel(definition, at, styles, [.. uses]);
    }

    /// <summary>
    /// The <c>when</c> of every rule of every style, in the order of the document. A rule without <c>when</c> is left
    /// out. The place of a rule counts all rules of its style.
    /// </summary>
    private static ImmutableArray<StyleCondition> ConditionsOf(ImmutableArray<StyleModel> styles)
    {
        var conditions = ImmutableArray.CreateBuilder<StyleCondition>();
        foreach (var style in styles)
        {
            for (var i = 0; i < style.Rules.Length; i++)
            {
                if (style.Rules[i].When is { } when)
                {
                    conditions.Add(new StyleCondition(style.Name, i, when));
                }
            }
        }

        return conditions.ToImmutable();
    }

    private T? Required<T>(Section section, string key, string expects, Func<Node, string, T?> read)
    {
        if (section.Get(key) is { } node)
        {
            return read(node, section.PathOf(key));
        }

        errors.Add(
            section.At,
            section.PathOf(key),
            $"{section.PathOf(key)}: missing. Write {expects}, for example `{key}: ...`."
        );
        return default;
    }

    private string? ReadSourceName(Section section, HashSet<string> sourceNames)
    {
        var path = section.PathOf("source");
        if (section.Get("source") is not { } node)
        {
            errors.Add(section.At, path, $"{path}: missing. Write the name of a source from `sources`.");
            return null;
        }

        if (ReadText(node, path, "the name of a source") is not { } name)
        {
            return null;
        }

        if (sourceNames.Contains(name))
        {
            return name;
        }

        var nearest = Display.Nearest(name, sourceNames);
        var advice =
            nearest is not null ? $"Did you mean \"{nearest}\"?"
            : sourceNames.Count == 0 ? "The document defines no source: add one under `sources`."
            : $"Sources of this document: {Display.Join(sourceNames.Order(StringComparer.Ordinal))}.";
        Bad(node, path, "is not a source of this document", advice);
        return null;
    }

    private Box? ReadExtent(Node node, string path)
    {
        var items = ReadList(node, path, "four numbers: minimum x, minimum y, maximum x, maximum y", 4, 4);
        if (items is null)
        {
            return null;
        }

        var values = new double[4];
        var ok = true;
        for (var i = 0; i < 4; i++)
        {
            var number = ReadNumber(
                items[i],
                $"{path}[{i}]",
                -1e15,
                false,
                1e15,
                "a coordinate in the units of the table"
            );
            ok &= number is not null;
            values[i] = number ?? 0;
        }

        if (!ok)
        {
            return null;
        }

        if (values[0] >= values[2] || values[1] >= values[3])
        {
            errors.Add(
                node.At,
                path,
                $"{path}: the box has no area. Write the minimum x and y first, then the larger maximum x and y, east first."
            );
            return null;
        }

        return new Box(values[0], values[1], values[2], values[3]);
    }

    private LayerServices? ReadServices(Node node, string path)
    {
        var items = ReadList(node, path, "wms, wfs or both", 1, 2);
        if (items is null)
        {
            return null;
        }

        var result = LayerServices.None;
        for (var i = 0; i < items.Count; i++)
        {
            if (
                ReadEnum(items[i], $"{path}[{i}]", [("wms", LayerServices.Wms), ("wfs", LayerServices.Wfs)])
                is not { } service
            )
            {
                continue;
            }

            if (result.HasFlag(service))
            {
                Bad(items[i], $"{path}[{i}]", "appears twice", "Name each service once.");
            }

            result |= service;
        }

        return result;
    }

    private (OverviewMode, int?) ReadOverview(Node node, string path)
    {
        if (node is MappingNode)
        {
            if (Open(node, path, ["finest"]) is { } section)
            {
                if (section.Get("finest") is { } finestNode)
                {
                    return ReadInt(finestNode, section.PathOf("finest"), 0, 24, "a map level") is { } level
                        ? (OverviewMode.Fixed, (int)level)
                        : (OverviewMode.Auto, null);
                }

                errors.Add(
                    node.At,
                    section.PathOf("finest"),
                    $"{section.PathOf("finest")}: missing. Write `overview: {{ finest: 12 }}` or `auto` or `off`."
                );
            }

            return (OverviewMode.Auto, null);
        }

        return (
            ReadEnum(node, path, [("auto", OverviewMode.Auto), ("off", OverviewMode.Off)]) ?? OverviewMode.Auto,
            null
        );
    }
}
