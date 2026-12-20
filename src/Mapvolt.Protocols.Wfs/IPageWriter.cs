using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>A writer of one page that also tells what it did not write as the type of the column.</summary>
internal interface IPageWriter : IFeatureWriter
{
    /// <summary>
    /// For each column of the layout, how many values of the page did not have the form of the column's type. Read it
    /// after the page was written.
    /// </summary>
    ReadOnlySpan<int> Misfits { get; }
}
