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
using Microsoft.Extensions.Options;

namespace Mapvolt.Host;

/// <summary>Builds the server application. Tests build it too and start it on port 0.</summary>
public static class MapvoltHost
{
    /// <summary>A bare start listens on localhost only. The container image sets all addresses.</summary>
    public const string DefaultListen = CommandLine.DefaultListen;

    /// <summary>Environment variable that sets the listen address, like <c>--listen</c>.</summary>
    public const string ListenVariable = CommandLine.ListenVariable;

    /// <summary>Environment variable that names the data directory, like <c>--data-dir</c>.</summary>
    public const string DataDirectoryVariable = CommandLine.DataDirectoryVariable;

    /// <summary>The data directory if neither the option nor the variable names one.</summary>
    public const string DefaultDataDirectory = CommandLine.DefaultDataDirectory;

    // The WMS module accepts a query of 32 KB, and the request line adds the method, the path and the version.
    private const int LargestRequestLine = 40 * 1024;
    private const int LargestHeaders = 32 * 1024;

    // A body is never needed. The smallest limit that a client with a normal POST still passes.
    private const int LargestBody = 4 * 1024;

    private static readonly TimeSpan MostPatience = TimeSpan.FromSeconds(5);

    /// <summary>The version of this build, without the build metadata after a plus sign.</summary>
    public static string Version { get; } =
        typeof(MapvoltHost)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    /// <summary>Creates the application. It is not started and has opened no port.</summary>
    /// <exception cref="ArgumentException">The command line is wrong, for example a listen address that is not <c>host:port</c>.</exception>
    /// <exception cref="StartupRefusedException">
    /// The document of <c>--config</c> cannot be read or has errors, or a source of it has no connection. The data
    /// directory holds revisions and there is <c>--config</c>. Without it: another process holds the lock of the
    /// directory, locks do nothing there, or it cannot be created or opened.
    /// </exception>
    public static WebApplication Build(string[] args)
    {
        var line = CommandLine.Parse(args, Environment.GetEnvironmentVariable);
        if (line.Command != CommandKind.Serve)
        {
            throw new ArgumentException($"The command '{line.Command}' does not start a server. Use serve.");
        }

        // Without --config this takes the lock of the data directory.
        var choice = StartChoice.Make(line);
        try
        {
            return Assemble(line, choice);
        }
        catch
        {
            choice.Dispose(); // a start that fails leaves the directory free
            throw;
        }
    }

    private static WebApplication Assemble(CommandLine line, StartChoice choice)
    {
        var document = choice.Document;
        var secrets = Secrets.None; // it learns each connection when that is read
        var state = new ServerState();
        var outcome = new Outcome();

        var projection = new ClosedFormProjection();
        var postgres = SourceSet.Create(
            document,
            stored: line.ConfigFile is null,
            choice.Label,
            source => new PostGisSources(
                [source],
                reference => Resolve(reference, secrets),
                projection,
                PostGisLimits.From(document.Server.Limits)
            )
        );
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

        // By factory, so that the container releases the lock.
        builder.Services.AddSingleton(_ => choice);
        // By factory, so that the container disposes it, and with it the connections, after the last request.
        var compiles = line.ConfigFile is not null || choice.Revision > SnapshotLoader.NotStored;
        builder.Services.AddSingleton(services => new LiveConfigurations(
            Configure(services, choice, compiles, postgres, state),
            services.GetRequiredService<IOptions<HostOptions>>().Value,
            services.GetRequiredService<ILogger<LiveConfigurations>>()
        ));
        builder.Services.AddSingleton<ISnapshotProvider>(services => services.GetRequiredService<LiveConfigurations>());
        // Only for tests: the state of the moment. What works for a request asks the configurations each time.
        builder.Services.AddTransient(services => services.GetRequiredService<LiveConfigurations>().Active.State);
        builder.Services.AddSingleton(outcome);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton<IProjection>(projection);
        builder.Services.AddSingleton(_ => slots);
        builder.Services.AddSingleton(budget);
        builder.Services.AddSingleton<IMemoryBudget>(budget);
        builder.Services.AddSingleton<IMapRenderer>(services => new SkippedRowsLog(
            new ConfigurationRenderer(services.GetRequiredService<LiveConfigurations>()),
            services.GetRequiredService<ILogger<SkippedRowsLog>>(),
            TimeProvider.System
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
            builder.Services.AddSingleton(services => new KeyFile(
                keysPath,
                KeyFileSystem.Instance,
                TimeProvider.System,
                services.GetRequiredService<ILoggerFactory>().CreateLogger<KeyFile>()
            ));
            builder.Services.AddHostedService(services => new KeyFileService(services.GetRequiredService<KeyFile>()));
        }

        builder.Services.AddHostedService(services => services.GetRequiredService<LiveConfigurations>());

        if (choice.IsUnreadable)
        {
            state.MarkUnreadable(); // alive, and never ready
        }
        else if (!compiles)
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
        // The container disposes what it was asked for, in reverse order. So the lock goes after everything that serves.
        _ = app.Services.GetRequiredService<StartChoice>();
        var told = app.Services.GetRequiredService<ILogger<StartChoice>>();
        foreach (var (level, text) in choice.Lines)
        {
            told.Log(level, "{Line}", text);
        }
        // Our own line about the open addresses, with the words that people and scripts look for. The framework's
        // line is dropped by the logger, because it passes the value filter (see LineLoggerProvider).
        var listening = app
            .Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger(LineLoggerProvider.ListeningCategory);
        app.Lifetime.ApplicationStarted.Register(() =>
            listening.LogInformation("Now listening on: {Addresses}", string.Join(", ", app.Urls))
        );
        var all = app.Services.GetRequiredService<LiveConfigurations>();
        ServerState Active() => all.Active.State;
        app.Use(all.Wrap); // around everything that asks for the active configuration
        app.Use(next => Cors.Wrap(next, () => all.Current?.Server ?? all.Active.Document.Server));
        var access = new AccessStep(Active, app.Services.GetRequiredService<ILogger<AccessStep>>());
        app.Use(access.Wrap);
        app.Lifetime.ApplicationStopping.Register(access.Stop);
        Health.Map(app, Active);
        StartPage.Map(app, Active, Version, line.ConfigFile is not null);
        app.MapWms(
            new WmsOptions
            {
                PictureSide = snapshot => budget.PictureSideFor(snapshot.Server.Limits),
                Client = access.ClientOf,
            }
        );
        app.MapWfs(
            new WfsOptions
            {
                PublicAddress = PublicAddress.Of,
                Client = access.ClientOf,
                // By the snapshot that the request took. The active configuration may be another one by now.
                Features = snapshot => all.Of(snapshot).Features,
            }
        );
        return app;
    }

    /// <summary>
    /// The connection text behind a reference. It is read once for its use, and hidden before anything can use it: a file
    /// that changes between two reads would otherwise give a password that the log does not know.
    /// </summary>
    private static string? Resolve(string reference, Secrets secrets)
    {
        var text = ConnectionReference.Resolve(reference);
        if (text is not null)
        {
            secrets.Add(text);
        }
        return text;
    }

    /// <summary>
    /// The configuration of the document that the server starts with. Its own: the connections, the state, the renderer,
    /// the reader and the loop. Maps and pages share the connections, and everything else is shared by the whole server,
    /// so there is never a second memory budget.
    /// </summary>
    private static LiveConfiguration Configure(
        IServiceProvider services,
        StartChoice choice,
        bool compiles,
        SourceSet postgres,
        ServerState state
    )
    {
        // Asked for here, so that the container disposes the slots and the file of keys after the configuration.
        var slots = services.GetRequiredService<CpuSlots>();
        var keys = state.Keys = services.GetService<KeyFile>();
        var budget = services.GetRequiredService<MemoryBudget>();
        var projection = services.GetRequiredService<IProjection>();
        // A read that is cancelled after this long without a first chunk is a doubt: a silent database ends a read only
        // at its deadline.
        var deadline = choice.Document.Server.Limits.Deadline;
        var sources = new ObservedSources(postgres, state, deadline / 2 < MostPatience ? deadline / 2 : MostPatience);
        var loop = compiles
            ? new SnapshotLoader(
                choice.Document,
                choice.Label,
                sources,
                projection,
                state,
                services.GetRequiredService<Outcome>(),
                services.GetRequiredService<Secrets>(),
                services.GetRequiredService<IHostApplicationLifetime>(),
                services.GetRequiredService<ILogger<SnapshotLoader>>(),
                Console.Error,
                SnapshotLoader.RetryEvery,
                TimeProvider.System,
                keys,
                choice.Revision
            )
            : null;
        return new LiveConfiguration(
            choice.Document,
            state,
            new MapRenderer(sources, projection, new SkiaRasterizer(), new PngEncoder(), budget, slots),
            new FeatureReader(sources, projection, budget, slots),
            loop,
            postgres
        );
    }

    /// <summary>
    /// The document, the command line and its variables (<see cref="CommandLine"/>) are the only settings of the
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
}
