using SpheneServices;
using SpheneShared.Services;
using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;

public class Program
{
    public static void Main(string[] args)
    {
        var hostBuilder = CreateHostBuilder(args);
        var host = hostBuilder.Build();

        using (var scope = host.Services.CreateScope())
        {
            var options = host.Services.GetService<IConfigurationService<ServicesConfiguration>>();
            var optionsServer = host.Services.GetService<IConfigurationService<ServerConfiguration>>();
            var logger = host.Services.GetService<ILogger<Program>>();
            logger.LogInformation("Loaded Sphene Services Configuration (IsMain: {isMain})", options.IsMain);
            logger.LogDebug("{config}", options.ToString());
            logger.LogInformation("Loaded Sphene Server Configuration (IsMain: {isMain})", optionsServer.IsMain);
            logger.LogDebug("{config}", optionsServer.ToString());
        }

        host.Run();
    }

    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .UseSystemd()
            .UseConsoleLifetime()
            .ConfigureAppConfiguration((ctx, config) =>
            {
                var appSettingsPath = Environment.GetEnvironmentVariable("APPSETTINGS_PATH");
                if (!string.IsNullOrEmpty(appSettingsPath))
                {
                    config.AddJsonFile(appSettingsPath, optional: true, reloadOnChange: true);
                }
                else
                {
                    config.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);
                }

                config.AddEnvironmentVariables();
            })
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.UseContentRoot(AppContext.BaseDirectory);
                webBuilder.ConfigureLogging((ctx, builder) =>
                {
                    builder.AddConfiguration(ctx.Configuration.GetSection("Logging"));
                    builder.AddFile(o => o.RootPath = AppContext.BaseDirectory);
                    FileLoggingProbe.Check(AppContext.BaseDirectory);
                });
                webBuilder.ConfigureKestrel((opt) =>
                {
                });
                webBuilder.UseStartup<Startup>();
            });
}
