using Mapvolt.Core;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The headers that the step adds when an answer starts, if the request has a credential or clients exist. They only
/// make a cache rule stricter: <c>no-store</c> for a credential, <c>Vary: Authorization</c> while clients exist,
/// <c>Expires: 0</c> exactly where the step finds or puts <c>no-store</c>, <c>Referrer-Policy: no-referrer</c>, and both
/// challenges on every 401. Otherwise an answer is as today.
/// </summary>
public sealed class AccessHeaderTests
{
    private static readonly string[] Targets =
    [
        WmsCapabilities,
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads&STYLES=&CRS=EPSG:3857"
            + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=64&HEIGHT=64&FORMAT=image/png",
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
            + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=64&HEIGHT=64&FORMAT=image/png",
        "/wms?SERVICE=WMS&REQUEST=Nothing",
        WfsCapabilities,
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=roads",
        "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=parcels",
        "/wfs?SERVICE=WFS&VERSION=9.9.9&REQUEST=Nothing",
        .. OpenRoutes,
        "/nowhere",
    ];

    /// <summary>A credential that goes into the address and not into a header.</summary>
    private const string InTheAddress = "key in the address";

    /// <summary>
    /// What a request may carry: nothing, the key of planning both ways and in the address, a wrong key, another scheme,
    /// a stranger.
    /// </summary>
    private static string?[] Credentials(AccessHost host) =>
        [
            null,
            InTheAddress,
            Bearer(host.PlanningKey),
            Basic(host.PlanningKey),
            Bearer(host.UnknownKey),
            "Digest x",
            Bearer(host.SurveyorsKey),
        ];

    /// <summary>
    /// Every rule of the headers for one answer; the broken ones as texts, so that one run shows them all. The step acts
    /// when the request has a credential (an Authorization header or a key parameter) or clients exist. Where it does
    /// not act, the answer is as today: no Expires, and Referrer-Policy only where the start page sets it itself.
    /// </summary>
    /// <param name="target">The path and query asked for, when known.</param>
    internal static IEnumerable<string> Broken(
        Answer answer,
        bool credential,
        bool clients,
        string what,
        string target = ""
    )
    {
        var acts = credential || clients;
        var noStore = answer.Tokens("Cache-Control").Contains("no-store");
        var cache = string.Join(" | ", answer.Values("Cache-Control"));
        string[] expires = answer.Values("Expires");
        string[] referrer = answer.Values("Referrer-Policy");
        if (answer.Status >= 500)
        {
            yield return $"{what}: status {answer.Status}";
        }
        if (credential && !noStore)
        {
            yield return $"{what}: a request with a credential got no no-store (Cache-Control: {cache})";
        }
        if (clients && answer.Status is 401 or 403 && !noStore)
        {
            yield return $"{what}: a {answer.Status} while clients exist has no no-store (Cache-Control: {cache})";
        }
        if (clients && answer.Status == 200 && what.Contains("GetCapabilities", StringComparison.Ordinal) && !noStore)
        {
            yield return $"{what}: Capabilities while clients exist have no no-store (Cache-Control: {cache})";
        }
        if (acts && noStore && expires is not ["0"])
        {
            yield return $"{what}: no-store without exactly one 'Expires: 0' (Expires: {string.Join(" | ", expires)})";
        }
        if ((!acts || !noStore) && expires.Length > 0)
        {
            yield return $"{what}: Expires where the step does not put no-store (Expires: {string.Join(" | ", expires)}, "
                + $"Cache-Control: {cache})";
        }
        if (acts && referrer is not ["no-referrer"])
        {
            yield return $"{what}: the step acts, but Referrer-Policy is not exactly no-referrer ({string.Join(" | ", referrer)})";
        }
        if (!acts && target is not ("" or "/") && referrer.Length > 0)
        {
            yield return $"{what}: Referrer-Policy where the step does not act ({string.Join(" | ", referrer)})";
        }
        if (clients && !answer.Tokens("Vary").Contains("authorization"))
        {
            yield return $"{what}: no 'Vary: Authorization' while clients exist (Vary: {string.Join(" | ", answer.Values("Vary"))})";
        }
        string[] challenges = [.. answer.Values("WWW-Authenticate").Order(StringComparer.Ordinal)];
        if (answer.Status == 401 && challenges is not [BasicChallenge, BearerChallenge])
        {
            yield return $"{what}: a 401 without exactly the two challenges (WWW-Authenticate: {string.Join(" | ", challenges)})";
        }
    }

    [Theory]
    [InlineData("without clients")]
    [InlineData("with clients")]
    [InlineData("with clients and nothing public")]
    public async Task Every_answer_follows_the_rules_of_the_headers(string world)
    {
        await using var host = await StartAsync();
        var snapshot = world switch
        {
            "without clients" => host.Open(),
            "with clients" => host.Restricted(),
            _ => host.NothingPublic(),
        };
        host.Activate(snapshot);
        var broken = new List<string>();

        foreach (var target in Targets)
        {
            foreach (var credential in Credentials(host))
            {
                foreach (var head in new[] { false, true })
                {
                    var asked =
                        credential == InTheAddress
                            ? target
                                + (target.Contains('?', StringComparison.Ordinal) ? "&" : "?")
                                + "key="
                                + host.PlanningKey.Key
                            : target;
                    var header = credential == InTheAddress ? null : credential;
                    var answer = await host.GetAsync(asked, header, head);
                    var what = $"{(head ? "HEAD" : "GET")} {target} with '{credential ?? "nothing"}'";
                    broken.AddRange(Broken(answer, credential is not null, snapshot.Clients.Count > 0, what, target));
                }
            }
        }

        Assert.True(broken.Count == 0, $"{broken.Count} rules broken {world}:\n{string.Join("\n", broken)}");
    }

    [Fact]
    public async Task Without_clients_and_without_Authorization_the_answers_keep_their_own_headers()
    {
        await using var host = await StartAsync();
        host.Activate(host.Open());

        foreach (
            var (target, cache) in new[]
            {
                (WmsCapabilities, "private, max-age=60"),
                (WfsCapabilities, "private, max-age=60"),
                ("/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=roads", "max-age=60"),
            }
        )
        {
            var answer = await host.GetAsync(target);

            Assert.Equal(200, answer.Status);
            Assert.Equal([cache], answer.Values("Cache-Control"));
            Assert.Empty(answer.Values("Expires"));
            Assert.Empty(answer.Values("WWW-Authenticate"));
            Assert.Empty(answer.Values("Referrer-Policy"));
            Assert.DoesNotContain("authorization", answer.Tokens("Vary"));

            var keyed = await host.GetAsync(target, Bearer(host.PlanningKey));
            Assert.True(
                keyed.Tokens("Cache-Control").Contains("no-store") && keyed.Values("Expires") is ["0"],
                $"{target} with a valid key and no clients: {keyed}"
            );
        }
    }

    [Fact]
    public async Task CORS_keeps_its_Vary_and_answers_a_preflight_without_reading_a_key()
    {
        await using var host = await StartAsync();
        const string Origin = "https://maps.example.org";
        host.Activate(host.Restricted(host.Initial.Server with { Cors = [Origin] }));

        using var request = new HttpRequestMessage(HttpMethod.Get, WmsCapabilities);
        request.Headers.Add("Origin", Origin);
        request.Headers.TryAddWithoutValidation("Authorization", Bearer(host.UnknownKey));
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var answer = await Answer.OfAsync(response);
        Assert.Equal(401, answer.Status);
        Assert.Contains("origin", answer.Tokens("Vary"));
        Assert.Contains("authorization", answer.Tokens("Vary"));
        Assert.Empty(answer.Values("Access-Control-Allow-Credentials"));

        var preflight = await host.SendRawAsync(
            "OPTIONS /wms?SERVICE=WMS&REQUEST=GetCapabilities HTTP/1.1\r\nHost: maps\r\n"
                + $"Origin: {Origin}\r\nAccess-Control-Request-Method: GET\r\n"
                + $"Access-Control-Request-Headers: authorization\r\nAuthorization: Digest x\r\n"
        );
        Assert.True(preflight.Status == 204, $"A preflight must be answered by CORS: {preflight}");
        Assert.Empty(preflight.Values("WWW-Authenticate"));
        Assert.Empty(preflight.Values("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task A_server_process_without_clients_sends_no_store_and_Expires_for_any_Authorization_header()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("mapvolt-access-process-").FullName;
        try
        {
            var key = TestKey.Make(new Random(4722));
            var file = Path.Combine(folder, "keys");
            await File.WriteAllTextAsync(file, KeyRig.Content(key.Line()), ct);
            await using var host = await HostProcess.StartAsync(
                "version: 1\n",
                new Dictionary<string, string> { [KeyFile.Variable] = file }
            );

            foreach (var target in new[] { WmsCapabilities, WfsCapabilities })
            {
                using var plain = await host.Client.GetAsync(target, ct);
                var nobody = await Answer.OfAsync(plain);
                Assert.Empty(nobody.Values("Expires"));
                foreach (
                    var credential in new[] { Bearer(key), Basic(key), Bearer(TestKey.Make(new Random(1))), "Digest x" }
                )
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, target);
                    request.Headers.TryAddWithoutValidation("Authorization", credential);
                    using var response = await host.Client.SendAsync(request, ct);
                    var answer = await Answer.OfAsync(response);
                    Assert.Equal(nobody.Body, answer.Body);
                    var broken = Broken(answer, credential: true, clients: false, $"{target} with '{credential}'");
                    Assert.Empty(broken);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
