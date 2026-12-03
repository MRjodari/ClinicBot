using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using ClinicBot.Services;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BotOptions>(builder.Configuration.GetSection("Bot"));
builder.Services.Configure<ClaudeOptions>(builder.Configuration.GetSection("Claude"));
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection("Gemini"));
builder.Services.Configure<WhatsAppOptions>(builder.Configuration.GetSection("WhatsApp"));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection("Security"));

builder.Services.AddHttpClient<ClaudeClient>();
builder.Services.AddHttpClient<GeminiClient>();
builder.Services.AddHttpClient<WhatsAppClient>();
builder.Services.AddSingleton<ILlmClient>(sp =>
{
    var provider = sp.GetRequiredService<IOptions<BotOptions>>().Value.Provider;
    return provider.Equals("Claude", StringComparison.OrdinalIgnoreCase)
        ? sp.GetRequiredService<ClaudeClient>()
        : sp.GetRequiredService<GeminiClient>();
});
builder.Services.AddSingleton<KnowledgeBase>();
builder.Services.AddSingleton<ConversationStore>();
builder.Services.AddSingleton<AppointmentStore>();
builder.Services.AddSingleton<BotEngine>();
builder.Services.AddSingleton<WhatsAppInbox>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WhatsAppInbox>());
// On shutdown, give queued WhatsApp replies time to finish (each LLM call can take up to 60 s).
// Docker must allow as long: `docker stop -t 90` or compose `stop_grace_period: 90s`.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(90));

var security = builder.Configuration.GetSection("Security").Get<SecurityOptions>() ?? new SecurityOptions();
var simulatorEnabled = security.EnableWebSimulator ?? builder.Environment.IsDevelopment();

// Per-IP limit on the public HTTP endpoints, so nobody can run up the LLM bill or brute-force the admin key.
// Behind a reverse proxy every request has the proxy's IP: configure ForwardedHeaders before relying on this.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("per-ip", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, security.RequestsPerMinute),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

var app = builder.Build();
WarnAboutInsecureConfig(app, simulatorEnabled);
app.UseRateLimiter();

// ---------- Web simulator (sales demo; works without any Meta setup) ----------
// Off by default outside Development. When on, a visitor only ever sees their own session's data.
if (simulatorEnabled)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();

    var sim = app.MapGroup("/api").RequireRateLimiting("per-ip");

    sim.MapPost("/chat", async (ChatRequest req, BotEngine bot, CancellationToken ct) =>
    {
        if (!IsValidSessionId(req.SessionId) || string.IsNullOrWhiteSpace(req.Message))
            return Results.BadRequest(new { error = "A valid sessionId and a message are required." });
        if (req.Message.Length > security.MaxMessageChars)
            return Results.BadRequest(new { error = $"Message is longer than {security.MaxMessageChars} characters." });

        var reply = await bot.HandleAsync(req.SessionId, req.Message, channel: "web", ct);
        return Results.Ok(new { reply });
    });

    sim.MapPost("/reset", (ChatRequest req, ConversationStore store) =>
    {
        if (!IsValidSessionId(req.SessionId)) return Results.BadRequest(new { error = "A valid sessionId is required." });
        store.Reset("web", req.SessionId);
        return Results.Ok();
    });

    // Only the requests this browser session made, never other patients'.
    sim.MapGet("/appointments", (string? sessionId, AppointmentStore store) =>
        IsValidSessionId(sessionId)
            ? Results.Ok(store.ForUser("web", sessionId!))
            : Results.BadRequest(new { error = "A valid sessionId is required." }));

    sim.MapGet("/clinic", (KnowledgeBase kb) => Results.Ok(new { name = kb.ClinicName }));
}

// ---------- Coordinator / admin ----------
// All appointment requests (patient names, phone numbers). Requires header X-Admin-Key; disabled while the key is empty.
app.MapGet("/api/admin/appointments", (HttpRequest r, AppointmentStore store, IOptions<SecurityOptions> opt) =>
{
    var key = opt.Value.AdminApiKey;
    if (string.IsNullOrEmpty(key)) return Results.NotFound();
    return SecretEquals(r.Headers["X-Admin-Key"].ToString(), key)
        ? Results.Ok(store.All())
        : Results.Unauthorized();
}).RequireRateLimiting("per-ip");

// ---------- WhatsApp Cloud API webhook ----------
// Verification handshake when you register the webhook in the Meta app dashboard.
app.MapGet("/webhook", (HttpRequest r, IOptions<WhatsAppOptions> opt) =>
{
    var mode = r.Query["hub.mode"].ToString();
    var token = r.Query["hub.verify_token"].ToString();
    var challenge = r.Query["hub.challenge"].ToString();
    var expected = opt.Value.VerifyToken;
    return mode == "subscribe" && !string.IsNullOrEmpty(expected) && SecretEquals(token, expected)
        ? Results.Text(challenge)
        : Results.StatusCode(403);
});

// Incoming messages. Meta expects a fast 200, so they are queued and answered in the background (WhatsAppInbox).
app.MapPost("/webhook", async (HttpRequest r, WhatsAppClient wa, WhatsAppInbox inbox, ILogger<Program> log) =>
{
    using var reader = new StreamReader(r.Body);
    var raw = await reader.ReadToEndAsync();

    if (!wa.IsSignatureValid(raw, r.Headers["X-Hub-Signature-256"].ToString()))
        return Results.StatusCode(401);

    List<IncomingMessage> messages;
    try
    {
        messages = WhatsAppClient.ParseIncoming(raw).ToList();
    }
    catch (Exception ex)
    {
        log.LogError(ex, "Could not parse a signed webhook payload");
        return Results.BadRequest();
    }

    var allTaken = true;
    foreach (var msg in messages)
        if (inbox.TryEnqueue(msg) == WhatsAppInbox.EnqueueResult.Unavailable) allTaken = false;

    // 503 makes Meta re-deliver the payload later; messages already queued are then skipped as duplicates.
    return allTaken ? Results.Ok() : Results.StatusCode(503);
});

app.Run();

// Web session ids are random tokens made by the browser (see wwwroot/index.html): letters, digits, '-' and '_', 16-64 chars.
static bool IsValidSessionId(string? id) =>
    id is not null && Regex.IsMatch(id, "^[A-Za-z0-9_-]{16,64}$");

// Constant-time comparison, so response timing doesn't leak how much of a secret matched.
static bool SecretEquals(string provided, string expected) =>
    CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
        SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

static void WarnAboutInsecureConfig(WebApplication app, bool simulatorEnabled)
{
    if (app.Environment.IsDevelopment()) return;
    var log = app.Services.GetRequiredService<ILogger<Program>>();
    var wa = app.Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
    var sec = app.Services.GetRequiredService<IOptions<SecurityOptions>>().Value;

    if (string.IsNullOrEmpty(wa.AppSecret))
        log.LogCritical("WhatsApp:AppSecret is empty: every webhook POST will be rejected. Set WhatsApp__AppSecret.");
    if (string.IsNullOrEmpty(wa.VerifyToken))
        log.LogWarning("WhatsApp:VerifyToken is empty: Meta webhook verification will fail. Set WhatsApp__VerifyToken.");
    if (!string.IsNullOrEmpty(sec.AdminApiKey) && sec.AdminApiKey.Length < 24)
        log.LogWarning("Security:AdminApiKey is short; use at least 24 random characters.");
    if (simulatorEnabled)
        log.LogWarning("The web chat simulator is publicly enabled (Security:EnableWebSimulator). Anyone can chat with the bot at your LLM cost.");
}

public record ChatRequest(string SessionId, string Message);
