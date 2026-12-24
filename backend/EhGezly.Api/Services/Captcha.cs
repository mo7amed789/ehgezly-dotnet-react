using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace EhGezly.Api.Services;

/// <summary>
/// Lightweight arithmetic captcha with no external keys or third-party calls.
/// GET /api/auth/captcha issues {id, question}; the answer is kept only as a
/// SHA-256 hash server-side, expires after 10 minutes, and every challenge is
/// single-use (consumed on the first verification attempt, right or wrong).
/// Challenges live in process memory: this deployment is a single instance,
/// so a restart simply invalidates outstanding challenges (the client fetches
/// a fresh one). Enforced on register/login unless Captcha:Enabled=false or
/// the Development DemoMode helpers are active.
/// </summary>
public sealed class CaptchaService(TimeProvider? clock = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const int MaxLiveChallenges = 10_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string AnswerHash, DateTime ExpiresAtUtc)> _challenges = new();

    private DateTime NowUtc => _clock.GetUtcNow().UtcDateTime;

    private static string HashAnswer(string id, long answer) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}:{answer}")))
            .ToLowerInvariant();

    public (string Id, string Question) Issue()
    {
        PruneExpired();
        var id = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        // Small arithmetic a human answers at a glance; subtraction never goes
        // negative and multiplication stays single-digit × single-digit.
        var (question, answer) = RandomNumberGenerator.GetInt32(3) switch
        {
            0 => Add(),
            1 => Subtract(),
            _ => Multiply()
        };
        _challenges[id] = (HashAnswer(id, answer), NowUtc.Add(Lifetime));
        return (id, question);

        static (string, long) Add()
        {
            var a = RandomNumberGenerator.GetInt32(2, 20);
            var b = RandomNumberGenerator.GetInt32(2, 20);
            return ($"ما ناتج {a} + {b}؟", a + b);
        }
        static (string, long) Subtract()
        {
            var a = RandomNumberGenerator.GetInt32(5, 30);
            var b = RandomNumberGenerator.GetInt32(1, a);
            return ($"ما ناتج {a} - {b}؟", a - b);
        }
        static (string, long) Multiply()
        {
            var a = RandomNumberGenerator.GetInt32(2, 10);
            var b = RandomNumberGenerator.GetInt32(2, 10);
            return ($"ما ناتج {a} × {b}؟", a * b);
        }
    }

    /// <summary>Consumes the challenge (one attempt only) and reports whether
    /// the answer was correct and unexpired. Accepts Western and Arabic-Indic
    /// digits.</summary>
    public bool Verify(string? id, string? answer)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(answer)) return false;
        if (!_challenges.TryRemove(id.Trim(), out var entry)) return false;
        if (entry.ExpiresAtUtc <= NowUtc) return false;
        if (!TryParseAnswer(answer, out var value)) return false;
        var expected = Encoding.UTF8.GetBytes(entry.AnswerHash);
        var actual = Encoding.UTF8.GetBytes(HashAnswer(id.Trim(), value));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static bool TryParseAnswer(string answer, out long value)
    {
        var normalized = new string(answer.Trim().Select(c => c switch
        {
            >= '٠' and <= '٩' => (char)('0' + (c - '٠')),
            >= '۰' and <= '۹' => (char)('0' + (c - '۰')),
            _ => c
        }).ToArray());
        return long.TryParse(normalized, out value);
    }

    private void PruneExpired()
    {
        if (_challenges.Count < MaxLiveChallenges) return;
        var now = NowUtc;
        foreach (var (key, entry) in _challenges)
            if (entry.ExpiresAtUtc <= now) _challenges.TryRemove(key, out _);
        // Still flooded with live challenges: drop the oldest-expiring ones so
        // memory stays bounded; affected clients just fetch a fresh challenge.
        while (_challenges.Count >= MaxLiveChallenges)
        {
            var oldest = _challenges.MinBy(x => x.Value.ExpiresAtUtc).Key;
            if (!_challenges.TryRemove(oldest, out _)) break;
        }
    }
}
