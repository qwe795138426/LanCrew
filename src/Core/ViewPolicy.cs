using System.Globalization;

namespace Sts2LanCoop.Core;

// Local quick-chat phrases only. Values never cross the LAN protocol beyond the normal chat text limit.
public static class ChatPhrases
{
    public const int MaxCount = 6;
    public const int MaxLength = 12;
    public static readonly string[] Defaults = ["收到", "等一下", "加油", "准备好了", "(＾▽＾)", "T_T"];

    public static bool TryParse(string? raw, out string[] phrases, out string error)
    {
        phrases = Defaults;
        error = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        var parts = raw.Replace('｜', '|').Split('|').Select(p => p.Trim()).ToArray();
        if (parts.Length is < 1 or > MaxCount)
        {
            error = $"快捷语应为 1–{MaxCount} 条，用 | 分隔。";
            return false;
        }
        foreach (var part in parts)
        {
            var length = new StringInfo(part).LengthInTextElements;
            if (part.Length == 0 || length > MaxLength || part.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            {
                error = $"每条快捷语应为 1–{MaxLength} 个字符，不能包含控制字符。";
                return false;
            }
        }
        if (parts.Distinct(StringComparer.Ordinal).Count() != parts.Length)
        {
            error = "快捷语不能重复，请修改后再保存。";
            return false;
        }
        phrases = parts;
        return true;
    }

    public static string[] Resolve(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return Defaults;
        return TryParse(stored, out var phrases, out _) ? phrases : Defaults;
    }

    public static string Serialize(IEnumerable<string> phrases) => string.Join("|", phrases);

    internal static string Canonical(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (!TryParse(raw, out var phrases, out _)) return "";
        return Serialize(phrases);
    }
}

// Pure presentation helpers for HUD/chat state so timing and hotkey policy can be tested without engine timing.
public static class HudFeedback
{
    public const int AutoCollapseMilliseconds = 20_000;

    public static bool ShouldAutoCollapse(bool enabled, bool panelVisible, bool chatEditing, bool hudVisible, long now, long lastActivity)
        => enabled && panelVisible && !chatEditing && hudVisible && now - lastActivity >= AutoCollapseMilliseconds;

    public static int AfterMessage(int unread, bool panelVisible) => panelVisible ? 0 : Math.Clamp(unread + 1, 0, 100);

    public static string ChatTitle(string baseTitle, int unread) => unread <= 0 ? baseTitle : unread >= 100 ? baseTitle + " (99+)" : $"{baseTitle} ({unread})";

    public static bool ShouldFocusHotkey(bool active, bool hudVisible, bool modalOpen, bool otherEditorFocused, bool chatEditing)
        => active && hudVisible && !modalOpen && !otherEditorFocused && !chatEditing;
}

public sealed record InviteDraft(string DefaultInvite, bool HasLAN, bool PublicHidden)
{
    public const string PublicHiddenNote = "公网地址需在邀请页手动选择后才显示，不会自动复制或写入剪贴板。";
}

public static class InviteDraftBuilder
{
    // LAN first and only; a configured public endpoint is never selected automatically.
    public static InviteDraft Build(IReadOnlyList<LocalAddress> addresses, ushort port, string externalEndpoint, string gameVersion)
    {
        if (addresses.FirstOrDefault(LocalAddresses.IsPrivateLan) is {} address && Endpoint.TryParse(address.Endpoint(port), out var local, out _))
            return new(RoomInvite.Format(local!, gameVersion), true, true);
        return new("", false, true);
    }
}

public static class UiError
{
    public const int MaxUserMessageLength = 140;

    public static bool LooksUserFacing(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var text = message.Trim();
        if (text.Length > MaxUserMessageLength * 2) return false;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Length > MaxUserMessageLength) return false;
            if (!line.Any(c => c >= 0x4E00 && c <= 0x9FFF)) return false;
            foreach (var token in new[]{"Exception", " ---> ", " at ", "System.", "Microsoft.", ".cs", "StackTrace", "\\", "/", "://", "SECRET", "C:\\"})
                if (line.Contains(token, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    // Keep technical details in logs; show only concise, actionable Chinese text to players.
    public static string ForUser(Exception error, string fallback, Action<string>? log = null)
    {
        log?.Invoke(error.ToString());
        var message = error.GetBaseException().Message;
        return LooksUserFacing(message) ? message.Trim() : fallback;
    }

    public static void Log(string context, Exception error) => Console.Error.WriteLine($"[LanCrew] {context}: {error}");
    public static void Log(string context, string detail) => Console.Error.WriteLine($"[LanCrew] {context}: {detail}");
}
