using System.Collections.Frozen;
using System.Text;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The access step: one <c>Authorization</c> header, Basic or Bearer in any ASCII case, at most 1,024 characters, looked up in the file of keys. It
/// notes nobody, a client, or no valid key, and the WMS and the WFS learn it through their <c>Client</c> option.
/// </summary>
public sealed class AccessStepTests
{
    private const string WmsMapOfRoads =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private const string WfsSchemaOfRoads =
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=roads";

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>Values with the valid key of planning: the scheme in any ASCII case, one or more spaces, 1,024 characters.</summary>
    private static string Valid(AccessHost host, string name) =>
        name switch
        {
            "Bearer" => Bearer(host.PlanningKey),
            "bearer in lower case" => "bearer " + host.PlanningKey.Key,
            "Bearer with three spaces" => "Bearer   " + host.PlanningKey.Key,
            "BASIC in capitals" => "BASIC " + Basic(host.PlanningKey)[6..],
            "Basic" => Basic(host.PlanningKey),
            "Basic with an empty user name" => Basic(host.PlanningKey, ""),
            "Basic with a Turkish user name" => Basic(host.PlanningKey, "İlçe Müdürlüğü"),
            "Bearer of exactly 1,024 characters" => "Bearer" + new string(' ', 970) + host.PlanningKey.Key,
            "Basic of exactly 1,024 characters" => "Basic   " + Basic(host.PlanningKey, new string('u', 713))[6..],
            _ => throw new ArgumentException(name),
        };

    /// <summary>Credentials that are no valid key. Each gets 401 with the text of the host, also for public layers.</summary>
    private static string Credential(AccessHost host, string name) =>
        name switch
        {
            "another scheme" => "Digest username=\"planning\", response=\"0a1b\"",
            "another scheme with a key" => "Token " + host.PlanningKey.Key,
            "a key without a scheme" => host.PlanningKey.Key,
            "Bearer without a key" => "Bearer",
            "Basic without anything" => "Basic",
            "Basic with an empty password" => "Basic " + Base64("anyname:"),
            "Basic without a colon" => "Basic " + Base64(host.PlanningKey.Key),
            "Basic with broken Base64" => "Basic " + Base64("anyname:" + host.PlanningKey.Key)[..^4] + "%%%=",
            "Basic in base64url" => "Basic " + UrlSafe(host.PlanningKey),
            "Basic without padding" => Basic(host.PlanningKey, "a").TrimEnd('='),
            "Basic with a space inside the Base64" => Basic(host.PlanningKey).Insert(20, " "),
            "a password longer than the key" => "Basic " + Base64("anyname:" + host.PlanningKey.Key + ":x"),
            "a space after the key in the password" => "Basic " + Base64("anyname:" + host.PlanningKey.Key + " "),
            "a tab after the scheme" => "Bearer\t" + host.PlanningKey.Key,
            "a token and something after it" => Bearer(host.PlanningKey) + " x",
            "an unknown key by Bearer" => Bearer(host.UnknownKey),
            "an unknown key by Basic" => Basic(host.UnknownKey),
            "a revoked key" => Bearer(host.RevokedKey),
            "an expired key" => Basic(host.ExpiredKey),
            "one character more" => Bearer(host.PlanningKey) + "A",
            "the key in other case" => "Bearer " + SwapCase(host.PlanningKey.Key),
            "two keys in one line" => Bearer(host.PlanningKey) + ", " + Bearer(host.PlanningKey),
            "Bearer of 1,025 characters" => "Bearer" + new string(' ', 971) + host.PlanningKey.Key,
            "Basic of 1,025 characters" => "Basic    " + Basic(host.PlanningKey, new string('u', 713))[6..],
            "an empty value" => "",
            _ => throw new ArgumentException(name),
        };

    private static string SwapCase(string key) =>
        string.Concat(key.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));

    /// <summary>
    /// The Base64 of a user name and the key in the alphabet of URLs. A question mark as third byte gives a slash in the
    /// standard alphabet, so the two forms differ.
    /// </summary>
    private static string UrlSafe(TestKey key)
    {
        var standard = Base64("???:" + key.Key);
        Assert.Contains('/', standard);
        return standard.Replace('+', '-').Replace('/', '_');
    }

    [Theory]
    [InlineData("another scheme")]
    [InlineData("another scheme with a key")]
    [InlineData("a key without a scheme")]
    [InlineData("Bearer without a key")]
    [InlineData("Basic without anything")]
    [InlineData("Basic with an empty password")]
    [InlineData("Basic without a colon")]
    [InlineData("Basic with broken Base64")]
    [InlineData("Basic in base64url")]
    [InlineData("Basic without padding")]
    [InlineData("Basic with a space inside the Base64")]
    [InlineData("a password longer than the key")]
    [InlineData("a space after the key in the password")]
    [InlineData("a tab after the scheme")]
    [InlineData("a token and something after it")]
    [InlineData("an unknown key by Bearer")]
    [InlineData("an unknown key by Basic")]
    [InlineData("a revoked key")]
    [InlineData("an expired key")]
    [InlineData("one character more")]
    [InlineData("the key in other case")]
    [InlineData("two keys in one line")]
    [InlineData("Bearer of 1,025 characters")]
    [InlineData("Basic of 1,025 characters")]
    [InlineData("an empty value")]
    public async Task A_credential_that_is_no_valid_key_gets_401_with_the_text_of_the_host(string name)
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var credential = Credential(host, name);
        Assert.True(!name.Contains("1,025", StringComparison.Ordinal) || credential.Length == 1025);

        foreach (var target in new[] { WmsCapabilities, WmsMapOfRoads, WfsCapabilities, WfsSchemaOfRoads })
        {
            var answer = await host.GetAsync(target, credential);
            Assert.True(answer.Status == 401, $"{name}, {target}: expected 401, got {answer}");
            Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(host.PlanningKey.Key, answer.Body, StringComparison.Ordinal);
            if (credential.Trim().Length >= 12)
            {
                Assert.DoesNotContain(credential.Trim(), answer.Body, StringComparison.Ordinal);
            }
            if (target.StartsWith("/wms", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("code=", answer.Body, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("exceptionCode=\"NoApplicableCode\"", answer.Body, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Two_Authorization_lines_get_401_also_when_both_hold_the_valid_key()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var line = $"Authorization: {Bearer(host.PlanningKey)}\r\n";

        var answer = await host.SendRawAsync($"GET {WmsCapabilities} HTTP/1.1\r\nHost: maps\r\n{line}{line}");

        Assert.True(answer.Status == 401, $"Expected 401 for two headers, got {answer}");
        Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("bearer in lower case")]
    [InlineData("Bearer with three spaces")]
    [InlineData("BASIC in capitals")]
    [InlineData("Basic")]
    [InlineData("Basic with an empty user name")]
    [InlineData("Basic with a Turkish user name")]
    [InlineData("Bearer of exactly 1,024 characters")]
    [InlineData("Basic of exactly 1,024 characters")]
    public async Task A_valid_key_gives_the_WMS_and_the_WFS_its_client(string name)
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var credential = Valid(host, name);
        Assert.True(!name.Contains("1,024", StringComparison.Ordinal) || credential.Length == 1024);

        foreach (var target in new[] { WmsCapabilities, WfsCapabilities })
        {
            var nobody = await host.GetAsync(target);
            Assert.DoesNotContain("parcels", nobody.Body, StringComparison.Ordinal);

            var answer = await host.GetAsync(target, credential);

            Assert.True(
                answer.Status == 200 && answer.Body.Contains("parcels", StringComparison.Ordinal),
                $"{target} with the key of planning does not list parcels, so the host did not tell the module who "
                    + $"asks. Got {answer.Status}:\n{answer.Body[..Math.Min(answer.Body.Length, 600)]}"
            );
        }
    }

    [Fact]
    public async Task A_valid_key_of_a_client_that_the_snapshot_does_not_name_gets_403()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        foreach (var target in new[] { WmsCapabilities, WfsCapabilities, WmsMapOfRoads })
        {
            var answer = await host.GetAsync(target, Bearer(host.SurveyorsKey));
            Assert.True(answer.Status == 403, $"{target}: expected 403 for a client that is not named, got {answer}");
        }
    }

    [Fact]
    public async Task A_wrong_key_gets_401_on_a_public_layer_and_is_not_read_on_the_open_routes()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        foreach (var target in new[] { WmsMapOfRoads, WfsSchemaOfRoads })
        {
            Assert.NotEqual(401, (await host.GetAsync(target)).Status);
            Assert.Equal(401, (await host.GetAsync(target, Bearer(host.UnknownKey))).Status);
        }
        foreach (var route in OpenRoutes)
        {
            foreach (var credential in new[] { Bearer(host.UnknownKey), "Digest x", "Basic %%%" })
            {
                var answer = await host.GetAsync(route, credential);
                Assert.True(answer.Status == 200, $"{route} with '{credential}': expected 200, got {answer}");
            }
            Assert.Equal(200, (await host.GetAsync(route + "?key=" + host.PlanningKey.Key)).Status);
        }
    }

    [Fact]
    public async Task Without_clients_every_credential_is_ignored_as_today()
    {
        await using var host = await StartAsync();
        host.Activate(host.Open());

        foreach (var target in new[] { WmsCapabilities, WfsCapabilities, WfsSchemaOfRoads })
        {
            var nobody = await host.GetAsync(target);
            Assert.Equal(200, nobody.Status);
            foreach (
                var credential in new[]
                {
                    Bearer(host.PlanningKey),
                    Bearer(host.UnknownKey),
                    Bearer(host.SurveyorsKey),
                    "Digest x",
                    "",
                }
            )
            {
                var answer = await host.GetAsync(target, credential);
                Assert.True(answer.Status == 200, $"{target} with '{credential}' and no clients: {answer}");
                Assert.Equal(nobody.Body, answer.Body);
            }
            Assert.Equal(nobody.Body, (await host.GetAsync(target + "&key=" + host.PlanningKey.Key)).Body);
        }
    }

    [Fact]
    public async Task With_clients_and_no_file_of_keys_no_key_is_valid()
    {
        await using var host = await StartAsync(withKeys: false);
        host.Activate(host.Restricted());

        Assert.Equal(200, (await host.GetAsync(WmsCapabilities)).Status);
        var answer = await host.GetAsync(WmsCapabilities, Bearer(host.PlanningKey));

        Assert.True(answer.Status == 401, $"Expected 401 without a file of keys, got {answer}");
        Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities&key={0}", "valid")]
    [InlineData("/wms?KEY={0}&SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities", "revoked")]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&Key={0}", "expired")]
    public async Task A_key_parameter_with_a_key_of_the_file_gets_401_and_one_warning_per_request(
        string target,
        string which
    )
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var key = which switch
        {
            "valid" => host.PlanningKey,
            "revoked" => host.RevokedKey,
            _ => host.ExpiredKey,
        };

        target = target.Replace("{0}", key.Key, StringComparison.Ordinal);
        var answer = await host.GetAsync(target);
        var withHeader = await host.GetAsync(target, Bearer(host.PlanningKey));

        Assert.True(answer.Status == 401, $"Expected 401 for a key in the address, got {answer}");
        Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
        Assert.True(withHeader.Status == 401, $"A valid header does not make a key in the address right: {withHeader}");
        Assert.DoesNotContain(host.Logs.Lines, l => l.Text.Contains(key.Key, StringComparison.Ordinal));
        Assert.Equal(
            [(LogLevel.Warning, Exposed(key, Planning)), (LogLevel.Warning, Exposed(key, Planning))],
            ExposedLines(host)
        );
    }

    [Theory]
    [InlineData("&key=")]
    [InlineData("&key")]
    [InlineData("&kEy=mvk1_")]
    [InlineData("&key=not-a-key")]
    [InlineData("&key={unknown}")]
    public async Task A_key_parameter_that_holds_no_key_of_the_file_gets_401_and_no_line(string parameter)
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        parameter = parameter.Replace("{unknown}", host.UnknownKey.Key, StringComparison.Ordinal);

        foreach (var target in new[] { WmsCapabilities, WfsCapabilities, WfsSchemaOfRoads })
        {
            var answer = await host.GetAsync(target + parameter);
            Assert.True(answer.Status == 401, $"{target}{parameter}: expected 401, got {answer}");
            Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
        }
        Assert.Equal(200, (await host.GetAsync(WmsCapabilities + "&keys=x")).Status);
        Assert.Empty(ExposedLines(host));
    }

    [Fact]
    public async Task A_key_parameter_on_an_open_route_is_not_read_and_writes_no_line()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        foreach (var route in OpenRoutes)
        {
            Assert.Equal(200, (await host.GetAsync(route + "?key=" + host.PlanningKey.Key)).Status);
        }
        Assert.Empty(ExposedLines(host));
    }

    [Fact]
    public async Task Without_clients_a_key_parameter_gets_200_with_no_store_and_one_warning()
    {
        await using var host = await StartAsync();
        host.Activate(host.Open());
        var today = await host.GetAsync(WmsCapabilities);

        var answer = await host.GetAsync(WmsCapabilities + "&key=" + host.PlanningKey.Key);

        Assert.True(answer.Status == 200 && answer.Body == today.Body, $"{answer}");
        Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: false, "key without clients"));
        Assert.Equal([(LogLevel.Warning, Exposed(host.PlanningKey, Planning))], ExposedLines(host));
    }

    private static (LogLevel, string)[] ExposedLines(AccessHost host) =>
        [.. host.Logs.Lines.Where(l => l.Text.Contains("was sent in the address", StringComparison.Ordinal))];

    [Fact]
    public async Task A_title_with_a_dotted_capital_I_and_quotes_still_gives_a_correct_401()
    {
        await using var host = await StartAsync();
        var server = host.Initial.Server with { Title = "İstanbul \"haritaları\", 'yollar' ve \\ işaretler" };

        var wrong = $"Authorization: {Bearer(host.UnknownKey)}\r\n";
        foreach (var (world, line) in new[] { (host.NothingPublic(server), ""), (host.Restricted(server), wrong) })
        {
            host.Activate(world);
            foreach (var target in new[] { WmsCapabilities, WfsCapabilities })
            {
                var answer = await host.SendRawAsync($"GET {target} HTTP/1.1\r\nHost: maps\r\n{line}");

                Assert.True(answer.Status == 401, $"{target}: expected 401, got {answer}");
                Assert.Equal(
                    [BasicChallenge, BearerChallenge],
                    answer.Values("WWW-Authenticate").Order(StringComparer.Ordinal)
                );
            }
        }
    }

    [Fact]
    public async Task The_host_refuses_to_activate_a_snapshot_in_which_a_layer_names_a_client_that_it_lacks()
    {
        await using var host = await StartAsync();
        var good = host.Restricted();
        host.Activate(good);
        var roads = good.InOrder[0];

        foreach (
            var (name, world) in new[]
            {
                ("a client that is not in Clients", Naming(good, "surveyors", away: false)),
                ("Public in other case, which is a name and not everybody", Naming(good, "Public", away: false)),
                ("a client in a snapshot without clients", Naming(host.Open(), Planning, away: false)),
                (
                    "a client that is not in Clients, on a layer that cannot be drawn",
                    Naming(good, "surveyors", away: true)
                ),
            }
        )
        {
            var error = Record.Exception(() => host.State.Activate(world));
            Assert.True(error is not null, $"A snapshot with {name} was activated.");
            Assert.Same(good, host.State.Current);
        }

        Snapshot Naming(Snapshot world, string who, bool away)
        {
            var parcels = Layer("parcels", [(LayerDefinition.Public, LayerRights.Map), (who, LayerRights.All)]);
            CompiledLayer[] drawn = away ? [roads] : [roads, parcels];
            return world with
            {
                InOrder = [.. drawn],
                Layers = drawn.ToFrozenDictionary(l => l.Definition.Name, StringComparer.Ordinal),
                Unavailable = away
                    ? [new UnavailableLayer(1, parcels.Definition, [], null, "The source is away.")]
                    : [],
            };
        }
    }
}
