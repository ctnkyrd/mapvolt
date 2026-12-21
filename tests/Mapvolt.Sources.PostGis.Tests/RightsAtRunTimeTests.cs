using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A right that is missing while a map is read, or while the connection is opened, still counts as a source that
/// cannot be read now. Only the inspection of a table judges it in another way.
/// </summary>
public sealed class RightsAtRunTimeTests : IAsyncLifetime
{
    private const string Text =
        "Source city, layer harbour: the database does not let this server read the table. Ask the operator to grant "
        + "SELECT on it, USAGE on its schema and USAGE on the schema that holds PostGIS.";

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    /// <summary>In the second case the map is read by an instance that did not inspect the layer and asks the catalog first.</summary>
    [Theory]
    [InlineData("REVOKE SELECT ON berths", false)]
    [InlineData("REVOKE SELECT ON berths", true)]
    [InlineData("REVOKE USAGE ON SCHEMA rights_tests", false)]
    [InlineData("REVOKE USAGE ON SCHEMA rights_tests", true)]
    public async Task A_right_that_disappears_makes_the_map_unavailable(string revoke, bool otherInstance)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync($"{RightsSchema.Berths} GRANT SELECT ON berths TO {RightsSchema.Reader};");
        await using var first = RightsSchema.Sources();
        await using var second = RightsSchema.Sources();
        var layer = RightsSchema.Layer();
        var facts = await first.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
        var source = (otherInstance ? second : first).Get("city");
        await RightsSchema.RunAsync($"{revoke} FROM {RightsSchema.Reader};");

        var error = await Assert.ThrowsAsync<MapvoltException>(() => RightsSchema.DrawAsync(source, layer, facts));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Text, error.Message);
    }
}

/// <summary>The same code of PostgreSQL before any table is asked for. Needs no database.</summary>
public sealed class RightsOfTheConnectionTests
{
    [Fact]
    public async Task A_missing_right_keeps_its_kind_where_errors_of_the_driver_are_translated()
    {
        var definition = new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
        await using var database = new Database(definition, _ => "Host=db;Username=reader", new PostGisLimits());
        var denied = new PostgresException("secret", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege);

        Assert.Equal(ErrorKind.SourceUnavailable, database.Translate(denied, "harbour").Kind);
        Assert.Equal(ErrorKind.SourceUnavailable, database.Translate(denied, null).Kind);
    }

    /// <summary>What PostgreSQL answers to a user without the right CONNECT on the database.</summary>
    [Fact]
    public async Task A_database_that_does_not_let_the_user_connect_is_unavailable_at_the_inspection()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var refusal = RefuseLoginAsync(listener, ct);
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { Deadline = TimeSpan.FromSeconds(5) },
            connection: $"Host=127.0.0.1;Port={port};Username=spyuser;Database=secretdb;SslMode=Disable"
        );

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), RightsSchema.Layer());

        await refusal;
        var cause = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, cause.SqlState);
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.DoesNotContain("secretdb", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("spyuser", error.Message, StringComparison.Ordinal);
    }

    /// <summary>One login: reads the startup message and answers with an ErrorResponse of the PostgreSQL protocol 3.0.</summary>
    private static async Task RefuseLoginAsync(TcpListener listener, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var length = new byte[4];
        await stream.ReadExactlyAsync(length, ct);
        await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32BigEndian(length) - 4], ct);

        var fields = Encoding.UTF8.GetBytes(
            "SFATAL\0VFATAL\0C42501\0Mpermission denied for database \"secretdb\"\0DUser does not have CONNECT privilege.\0\0"
        );
        var answer = new byte[5 + fields.Length];
        answer[0] = (byte)'E';
        BinaryPrimitives.WriteInt32BigEndian(answer.AsSpan(1), 4 + fields.Length);
        fields.CopyTo(answer, 5);
        await stream.WriteAsync(answer, ct);
    }
}
