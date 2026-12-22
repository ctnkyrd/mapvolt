namespace Mapvolt.Host.Tests;

/// <summary>What a command does when its own side fails half way.</summary>
[Trait("Package", "Admin")]
public sealed class AdminClientUnitTests : IDisposable
{
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task A_document_that_cannot_be_written_is_an_error()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        using var closed = new MemoryStream([], writable: false);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await Cli.RunAsync(["show", "--data-dir", _rig.Data], output, error, closed);

        Assert.Equal(
            (
                1,
                "",
                "mapvolt: The document could not be written to standard output, so what arrived is incomplete. Do not use it.\n"
            ),
            (code, output.ToString(), error.ToString())
        );
    }
}
