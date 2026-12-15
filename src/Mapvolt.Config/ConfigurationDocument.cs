using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// A configuration document that was read and checked on its own: every key, type and range, and every name that
/// refers to another part of the document. It is not yet connected to a database; <see cref="SnapshotCompiler"/> does that.
/// </summary>
public sealed class ConfigurationDocument
{
    private ConfigurationDocument(DocumentModel model, string digest, string text)
    {
        Model = model;
        Digest = digest;
        Text = text;
    }

    internal DocumentModel Model { get; }

    /// <summary>What the document itself makes doubtful, before any database is asked.</summary>
    internal ImmutableArray<ConfigurationError> Warnings { get; init; } = [];

    /// <summary>Settings of the server, with the defaults of section 1.2 filled in.</summary>
    public ServerSettings Server => Model.Server;

    public ImmutableArray<SourceDefinition> Sources => Model.Sources;

    public ImmutableArray<LayerDefinition> Layers => [.. Model.Layers.Select(l => l.Definition)];

    /// <summary>
    /// Hash of the content. Comments, spacing, quoting and the order of keys inside a mapping do not change it;
    /// the order of rules and of other lists does.
    /// </summary>
    public string Digest { get; }

    /// <summary>
    /// The text as it was read, with its comments. The revision store keeps this text, not the model, so only a
    /// document that was parsed and found valid can be stored.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Reads and checks a document. All errors are collected and sorted by position, so one run lists everything.
    /// Never throws for a bad document, whatever the text holds.
    /// </summary>
    public static ParseResult Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var errors = new ErrorList();
        var found = KeyForm.Report(text, errors); // first: the reader's errors must not push a key out of the list
        var root = NodeReader.Read(text, errors);
        KeyForm.ReportValues(root, found, errors);
        var binder = new Binder(errors);
        var model = root is null ? null : binder.Bind(root);
        if (errors.Count > 0 || model is null)
        {
            if (errors.Count == 0)
            {
                errors.Add(new Position(1, 1), "", "The document cannot be read.");
            }

            return new ParseResult(null, errors.ToSorted());
        }

        return new ParseResult(
            new ConfigurationDocument(model, Canonical.Hash(Canonical.Document(model)), text)
            {
                Warnings = binder.Warnings.ToSorted(),
            },
            []
        );
    }
}
