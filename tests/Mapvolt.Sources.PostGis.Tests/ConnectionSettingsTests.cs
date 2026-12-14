using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>What the reader adds to the operator's connection text. No database is needed.</summary>
public sealed class ConnectionSettingsTests
{
    // Read back from the finished text, as the driver does it, and not from the object that was filled.
    private static NpgsqlConnectionStringBuilder Settings(string text) =>
        new(
            Database
                .Settings(
                    text,
                    new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
                    new PostGisLimits()
                )
                .ConnectionString
        );

    [Fact]
    public void GSS_encryption_is_off_when_the_text_does_not_mention_it() =>
        Assert.Equal(GssEncryptionMode.Disable, Settings("Host=db;Username=reader").GssEncryptionMode);

    /// <summary>Prefer is the default of the driver: written down, it is still a decision of the operator.</summary>
    [Theory]
    [InlineData("GSS Encryption Mode=Prefer", GssEncryptionMode.Prefer)]
    [InlineData("Gss Encryption Mode=Require", GssEncryptionMode.Require)]
    [InlineData("gss encryption mode=require", GssEncryptionMode.Require)]
    [InlineData("GssEncryptionMode=Prefer", GssEncryptionMode.Prefer)]
    [InlineData("GSS Encryption Mode=Disable", GssEncryptionMode.Disable)]
    public void GSS_encryption_stays_as_the_text_sets_it(string setting, GssEncryptionMode expected) =>
        Assert.Equal(expected, Settings($"Host=db;{setting};Username=reader").GssEncryptionMode);
}
