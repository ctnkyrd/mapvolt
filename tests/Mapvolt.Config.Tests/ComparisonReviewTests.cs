using System.Collections.Immutable;
using System.Reflection;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ComparisonDocs;

namespace Mapvolt.Config.Tests;

/// <summary>Limits, borders of units, large gaps and the safety net for new keys.</summary>
[Trait("Package", "Comparison")]
public sealed class ComparisonReviewTests
{
    private const string RulesOfA = "layers.a.styles.default.rules";
    private const string CannotSay = "changed, but this text cannot say how.";

    // ---- maxLines ----

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Fewer_lines_than_one_are_refused_and_the_error_names_the_number(int maxLines)
    {
        var changes = Compare(Layers(("a", "table: t")), Layers(("a", "table: u")));

        foreach (var some in new[] { changes, [] })
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
                DocumentComparison.Describe(some, 0, maxLines)
            );
            Assert.Equal("maxLines", error.ParamName);
            Assert.Contains($"{maxLines}", error.Message);
            Assert.Contains("at least 1", error.Message);
        }
    }

    // ---- units ----

    /// <summary>Both sides of every border between two units, and the ends of the allowed range.</summary>
    [Theory]
    [InlineData("100ms", "100ms")]
    [InlineData("999ms", "999ms")]
    [InlineData("1000ms", "1s")]
    [InlineData("1001ms", "1001ms")]
    [InlineData("59s", "59s")]
    [InlineData("60s", "1m")]
    [InlineData("61s", "61s")]
    [InlineData("60001ms", "60001ms")]
    [InlineData("600000ms", "10m")]
    public void A_deadline_at_the_border_of_a_unit(string written, string shown)
    {
        var line = Only("limits: { deadline: 7s }\n", $"limits: {{ deadline: {written} }}\n");

        Assert.Equal($"limits.deadline 7s -> {shown}", line.Rest);
    }

    [Theory]
    [InlineData("59m", "59m")]
    [InlineData("60m", "1h")]
    [InlineData("61m", "61m")]
    [InlineData("23h", "23h")]
    [InlineData("24h", "1d")]
    [InlineData("25h", "25h")]
    [InlineData("1440m", "1d")]
    [InlineData("1441m", "1441m")]
    [InlineData("86400001ms", "86400001ms")]
    [InlineData("366d", "366d")]
    public void A_refresh_at_the_border_of_a_unit(string written, string shown)
    {
        var line = Assert.Single(
            Statements(Describe(Layers(("a", "table: t")), Layers(("a", $"table: t, refresh: {written}"))))
        );

        Assert.Equal($"refresh (not set) -> {shown}", line.Rest);
    }

    [Theory]
    [InlineData("1024", "1KB")]
    [InlineData("1025", "1025B")]
    [InlineData("1023KB", "1023KB")]
    [InlineData("1048575", "1048575B")]
    [InlineData("1048576", "1MB")]
    [InlineData("1025KB", "1025KB")]
    [InlineData("1023MB", "1023MB")]
    [InlineData("1073741823", "1073741823B")]
    [InlineData("1048576KB", "1GB")]
    [InlineData("1025MB", "1025MB")]
    [InlineData("64GB", "64GB")]
    public void A_size_at_the_border_of_a_unit(string written, string shown)
    {
        var line = Only("limits: { waiting_bytes: 7MB }\n", $"limits: {{ waiting_bytes: {written} }}\n");

        Assert.Equal($"limits.waiting_bytes 7MB -> {shown}", line.Rest);
    }

    private static Statement Only(string before, string after) =>
        Assert.Single(Statements(Describe(Head + before, Head + after)));

    // ---- large gaps ----

    /// <summary>
    /// No rule has an equal one. With the same condition they are paired in order, with another condition and the same
    /// look too, and with another condition and another look not at all. Every rule of both documents is named exactly
    /// once, and the order of the pairs stays.
    /// </summary>
    [Theory]
    [InlineData(300, 250)]
    [InlineData(250, 300)]
    [InlineData(1, 1000)]
    [InlineData(1000, 1)]
    [InlineData(100, 100)]
    [InlineData(101, 100)]
    [InlineData(100, 101)]
    [InlineData(1000, 1000)]
    public void Without_equal_rules_every_rule_is_named_once(int before, int after)
    {
        static string[] Some(int count, int condition, string end) =>
            [
                .. Enumerable
                    .Range(0, count)
                    .Select(i => $"{{ when: {{ c: {condition + i} }}, fill: \"#{i:x4}{end}\" }}"),
            ];

        var old = Rules(Some(before, 0, "aa"));
        Assert.Equal(Math.Min(before, after), Pairs(old, Rules(Some(after, 0, "bb"))));
        Assert.Equal(Math.Min(before, after), Pairs(old, Rules(Some(after, 5000, "aa"))));
        Assert.Equal(0, Pairs(old, Rules(Some(after, 5000, "bb"))));

        int Pairs(string one, string other)
        {
            static int Number(DocumentChange c) => int.Parse(c.Path[(c.Path.IndexOf('[') + 1)..c.Path.IndexOf(']')]);
            var changes = Compare(one, other);
            var added = changes.Where(c => c.Kind == ChangeKind.Added).Select(Number).ToList();
            var removed = changes.Where(c => c.Kind == ChangeKind.Removed).Select(Number).ToList();
            var pairs = changes
                .Where(c => c.Kind == ChangeKind.Changed)
                .Select(c => (Now: Number(c), Was: c.OldRule ?? Number(c)))
                .Distinct()
                .ToList();
            Assert.Equal(Enumerable.Range(0, after), added.Concat(pairs.Select(p => p.Now)).Order());
            Assert.Equal(Enumerable.Range(0, before), removed.Concat(pairs.Select(p => p.Was)).Order());
            Assert.Equal(pairs.OrderBy(p => p.Now).Select(p => p.Was), pairs.Select(p => p.Was).Order());
            return pairs.Count;
        }
    }

    /// <summary>
    /// Every rule got another column in its condition and kept its look, so each is compared with itself.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(1000)]
    public void Any_number_of_rules_keep_their_partner_by_their_look(int count)
    {
        static string[] Some(int count, string column) =>
            [.. Enumerable.Range(1, count).Select(i => $"{{ when: {{ {column}: {i} }}, fill: \"#{i:x6}\" }}")];

        var changes = Compare(Rules(Some(count, "kod")), Rules(Some(count, "code")));

        Assert.All(changes, c => Assert.Equal((ChangeKind.Changed, (int?)null), (c.Kind, c.OldRule)));
        Assert.Equal(2 * count, changes.Length);
    }

    /// <summary>
    /// One rule inserted at the top is one line, also when every other rule changed. The step from 100 to 101
    /// rules must not turn "stroke.width" of each rule into another condition of each rule.
    /// </summary>
    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(999)]
    public void A_new_rule_on_top_is_one_added_rule_when_all_others_got_another_width(int count)
    {
        static string Rule(int code, int width) =>
            $"{{ when: {{ code: {code} }}, fill: \"#{code:x6}\", stroke: {{ color: \"#604020\", width: {width} }} }}";
        string[] before = [.. Enumerable.Range(1, count).Select(i => Rule(i, 1))];
        string[] after = [Rule(5000, 2), .. Enumerable.Range(1, count).Select(i => Rule(i, 2))];

        var changes = Compare(Rules(before), Rules(after));

        Assert.Equal((ChangeKind.Added, $"{RulesOfA}[0]"), (changes[0].Kind, changes[0].Path));
        Assert.Equal(
            Enumerable.Range(1, count).Select(i => $"{RulesOfA}[{i}].stroke.width"),
            changes.Skip(1).Select(c => c.Path)
        );
    }

    // ---- the safety net for a key that is added later ----

    /// <summary>
    /// What an operator reads if a part changed and no key of it shows how. No such document should exist, so the line
    /// is made by hand.
    /// </summary>
    [Theory]
    [InlineData("server", "", "  ~ server  ")]
    [InlineData("server", "server", "  ~ server  ")]
    [InlineData("source city", "sources.city", "  ~ source city  ")]
    [InlineData("a", "layers.a", "  ~ a  ")]
    [InlineData("a", RulesOfA + "[1]", "  ~ a  style \"default\", rule 2 (was 1): ")]
    public void A_change_that_no_key_explains_is_one_line_that_says_so(string subject, string path, string start)
    {
        var changes = new Changes { Subject = subject };
        changes.Guard(0, path, path.EndsWith(']') ? 0 : null);

        Assert.Equal(
            start + CannotSay + " This is a defect of Mapvolt: please report it.",
            Assert.Single(Body(DocumentComparison.Describe(changes.ToImmutable(), 0)))
        );
    }

    [Fact]
    public void The_safety_net_adds_nothing_to_a_part_that_is_explained()
    {
        var changes = new Changes { Subject = "a" };
        changes.Guard(0, "layers.a");
        Assert.Equal(1, changes.Count);

        changes.Guard(0, "layers.a");
        Assert.Equal(1, changes.Count);

        changes.Guard(1, "layers.a");
        Assert.Equal(2, changes.Count);
    }

    /// <summary>
    /// <see cref="Flat"/> takes these records apart by position, so a new positional member does not compile there. A
    /// property in the body of a record is not part of that, and the comparison would miss it without a word.
    /// </summary>
    [Theory]
    [InlineData(typeof(ServerSettings))]
    [InlineData(typeof(LimitSettings))]
    [InlineData(typeof(SourceDefinition))]
    [InlineData(typeof(LayerDefinition))]
    [InlineData(typeof(StyleModel))]
    [InlineData(typeof(RuleModel))]
    [InlineData(typeof(Stroke))]
    [InlineData(typeof(Symbol))]
    public void Every_property_of_a_record_that_is_taken_apart_is_positional(Type record)
    {
        var deconstruct = Assert.Single(record.GetMethods(), m => m.Name == "Deconstruct");

        Assert.Equal(
            deconstruct.GetParameters().Select(p => p.Name!).Order(),
            Members(record).Except(_shownAnotherWay.Where(m => m.Record == record).Select(m => m.Member))
        );
    }

    /// <summary>
    /// Members in the body of a record that the comparison does not need, because it shows the same content in another
    /// place. Each one needs a test that pins that the two cannot drift apart, so this list is no way to make a new
    /// member pass unseen.
    /// </summary>
    private static readonly (Type Record, string Member)[] _shownAnotherWay =
    [
        // Repeats the `when` of the styles, which the comparison shows rule by rule. The design carries it beside the
        // styles so that a source can check it at inspection; leaving it out here follows from that and weakens no
        // check of the comparison. The test
        // StyleConditionTests.The_conditions_of_all_rules_of_all_styles_reach_the_definition_in_the_order_of_the_document
        // pins that the Binder fills it from the same styles and that it agrees with the compiled conditions.
        (typeof(LayerDefinition), nameof(LayerDefinition.StyleConditions)),
    ];

    /// <summary>
    /// The comparison reads these by name, so the compiler says nothing about a new member, positional or not. If this
    /// test fails: show the new member in the comparison first, then add it here.
    /// </summary>
    [Theory]
    [InlineData(typeof(DocumentModel), "Clients, CrsPositions, Layers, Server, SourcePositions, Sources")]
    [InlineData(typeof(LayerModel), "At, Definition, Styles, Uses")]
    [InlineData(typeof(Compare), "Column, Operator, Value")]
    [InlineData(typeof(AnyOf), "Column, Values")]
    [InlineData(typeof(IsNull), "Column")]
    [InlineData(typeof(AllOf), "Items")]
    [InlineData(typeof(Box), "MaxX, MaxY, MinX, MinY")]
    [InlineData(typeof(Rgba), "A, B, G, R")]
    public void A_record_that_is_read_by_name_has_no_member_the_comparison_does_not_know(Type record, string members) =>
        Assert.Equal(members.Split(", "), Members(record));

    /// <summary>The kinds that only a WFS filter has. No document can write them.</summary>
    private static readonly RowFilter[] _onlyInRequests =
    [
        new Or([new IsNull("a")]),
        new Not(new IsNull("a")),
        new Like("a", "b%", true),
        new InBox(new Box(0, 0, 1, 1)),
    ];

    /// <summary>A new kind of condition would throw, and a new operator would be shown as "lte".</summary>
    [Fact]
    public void There_is_no_kind_of_condition_and_no_operator_the_comparison_does_not_know()
    {
        Assert.Equal(
            ["AllOf", "AnyOf", "Compare", "IsNull"],
            typeof(RowFilter)
                .Assembly.GetTypes()
                .Where(t => t.BaseType == typeof(RowFilter))
                .Except(_onlyInRequests.Select(f => f.GetType()))
                .Select(t => t.Name)
                .Order()
        );
        Assert.All(_onlyInRequests, f => Assert.Throws<ArgumentOutOfRangeException>(() => Canonical.Filter(f)));
        Assert.Equal(
            ["Equal", "Greater", "GreaterOrEqual", "Less", "LessOrEqual", "NotEqual"],
            Enum.GetNames<CompareOperator>().Order()
        );
    }

    private static IEnumerable<string> Members(Type record) =>
        record.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order();
}
