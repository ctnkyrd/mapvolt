using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Pairs of documents with clients, one word of a right apart. The comparison says nothing exactly when the digests are
/// equal, explains every change, and every snapshot, also one compiled while the source is silent or a layer is off,
/// names in access only its own clients and public, as the host requires before it activates one.
/// </summary>
[Trait("Package", "Access")]
public sealed class AccessPairTests
{
    private const int Seed = 20261216;

    private static ConfigurationDocument? Valid(string text) => ConfigurationDocument.Parse(text).Document;

    private static readonly string[] Names = ["planning", "Planning", "imar", "surveyors", "ofis"];
    private static readonly string[] Rights = ["map", "features", "all"];
    private static readonly string[] Layers = ["lakes", "rivers", "parcels", "permits"];

    /// <summary>Clients, and for each layer its services and access; written in one of the spellings that mean the same.</summary>
    private sealed record Model(
        List<string> Clients,
        Dictionary<string, (string Services, Dictionary<string, string> Access)> Of
    )
    {
        public static Model Make(Random random)
        {
            var clients = Names.Where(_ => random.Next(2) == 0).ToList();
            if (clients.Count == 0)
            {
                clients.Add("planning");
            }

            var of = Layers.ToDictionary(l => l, _ => (Services(random), Access(random, clients)));
            return new Model(clients, of);
        }

        private static string Services(Random random) => new[] { "", "[wms]", "[wfs]", "[wms, wfs]" }[random.Next(4)];

        private static Dictionary<string, string> Access(Random random, List<string> clients)
        {
            var access = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var who in clients.Append("public").Where(_ => random.Next(3) == 0))
            {
                access[who] = Rights[random.Next(3)];
            }

            if (access.Count == 0)
            {
                access[clients[random.Next(clients.Count)]] = Rights[random.Next(3)];
            }

            return access;
        }

        /// <summary>One step: a right, an entry, a client that comes or goes, or services.</summary>
        public Model Step(Random random)
        {
            var clients = Clients.ToList();
            var of = Of.ToDictionary(
                e => e.Key,
                e => (e.Value.Services, new Dictionary<string, string>(e.Value.Access, StringComparer.Ordinal))
            );
            var layer = Layers[random.Next(Layers.Length)];
            var access = of[layer].Item2;
            switch (random.Next(5))
            {
                case 0:
                    var who = access.Keys.ElementAt(random.Next(access.Count));
                    access[who] = Rights[random.Next(3)];
                    break;
                case 1:
                    access[clients.Append("public").ElementAt(random.Next(clients.Count + 1))] = Rights[random.Next(3)];
                    break;
                case 2 when access.Count > 1:
                    access.Remove(access.Keys.ElementAt(random.Next(access.Count)));
                    break;
                case 3:
                    var name = Names[random.Next(Names.Length)];
                    if (!clients.Remove(name))
                    {
                        clients.Add(name);
                    }
                    else
                    {
                        foreach (var (_, (_, a)) in of)
                        {
                            a.Remove(name);
                            if (a.Count == 0)
                            {
                                a["public"] = "map";
                            }
                        }
                    }

                    if (clients.Count == 0)
                    {
                        clients.Add("ofis");
                    }

                    break;
                default:
                    of[layer] = (Services(random), access);
                    break;
            }

            return new Model(clients, of);
        }

        public string Write(Random random)
        {
            var text = new System.Text.StringBuilder(
                "version: 1\nsources:\n  city: { type: postgis, connection: env:CITY_DB }\nclients:\n"
            );
            foreach (var client in Clients.OrderBy(_ => random.Next()))
            {
                text.Append($"  {client}:{new[] { " {}", "", " ~" }[random.Next(3)]}\n");
            }

            text.Append("layers:\n");
            foreach (var layer in Layers)
            {
                var (services, access) = Of[layer];
                text.Append($"  {layer}:\n    source: city\n    table: t.{layer}\n");
                if (services.Length > 0)
                {
                    text.Append($"    services: {services}\n");
                }

                var entries = access.OrderBy(_ => random.Next()).Select(e => $"{e.Key}: {e.Value}").ToList();
                text.Append(
                    random.Next(2) == 0
                        ? $"    access: {{ {string.Join(", ", entries)} }}\n"
                        : "    access:\n" + string.Concat(entries.Select(e => $"      {e}\n"))
                );
            }

            return text.ToString();
        }
    }

    private static void OnlyOwnClients(Snapshot snapshot, string context)
    {
        foreach (
            var layer in snapshot
                .InOrder.Select(l => l.Definition)
                .Concat(snapshot.Unavailable.Select(l => l.Definition))
        )
        {
            Assert.All(layer.Access.Keys, who =>
                Assert.True(who == "public" || snapshot.Clients.Contains(who), $"{layer.Name}: {who}. {context}")
            );
            Assert.True(snapshot.Clients.Count > 0 || layer.RightsOf(null) == LayerRights.All, context);
        }
    }

    [Fact]
    public async Task Two_documents_with_clients_compare_by_their_digest_and_every_snapshot_names_only_its_clients()
    {
        var random = new Random(Seed);
        var (pairs, changed, silent) = (0, 0, 0);
        for (var n = 0; n < 400; n++)
        {
            var model = Model.Make(random);
            var next = random.Next(4) == 0 ? model : model.Step(random);
            var (one, other) = (model.Write(random), next.Write(random));
            var (a, b) = (Valid(one), Valid(other));
            Assert.True(
                a is not null && b is not null,
                $"a valid model gave errors: {string.Join("; ", ConfigurationDocument.Parse(a is null ? one : other).Errors)}\n{(a is null ? one : other)}"
            );

            pairs++;
            var context = $"pair {n} (seed {Seed}):\n{one}\n----\n{other}";
            var changes = DocumentComparison.Compare(a!, b!);
            Assert.True(changes.IsEmpty == (a!.Digest == b!.Digest), context);
            Assert.DoesNotContain(changes, c => c.Before == "(not described)");
            Assert.DoesNotContain("cannot say how", DocumentComparison.Describe(changes, 0), StringComparison.Ordinal);
            changed += changes.IsEmpty ? 0 : 1;

            var running = await SilentSourceWorld.Running(one);
            foreach (
                var world in new[]
                {
                    SilentSourceWorld.Without(ErrorKind.SourceUnavailable, "city"),
                    RunningUnavailable.World(("lakes", "busy")),
                }
            )
            {
                var result = await world.Compile(other, running);
                if (result.IsValid)
                {
                    silent++;
                    OnlyOwnClients(result.Snapshot, context);
                }
            }

            OnlyOwnClients(
                (await RunningUnavailable.World(("rivers", "down")).CompileActive(other, known: null)).Snapshot,
                context
            );
        }

        Assert.True(pairs > 50 && changed > 30 && silent > 30, $"{pairs} pairs, {changed} changed, {silent} compiled");
    }
}
