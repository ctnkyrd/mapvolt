using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>The table of codes in section 13 of the specification, in both versions.</summary>
public sealed class ErrorTests
{
    /// <summary>Change of a working GetMap, code, and words the text must contain.</summary>
    public static TheoryData<string, string, string, string> WrongMaps =>
        new()
        {
            // missing or empty
            { "LAYERS", "", "MissingParameterValue", "LAYERS" },
            { "{CRS}", "", "MissingParameterValue", "{CRS}=EPSG:3857" },
            { "BBOX", "", "MissingParameterValue", "BBOX=" },
            { "WIDTH", "", "MissingParameterValue", "from 1 to 4096" },
            { "HEIGHT", "", "MissingParameterValue", "HEIGHT" },
            { "FORMAT", "", "MissingParameterValue", "FORMAT=image/png" },
            // cannot be read, above a limit, no area
            { "WIDTH", "WIDTH=0", "InvalidParameterValue", "WIDTH '0'" },
            { "WIDTH", "WIDTH=-5", "InvalidParameterValue", "from 1 to 4096" },
            { "WIDTH", "WIDTH=4097", "InvalidParameterValue", "from 1 to 4096" },
            { "HEIGHT", "HEIGHT=99999999999999999999", "InvalidParameterValue", "from 1 to 4096" },
            { "HEIGHT", "HEIGHT=200.5", "InvalidParameterValue", "whole number" },
            { "HEIGHT", "HEIGHT=200&HEIGHT=201", "InvalidParameterValue", "more than once" },
            { "LAYERS", "LAYERS=parcels&layers=roads", "InvalidParameterValue", "'parcels' and 'roads'" },
            { "BBOX", "BBOX=1,2,3", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=1,2,3,4,5", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=1,2,3,x", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=1,2,3,", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=0,0, 1,1", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=1;2;3;4", "InvalidParameterValue", "decimal point" },
            { "BBOX", "BBOX=0,0,NaN,1", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=0,0,Infinity,1", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=0,0,1e999,1", "InvalidParameterValue", "four numbers" },
            { "BBOX", "BBOX=5,0,5,1", "InvalidParameterValue", "no area" },
            { "BBOX", "BBOX=0,0,1,0", "InvalidParameterValue", "no area" },
            { "BBOX", "BBOX=1,0,0,1", "InvalidParameterValue", "minimum east, minimum north" },
            { "BBOX", "BBOX=-1e308,0,1e308,1", "InvalidParameterValue", "too large" },
            { "BBOX", "BBOX=0,0,1,1e307", "InvalidParameterValue", "too large" },
            { "BBOX", "BBOX=3200000,4800000,3200000.0000000005,4800001", "InvalidParameterValue", "0.01 mm" },
            { "BBOX", "BBOX=3200000,4800000,3200001,4800000.000000001", "InvalidParameterValue", "0.01 mm" },
            { "BBOX", "BBOX=0,0,1e-320,1", "InvalidParameterValue", "too small for 400 x 200 pixels" },
            { "STYLES", "STYLES=default,default", "InvalidParameterValue", "STYLES has 2 entries, but LAYERS has 1" },
            { "", "TRANSPARENT=yes", "InvalidParameterValue", "TRUE or FALSE" },
            { "", "BGCOLOR=ffffff", "InvalidParameterValue", "0xRRGGBB" },
            { "", "BGCOLOR=0xfffff", "InvalidParameterValue", "0xRRGGBB" },
            { "", "BGCOLOR=0x-12345", "InvalidParameterValue", "0xRRGGBB" },
            { "", "BGCOLOR=0Xffffff", "InvalidParameterValue", "0xRRGGBB" },
            { "SERVICE", "SERVICE=WFS", "InvalidParameterValue", "SERVICE=WMS" },
            // names
            { "LAYERS", "LAYERS=Parcels", "LayerNotDefined", "'Parcels'" },
            { "LAYERS", "LAYERS=parcels,,roads", "LayerNotDefined", "''" },
            { "LAYERS", "LAYERS=hidden", "LayerNotDefined", "GetCapabilities" }, // WFS only
            { "STYLES", "STYLES=Outline", "StyleNotDefined", "layer parcels" },
            { "{CRS}", "{CRS}=EPSG:4326", "Invalid{CRS}", "Use one of: EPSG:3857" },
            { "{CRS}", "{CRS}=epsg:3857", "Invalid{CRS}", "EPSG:3857" },
            { "{CRS}", "{CRS}=urn:ogc:def:crs:EPSG::3857", "Invalid{CRS}", "EPSG:3857" },
            { "FORMAT", "FORMAT=image/jpeg", "InvalidFormat", "FORMAT=image/png" },
            { "FORMAT", "FORMAT=image/png; mode=8bit", "InvalidFormat", "FORMAT=image/png" },
            // operations
            { "REQUEST", "", "OperationNotSupported", "REQUEST=GetMap" },
            { "REQUEST", "REQUEST=GetFeatureInfo", "OperationNotSupported", "'GetFeatureInfo'" },
            { "REQUEST", "REQUEST=GetLegendGraphic", "OperationNotSupported", "'GetLegendGraphic'" },
        };

    [Theory]
    [MemberData(nameof(WrongMaps))]
    public async Task A_wrong_map_gets_its_code_and_a_text_that_helps_in_both_versions(
        string removed,
        string added,
        string code,
        string words
    )
    {
        await using var server = TestServer.Start();
        foreach (var (query, crs) in new[] { (Samples.Map130, "CRS"), (Samples.Map111, "SRS") })
        {
            string Fill(string text) => text.Replace("{CRS}", crs, StringComparison.Ordinal);
            var kept = query
                .Split('&')
                .Where(p => !p.StartsWith(Fill(removed) + "=", StringComparison.Ordinal) || removed.Length == 0);

            var (actual, text) = await server.GetErrorAsync(string.Join('&', kept.Append(Fill(added))));

            Assert.Equal(Fill(code), actual);
            Assert.Contains(Fill(words), text, StringComparison.Ordinal);
            Assert.Null(server.Renderer.Last);
        }
    }

    /// <summary>The name came with 1.3.0 (OGC 06-042, annex B). What 1.1.1 refuses, its text must not offer either.</summary>
    [Theory]
    [InlineData(Samples.Map111, "SRS=CRS:84", "InvalidSRS", "Use one of: EPSG:3857, EPSG:4326.")]
    [InlineData(Samples.Map111, "SRS=EPSG:5254", "InvalidSRS", "Use one of: EPSG:3857, EPSG:4326.")]
    [InlineData(Samples.Map130, "CRS=EPSG:5254", "InvalidCRS", "Use one of: EPSG:3857, EPSG:4326, CRS:84.")]
    public async Task CRS_84_is_neither_accepted_nor_named_in_1_1_1(string query, string asked, string code, string end)
    {
        await using var server = TestServer.Start();
        Crs[] published = [FakeProjection.Mercator, FakeProjection.Wgs84, FakeProjection.Crs84];
        server.Snapshots.Current = Samples.WithCrs(Samples.Snapshot(), published);

        var (actual, text) = await server.GetErrorAsync(
            query.Replace($"{asked[..3]}=EPSG:3857", asked, StringComparison.Ordinal)
        );

        Assert.Equal(code, actual);
        Assert.EndsWith(end, text, StringComparison.Ordinal);
        Assert.Null(server.Renderer.Last);
    }

    [Fact]
    public async Task More_than_50_layers_or_a_very_long_box_are_refused_before_they_are_read()
    {
        await using var server = TestServer.Start();

        var (code, text) = await server.GetErrorAsync(
            Samples.Map130.Replace("LAYERS=parcels", "LAYERS=" + new string(',', 50), StringComparison.Ordinal)
        );
        Assert.Equal("InvalidParameterValue", code);
        Assert.Contains("51 layers. The limit is 50", text, StringComparison.Ordinal);

        (code, text) = await server.GetErrorAsync(
            Samples.Map130.Replace("BBOX=", "BBOX=" + new string('0', 600), StringComparison.Ordinal)
        );
        Assert.Equal("InvalidParameterValue", code);
        Assert.Contains("The limit is 512", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "MissingParameterValue", "VERSION=1.3.0 with CRS")]
    [InlineData("", "MissingParameterValue", "VERSION=1.1.1 with SRS")]
    [InlineData("1.3", "InvalidParameterValue", "'1.3'")]
    [InlineData("1.1.0", "InvalidParameterValue", "'1.1.0'")]
    public async Task A_map_without_a_known_version_is_refused(string? version, string code, string words)
    {
        await using var server = TestServer.Start();
        var query = Samples.Map130.Replace(
            "&VERSION=1.3.0",
            version is null ? "" : $"&VERSION={version}",
            StringComparison.Ordinal
        );

        var (actual, text) = await server.GetErrorAsync(query);

        Assert.Equal(code, actual);
        Assert.Contains(words, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Samples.Map130, "CRS=", "SRS=", "CRS is missing")]
    [InlineData(Samples.Map111, "SRS=", "CRS=", "SRS is missing")]
    public async Task The_crs_parameter_of_the_other_version_counts_as_missing(
        string query,
        string right,
        string wrong,
        string words
    )
    {
        await using var server = TestServer.Start();

        var (code, text) = await server.GetErrorAsync(query.Replace(right, wrong, StringComparison.Ordinal));

        Assert.Equal("MissingParameterValue", code);
        Assert.Contains(words, text, StringComparison.Ordinal);
        Assert.Contains("belongs to the other version", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ErrorKind.LimitReached, 200, "InvalidParameterValue")]
    [InlineData(ErrorKind.Busy, 503, null)]
    [InlineData(ErrorKind.SourceUnavailable, 503, null)]
    public async Task Errors_of_the_renderer_keep_their_text(ErrorKind kind, int status, string? code)
    {
        await using var server = TestServer.Start();
        const string Sentence = "Layer parcels: 1,043,000 features read. Zoom in.";
        foreach (var query in new[] { Samples.Map130, Samples.Map111 })
        {
            server.Renderer.Before = _ => throw new MapvoltException(kind, Sentence);
            Assert.Equal((code, Sentence), await server.GetErrorAsync(query, status));

            // The cause goes to the log under the id that the answer shows.
            server.Renderer.Before = _ =>
                throw new MapvoltException(kind, Sentence, new TimeoutException("text of the driver"));
            var (_, text) = await server.GetErrorAsync(query, status);
            Assert.StartsWith(Sentence + " Request id: ", text, StringComparison.Ordinal);
            var id = text[(text.LastIndexOf(' ') + 1)..];
            Assert.Contains(server.Log.Lines, line =>
                line.Level == LogLevel.Warning
                && line.Text.Contains(id, StringComparison.Ordinal)
                && line.Text.Contains("text of the driver", StringComparison.Ordinal)
            );
        }
    }

    /// <summary>The Engine found a shape near a pole. The cause is there, so the client can give the operator an id.</summary>
    [Theory]
    [InlineData(Samples.Map130)]
    [InlineData(Samples.Map111)]
    public async Task A_shape_near_a_pole_is_told_with_a_request_id_and_one_line_for_each_failed_map(string query)
    {
        await using var server = TestServer.Start();
        const string Sentence = "Layer parcels cannot be drawn completely. Ask the operator to check the log.";
        server.Renderer.Before = _ =>
            throw new MapvoltException(
                ErrorKind.InvalidParameter,
                Sentence,
                new MapvoltException(ErrorKind.InvalidParameter, "a line reaches within 1 degree of a pole")
            );
        var ids = new List<string>();
        for (var map = 0; map < 3; map++)
        {
            var (code, text) = await server.GetErrorAsync(query);

            Assert.Equal("InvalidParameterValue", code);
            Assert.StartsWith(Sentence + " Request id: ", text, StringComparison.Ordinal);
            ids.Add(text[(text.LastIndexOf(' ') + 1)..]);
        }

        Assert.Equal(3, ids.Distinct().Count());
        var lines = server.Log.Lines.Where(line => line.Level >= LogLevel.Warning).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.All(ids.Zip(lines), pair =>
        {
            Assert.Equal(LogLevel.Warning, pair.Second.Level);
            Assert.Contains(pair.First, pair.Second.Text, StringComparison.Ordinal);
            Assert.Contains("within 1 degree of a pole", pair.Second.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task An_internal_error_shows_a_request_id_and_nothing_else()
    {
        await using var server = TestServer.Start();
        server.Renderer.Before = _ => throw new InvalidOperationException("Host=db;Password=secret");
        foreach (var query in new[] { Samples.Map130, Samples.Map111 })
        {
            var (code, text) = await server.GetErrorAsync(query, 500);

            Assert.Null(code);
            Assert.Matches(@"^Internal error\. Request id: [0-9A-Z:]+$", text);
            var id = text[(text.LastIndexOf(' ') + 1)..];
            Assert.Contains(server.Log.Lines, line =>
                line.Level == LogLevel.Error
                && line.Text.Contains(id, StringComparison.Ordinal)
                && line.Text.Contains("InvalidOperationException", StringComparison.Ordinal)
            );
        }
    }

    [Fact]
    public async Task Without_a_snapshot_everything_is_503()
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = null;
        foreach (var query in new[] { Samples.Map130, Samples.Map111, "REQUEST=GetCapabilities", "" })
        {
            var (code, text) = await server.GetErrorAsync(query, 503);

            Assert.Null(code);
            Assert.Contains("Try again", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_client_that_leaves_cancels_the_map_and_is_not_an_error()
    {
        await using var server = TestServer.Start();
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        server.Renderer.Before = async ct =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled.SetResult();
            }
        };
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var request = server.Client.GetAsync($"/wms?{Samples.Map130}", leave.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        server.Renderer.Before = null;
        using var next = await server.GetAsync(Samples.Map130);
        Assert.Equal("image/png", next.Content.Headers.ContentType?.ToString());
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_map_that_breaks_while_it_is_sent_never_looks_complete()
    {
        await using var server = TestServer.Start();
        server.Renderer.BreakWhileSending = true;

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => server.GetAsync(Samples.Map130));

        Assert.Equal(1, server.Renderer.DisposedMaps);
    }

    [Fact]
    public async Task Foreign_text_in_an_error_is_short_and_safe()
    {
        await using var server = TestServer.Start();
        // Markup, a control character, half a surrogate pair as broken UTF-8, Turkish letters, and 5,000 characters.
        var name = "%3C/ServiceException%3E%26%22%27]]%3E%01%0A%ED%A0%80%C4%B0%C5%9F" + new string('x', 5000);

        var (code, text) = await server.GetErrorAsync(
            Samples.Map130.Replace("LAYERS=parcels", "LAYERS=" + name, StringComparison.Ordinal)
        );

        Assert.Equal("LayerNotDefined", code);
        Assert.Contains("'</ServiceException>&\"']]>??", text, StringComparison.Ordinal);
        Assert.Contains("İş", text, StringComparison.Ordinal);
        Assert.True(text.Length < 300, text);
    }

    [Fact]
    public void Quoted_text_holds_only_characters_of_xml()
    {
        // Not InlineData: an attribute stores UTF-8 and loses half surrogate pairs.
        Assert.Equal("'abc'", RequestText.Quote("abc"));
        Assert.Equal("'a?b?c?'", RequestText.Quote("a\tb\u0000c\u0085"));
        Assert.Equal("'\uD83D\uDDFA'", RequestText.Quote("\uD83D\uDDFA"));
        Assert.Equal("'?'", RequestText.Quote("\uD83D"));
        Assert.Equal("'??'", RequestText.Quote("\uDDFA\uD83D"));
        Assert.Equal("'?'", RequestText.Quote("\uFFFE"));
    }

    [Fact]
    public void Shortening_does_not_cut_a_surrogate_pair()
    {
        var value = new string('a', 39) + "🗺 and more";

        Assert.Equal($"'{new string('a', 39)}...'", RequestText.Quote(value));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task Other_methods_are_not_offered(string method)
    {
        await using var server = TestServer.Start();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/wms?{Samples.Map130}");

        using var response = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(405, (int)response.StatusCode);
    }
}
