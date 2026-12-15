using System.Globalization;
using System.Text;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;
using static Mapvolt.Protocols.Wfs.FilterTerms;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// One reading of FILTER. It walks the XML once and keeps the open elements in a list, never on the call stack, so a
/// filter of 10,000 levels needs no deep stack. The tree is built from the inside out; the limits are checked as each
/// node is made, so they count the tree that comes out.
/// </summary>
internal sealed class FilterParser(FeatureType type, AnswerCrs? requested, IProjection projection, string features)
{
    private const int MaxCharacters = 1 << 20;
    private const int MaxTerms = 1_000;

    /// <summary>As the deepest filter of the source: the top is level 0, a test at level 32 is allowed.</summary>
    private const int MaxDepth = 32;

    private const string NotWellFormed = "FILTER is not well-formed XML, or has a DOCTYPE";

    private readonly Scopes _scopes = new(new NameTable());
    private readonly List<Frame> _frames = [];
    private readonly StringBuilder _text = new();
    private int _open;
    private int _terms;
    private RowFilter? _result;

    private Frame Top => _frames[_open - 1];

    public RowFilter Read(string xml)
    {
        if (xml.Length > MaxCharacters)
        {
            throw Invalid(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"FILTER has {xml.Length:N0} characters; at most {MaxCharacters:N0} (1 MB) are allowed."
                )
            );
        }
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(
                new StringReader(xml),
                settings,
                new XmlParserContext(_scopes.NameTable, _scopes, null, XmlSpace.None)
            );
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        Open(reader);
                        if (reader.IsEmptyElement)
                        {
                            Close();
                        }
                        break;
                    case XmlNodeType.EndElement:
                        Close();
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        Text(reader.Value, whitespace: false);
                        break;
                    case XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                        Text(reader.Value, whitespace: true);
                        break;
                }
            }
        }
        catch (XmlException e)
        {
            // The message of the exception repeats the input, so only its place is passed on.
            throw _scopes.Missing is { } prefix
                ? Parsing(
                    $"FILTER uses the prefix {RequestText.Quote(prefix)} without declaring it. Add xmlns:fes=\"{Fes}\" for the filter and xmlns:gml=\"{Gml}\" for an Envelope."
                )
                : Parsing(
                    e.LineNumber > 0
                        ? $"{NotWellFormed}: line {e.LineNumber}, position {e.LinePosition}."
                        : $"{NotWellFormed}."
                );
        }
        return _result ?? throw Parsing($"{NotWellFormed}.");
    }

    private void Open(XmlReader reader)
    {
        var (space, name) = (reader.NamespaceURI, reader.LocalName);
        var kind = KindOf(space, name);
        if (_open == 0)
        {
            Push(kind == FilterKind.Filter ? FilterKind.Filter : throw Parsing(NotVersion2), "Filter", null);
            return;
        }
        var parent = Top;
        if (kind is not { } known || !Accepts(parent.Kind, known))
        {
            throw Refused(space, name, kind, parent);
        }
        var joined = known == parent.Kind && known is FilterKind.And or FilterKind.Or;
        var frame = Push(known, name, joined ? parent.Owner ?? parent : null);
        if (known is FilterKind.Compare or FilterKind.Like)
        {
            frame.MatchCase = MatchCase(reader.GetAttribute("matchCase"));
            (frame.Wild, frame.Single, frame.Escape) = (
                reader.GetAttribute("wildCard"),
                reader.GetAttribute("singleChar"),
                reader.GetAttribute("escapeChar")
            );
        }
        frame.SrsName = known == FilterKind.Envelope ? reader.GetAttribute("srsName") : null;
        _text.Clear();
    }

    private static WfsException Refused(string space, string name, FilterKind? kind, Frame parent) =>
        (space, name) switch
        {
            (Fes, "PropertyName") => Parsing(
                "FILTER uses PropertyName, which belongs to an older version. Use ValueReference."
            ),
            (Gml31, "Envelope") => Parsing($"FILTER has an Envelope of GML 3.1. Use xmlns:gml=\"{Gml}\"."),
            _ when parent.Kind is FilterKind.Reference or FilterKind.Literal or FilterKind.Corner => Parsing(
                $"FILTER has an element inside {parent.Name}, which holds only text."
            ),
            (Fes, _) when kind is null => NotSupported(
                $"FILTER uses {RequestText.Quote(name)}, which is not supported. Use comparisons, PropertyIsLike, PropertyIsBetween, PropertyIsNull, And, Or, Not and BBOX."
            ),
            _ when kind is null => Parsing(
                $"FILTER uses {RequestText.Quote(name)} of a namespace that does not belong there. Use {Fes} for the filter and {Gml} for an Envelope."
            ),
            _ => Parsing($"FILTER has {name} inside {parent.Name}, where it does not belong."),
        };

    /// <summary>Text belongs only in a value, a name or a corner; elsewhere only the spaces of XML may stand.</summary>
    private void Text(string value, bool whitespace)
    {
        if (_open == 0)
        {
            return;
        }
        if (Top.Kind is FilterKind.Reference or FilterKind.Literal or FilterKind.Corner)
        {
            _text.Append(value);
        }
        else if (!whitespace && value.AsSpan().IndexOfAnyExcept(White) >= 0)
        {
            throw Parsing($"FILTER has text inside {Top.Name}, where only elements belong.");
        }
    }

    private void Close()
    {
        var frame = _frames[--_open];
        switch (frame.Kind)
        {
            case FilterKind.Filter:
                _result = frame.Items.Count == 1 ? frame.Items[0] : throw Needs(frame.Kind, frame.Name);
                break;
            case FilterKind.Reference:
                Referenced(_text.ToString().Trim(White), Top);
                break;
            case FilterKind.Literal:
                (Top.Literal, Top.Literals, Top.LiteralFirst) = (
                    _text.ToString(),
                    Top.Literals + 1,
                    Top.LiteralFirst || Top.References == 0
                );
                break;
            case FilterKind.Lower or FilterKind.Upper:
                Bound(frame, Top);
                break;
            case FilterKind.Corner:
                Corner(frame.Name == "lowerCorner", Top);
                break;
            case FilterKind.Envelope:
                if (frame.Lower is null || frame.Upper is null || Top.Box is not null)
                {
                    throw frame.Upper is null ? Needs(frame.Kind, frame.Name) : Needs(Top.Kind, Top.Name);
                }
                Top.Box = FilterTerms.Box(type, requested, projection, frame.SrsName, frame.Lower, frame.Upper);
                break;
            case FilterKind.Bbox:
                Add(frame.Box ?? throw Needs(frame.Kind, frame.Name), 0, term: true);
                break;
            case FilterKind.Null:
                Add(new IsNull(PropertyOf(frame).Name), 0, term: true);
                break;
            case FilterKind.Compare:
                Compared(frame);
                break;
            case FilterKind.Like:
                var like = Comparable(PropertyOf(frame, literals: 1));
                Add(
                    like.Type == AttributeType.Text
                        ? new Like(
                            like.Name,
                            Pattern(frame.Literal!, frame.Wild, frame.Single, frame.Escape),
                            frame.MatchCase
                        )
                        : throw Invalid(
                            $"PropertyIsLike in FILTER works on text only, and property '{like.Name}' is no text."
                        ),
                    0,
                    term: true
                );
                break;
            case FilterKind.Between:
                Between(frame);
                break;
            case FilterKind.Not:
                Add(
                    new Not(frame.Items.Count == 1 ? frame.Items[0] : throw Needs(frame.Kind, frame.Name)),
                    frame.Height + 1,
                    term: false
                );
                break;
            default:
                Joined(frame);
                break;
        }
    }

    /// <summary>And in And, Or in Or: the items are already in the outer list. Otherwise the list becomes a node.</summary>
    private void Joined(Frame frame)
    {
        if (frame.Count == 0)
        {
            throw Needs(frame.Kind, frame.Name);
        }
        if (frame.Owner is not null)
        {
            Top.Count++;
            return;
        }
        RowFilter node = frame.Kind == FilterKind.And ? new AllOf([.. frame.Items]) : new Or(Lists(frame.Items));
        Add(node, frame.Height + 1, term: false);
    }

    /// <summary>A name is checked when it is read, so the first wrong name is the one in the error.</summary>
    private void Referenced(string name, Frame parent)
    {
        parent.References++;
        if (parent.Kind != FilterKind.Bbox)
        {
            parent.Property = Find(name)
                ?? throw Invalid($"Layer {type.Definition.Name} has no property {RequestText.Quote(name)}.");
            return;
        }
        if (parent.References > 1 || parent.Box is not null)
        {
            throw Needs(parent.Kind, parent.Name);
        }
        if (Find(name) is not { Type: null })
        {
            throw Invalid(
                $"BBOX in FILTER can only test the geometry of layer {type.Definition.Name}: name '{type.Geometry}' or no property."
            );
        }
    }

    /// <summary>Any prefix bound to the namespace of the features counts as <c>mapvolt:</c>, also one never declared.</summary>
    private Property? Find(string name)
    {
        var colon = name.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return type.Find(name);
        }
        var space = _scopes.Peek(name[..colon]);
        return space == features ? type.Find($"{FeatureTypes.Prefix}:{name[(colon + 1)..]}")
            : space is null ? type.Find(name)
            : null;
    }

    private static void Bound(Frame frame, Frame between)
    {
        var lower = frame.Kind == FilterKind.Lower;
        if (frame.Literals != 1 || (lower ? between.Lower : between.Upper) is not null)
        {
            throw frame.Literals != 1 ? Needs(frame.Kind, frame.Name) : Needs(between.Kind, between.Name);
        }
        (between.Lower, between.Upper) = lower ? (frame.Literal, between.Upper) : (between.Lower, frame.Literal);
    }

    private void Corner(bool lower, Frame envelope)
    {
        if (envelope.Upper is not null || (lower ? envelope.Lower is not null : envelope.Lower is null))
        {
            throw Needs(envelope.Kind, envelope.Name);
        }
        (envelope.Lower, envelope.Upper) = lower ? (_text.ToString(), null) : (envelope.Lower, _text.ToString());
    }

    private void Compared(Frame frame)
    {
        if (frame.References + frame.Literals == 2 && frame.References != 1)
        {
            var two = frame.References == 2 ? "two properties" : "two literals";
            throw NotSupported($"FILTER compares {two} in {frame.Name}. Compare a property with a literal.");
        }
        var property = Comparable(PropertyOf(frame, literals: 1));
        var operation = OperatorOf(frame.Name, frame.LiteralFirst);
        if (property.Type != AttributeType.Text || frame.MatchCase)
        {
            Add(new Compare(property.Name, operation, Value(property, frame.Literal!)), 0, term: true);
            return;
        }
        var like = new Like(property.Name, Escaped(frame.Literal!), MatchCase: false);
        switch (operation)
        {
            case CompareOperator.Equal:
                Add(like, 0, term: true);
                break;
            case CompareOperator.NotEqual:
                Add(new Not(like), 1, term: true);
                break;
            default:
                throw NotSupported(
                    $"FILTER orders text without case in {frame.Name}, which is not supported. Remove matchCase=\"false\"."
                );
        }
    }

    private void Between(Frame frame)
    {
        if (frame.Lower is null || frame.Upper is null)
        {
            throw Needs(frame.Kind, frame.Name);
        }
        var property = Comparable(PropertyOf(frame));
        var (from, to) = (Value(property, frame.Lower), Value(property, frame.Upper));
        Add(
            new AllOf([
                new Compare(property.Name, CompareOperator.GreaterOrEqual, from),
                new Compare(property.Name, CompareOperator.LessOrEqual, to),
            ]),
            1,
            term: true
        );
    }

    private static Property PropertyOf(Frame frame, int literals = 0) =>
        frame.References == 1 && frame.Literals == literals && frame.Property is { } property
            ? property
            : throw Needs(frame.Kind, frame.Name);

    /// <summary>Puts a node into the list of the open container and checks both limits on the tree that comes out.</summary>
    private void Add(RowFilter node, int height, bool term)
    {
        if (term && ++_terms > MaxTerms)
        {
            throw Invalid(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"FILTER has {_terms:N0} terms or more; at most {MaxTerms:N0} are allowed. A term is a comparison, PropertyIsLike, PropertyIsBetween, PropertyIsNull or BBOX."
                )
            );
        }
        if (height > MaxDepth)
        {
            throw Invalid($"FILTER has a condition {height} levels below the top; at most {MaxDepth} are allowed.");
        }
        var parent = Top;
        parent.Count++;
        var list = parent.Owner ?? parent;
        list.Items.Add(node);
        list.Height = Math.Max(list.Height, height);
    }

    private Frame Push(FilterKind kind, string name, Frame? owner)
    {
        if (_open == _frames.Count)
        {
            _frames.Add(new Frame());
        }
        var frame = _frames[_open++];
        frame.Reset(kind, name, owner);
        return frame;
    }

    /// <summary>One open element. The frames are kept and used again at the same level.</summary>
    private sealed class Frame
    {
        public FilterKind Kind;
        public string Name = "";

        /// <summary>The frame whose list takes the items: set for And directly in And and Or directly in Or.</summary>
        public Frame? Owner;

        public readonly List<RowFilter> Items = [];
        public int Height;
        public int Count;
        public int References;
        public int Literals;
        public bool LiteralFirst;
        public bool MatchCase;
        public Property? Property;
        public PlacedBox? Box;
        public string? Literal;
        public string? Lower;
        public string? Upper;
        public string? Wild;
        public string? Single;
        public string? Escape;
        public string? SrsName;

        public void Reset(FilterKind kind, string name, Frame? owner)
        {
            (Kind, Name, Owner) = (kind, name, owner);
            Items.Clear();
            (Height, Count, References, Literals, LiteralFirst, MatchCase) = (0, 0, 0, 0, false, true);
            (Property, Box, Literal, Lower, Upper) = (null, null, null, null, null);
        }
    }

    /// <summary>The namespaces in scope. It notes the first prefix that the reader asked for and did not find.</summary>
    private sealed class Scopes(XmlNameTable names) : XmlNamespaceManager(names)
    {
        public string? Missing { get; private set; }

        public override string? LookupNamespace(string prefix)
        {
            var space = base.LookupNamespace(prefix);
            if (space is null)
            {
                Missing ??= prefix;
            }
            return space;
        }

        /// <summary>For the prefix in a ValueReference: looks without taking notes.</summary>
        public string? Peek(string prefix) => base.LookupNamespace(prefix);
    }
}
