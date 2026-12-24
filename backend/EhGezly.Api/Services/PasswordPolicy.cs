using System.Text.RegularExpressions;

namespace EhGezly.Api.Services;

/// <summary>Offline password policy (B-03/B-19): length + common-password denylist.
/// No network breach-corpus lookup (residual: provider choice); the denylist covers the
/// most-abused passwords and trivial patterns.</summary>
public static partial class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 256;

    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "password","password1","password123","password1234","passw0rd","p@ssw0rd","p@ssword123",
        "123456789012","12345678901","1234567890","123456789","12345678","1234567","123456",
        "qwertyuiop","qwerty123","qwerty1234","qwertyuiop123","1q2w3e4r5t","1q2w3e4r","qazwsxedc",
        "letmein123","welcome123","welcome1234","admin12345","admin1234","administrator",
        "iloveyou123","sunshine123","princess123","football123","baseball123","dragon1234",
        "monkey1234","shadow1234","master1234","superman123","batman1234","trustno1234",
        "starwars123","whatever123","freedom123","hello12345","world12345","computer123",
        "internet123","samsung123","google1234","facebook123","youtube123","instagram1",
        "ehgezly123","ehgezly1234","clinic1234","doctor1234","patient123","reception1",
        "mohamed123","mohammed123","ahmed12345","egypt12345","cairo12345","arabic1234",
        "changeme123","change1234","default123","demo123456","test123456","testing123",
        "abcd123456","abc1234567","aaaa111111","111111111111","000000000000","121212121212",
        "112233445566","123443211234","9876543210","0987654321","zxcvbnm123","asdfghjkl1",
        "asdf123456","poiuytrewq","lkjhgfdsaa","mnbvcxz123","qweasdzxc1","123qweasdzxc",
        "password12345","pass123456","pass1234567","secret1234","secret12345","login12345",
        "user123456","guest12345","root123456","toor123456","manager123","company123",
        "summer2024","summer2025","summer2026","winter2024","winter2025","winter2026",
        "spring2025","autumn2025","january123","february12","december12","monday1234",
        "friday1234","saturday12","sunday1234","allah12345","islam12345","muslim1234",
        "quran12345","football12","liverpool1","arsenal123","chelsea123","madrid1234",
        "barcelona1","messi12345","ronaldo123","salah12345","ahly123456","zamalek123"
    };

    /// <returns>null when acceptable, else a stable error code.</returns>
    public static string? Validate(string? password, string? email = null)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return "password_too_short";
        if (password.Length > MaxLength) return "password_too_long";
        var lower = password.ToLowerInvariant();
        if (Denied.Contains(lower)) return "password_too_common";
        // Denylist roots with trivial suffixes (digits / !@#) are still common.
        var root = TrailingJunk().Replace(lower, "");
        if (root.Length >= 6 && Denied.Contains(root)) return "password_too_common";
        // Denied root embedded anywhere (Password123!abcd) is still common.
        if (Denied.Any(d => d.Length >= 8 && lower.Contains(d))) return "password_too_common";
        if (password.Distinct().Count() < 5) return "password_too_simple";
        if (IsSequence(lower)) return "password_too_simple";
        if (!string.IsNullOrWhiteSpace(email))
        {
            var local = email.Split('@')[0].Trim().ToLowerInvariant();
            if (local.Length >= 4 && (lower == local || lower.Contains(local))) return "password_contains_email";
        }
        if (lower.Contains("ehgezly") || lower.Contains("احجزلي")) return "password_too_common";
        return null;
    }

    private static bool IsSequence(string s)
    {
        if (s.Length < 8) return false;
        int up = 1, down = 1;
        for (var i = 1; i < s.Length; i++)
        {
            up = s[i] == s[i - 1] + 1 ? up + 1 : 1;
            down = s[i] == s[i - 1] - 1 ? down + 1 : 1;
            if (up >= 8 || down >= 8) return true;
        }
        return false;
    }

    [GeneratedRegex(@"[\d!@#$%^&*._\-]+$")]
    private static partial Regex TrailingJunk();
}

public static class IdentityNormalize
{
    public static string Email(string? email) => (email ?? "").Trim().ToLowerInvariant();

    /// <summary>Egyptian-friendly phone normalization (contracts): strip spaces/dashes/parens,
    /// 01xxxxxxxxx -> +201xxxxxxxxx, 0020... -> +20..., keep other +... as-is.
    /// Returns null when the result is not a plausible phone (7..15 digits).</summary>
    public static string? Phone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var s = new string(phone.Where(c => char.IsDigit(c) || c == '+').ToArray());
        if (s.Count(c => c == '+') > 1 || (s.Contains('+') && !s.StartsWith('+'))) return null;
        if (s.StartsWith("00")) s = "+" + s[2..];
        else if (s.StartsWith("01") && s.Length == 11) s = "+20" + s[1..];
        else if (s.StartsWith('0')) s = "+20" + s[1..];
        else if (!s.StartsWith('+') && s.Length == 10 && s.StartsWith('1')) s = "+20" + s;
        var digits = s.TrimStart('+');
        if (digits.Length is < 7 or > 15 || !digits.All(char.IsDigit)) return null;
        return s.StartsWith('+') ? s : "+" + s;
    }
}
