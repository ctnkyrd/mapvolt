using System.Globalization;
using System.Text;
using Mapvolt.Config;

namespace Mapvolt.Revisions.Worker;

/// <summary>
/// A second process that works on a revision directory. It says on standard output what it is about to do and what
/// is done, one line each, so that the test knows what a kill has hit. It ends when its standard input closes, so a
/// test run that dies leaves no process behind.
/// </summary>
/// <remarks>
/// <c>loop directory seed other</c>: stores and activates without a pause, after one round in the other directory. <c>hold directory</c>: takes the lock and keeps it.
/// <c>probe directory</c>: tries to take the lock, reads what is active, and ends.
/// <c>list directory</c>: says how many revisions the list has without an error, and ends.
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var store = new RevisionStore(args[1]);
        switch (args[0])
        {
            case "loop":
                EndWithStandardInput();
                return Loop(
                    store,
                    new RevisionStore(args[3]),
                    output,
                    new Random(int.Parse(args[2], CultureInfo.InvariantCulture))
                );
            case "hold":
                return Hold(store, output);
            case "probe":
                return Probe(store, output);
            case "list":
                output.WriteLine(Line("listed", store.List().Count(entry => entry.Error is null)));
                return 0;
            default:
                Console.Error.WriteLine($"Unknown mode '{args[0]}'.");
                return 64;
        }
    }

    private static int Loop(RevisionStore store, RevisionStore other, StreamWriter output, Random random)
    {
        // The first round of a new process is slow, because its code is compiled then. It is done elsewhere, so that
        // the kills hit the work on the files and not the compiler.
        using (var first = other.TryOpenWriter().Writer)
        {
            if (first is null || !Apply(other, first, StreamWriter.Null, random))
            {
                return Fail("the round in the other directory failed");
            }
        }

        var opened = store.TryOpenWriter();
        if (opened.Writer is null)
        {
            return Fail($"no writer: {opened.Error}");
        }

        using var writer = opened.Writer;
        output.WriteLine("ready");
        while (Apply(store, writer, output, random)) { }

        return 1;
    }

    private static bool Apply(RevisionStore store, RevisionWriter writer, StreamWriter output, Random random)
    {
        var active = store.ReadActive();
        var document = ConfigurationDocument.Parse(TextAfter(active.Number, random)).Document!;

        output.WriteLine("store");
        var stored = writer.Store(document, active, "worker");
        if (stored.Stored is null)
        {
            Console.Error.WriteLine($"not stored: {stored.Error}");
            return false;
        }

        output.WriteLine(Line("stored", stored.Stored.Number));
        output.WriteLine(Line("activate", stored.Stored.Number));
        var activated = writer.Activate(stored.Stored.Number);
        if (activated.Error is not null)
        {
            Console.Error.WriteLine($"not activated: {activated.Error}");
            return false;
        }

        output.WriteLine(Line("active", stored.Stored.Number));
        return true;
    }

    /// <summary>
    /// A valid document that names the revision it follows and ends with a mark. So the test can see from the text
    /// alone whether it belongs to the facts beside it and whether it is complete. The size differs, up to 256 KB.
    /// </summary>
    private static string TextAfter(long? parent, Random random)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# after {parent ?? 0}\nversion: 1\n");
        var lines = random.Next(1 << random.Next(13));
        for (var line = 0; line < lines; line++)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"# {random.NextInt64():x16} filling, filling, filling, filling\n"
            );
        }

        return text.Append("# end\n").ToString();
    }

    private static int Hold(RevisionStore store, StreamWriter output)
    {
        var opened = store.TryOpenWriter();
        output.WriteLine(opened.Error is null ? "locked" : opened.Error.Kind.ToString());
        Console.In.ReadToEnd();
        opened.Writer?.Dispose();
        return 0;
    }

    private static int Probe(RevisionStore store, StreamWriter output)
    {
        var opened = store.TryOpenWriter();
        output.WriteLine(opened.Error is null ? "locked" : opened.Error.Kind.ToString());
        output.WriteLine(opened.Writer is null ? "no writer" : "writer");
        opened.Writer?.Dispose();

        var active = store.ReadActive();
        output.WriteLine(active.Number is { } number ? Line("active", number) : $"nothing active, {active.IsDamaged}");
        output.WriteLine(active.Number is { } n && store.Read(n).Revision is { } revision ? revision.Facts.Sha256 : "");
        return 0;
    }

    private static string Line(string what, long number) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} {number}");

    private static int Fail(string reason)
    {
        Console.Error.WriteLine(reason);
        return 1;
    }

    private static void EndWithStandardInput() =>
        new Thread(() =>
        {
            Console.In.ReadToEnd();
            Environment.Exit(2);
        })
        {
            IsBackground = true,
        }.Start();
}
