using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Protocols.Wfs;
using Mapvolt.Protocols.Wms;
using Mapvolt.Render;
using Mapvolt.Sources.PostGis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>Builds the server application. Tests build it too and start it on port 0.</summary>
public static class MapvoltHost
{
    /// <summary>A bare start listens on localhost only. The container image sets all addresses.</summary>
    public const string DefaultListen = CommandLine.DefaultListen;

    /// <summary>Environment variable that sets the listen address, like <c>--listen</c>.</summary>
    public const string ListenVariable = CommandLine.ListenVariable;

    // The WMS module accepts a query of 32 KB, and the request line adds the method, the path and the version.
    private const int LargestRequestLine = 40 * 1024;
    private const int LargestHeaders = 32 * 1024;

    // A body is never needed. The smallest limit that a client with a normal POST still passes.
    private const int LargestBody = 4 * 1024;

    // A running map ends at its deadline, and the answer needs a moment to leave.
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MostPatience = TimeSpan.FromSeconds(5);

    /// <summary>The version of this build, without the build metadata after a plus sign.</summary>
    public static string Version { get; } =
        typeof(MapvoltHost)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>Creates the application. It is not started and has opened no port.</summary>
    /// <exception cref="ArgumentException">The command line is wrong, for example a listen address that is not <c>host:port</c>.</exception>
    /// <exception cref="StartupRefusedException">The document cannot be read or has errors, or a source has no connection.</exception>
    public static WebApplication Build(string[] args)
    {
        var line = CommandLine.Parse(args, Environment.GetEnvironmentVariable);
        if (line.Command != CommandKind.Serve)
        {
            throw new ArgumentException($"The command '{line.Command}' does not start a server. Use serve.");
        }

        var document = line.ConfigFile is { } file ? ConfigFile.Load(file) : Empty();
        var secrets = new Secrets(
            document.Sources.Select(s => ConnectionReference.Resolve(s.Connection)).OfType<string>()
        );
        var state = new ServerState();
        var outcome = new Outcome();
        var limits = document.Server.Limits;

        var projection = new ClosedFormProjection();
        var postgres = CreateSources(document, line.ConfigFile, projection);
        var slots = new CpuSlots();
        var budget = new MemoryBudget();
        // Long native calls must not take the threads that Kestrel needs.
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, slots.MinThreads), Math.Max(io, slots.MinThreads));

        var builder = WebApplication.CreateSlimBuilder(
            // The name is fixed: in Development the framework answers a failed request with a page that holds the stack
            // trace, the query and every header. Nothing of ours reads the name.
            new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                EnvironmentName = Environments.Production,
                // Not the command line of the program: one fixed setting of the framework. The builder reads
                // appsettings.json beside the program and watches it for changes, before ForgetForeignSettings runs.
                // A place that forbids file watchers (the sandbox of Homebrew) then stops the start without a word.
                Args = ["--hostBuilder:reloadConfigOnChange=false"],
            }
        );
        ForgetForeignSettings(builder.Configuration);
        builder.WebHost.UseUrls(line.ListenUrl);
        builder.WebHost.ConfigureKestrel(Kestrel);
        builder
            .Services.AddOptions<SocketTransportOptions>()
            .Configure<ILoggerFactory>(
                (sockets, loggers) =>
                    sockets.CreateBoundListenSocket = endpoint =>
                        ListenSocket.Create(endpoint, loggers.CreateLogger(typeof(ListenSocket).FullName!))
            );
        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning).AddFilter("System", LogLevel.Warning);
        // No access log at the default level: it would hold every query string. Start and stop messages stay.
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
        builder.Services.AddSingleton<ILoggerProvider>(new LineLoggerProvider(secrets, Console.Out));
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = limits.Deadline + ShutdownGrace);

        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton<ISnapshotProvider>(state);
        builder.Services.AddSingleton(outcome);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton<IProjection>(projection);
        // By factory, so that the container disposes them after the last request.
        builder.Services.AddSingleton(_ => postgres);
        // A read that is cancelled after this long without a first chunk is a doubt: a silent database ends a read only
        // at its deadline.
        var patience = limits.Deadline / 2 < MostPatience ? limits.Deadline / 2 : MostPatience;
        builder.Services.AddSingleton<IVectorSources>(services => new ObservedSources(
            services.GetRequiredService<PostGisSources>(),
            state,
            patience
        ));
        builder.Services.AddSingleton(_ => slots);
        builder.Services.AddSingleton(budget);
        builder.Services.AddSingleton<IMemoryBudget>(budget);
        builder.Services.AddSingleton<IMapRenderer>(services => new SkippedRowsLog(
            new MapRenderer(
                services.GetRequiredService<IVectorSources>(),
                projection,
                new SkiaRasterizer(),
                new PngEncoder(),
                budget,
                slots
            ),
            services.GetRequiredService<ILogger<SkippedRowsLog>>(),
            TimeProvider.System
        ));

        // The pages of WFS share sources, projection, budget and slots with the maps: no second pool, no second budget.
        builder.Services.AddSingleton(services => new FeatureReader(
            services.GetRequiredService<IVectorSources>(),
            projection,
            budget,
            slots
        ));

        builder.Services.AddHostedService(services => new BusyLog(
            budget.Load.TakeReport,
            services.GetRequiredService<ILogger<BusyLog>>(),
            TimeProvider.System
        ));

        var keysPath = Environment.GetEnvironmentVariable(KeyFile.Variable);
        if (!string.IsNullOrEmpty(keysPath))
        {
            // By factory, so that the container disposes it after the last request.
            builder.Services.AddSingleton(services =>
                state.Keys = new KeyFile(
                    keysPath,
                    KeyFileSystem.Instance,
                    TimeProvider.System,
                    services.GetRequiredService<ILoggerFactory>().CreateLogger<KeyFile>()
                )
            );
            builder.Services.AddHostedService(services => new KeyFileService(services.GetRequiredService<KeyFile>()));
        }

        if (line.ConfigFile is { } path)
        {
            builder.Services.AddSingleton<IHostedService>(services => new SnapshotLoader(
                document,
                path,
                services.GetRequiredService<IVectorSources>(),
                projection,
                state,
                outcome,
                secrets,
                services.GetRequiredService<IHostApplicationLifetime>(),
                services.GetRequiredService<ILogger<SnapshotLoader>>(),
                Console.Error,
                SnapshotLoader.RetryEvery,
                TimeProvider.System,
                services.GetService<KeyFile>()
            ));
        }
        else
        {
            // Nothing to compile and nothing to wait for: ready at once.
            state.Activate(
                new Snapshot(
                    0,
                    document.Digest,
                    document.Server,
                    [.. SnapshotCompiler.OfferedCrs.Select(projection.Resolve)],
                    [],
                    FrozenDictionary<string, CompiledLayer>.Empty
                )
            );
        }

        var app = builder.Build();
        // Our own line about the open addresses, with the words that people and scripts look for. The framework's
        // line is dropped by the logger, because it passes the value filter (see LineLoggerProvider).
        var listening = app
            .Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger(LineLoggerProvider.ListeningCategory);
        app.Lifetime.ApplicationStarted.Register(() =>
            listening.LogInformation("Now listening on: {Addresses}", string.Join(", ", app.Urls))
        );
        app.Use(next => Cors.Wrap(next, () => state.Current?.Server ?? document.Server));
        var access = new AccessStep(state, app.Services.GetRequiredService<ILogger<AccessStep>>());
        app.Use(access.Wrap);
        app.Lifetime.ApplicationStopping.Register(access.Stop);
        Health.Map(app, state);
        StartPage.Map(app, state, Version, line.ConfigFile is not null);
        app.MapWms(
            new WmsOptions
            {
                PictureSide = snapshot => budget.PictureSideFor(snapshot.Server.Limits),
                Client = access.ClientOf,
            }
        );
        app.MapWfs(new WfsOptions { PublicAddress = PublicAddress.Of, Client = access.ClientOf });
        return app;
    }

    /// <summary>
    /// The document, the command line and its two variables (<see cref="CommandLine"/>) are the only settings of the
    /// server. The framework would also read other variables and <c>appsettings.json</c> beside the program, and follow
    /// changes of that file: they could open another address than <c>--listen</c>, believe every forwarded header or
    /// refuse the health check.
    /// </summary>
    private static void ForgetForeignSettings(IConfigurationBuilder settings)
    {
        foreach (var source in settings.Sources.Where(source => source is not MemoryConfigurationSource).ToList())
        {
            settings.Sources.Remove(source);
        }
    }

    private static void Kestrel(KestrelServerOptions server)
    {
        server.AddServerHeader = false;
        server.Limits.MaxRequestLineSize = LargestRequestLine;
        server.Limits.MaxRequestBufferSize = LargestRequestLine + LargestHeaders;
        server.Limits.MaxRequestHeadersTotalSize = LargestHeaders;
        server.Limits.MaxRequestBodySize = LargestBody;
        // A client that opens a connection and then sends nothing, or one byte a minute, is dropped.
        server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
        // For the small answers outside of WMS. Maps and Capabilities apply the rule themselves, more exactly.
        var slow = SlowClientRule.Default;
        server.Limits.MinResponseDataRate = new MinDataRate(slow.BytesPerSecond, slow.Grace);
    }

    private static PostGisSources CreateSources(ConfigurationDocument document, string? file, IProjection projection)
    {
        try
        {
            return new PostGisSources(
                document.Sources,
                ConnectionReference.Resolve,
                projection,
                PostGisLimits.From(document.Server.Limits)
            );
        }
        catch (MapvoltException error)
        {
            throw new StartupRefusedException([$"{file}: {error.Message}"]);
        }
    }

    /// <summary>The defaults of section 1.2, from a document that says nothing but its version.</summary>
    private static ConfigurationDocument Empty() =>
        ConfigurationDocument.Parse("version: 1\n").Document
        ?? throw new InvalidOperationException("The built-in empty document is refused by the configuration reader.");
}
