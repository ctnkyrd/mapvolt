using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Mapvolt.Host.Tests;

/// <summary>Listens in the place of the server, and keeps what it was sent.</summary>
internal sealed class FalseServer(WebApplication app, string place) : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public List<(string What, byte[] Body)> Requests { get; } = [];

    public static async Task<FalseServer> StartAsync(AdminRig rig, Func<HttpContext, Task> answer)
    {
        Directory.CreateDirectory(rig.Admin);
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.ListenUnixSocket(rig.Socket));
        var app = builder.Build();
        var server = new FalseServer(app, rig.Admin);
        app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            server.Requests.Add(
                ($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}", body.ToArray())
            );
            await answer(context);
        });
        await app.StartAsync(Ct);
        return server;
    }

    public static Task<FalseServer> StartAsync(AdminRig rig, string body, int code = 200, string? version = null) =>
        StartAsync(rig, context =>
        {
            context.Response.StatusCode = code;
            context.Response.Headers["Mapvolt-Version"] = version ?? MapvoltHost.Version;
            return context.Response.WriteAsync(body);
        });

    public async ValueTask DisposeAsync()
    {
        using var now = new CancellationTokenSource(0);
        await app.StopAsync(now.Token);
        await app.DisposeAsync();
        Directory.Delete(place, recursive: true);
    }
}
