using System.Buffers.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using static Mapvolt.Config.Tests.AccessErrorTests;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The cost of a document full of mistakes stays bounded: the error for an unknown client names at most 10 clients and
/// counts the others, nothing more is worked out once the list of errors is full, and the search for keys stops at the
/// limit of the list. Measured by counts, lengths and allocated bytes of this thread, never by the clock.
/// </summary>
[Trait("Package", "Access")]
public sealed partial class AccessLimitTests
{
    private const int Named = 10;

    private static readonly string Body = Base64Url.EncodeToString(
        Enumerable.Range(0, 32).Select(i => (byte)(i * 5 + 1)).ToArray()
    );

    private static string Team(int i) => $"team_{i:D5}";

    private static string Clients(int count) =>
        "{ " + string.Join(", ", Enumerable.Range(0, count).Select(i => $"{Team(i)}: {{}}")) + " }";

    [GeneratedRegex(@"team_\d{5}")]
    private static partial Regex TeamName();

    // A whole number in the text, with or without group separators, that is not part of a name.
    [GeneratedRegex(@"(?<![\w.,])\d{1,3}(?:[,.   ]\d{3})+(?![\w])|(?<![\w.,])\d+(?![\w])")]
    private static partial Regex Number();

    private static string UnknownClientError(int clients)
    {
        var text = Document(Clients(clients), Layer("roads", "{ public: map, nobody: all }"));
        return ErrorAt(text, "layers.roads.access.nobody", Where(text, "nobody", "access:")).Message;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)] // the boundary: every client is still named
    public void The_unknown_client_error_names_every_client_up_to_ten(int clients)
    {
        var message = UnknownClientError(clients);

        for (var i = 0; i < clients; i++)
        {
            Assert.Contains(Team(i), message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(20_000)]
    public void The_unknown_client_error_names_at_most_ten_clients_and_counts_the_others(int clients)
    {
        var message = UnknownClientError(clients);

        var named = TeamName().Matches(message).Select(m => m.Value).Distinct().Count();
        Assert.True(
            named <= Named,
            $"{named:N0} clients named, at most {Named}: {message[..Math.Min(300, message.Length)]}"
        );
        var numbers = Number()
            .Matches(message)
            .Select(m => long.Parse(new string([.. m.Value.Where(char.IsAsciiDigit)]), CultureInfo.InvariantCulture));
        Assert.Contains((long)(clients - named), numbers);
    }

    /// <summary>
    /// 20,000 clients against 12: the names are all as long, so the two messages differ only in the count of the
    /// others, "19,990" against "2", at most 5 characters.
    /// </summary>
    [Fact]
    public void The_unknown_client_error_does_not_grow_with_the_number_of_clients()
    {
        var few = UnknownClientError(12);
        var many = UnknownClientError(20_000);

        Assert.True(
            many.Length - few.Length <= "19,990".Length - "2".Length,
            $"12 clients: {few.Length:N0} characters; 20,000 clients: {many.Length:N0} characters."
        );
    }

    /// <summary>
    /// 2,000 clients, all named by one layer. A second layer names 100 unknown clients, which fill the list of errors,
    /// and then 400 more names, either unknown or known. Once the list is full an unknown name may cost no more than a
    /// known one: no nearest name, no list of clients, no message. 256 bytes a name leave room for small things such as
    /// a path, and are far below one message of 10 names.
    /// </summary>
    [Fact]
    public void Unknown_clients_after_the_list_of_errors_is_full_cost_nothing_more()
    {
        const int clients = 2_000;
        const int more = 400;
        string Text(string prefix) =>
            Document(
                "{ " + string.Join(", ", Enumerable.Range(0, clients).Select(i => $"c_{i:D4}: {{}}")) + " }",
                Layer(
                    "lakes",
                    "{ public: map, "
                        + string.Join(", ", Enumerable.Range(0, clients).Select(i => $"c_{i:D4}: map"))
                        + " }"
                ),
                Layer(
                    "rivers",
                    "{ "
                        + string.Join(", ", Enumerable.Range(0, ErrorList.Limit).Select(i => $"x_{i:D4}: map"))
                        + ", "
                        + string.Join(", ", Enumerable.Range(0, more).Select(i => $"{prefix}_{i:D4}: map"))
                        + " }"
                )
            );
        var unknown = Text("y");
        var known = Text("c");
        Assert.Equal(known.Length, unknown.Length);

        var (knownBytes, unknownBytes) = Allocated(known, unknown, out var knownResult, out var unknownResult);

        Assert.Equal(ErrorList.Limit, knownResult.Errors.Length);
        Assert.Equal(ErrorList.Limit + 1, unknownResult.Errors.Length); // the last line says the rest is not listed
        Assert.True(
            unknownBytes - knownBytes < more * 256,
            $"{more} unknown names after the limit allocated {unknownBytes - knownBytes:N0} bytes more than {more} known ones."
        );
    }

    /// <summary>
    /// One comment line with 4,000 keys, against the same line with 101 keys and 3,899 near-misses (<c>mvk1-</c>).
    /// After 100 keys the list is full, so the other keys cost nothing: not 16 bytes a key.
    /// </summary>
    [Fact]
    public void The_search_for_keys_stops_when_the_list_of_errors_is_full()
    {
        const int keys = 4_000;
        string Text(int real) =>
            "# "
            + string.Concat(Enumerable.Range(0, keys).Select(i => (i < real ? "mvk1_" : "mvk1-") + Body + " "))
            + "\n"
            + Valid;
        var all = Text(keys);
        var few = Text(ErrorList.Limit + 1);

        var (fewBytes, allBytes) = Allocated(few, all, out var fewResult, out var allResult);

        Assert.All(allResult.Errors.Take(ErrorList.Limit), e =>
            Assert.Contains("revoke", e.Message, StringComparison.Ordinal)
        );
        Assert.Equal(ErrorList.Limit + 1, allResult.Errors.Length);
        Assert.Equal(ErrorList.Limit + 1, fewResult.Errors.Length);
        Assert.True(
            allBytes - fewBytes < (keys - ErrorList.Limit - 1) * 16,
            $"{keys - ErrorList.Limit - 1:N0} keys after the limit allocated {allBytes - fewBytes:N0} bytes."
        );
    }

    /// <summary>
    /// Bytes allocated by this thread for a cheap and a costly text, the smallest of five pairs after one pair to warm up.
    /// Tiered compilation swaps methods for optimised code while the test runs, at a moment no test controls, and
    /// optimised code allocates less (a step of about 500,000 bytes here). The costly text is therefore always measured
    /// right after the cheap one: a swap can only make it look cheaper, never costlier, and the difference stays a fact
    /// about the code. The other order failed when the swap came between the two texts.
    /// </summary>
    private static (long Cheap, long Costly) Allocated(
        string cheap,
        string costly,
        out ParseResult cheapResult,
        out ParseResult costlyResult
    )
    {
        cheapResult = ConfigurationDocument.Parse(cheap);
        costlyResult = ConfigurationDocument.Parse(costly);
        var least = (Cheap: long.MaxValue, Costly: long.MaxValue);
        for (var pair = 0; pair < 5; pair++)
        {
            least.Cheap = Math.Min(least.Cheap, Bytes(cheap));
            least.Costly = Math.Min(least.Costly, Bytes(costly));
        }

        return least;
    }

    private static long Bytes(string text)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        ConfigurationDocument.Parse(text);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
