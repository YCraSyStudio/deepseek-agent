using System.Net.Sockets;
using System.Text.Json;
using YCraSy.Agent.Runtime.Configuration;
using YCraSy.Agent.Runtime.Model;
using YCraSy.Agent.Runtime.Webview;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
if (Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString() ||
    Environment.GetEnvironmentVariable("LISTEN_FDS") != "1")
    throw new InvalidOperationException("Start the runtime through ycrasy-agent.socket.");

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux socket activation required.");
using (var inherited = new Socket(new SafeSocketHandle((IntPtr)3, ownsHandle: false)))
{
    if (inherited.LocalEndPoint is not UnixDomainSocketEndPoint endpoint ||
        !Path.IsPathFullyQualified(endpoint.ToString()) ||
        File.GetUnixFileMode(endpoint.ToString()) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
        throw new InvalidOperationException("A private mode 0600 account socket is required.");
}
builder.WebHost.ConfigureKestrel(options =>
{
    options.Configure(new ConfigurationBuilder().Build());
    options.ListenHandle(3);
});

builder.Services.AddSingleton<WebviewHub>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<DraftStore>();
builder.Services.AddSingleton<SecretStore>();
builder.Services.AddSingleton<ConfigService>();
builder.Services.AddSingleton<IGenerationEvents>(sp => sp.GetRequiredService<WebviewHub>());
builder.Services.AddSingleton<IGenerationSettings, GenerationSettings>();
builder.Services.AddSingleton<IConversationStore, ConversationStore>();
builder.Services.AddHttpClient("provider").RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient<IModelClient, DeepSeekClient>().RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<IToolBroker, SnapshotToolBroker>();
builder.Services.AddSingleton<GenerationService>();
builder.Services.AddSingleton<EditorService>();
builder.Services.AddSingleton<EditorBridge>();
builder.Services.AddSingleton<ProtocolHandler>();
builder.Services.AddHostedService<EngineLifetime>();

var app = builder.Build();
var hub = app.Services.GetRequiredService<WebviewHub>();
var protocol = app.Services.GetRequiredService<ProtocolHandler>();
var ui = new UiBundle(app.Configuration, app.Environment);

app.Use(async (context, next) =>
{
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path == "/ui/events" || context.Request.Path == "/ui/post")
    {
        if (!Guid.TryParseExact(context.Request.Headers["X-YcraSy-Channel"], "N", out var channel))
        {
            context.Response.StatusCode = 401;
            return;
        }
        hub.Bind(channel.ToString("N"));
    }
    await next();
});

app.MapPost("/api/editor/reply/{id}", async (string id, HttpContext context, EditorReply reply, EditorBridge bridge) =>
{
    if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers["X-YcraSy-Client"] != "extension" ||
        !Guid.TryParseExact(context.Request.Headers["X-YcraSy-Channel"], "N", out var channel))
        return Results.StatusCode(403);
    return await bridge.ReplyAsync(channel.ToString("N"), id, reply, context.RequestAborted)
        ? Results.NoContent() : Results.Conflict();
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024));
app.MapPost("/api/editor/completion", async (HttpContext context, EditorRequest input, EditorService editor) =>
{
    if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers["X-YcraSy-Client"] != "extension")
        return Results.StatusCode(403);
    context.Response.Headers.CacheControl = "no-store";
    try { return Results.Ok(new { text = await editor.GenerateAsync(input, context.RequestAborted) }); }
    catch (GenerationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (OperationCanceledException) { return Results.StatusCode(408); }
    catch (Exception) { return Results.StatusCode(502); }
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024));
app.MapPost("/api/history/import", HistoryImport.ImportAsync)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024 * 1024));
app.MapMethods("/api/provider", ["GET", "POST", "DELETE"], ProviderTransport.ForwardAsync)
    .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(65 * 1024 * 1024));
app.MapPost("/api/credentials/{operation}", async (string operation, HttpContext context, SecretStore secrets) =>
{
    if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers["X-YcraSy-Client"] != "extension" || !context.Request.HasJsonContentType())
        return Results.BadRequest();
    var input = await context.Request.ReadFromJsonAsync<CredentialImport>(context.RequestAborted);
    if (input is null || !Uri.TryCreate(input.Origin, UriKind.Absolute, out var uri) ||
        (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
        !string.IsNullOrEmpty(uri.UserInfo))
        return Results.BadRequest();
    context.Response.Headers.CacheControl = "no-store";
    if (operation == "status")
    {
        var key = await secrets.ReadAsync(input.Origin, context.RequestAborted);
        return key is null ? Results.NoContent() : Results.Ok(new { configured = true });
    }
    if (operation == "delete")
    {
        secrets.Delete(input.Origin);
        return Results.NoContent();
    }
    if (operation is not ("import" or "put") || string.IsNullOrWhiteSpace(input.Key)) return Results.BadRequest();
    await secrets.WriteAsync(input.Origin, input.Key, context.RequestAborted, replace: operation == "put");
    var stored = await secrets.ReadAsync(input.Origin, context.RequestAborted);
    return string.Equals(stored, input.Key, StringComparison.Ordinal) ? Results.NoContent() : Results.Conflict();
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32768));
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    protocolVersion = ProtocolHandler.ProtocolVersion,
}));
app.MapGet("/", () => Results.Redirect("/ui/"));
app.MapGet("/ui/", ui.WriteIndexAsync);
app.MapGet("/ui/shim.js", WriteShimAsync);
app.MapGet("/ui/events", (HttpContext context) => hub.StreamAsync(context, context.RequestAborted));
app.MapGet("/ui/assets/{**path}", (HttpContext context, string path) =>
    ui.WriteAssetAsync(context, path, context.RequestAborted));
app.MapPost("/ui/post", PostAsync);
app.Run();

async Task WriteShimAsync(HttpContext context)
{
    context.Response.ContentType = "text/javascript; charset=utf-8";
    context.Response.Headers.CacheControl = "no-store";
    await context.Response.WriteAsync(UiBundle.Shim, context.RequestAborted);
}

async Task PostAsync(HttpContext context)
{
    if (!context.Request.HasJsonContentType())
    {
        context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
        return;
    }

    if (context.Request.Headers.Origin is { Count: > 0 } origin &&
        !string.Equals(origin, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
    string? revision = null;
    if (context.Request.Headers["X-YcraSy-Client"] == "extension" && !context.Request.Headers.ContainsKey("Origin")
        && context.Request.Headers["X-YcraSy-Revision"].ToString() is { Length: > 0 and <= 256 } provided)
        revision = provided;
    await protocol.HandleAsync(document.RootElement, hub, context.RequestAborted, revision);
    context.Response.StatusCode = StatusCodes.Status202Accepted;
}

internal sealed record CredentialImport(string Origin, string? Key);

internal sealed class EngineLifetime(GenerationService generations) : IHostedService
{
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => generations.DrainAsync(ct);
}
