using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WakfuCompanion;

internal static class Program
{
    private const string Origin = "http://127.0.0.1:18432";
    private static readonly Uri[] Mirrors =
    [
        new("https://smiorld.github.io/Wakfu-Companion/"),
        new("https://t2chips.flashhub.net/Wakfu-Companion/")
    ];

    [STAThread]
    public static void Main(string[] args)
    {
        bool headless = args.Contains("--headless");
        int portArg = Array.IndexOf(args, "--port");
        int port = headless && portArg >= 0 && portArg + 1 < args.Length &&
            int.TryParse(args[portArg + 1], out int selectedPort) && selectedPort is > 1023 and <= 65535
            ? selectedPort : 18432;
        string origin = port == 18432 ? Origin : $"http://127.0.0.1:{port}";
        string instanceName = port == 18432 ? @"Local\WakfuCompanion" : $@"Local\WakfuCompanion-{port}";
        using var instance = new Mutex(true, instanceName, out bool first);
        if (!first)
        {
            if (!headless) Open(Origin);
            return;
        }
        string? Option(string key)
        {
            int index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
        }

        string state = Option("--state") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WakfuCompanion");
        Directory.CreateDirectory(state);
        string? site = Option("--site");
        using var frontend = new FrontendStore(site, Path.Combine(state, "frontends"), Mirrors);
        var logs = new LogSource(Option("--appdata") ??
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), state, Option("--logs"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(origin);
        var app = builder.Build();
        bool updatesEnabled = site is null && !args.Contains("--no-update");
        Configure(app, logs, frontend, origin, updatesEnabled);

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
            var updater = !updatesEnabled
                ? Task.CompletedTask
                : frontend.RunAsync(app.Lifetime.ApplicationStopping);
            var monitor = logs.MonitorAsync(app.Lifetime.ApplicationStopping);
            if (headless)
            {
                app.WaitForShutdownAsync().GetAwaiter().GetResult();
            }
            else
            {
                ApplicationConfiguration.Initialize();
                using var tray = CreateTray(logs);
                Open(Origin);
                Application.Run();
            }
            app.StopAsync().GetAwaiter().GetResult();
            try { Task.WhenAll(updater, monitor).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(state, "startup-error.txt"), error.ToString());
            if (!headless) MessageBox.Show(error.Message, "Wakfu Companion");
            Environment.ExitCode = 1;
        }
        finally
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Configure(WebApplication app, LogSource logs, FrontendStore frontend, string origin, bool updatesEnabled)
    {
        string host = new Uri(origin).Authority;
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Host.Value != host ||
                !IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? IPAddress.None))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            if (request.Path.StartsWithSegments("/local-api") &&
                (request.Headers["X-Wakfu-Local"] != "1" ||
                 (request.Headers.ContainsKey("Origin") && request.Headers.Origin != origin) ||
                 (request.Headers.ContainsKey("Sec-Fetch-Site") && request.Headers["Sec-Fetch-Site"] != "same-origin")))
            {
                context.Response.StatusCode = 403;
                return;
            }
            await next(context);
        });

        app.MapGet("/local-api/status", () => Results.Json(new { protocol = 1, source = logs.Status(), frontend = frontend.Status }));
        if (updatesEnabled)
        {
            app.MapPost("/local-api/frontend/check", async () =>
            {
                await frontend.CheckAsync(app.Lifetime.ApplicationStopping);
                return Results.NoContent();
            });
        }
        app.MapGet("/local-api/logs/{name}", IResult (string name, string? generation, long? start, long? end) =>
        {
            if (!LogSource.Names.Contains(name)) return Results.NotFound();
            try
            {
                if (generation is null) return Results.Json(logs.Inspect(name));
                if (start is null || end is null) return Results.BadRequest();
                return Results.Bytes(logs.Read(name, generation, start.Value, end.Value), "application/octet-stream");
            }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (IOException) { return Results.Conflict(); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(503); }
        });

        async Task<IResult> Index(HttpContext context)
        {
            var build = frontend.Active;
            string? path = build is null ? null : await frontend.ResolveAssetAsync(build, "index.html", context.RequestAborted);
            if (path is null || !File.Exists(path))
            {
                var stream = typeof(Program).Assembly.GetManifestResourceStream("WakfuCompanion.Startup")!;
                return Results.Stream(stream, "text/html; charset=utf-8");
            }
            string html = File.ReadAllText(path).Replace("<head>",
                $"<head><base href=\"/web/{build!.Id}/\"><meta name=\"wakfu-local-helper\" content=\"1\">",
                StringComparison.Ordinal);
            return Results.Content(html, "text/html; charset=utf-8");
        }
        app.MapGet("/", (Delegate)Index);
        app.MapGet("/index.html", (Delegate)Index);
        var types = new FileExtensionContentTypeProvider();
        app.MapGet("/web/{id}/{**asset}", async Task<IResult> (HttpContext context, string id, string? asset) =>
        {
            var build = frontend.GetBuild(id);
            if (build is null || string.IsNullOrWhiteSpace(asset)) return Results.NotFound();
            try
            {
                string? file = await frontend.ResolveAssetAsync(build, asset, context.RequestAborted);
                if (file is null) return Results.NotFound();
                if (build.Id != "development") context.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
                return Results.File(file, types.TryGetContentType(asset, out string? type) ? type : "application/octet-stream");
            }
            catch (IOException) { return Results.StatusCode(502); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(503); }
        });
    }

    private static NotifyIcon CreateTray(LogSource logs)
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("WakfuCompanion.favicon.ico");
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开沃土伴侣", null, (_, _) => Open(Origin));
        menu.Items.Add("打开日志目录", null, (_, _) =>
        {
            logs.Status();
            if (logs.DirectoryPath is { } path && Directory.Exists(path)) Open(path);
            else MessageBox.Show("尚未找到游戏日志。", "沃土伴侣");
        });
        menu.Items.Add("选择日志目录", null, (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "选择包含两份沃土日志的文件夹", UseDescriptionForTitle = true };
            if (dialog.ShowDialog() == DialogResult.OK && !logs.SelectDirectory(dialog.SelectedPath))
                MessageBox.Show("该目录缺少 wakfu.log 或 wakfu_chat.log。", "沃土伴侣");
        });
        menu.Items.Add("退出", null, (_, _) => Application.ExitThread());
        var tray = new NotifyIcon
        {
            Text = "沃土伴侣",
            ContextMenuStrip = menu,
            Icon = stream is not null ? new Icon(stream) : SystemIcons.Application,
            Visible = true
        };
        tray.DoubleClick += (_, _) => Open(Origin);
        return tray;
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
