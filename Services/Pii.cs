using System.Text;

namespace ClinicBot.Services;

/// <summary>Helpers that keep patient data out of logs and prompts.</summary>
public static class Pii
{
    /// <summary>"905321234567" → "*******4567". Enough to correlate log lines, not enough to identify the patient.</summary>
    public static string Mask(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        return id.Length <= 4 ? new string('*', id.Length) : new string('*', id.Length - 4) + id[^4..];
    }

    /// <summary>Cleans a user-controlled display name (e.g. WhatsApp profile name) before it goes into the system
    /// prompt: no control characters, quotes or brackets, collapsed whitespace, at most 50 characters.</summary>
    public static string? SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || "\"'`<>{}[]\\".Contains(ch)) sb.Append(' ');
            else sb.Append(ch);
        }
        var clean = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length > 50) clean = clean[..(char.IsHighSurrogate(clean[49]) ? 49 : 50)];
        return clean.Length == 0 ? null : clean;
    }
}
