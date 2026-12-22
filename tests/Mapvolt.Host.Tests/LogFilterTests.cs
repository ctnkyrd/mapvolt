using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// No line that the program writes holds a key: the filter masks <c>mvk1_</c> and what follows it, in every line of the
/// host and of the framework, and in the lines of the command line on the error stream. The text around a key stays.
/// </summary>
public sealed partial class LogFilterTests
{
    private static readonly TestKey K = TestKey.Make(new Random(8801));
    private static readonly TestKey L = TestKey.Make(new Random(8802));

    /// <summary>A key, or what is left of one: the prefix and one character of the alphabet of keys after it.</summary>
    [GeneratedRegex("mvk1_[A-Za-z0-9_-]")]
    private static partial Regex KeyLike();

    /// <summary>The line holds nothing of the key: no prefix with a character after it, no six characters of its rest.</summary>
    private static void HoldsNoKey(string line, params TestKey[] keys)
    {
        Assert.False(KeyLike().IsMatch(line), $"A key is in the line: {line}");
        foreach (var key in keys)
        {
            var rest = key.Key[AccessKey.Prefix.Length..];
            for (var i = 0; i + 6 <= rest.Length; i++)
            {
                Assert.False(
                    line.Contains(rest.Substring(i, 6), StringComparison.Ordinal),
                    $"Part of a key is in the line: {line}"
                );
            }
        }
    }

    public static TheoryData<string> Categories =>
        [
            "Mapvolt.Host.AccessStep",
            "Mapvolt.Host.KeyFile",
            "Mapvolt.Host.SnapshotLoader",
            "Microsoft.AspNetCore.Server.Kestrel",
            "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware",
            "Microsoft.Hosting.Lifetime",
            LineLoggerProvider.ListeningCategory,
            "Npgsql.Connection",
        ];

    [Theory]
    [MemberData(nameof(Categories))]
    public void Every_category_masks_a_key_in_the_message_and_keeps_the_text_around_it(string category)
    {
        var provider = new LineLoggerProvider(Secrets.None, TextWriter.Null);
        (string Message, string[] Kept)[] cases =
        [
            ($"before {K.Key} after", ["before ", " after"]),
            ($"{K.Key} at the start", [" at the start"]),
            ($"at the end {K.Key}", ["at the end "]),
            ($"/wms?LAYERS=roads&key={K.Key}&STYLES=", ["/wms?LAYERS=roads&key=", "&STYLES="]),
            ($"path /srv/{K.Key}/keys", ["path /srv/", "/keys"]),
            ($"\"{K.Key}\", '{L.Key}'", ["\"", "\", '", "'"]),
            ($"two {K.Key},{L.Key}.", ["two ", ","]),
            ($"longer {K.Key}AbC-_9 end", ["longer ", " end"]),
            ($"cut mvk1_{K.Key[5..20]} end", ["cut ", " end"]),
            ($"Bearer {K.Key}", ["Bearer "]),
        ];

        foreach (var (message, kept) in cases)
        {
            foreach (var level in new[] { LogLevel.Information, LogLevel.Warning, LogLevel.Error })
            {
                var line = provider.Format(DateTimeOffset.UnixEpoch, level, category, message, null);

                HoldsNoKey(line, K, L);
                foreach (var text in kept)
                {
                    Assert.Contains(text, line, StringComparison.Ordinal);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Categories))]
    public void A_key_in_an_exception_at_any_depth_is_masked(string category)
    {
        var provider = new LineLoggerProvider(Secrets.None, TextWriter.Null);
        var error = new InvalidOperationException(
            $"outer {K.Key}",
            new AggregateException(new IOException($"inner {L.Key}"), new FormatException(K.Key))
        );

        var line = provider.Format(DateTimeOffset.UnixEpoch, LogLevel.Error, category, "A request failed.", error);

        HoldsNoKey(line, K, L);
        Assert.Contains("A request failed.", line, StringComparison.Ordinal);
        Assert.Contains("outer ", line, StringComparison.Ordinal);
        Assert.Contains("inner ", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// A person pastes a key where a path, a command or an address belongs. The refusal must not repeat it. Wrong use ends
    /// with 64 (section 1.4 of the specification); a document that cannot be read with 1.
    /// </summary>
    [Theory]
    [InlineData(1, "serve", "--data-dir", "/nonexistent-mapvolt/data", "--config", "/nonexistent-mapvolt/{key}.yaml")]
    [InlineData(64, "{key}")]
    [InlineData(64, "--{key}")]
    [InlineData(64, "--listen", "{key}")]
    [InlineData(64, "serve", "--listen", "{key}:8080x")]
    public async Task The_command_line_writes_no_key_on_its_error_stream(int code, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await Cli.RunAsync([.. args.Select(a => a.Replace("{key}", K.Key))], output, error);

        Assert.Equal(code, exit);
        Assert.NotEqual("", error.ToString().Trim());
        HoldsNoKey(error.ToString(), K);
        HoldsNoKey(output.ToString(), K);
    }

    /// <summary>
    /// The program as it runs: a key in the path of the file of keys, in every place of a request, and in a document path.
    /// Nothing it writes holds the key, and the lines that name the path are still written. The answers of the host itself
    /// hold no key either; the error texts of the WMS and the WFS quote a name of LAYERS or TYPENAMES, which is their
    /// module's matter.
    /// </summary>
    [Fact]
    public async Task The_running_program_writes_no_key_on_its_output_or_its_error_stream()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("mapvolt-log-filter-").FullName;
        try
        {
            var keys = Path.Combine(folder, K.Key, "keys");
            await using var host = await HostProcess.StartAsync(
                "version: 1\n",
                new Dictionary<string, string> { [KeyFile.Variable] = keys }
            );

            string[] targets =
            [
                "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities&key=" + K.Key,
                "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=" + K.Key,
                "/wfs?SERVICE=WFS&REQUEST=GetFeature&TYPENAMES=" + K.Key,
                "/" + K.Key,
                "/health/ready?" + K.Key,
            ];
            foreach (var target in targets)
            {
                foreach (var authorization in new[] { "Bearer " + K.Key, AccessHost.Basic(K), "Token " + K.Key })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, target);
                    request.Headers.TryAddWithoutValidation("Authorization", authorization);
                    using var answer = await host.Client.SendAsync(request, ct);
                    if (
                        !target.StartsWith("/wms", StringComparison.Ordinal)
                        && !target.StartsWith("/wfs", StringComparison.Ordinal)
                    )
                    {
                        HoldsNoKey(await answer.Content.ReadAsStringAsync(ct), K);
                    }
                }
            }
            var all = await host.StopAsync();

            Assert.Contains("MAPVOLT_KEYS", all, StringComparison.Ordinal);
            foreach (var line in all.Split('\n'))
            {
                HoldsNoKey(line, K);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
