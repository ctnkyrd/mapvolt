using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed partial class Binder
{
    /// <summary>The unknown-client error names this many clients and counts the others: its size does not grow with the document.</summary>
    private const int MaxNamedClients = 10;

    private const string SayAccess = "Write `access: { public: all }` to keep it public, or name a client.";

    /// <summary>
    /// The clients of a document that has the key <c>clients</c>. <c>IsReadable</c> is false when the key has mistakes of
    /// its own: the layers then say nothing about unknown clients, which would only repeat them.
    /// </summary>
    private sealed record Clients(ImmutableArray<string> Names, ImmutableArray<Position> At, bool IsReadable)
    {
        public bool Has(string name) => Names.Contains(name, StringComparer.Ordinal);
    }

    /// <summary>The clients that layers named in a valid <c>access</c>, for the warning about a client nobody names.</summary>
    private readonly HashSet<string> _named = new(StringComparer.Ordinal);

    private static bool IsNothing(Node node) =>
        node is ScalarNode { IsQuoted: false, Value: "" or "~" or "null" or "Null" or "NULL" };

    private static bool IsReserved(string name) =>
        name.Equals(LayerDefinition.Public, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>clients</c>: one entry per name, each an empty mapping. An empty section counts as missing elsewhere; here it
    /// would make every layer public without a word, so it is an error. Null: the document has no clients.
    /// </summary>
    private Clients? BindClients(Node? node)
    {
        if (node is null)
        {
            return null;
        }

        var unreadable = new Clients([], [], false);
        if (node.Broken)
        {
            return unreadable;
        }

        if (IsNothing(node) || node is MappingNode { Entries.Count: 0 })
        {
            errors.Add(
                node.At,
                "clients",
                "clients: is empty. Without clients every layer is public and no key is needed: remove `clients`, "
                    + "or name a client, for example `clients: { planning: {} }`."
            );
            return unreadable;
        }

        if (Open(node, "clients", null) is not { } section)
        {
            return unreadable;
        }

        var names = ImmutableArray.CreateBuilder<string>();
        var positions = ImmutableArray.CreateBuilder<Position>();
        var readable = true;
        foreach (var entry in section.Entries)
        {
            var name = entry.Key.Value;
            var path = $"clients.{Display.Clip(name)}";
            var nameOk = CheckClientName(entry.Key, path);
            readable &= BindClientValue(entry.Value, path) && nameOk;
            if (nameOk)
            {
                names.Add(name);
                positions.Add(entry.Key.At);
            }
        }

        return new Clients(names.ToImmutable(), positions.ToImmutable(), readable);
    }

    private bool CheckClientName(ScalarNode key, string path)
    {
        if (IsReserved(key.Value))
        {
            errors.Add(
                key.At,
                path,
                $"{path}: the name public is reserved for everybody, in any letter case. Give the client another name."
            );
            return false;
        }

        if (key.Value.StartsWith("mvk1_", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(
                key.At,
                path,
                $"{path}: a client name must not start like an access key, in any letter case, because every line "
                    + "about it would be hidden. Give the client another name."
            );
            return false;
        }

        return CheckName(key, path, "client");
    }

    /// <summary>A client's value is a mapping kept for later settings, and empty for now: <c>planning:</c>, <c>~</c>, <c>{}</c>.</summary>
    private bool BindClientValue(Node node, string path)
    {
        if (node.Broken || IsNothing(node))
        {
            return !node.Broken;
        }

        if (node is MappingNode)
        {
            return Open(node, path, []) is { Entries.Count: 0 };
        }

        Bad(
            node,
            path,
            "is not an empty mapping",
            "A client has no settings yet: write `{}` or leave the value empty."
        );
        return false;
    }

    /// <summary>
    /// The rights of a layer. Without clients every layer is public, and the key is an error. With clients the layer must
    /// say who may read it: a missing, empty or broken <c>access</c> is an error and never public.
    /// </summary>
    private FrozenDictionary<string, LayerRights> BindAccess(Section layer, Clients? clients, LayerServices services)
    {
        var path = layer.PathOf("access");
        var node = layer.Get("access");
        if (clients is null)
        {
            if (node is not null)
            {
                errors.Add(
                    layer.Entries.First(e => e.Key.Value == "access").Key.At,
                    path,
                    $"{path}: this document has no clients, so every layer is public and needs no access. "
                        + "Name the clients under `clients`, or remove `access`."
                );
            }

            return EveryoneMayDoAll;
        }

        var none = FrozenDictionary<string, LayerRights>.Empty;
        if (node is null)
        {
            errors.Add(
                layer.At,
                path,
                $"{path}: missing. This document has clients, so every layer says who may read it. {SayAccess}"
            );
            return none;
        }

        if (node.Broken)
        {
            return none;
        }

        if (IsNothing(node) || node is MappingNode { Entries.Count: 0 })
        {
            errors.Add(node.At, path, $"{path}: is empty, which would mean nobody. {SayAccess}");
            return none;
        }

        if (Open(node, path, null) is not { } section)
        {
            return none;
        }

        var rights = new Dictionary<string, LayerRights>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            var who = entry.Key.Value;
            var whoPath = section.PathOf(Display.Clip(who));
            if (!CheckWho(entry.Key, whoPath, clients) || ReadRight(entry.Value, whoPath) is not { } right)
            {
                continue;
            }

            rights[who] = right;
            if (who != LayerDefinition.Public)
            {
                _named.Add(who);
            }

            WarnAboutService(entry.Key.At, whoPath, right, services);
        }

        return rights.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private bool CheckWho(ScalarNode key, string path, Clients clients)
    {
        var who = key.Value;
        if (who == LayerDefinition.Public || (clients.IsReadable && clients.Has(who)))
        {
            return true;
        }

        if (IsReserved(who))
        {
            errors.Add(
                key.At,
                path,
                $"{path}: everybody is `public`, in lower case. A name like this one is no client."
            );
        }
        else if (clients.IsReadable)
        {
            if (errors.IsFull)
            {
                errors.Add(key.At, path, ""); // only marks the list as cut: nothing is worked out for a lost line
                return false;
            }

            var nearest = Display.Nearest(who, clients.Names);
            var shown = (nearest is null ? [] : new[] { nearest })
                .Concat(clients.Names.Where(n => n != nearest))
                .Take(MaxNamedClients)
                .Select(Display.Clip)
                .ToList();
            var others = clients.Names.Length - shown.Count;
            var known =
                clients.Names.Length == 0 ? "none"
                : others == 0 ? Display.Join(shown)
                : $"{Display.Join(shown)} and {Show.Count(others, "other client", "other clients")}";
            errors.Add(
                key.At,
                path,
                $"{path}: {Display.Show(who)} is not a client of this document. "
                    + (nearest is null ? "" : $"Did you mean \"{Display.Clip(nearest)}\"? ")
                    + $"Clients: {known}; names are compared letter by letter. Use `public` for everybody."
            );
        }

        return false;
    }

    private LayerRights? ReadRight(Node node, string path) =>
        ReadEnum(node, path, [("map", LayerRights.Map), ("features", LayerRights.Features), ("all", LayerRights.All)]);

    /// <summary>A right for a service that the layer does not offer gives nothing: the layer is as hidden as before.</summary>
    private void WarnAboutService(Position at, string path, LayerRights right, LayerServices services)
    {
        var (service, other) =
            right == LayerRights.Map && !services.HasFlag(LayerServices.Wms) ? ("wms", "features")
            : right == LayerRights.Features && !services.HasFlag(LayerServices.Wfs) ? ("wfs", "map")
            : default;
        if (service is not null)
        {
            Warnings.Add(
                at,
                path,
                $"{path}: {right.ToString().ToLowerInvariant()} gives nothing here, because the layer is not offered by "
                    + $"{service.ToUpperInvariant()} (services). Write {other}, or add {service} to services."
            );
        }
    }

    private void WarnAboutUnusedClients(Clients? clients, ImmutableArray<LayerModel> layers)
    {
        if (clients is not { IsReadable: true })
        {
            return;
        }

        for (var i = 0; i < clients.Names.Length; i++)
        {
            if (!_named.Contains(clients.Names[i]))
            {
                var path = $"clients.{Display.Clip(clients.Names[i])}";
                Warnings.Add(
                    clients.At[i],
                    path,
                    $"{path}: no layer names this client in access, so its keys see only the public layers. "
                        + "Give it a right in the access of a layer, or remove it."
                );
            }
        }
    }
}
