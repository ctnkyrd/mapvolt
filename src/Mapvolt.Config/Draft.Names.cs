using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mapvolt.Config;

public static partial class Draft
{
    // Latin letters outside ASCII, each group behind what stands for it. A fixed table, because string.Normalize does
    // nothing without ICU, and names must be the same on every machine.
    private static readonly FrozenDictionary<char, string> Ascii = (
        "A:ÀÁÂÃÄÅĀĂĄ AE:Æ C:ÇĆĈĊČ D:ÐĎĐ E:ÈÉÊËĒĔĖĘĚ G:ĜĞĠĢ H:ĤĦ I:ÌÍÎÏĨĪĬĮİ IJ:Ĳ J:Ĵ K:Ķ L:ĹĻĽĿŁ N:ÑŃŅŇŊ "
        + "O:ÒÓÔÕÖØŌŎŐ OE:Œ R:ŔŖŘ S:ŚŜŞŠ T:ŢŤŦ Th:Þ U:ÙÚÛÜŨŪŬŮŰŲ W:Ŵ Y:ÝŶŸ Z:ŹŻŽ "
        + "a:àáâãäåāăą ae:æ c:çćĉċč d:ðďđ e:èéêëēĕėęě g:ĝğġģ h:ĥħ i:ìíîïĩīĭįı ij:ĳ j:ĵ k:ķĸ l:ĺļľŀł n:ñńņňŉŋ "
        + "o:òóôõöøōŏő oe:œ r:ŕŗř s:śŝşšſ ss:ß t:ţťŧ th:þ u:ùúûüũūŭůűų w:ŵ y:ýÿŷ z:źżž"
    )
        .Split(' ')
        .Select(group => group.Split(':'))
        .SelectMany(group => group[1].Select(letter => KeyValuePair.Create(letter, group[0])))
        .ToFrozenDictionary();

    /// <summary>
    /// The name of each layer: the table, with the schema in front unless it is <c>public</c>. A name that is taken
    /// gets a number, in the order of the layers. A name never has the form of an access key.
    /// </summary>
    public static string[] LayerNames(ImmutableArray<DraftLayer> layers)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal); // where the search for a free one goes on

        string Free(string name)
        {
            if (!taken.Contains(name))
            {
                return name;
            }

            var number = numbers.GetValueOrDefault(name, 2);
            while (taken.Contains($"{name}_{number}"))
            {
                number++;
            }

            numbers[name] = number;
            return $"{name}_{number}";
        }

        var names = new string[layers.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var (schema, table) = (layers[i].Schema, layers[i].Table);
            var name = schema == "public" ? Clean(table) : $"{Clean(schema)}_{Clean(table)}";
            name = Free(char.IsAsciiDigit(name[0]) ? "_" + name : name);
            // The whole name counts: the parts, a space that became _ or a number can make the form of a key.
            names[i] = KeyForm.Find(name).Any() ? Free("layer") : name;
            taken.Add(names[i]);
        }

        return names;
    }

    private static string Clean(string part)
    {
        var letters = new StringBuilder(part.Length);
        foreach (var rune in part.EnumerateRunes())
        {
            if (
                Rune.GetUnicodeCategory(rune)
                is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark
                    or UnicodeCategory.EnclosingMark
            )
            {
                continue;
            }

            var ascii = rune.IsBmp ? Ascii.GetValueOrDefault((char)rune.Value) : null;
            letters.Append(ascii ?? rune.ToString());
        }

        // Signs at an end are dropped. Inside, hyphens stay and every other run of signs becomes one _.
        var name = SignRun()
            .Replace(SignsAtAnEnd().Replace(letters.ToString(), ""), run =>
                run.ValueSpan.ContainsAnyExcept('-') ? "_" : run.Value
            );
        return name.Any(char.IsAsciiLetterOrDigit) ? name : "layer";
    }

    [GeneratedRegex(@"[^A-Za-z0-9_]+")]
    private static partial Regex SignRun();

    [GeneratedRegex(@"^[^A-Za-z0-9_]+|[^A-Za-z0-9_]+\z")]
    private static partial Regex SignsAtAnEnd();
}
