using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed record RuleModel(
    RowFilter? When,
    double FromScale,
    double ToScale,
    Rgba? Fill,
    Stroke? Line,
    Symbol? Symbol
);

internal sealed record StyleModel(string Name, float Opacity, ImmutableArray<RuleModel> Rules);

internal enum UseKind
{
    /// <summary>The column must exist (key, properties).</summary>
    Exists,
    IsNull,
    Compare,
}

/// <summary>A place in the document that names a column. The compiler checks it against what the source found.</summary>
internal sealed record ColumnUse(
    string Column,
    string Path,
    Position At, // the name of the column
    UseKind Kind,
    CompareOperator Operator,
    object? Value,
    Position ValueAt = default // the value that is compared with it
);

internal sealed record LayerModel(
    LayerDefinition Definition,
    Position At,
    ImmutableArray<StyleModel> Styles,
    ImmutableArray<ColumnUse> Uses
);

internal sealed record DocumentModel(
    ServerSettings Server,
    ImmutableArray<Position> CrsPositions,
    ImmutableArray<SourceDefinition> Sources,
    ImmutableArray<Position> SourcePositions, // the name of each source, in the order of Sources
    ImmutableArray<LayerModel> Layers,
    ImmutableArray<string> Clients // in the order of the document; empty: no key is ever needed
);
