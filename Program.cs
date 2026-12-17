using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using ScreenStream;

// ---------- Настройки запуска ----------
// Использование: ScreenStream [--port 8080] [--token ПАРОЛЬ] [--max-clients 4]
int port = 8080;
string? token = null;
int maxClients = 4;

for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": int.TryParse(args[i + 1], out port); break;
        case "--token": token = args[i + 1]; break;
        case "--max-clients": int.TryParse(args[i + 1], out maxClients); break;
    }
}

var streamer = new ScreenStreamer();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
var app = builder.Build();

bool AuthOk(HttpContext ctx)
{
    if (string.IsNullOrEmpty(token)) return true;
    // токен в query-параметре (?token=...) или в заголовке X-Token
    if (ctx.Request.Query["token"] == token) return true;
    return ctx.Request.Headers["X-Token"] == token;
}

// ---------- Страница просмотра ----------
app.MapGet("/", async (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/html; charset=utf-8";
    string html = await File.ReadAllTextAsync(
        Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"), ctx.RequestAborted);
    await ctx.Response.WriteAsync(html, ctx.RequestAborted);
});

// ---------- MJPEG-поток ----------
app.MapGet("/stream", async (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) { ctx.Response.StatusCode = 401; await ctx.Response.WriteAsync("Требуется токен"); return; }
    if (!streamer.IsRunning) { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsync("Трансляция остановлена"); return; }
    if (streamer.Clients >= maxClients) { ctx.Response.StatusCode = 503; await ctx.Response.WriteAsync("Слишком много подключений"); return; }

    ctx.Response.StatusCode = 200;
    ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
    ctx.Response.Headers["Cache-Control"] = "no-store";
    ctx.Response.Headers["Pragma"] = "no-cache";

    streamer.AddClient();
    try
    {
        long lastVersion = -1;
        while (!ctx.RequestAborted.IsCancellationRequested && streamer.IsRunning)
        {
            var (version, frame) = streamer.GetLatest();
            if (frame == null || version == lastVersion)
            {
                await Task.Delay(15, ctx.RequestAborted);
                continue;
            }
            lastVersion = version;

            string header = $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n";
            await ctx.Response.Body.WriteAsync(Encoding.ASCII.GetBytes(header), ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(frame, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(new byte[] { (byte)'\r', (byte)'\n' }, ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }
    }
    catch (OperationCanceledException) { /* клиент закрыл страницу */ }
    catch (IOException) { /* обрыв соединения */ }
    finally
    {
        streamer.RemoveClient();
    }
});

// ---------- Статус / статистика ----------
app.MapGet("/api/status", (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) return Results.Unauthorized();
    var elapsed = streamer.IsRunning ? DateTime.Now - streamer.StartedAt : TimeSpan.Zero;
    double fps = elapsed.TotalSeconds > 0 ? streamer.FramesCaptured / elapsed.TotalSeconds : 0;
    return Results.Json(new
    {
        running = streamer.IsRunning,
        clients = streamer.Clients,
        fps = Math.Round(fps, 1),
        targetFps = streamer.Fps,
        jpegQuality = streamer.JpegQuality,
        monitor = streamer.MonitorIndex,
        showCursor = streamer.ShowCursor,
        totalFrames = streamer.FramesCaptured,
        trafficMb = Math.Round(streamer.TotalBytesSent / 1024.0 / 1024.0, 1),
        maxClients,
        auth = !string.IsNullOrEmpty(token)
    });
});

app.MapGet("/api/monitors", (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) return Results.Unauthorized();
    return Results.Json(ScreenStreamer.ListMonitors());
});

// ---------- Управление трансляцией ----------
app.MapPost("/api/start", (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) return Results.Unauthorized();
    streamer.Start();
    return Results.Ok(new { ok = true, running = true });
});

app.MapPost("/api/stop", (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) return Results.Unauthorized();
    streamer.Stop();
    return Results.Ok(new { ok = true, running = false });
});

app.MapPost("/api/config", async (HttpContext ctx) =>
{
    if (!AuthOk(ctx)) return Results.Unauthorized();
    ConfigDto? cfg;
    try { cfg = await ctx.Request.ReadFromJsonAsync<ConfigDto>(cancellationToken: ctx.RequestAborted); }
    catch (JsonException) { return Results.BadRequest("Некорректный JSON"); }
    if (cfg == null) return Results.BadRequest();
    streamer.ApplyConfig(cfg.Fps, cfg.Quality, cfg.Monitor, cfg.ShowCursor);
    return Results.Ok(new { ok = true, fps = streamer.Fps, quality = streamer.JpegQuality, monitor = streamer.MonitorIndex, showCursor = streamer.ShowCursor });
});

// ---------- Вывод адресов доступа ----------
Console.WriteLine();
Console.WriteLine($"=== ScreenStream ===  порт: {port}");
Console.WriteLine($"Локальный просмотр:   http://localhost:{port}/");
foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
             .Where(n => n.OperationalStatus == OperationalStatus.Up
                      && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
{
    foreach (var ip in ni.GetIPProperties().UnicastAddresses
                 .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
    {
        Console.WriteLine($"В локальной сети:     http://{ip.Address}:{port}/   ({ni.Name})");
    }
}
if (!string.IsNullOrEmpty(token))
    Console.WriteLine($"Защита токеном ВКЛ: добавьте ?token={token} к адресу");
Console.WriteLine();

app.Run();

record ConfigDto(int Fps, int Quality, int Monitor, bool ShowCursor);