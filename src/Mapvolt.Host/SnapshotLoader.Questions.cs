using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The questions of the loop. A source that raised a doubt is asked whether it answers at all, with an inspection of one
/// of its layers whose result is dropped. A question that fails refuses the source, and a refused source is asked in
/// each round until it answers.
/// </summary>
internal sealed partial class SnapshotLoader
{
    /// <summary>A question may last this much longer than the deadline, so that a statement timeout reaches it as an answer.</summary>
    private static readonly TimeSpan QuestionMargin = TimeSpan.FromSeconds(5);

    // Only the loop uses it: the sources whose refusal the log has told.
    private readonly HashSet<string> _announced = new(StringComparer.Ordinal);

    /// <summary>
    /// What one question came to, for the loop to act on. <c>Failure</c>: the source is refused, with this error.
    /// <c>Facts</c>: it answered, and these are the facts of <c>Layer</c>. <c>Unexpected</c>: a bug or a state that was not
    /// foreseen. With none of the three, the state of the source already says what follows.
    /// </summary>
    private readonly record struct Asked(
        string Source,
        string Layer,
        Exception? Failure = null,
        LayerFacts? Facts = null,
        ExceptionDispatchInfo? Unexpected = null
    );

    /// <summary>
    /// One question to each source that is doubtful or refused, side by side, and what follows from them. The questions
    /// only report; the sets of the loop are changed here, on its own thread, in the order of the document. Returns the
    /// first unexpected exception of a question, for the round to throw when it is done.
    /// </summary>
    private async Task<ExceptionDispatchInfo?> AskSilentSourcesAsync(Snapshot before, CancellationToken ct)
    {
        var limit = document.Server.Limits.Deadline + QuestionMargin;
        var results = await Task.WhenAll(
            _layersOf.Where(source => state.BeginQuestion(source.Key)).Select(source => AskAsync(source, limit, ct))
        );
        ct.ThrowIfCancellationRequested(); // as after the compile

        foreach (var result in results)
        {
            if (result.Failure is { } failure && _announced.Add(result.Source))
            {
                // Tables may change during an outage, so all of its layers are read again when it returns.
                _unchecked = [.. _unchecked.Union(_layersOf[result.Source].Select(l => l.Name))];
                Silent(failure, result.Source, (int)retry.TotalSeconds);
            }
            else if (
                result.Facts is { } answer
                && before.Layers.TryGetValue(result.Layer, out var drawn)
                && !SameFacts(drawn.Facts, answer with { Extent = drawn.Facts.Extent })
                && !_unchecked.Contains(result.Layer)
            )
            {
                // The question has refreshed what the source knows of the table: the layer is read again in this round.
                _unchecked = _unchecked.Add(result.Layer);
            }
        }

        foreach (var name in _announced.Where(name => !state.IsRefused(name)).ToList())
        {
            _announced.Remove(name);
            Answers(name);
        }
        return results.Select(r => r.Unexpected).FirstOrDefault(e => e is not null);
    }

    /// <summary>
    /// What a drawn layer is, as far as a map and Capabilities can tell. A row estimate, warnings and the flag for
    /// overlapping polygons say nothing about the table that a client would see.
    /// </summary>
    private static bool SameFacts(LayerFacts a, LayerFacts b) =>
        a.Key.SequenceEqual(b.Key) && a.Columns.SequenceEqual(b.Columns) && Plain(a) == Plain(b);

    private static LayerFacts Plain(LayerFacts facts) =>
        facts with
        {
            Key = default,
            Columns = default,
            Warnings = default,
            EstimatedRows = 0,
            PolygonsOverlap = null,
        };

    /// <summary>Asks one source. It never throws, except when the loop is stopping.</summary>
    private async Task<Asked> AskAsync(IGrouping<string, LayerDefinition> source, TimeSpan limit, CancellationToken ct)
    {
        var layers = source.ToArray();
        // The extent is given, so that the table is not read for it.
        var layer = layers[Random.Shared.Next(layers.Length)];
        var asked = layer.Name;
        layer = layer with { Extent = layer.Extent ?? new Box(0, 0, 1, 1) };

        using var own = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var question = sources.Get(source.Key).InspectAsync(layer, own.Token).AsTask();
        try
        {
            var facts = await question.WaitAsync(limit, _time, ct);
            return new Asked(source.Key, asked, Facts: facts);
        }
        catch (TimeoutException error)
        {
            Stop(own, question);
            return Unanswered(source.Key, asked, error);
        }
        catch (MapvoltException error)
            when (error.Kind == ErrorKind.SourceUnavailable && !ObservedSources.HasSqlState(error))
        {
            return Unanswered(source.Key, asked, error);
        }
        catch (MapvoltException)
        {
            // An answer, as the sources see it, or a full pool: the state of the source already says what follows.
            return new Asked(source.Key, asked);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // The other questions go on, and the round is finished before this one is reported.
            return new Asked(source.Key, asked, Unexpected: ExceptionDispatchInfo.Capture(error));
        }
    }

    /// <summary>
    /// A question that ignores its token goes on, and nobody waits for it. Cancelling runs code of the source, which can
    /// throw, and its end is observed and dropped.
    /// </summary>
    private static void Stop(CancellationTokenSource own, Task question)
    {
        _ = question.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        try
        {
            own.Cancel();
        }
        catch (AggregateException)
        {
            // Nothing is left to do with a source that fails to stop.
        }
    }

    /// <summary>A question failed: the source is refused at once, unless an answer came while it ran.</summary>
    private Asked Unanswered(string source, string layer, Exception error) =>
        new(source, layer, Failure: state.Refuse(source) ? error : null);

    [LoggerMessage(
        LogLevel.Warning,
        "Source {Source} does not answer. Its maps are refused, and it is asked again every {Seconds} s."
    )]
    private partial void Silent(Exception error, string source, int seconds);

    [LoggerMessage(LogLevel.Information, "Maps of source {Source} are drawn again.")]
    private partial void Answers(string source);
}
