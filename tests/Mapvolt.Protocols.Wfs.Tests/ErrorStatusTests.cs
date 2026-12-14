namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Table D.2 of OGC 09-025r2 says 500 for OperationProcessingFailed and calls 400 deprecated. All other codes that we
/// send are mistakes of the client.
/// </summary>
public sealed class ErrorStatusTests
{
    [Theory]
    [InlineData("OperationProcessingFailed", 500)]
    [InlineData("OperationParsingFailed", 400)]
    [InlineData("MissingParameterValue", 400)]
    [InlineData("InvalidParameterValue", 400)]
    [InlineData("OperationNotSupported", 400)]
    [InlineData("OptionNotSupported", 400)]
    [InlineData("VersionNegotiationFailed", 400)]
    [InlineData("NoApplicableCode", 400)]
    public void Each_code_has_its_status(string code, int status) =>
        Assert.Equal(status, new WfsException(code, null, "text").Status);
}
