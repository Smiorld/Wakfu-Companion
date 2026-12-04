using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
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
        using var devFiles = site is null ? null : new PhysicalFileProvider(site);
        var logs = new LogSource(Option("--appdata") ??
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), state, Option("--logs"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(origin);
        var app = builder.Build();
        Configure(app, logs, origin, devFiles);

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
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
            try { monitor.GetAwaiter().GetResult(); }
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

    private static void Configure(WebApplication app, LogSource logs, string origin, PhysicalFileProvider? devFiles)
    {
        string host = new Uri(origin).Authority;
        var sites = Mirrors.Select(url => new { url = url.AbsoluteUri, session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) }).ToArray();
        var sessions = sites.ToDictionary(site => new Uri(site.url).GetLeftPart(UriPartial.Authority), site => site.session, StringComparer.Ordinal);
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
            if (request.Path.StartsWithSegments("/local-api"))
            {
                string source = request.Headers.Origin.ToString();
                bool remoteReadable = request.Path.Value is "/local-api/status" or "/local-api/logs/wakfu.log" or "/local-api/logs/wakfu_chat.log";
                if (remoteReadable && sessions.TryGetValue(source, out string? session))
                {
                    var headers = context.Response.Headers;
                    headers.Vary = "Origin";
                    headers.AccessControlAllowOrigin = source;
                    if (HttpMethods.IsOptions(request.Method) && request.Headers.AccessControlRequestMethod == "GET" &&
                        request.Headers.AccessControlRequestHeaders.ToString().Equals("x-wakfu-session", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.AccessControlAllowMethods = "GET";
                        headers.AccessControlAllowHeaders = "X-Wakfu-Session";
                        if (request.Headers["Access-Control-Request-Private-Network"] == "true")
                            headers["Access-Control-Allow-Private-Network"] = "true";
                        context.Response.StatusCode = 204;
                        return;
                    }
                    string supplied = request.Headers["X-Wakfu-Session"].ToString();
                    if (HttpMethods.IsGet(request.Method) && supplied.Length == session.Length &&
                        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(supplied), System.Text.Encoding.ASCII.GetBytes(session)))
                    {
                        await next(context);
                        return;
                    }
                }
                else if (request.Headers["X-Wakfu-Local"] == "1" && (source == "" || source == origin) &&
                    (!request.Headers.ContainsKey("Sec-Fetch-Site") || request.Headers["Sec-Fetch-Site"] == "same-origin"))
                {
                    await next(context);
                    return;
                }
                context.Response.StatusCode = 403;
                return;
            }
            await next(context);
        });

        app.MapGet("/local-api/status", () => Results.Json(new { protocol = 1, source = logs.Status() }));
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

        IResult Launch(HttpContext context, string mode)
        {
            if (mode is not ("auto" or "github" or "oracle" or "test")) return Results.NotFound();
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                "img-src https://smiorld.github.io https://t2chips.flashhub.net; frame-ancestors 'none'; base-uri 'none'";
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("WakfuCompanion.Launch")!;
            using var reader = new StreamReader(stream);
            string html = reader.ReadToEnd().Replace("__WAKFU_SITES__", JsonSerializer.Serialize(sites), StringComparison.Ordinal)
                .Replace("__WAKFU_MODE__", JsonSerializer.Serialize(mode), StringComparison.Ordinal);
            return Results.Content(html, "text/html; charset=utf-8");
        }

        app.MapGet("/launch/{mode}", Launch);
        if (devFiles is null) app.MapGet("/", IResult (HttpContext context) => Launch(context, "auto"));
        else
        {
            app.UseStaticFiles(new StaticFileOptions { FileProvider = devFiles, RequestPath = "/dev" });
            app.MapGet("/", () => Results.Content(File.ReadAllText(Path.Combine(devFiles.Root, "index.html")).Replace("<head>",
                "<head><base href=\"/dev/\"><meta name=\"wakfu-local-helper\" content=\"1\">", StringComparison.Ordinal), "text/html; charset=utf-8"));
        }
    }

    private static NotifyIcon CreateTray(LogSource logs)
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("WakfuCompanion.favicon.ico");
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开沃土伴侣", null, (_, _) => Open(Origin));
        menu.Items.Add("打开 GitHub Pages", null, (_, _) => Open(Origin + "/launch/github"));
        menu.Items.Add("打开 Oracle", null, (_, _) => Open(Origin + "/launch/oracle"));
        menu.Items.Add("测试站点连通性", null, (_, _) => Open(Origin + "/launch/test"));
        menu.Items.Add(new ToolStripSeparator());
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
