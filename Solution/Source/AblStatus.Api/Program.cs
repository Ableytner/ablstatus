using System.Text.Json;
using System.Text.Json.Serialization;
using AblStatus.Api.Configuration;
using AblStatus.Api.Services;
using AblStatus.Core.Collectors;
using AblStatus.DataAccess;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // The database lives on the /data volume (pre-created in the Dockerfile).
        const string DbPath = "/data/ablstatus.db";

        // Fail fast if /data isn't writable — the SQLite DB and the notice file
        // both live there, so a read-only /data means the app can't do anything.
        EnsureDirectoryWritable(Path.GetDirectoryName(DbPath)!);

        // ---- configuration ----
        var options = AblStatusOptions.Load(builder.Configuration);
        options.Validate();

        // ---- services ----
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => Store.Open(DbPath));
        builder.Services.AddSingleton<NoticeFile>();
        builder.Services.AddSingleton<CollectorStatus>();
        builder.Services.AddSingleton<ActiveServices>();
        builder.Services.AddSingleton<SyncRegistry>();
        builder.Services.AddSingleton<InMemoryCache>();
        builder.Services.AddSingleton<SnapshotReader>();
        builder.Services.AddHttpClient("prometheus", c => c.Timeout = TimeSpan.FromSeconds(10));
        builder.Services.AddHttpClient("loki", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            if (!string.IsNullOrEmpty(options.LokiUrl))
            {
                c.BaseAddress = new Uri(options.LokiUrl.TrimEnd('/') + "/");
            }
        });
        builder.Services.AddSingleton(sp => new LokiClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("loki")));
        builder.Services.AddSingleton<ICollector>(sp => new PrometheusCollector(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("prometheus"),
            options.PrometheusUrl,
            sp.GetRequiredService<Store>(),
            sp.GetRequiredService<ActiveServices>(),
            sp.GetRequiredService<SyncRegistry>(),
            sp.GetRequiredService<ILogger<PrometheusCollector>>()));
        builder.Services.AddHostedService<CollectorService>();
        builder.Services.AddHostedService<PruneService>();

        builder.Services
            .AddControllers()
            .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = ctx =>
                new BadRequestObjectResult(ctx.ModelState))
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            });

        var app = builder.Build();

        // ---- origin-reflecting CORS (useful when the dashboard is served from a
        // different origin than the API, e.g. behind a tunnel) ----
        app.Use(async (ctx, next) =>
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0)
            {
                ctx.Response.Headers["Access-Control-Allow-Origin"] = origin;
                ctx.Response.Headers["Access-Control-Allow-Credentials"] = "true";
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
                ctx.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
                ctx.Response.Headers["Access-Control-Max-Age"] = "86400";
                if (ctx.Request.Method == HttpMethods.Options)
                {
                    ctx.Response.StatusCode = 204;
                    return;
                }
            }

            await next();
        });

        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = (ctx) => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });

        // SPA routes.
        var wwwroot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        app.MapGet("/service/{id?}", (string? id) => Results.File(Path.Combine(wwwroot, "service.html"), "text/html"));
        app.MapFallbackToFile("index.html");

        app.MapControllers();

        app.Run();
    }

    /// <summary>
    /// Verifies that <paramref name="dir"/> exists and is writable, throwing a
    /// descriptive exception otherwise.
    /// </summary>
    private static void EnsureDirectoryWritable(string dir)
    {
        if (!Directory.Exists(dir))
        {
            throw new InvalidOperationException(
                $"Data directory '{dir}' does not exist. Create it on the host before " +
                $"starting the container: mkdir -p data && chmod 777 data");
        }

        var probe = Path.Combine(dir, $".ablstatus-write-probe-{Guid.NewGuid():N}");
        try
        {
            using var fs = File.Create(probe);
            fs.WriteByte(1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Data directory '{dir}' is not writable by the app user (UID 1654). " +
                $"The container runs as a non-root user and bind mounts keep their " +
                $"host ownership, so the host directory must be writable by UID 1654. " +
                $"Fix it on the host, then restart the container: " +
                $"sudo chown -R 1654:1654 data && sudo chmod 777 data",
                ex);
        }
        finally
        {
            try { File.Delete(probe); } catch { /* best effort */ }
        }
    }
}
