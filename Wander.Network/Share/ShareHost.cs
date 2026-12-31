using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Wander.Core.Services;
using Wander.Core.Share;
using Wander.Network.Services;

namespace Wander.Network.Share
{
    /// <summary>
    /// Share as a program of its own, beside sync: the hub (web server and store), the receiver, or both. Sync speaks HTTP/2
    /// without TLS, which browsers refuse, so Share has its own port.
    /// </summary>
    public static class ShareHost
    {
        /// <summary>A machine's own settings: outside the program's folder, so an update never replaces them.</summary>
        public static string MachineSettings { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wander", "settings.json");

        public static IConfigurationBuilder AddShareSettings(this IConfigurationBuilder configuration, string[] args) => configuration
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(MachineSettings, optional: true)
            .AddCommandLine(args);

        public static ShareOptions ReadOptions(IConfiguration configuration) =>
            configuration.GetSection(ShareOptions.SectionName).Get<ShareOptions>() ?? new ShareOptions();

        /// <summary>Null when this machine is set up for neither.</summary>
        public static async Task<IHost?> BuildAsync(string[] args)
        {
            var options = ReadOptions(new ConfigurationBuilder().AddShareSettings(args).Build());
            if (options.Hub)
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
                builder.Configuration.AddShareSettings(args);
                // Never on every address: the tailnet and this machine
                var addresses = new[] { IPAddress.Loopback, await TailnetAddressAsync() };
                builder.WebHost.ConfigureKestrel(kestrel =>
                {
                    foreach (var address in addresses) kestrel.Listen(address, options.Port, l => l.Protocols = HttpProtocols.Http1);
                });
                return BuildHub(builder, options);
            }
            if (options.Receive)
            {
                var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
                builder.Configuration.AddShareSettings(args);
                AddReceiver(builder.Services, options);
                return builder.Build();
            }
            return null;
        }

        /// <param name="change">For tests: replaces services before the hub is built.</param>
        public static WebApplication BuildHub(WebApplicationBuilder builder, ShareOptions options, Action<IServiceCollection>? change = null)
        {
            var store = new OfferStore(options);   // here, so a missing folder stops the start and says why
            builder.Services.AddSingleton(store);
            builder.Services.AddSingleton<ShareEvents>();
            builder.Services.AddSingleton<TailscaleService>();
            builder.Services.AddSingleton<TailnetDirectory>();
            builder.Services.AddHostedService<ShareCleaner>();
            if (options.Receive) AddReceiver(builder.Services, options);
            else builder.Services.AddSingleton(Options.Create(options));

            change?.Invoke(builder.Services);
            var app = builder.Build();
            var events = app.Services.GetRequiredService<ShareEvents>();
            store.Changed += events.Tell;
            app.MapShare();
            return app;
        }

        private static void AddReceiver(IServiceCollection services, ShareOptions options)
        {
            services.AddSingleton(Options.Create(options));
            services.AddSingleton<ActivityLog>();
            services.AddSingleton(_ => new ShareClient(options.ResolvedHubUrl));
            services.AddHostedService<ShareReceiver>();
        }

        /// <summary>After a restart of the machine Tailscale can take a while; listening elsewhere instead would be worse.</summary>
        private static async Task<IPAddress> TailnetAddressAsync()
        {
            for (var tries = 0; ; tries++)
            {
                if (WanderHost.GetTailscaleIpAddress() is { } address) return address;
                if (tries == 60) throw new InvalidOperationException("Tailscale has no address on this machine.");
                if (tries == 0) Console.WriteLine("[Share] waiting for Tailscale");
                await Task.Delay(TimeSpan.FromSeconds(3));
            }
        }

        private sealed class ShareCleaner(OfferStore store) : BackgroundService
        {
            protected override async Task ExecuteAsync(CancellationToken stop)
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
                try
                {
                    do store.CleanUp();
                    while (await timer.WaitForNextTickAsync(stop));
                }
                catch (OperationCanceledException) { }
            }
        }

        private static class Options
        {
            public static Microsoft.Extensions.Options.IOptions<ShareOptions> Create(ShareOptions options) =>
                Microsoft.Extensions.Options.Options.Create(options);
        }
    }
}
