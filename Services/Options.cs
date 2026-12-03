namespace ClinicBot.Services;

public class BotOptions
{
    /// <summary>Folder (under knowledge/) holding this client's markdown files. One folder per customer.</summary>
    public string KnowledgeFolder { get; set; } = "knowledge/demo-clinic";
    /// <summary>Below this many characters the whole knowledge base goes into the prompt (cached). Above it, top-K retrieval.</summary>
    public int FullContextMaxChars { get; set; } = 60_000;
    public int RetrievalTopK { get; set; } = 6;
    public int MaxHistoryTurns { get; set; } = 20;
    /// <summary>Optional WhatsApp number of the clinic coordinator, notified on new requests / handoffs (E.164 without +).</summary>
    public string? StaffNotifyNumber { get; set; }
    /// <summary>Which ILlmClient answers patient messages: "Gemini" (default) or "Claude".</summary>
    public string Provider { get; set; } = "Gemini";
}

public class ClaudeOptions
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-haiku-5-5";
    public int MaxTokens { get; set; } = 800;
    public string BaseUrl { get; set; } = "https://api.anthropic.com/";
}

public class GeminiOptions
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "gemini-2.5-flash";
    public int MaxTokens { get; set; } = 800;
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
}

public class SecurityOptions
{
    /// <summary>Secret for GET /api/admin/appointments (sent as header X-Admin-Key). Empty = admin endpoint disabled.
    /// Use a long random value, e.g. 32+ characters.</summary>
    public string AdminApiKey { get; set; } = "";
    /// <summary>Serves the web chat simulator (index.html, /api/chat, /api/reset, /api/appointments).
    /// Unset = on in Development only. Turn it on in production only for a public demo site.</summary>
    public bool? EnableWebSimulator { get; set; }
    /// <summary>Per client IP, for the simulator and admin endpoints.</summary>
    public int RequestsPerMinute { get; set; } = 20;
    /// <summary>Longest message accepted from the web simulator (bounds LLM cost per request).</summary>
    public int MaxMessageChars { get; set; } = 2000;
}

public class WhatsAppOptions
{
    public string AccessToken { get; set; } = "";
    public string PhoneNumberId { get; set; } = "";
    /// <summary>Token you type into the Meta dashboard when registering the webhook. Empty = verification always fails.</summary>
    public string VerifyToken { get; set; } = "";
    /// <summary>Meta app secret; used to validate X-Hub-Signature-256. Required outside Development:
    /// when empty, webhook POSTs are rejected unless the app runs in Development.</summary>
    public string AppSecret { get; set; } = "";
    public string GraphVersion { get; set; } = "v23.0";
}
