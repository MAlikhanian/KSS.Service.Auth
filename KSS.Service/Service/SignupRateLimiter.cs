using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;

namespace KSS.Service.Service
{
    /// <summary>Which sign-up limit refused an attempt.</summary>
    public enum SignupLimit { None, PerIp, PerCode }

    /// <summary>Counts sign-up attempts per client IP and per canonical national code.</summary>
    public interface ISignupRateLimiter
    {
        /// <summary>
        /// Records one attempt and says whether it is over a limit. A refused attempt is counted too, so a burst
        /// cannot wait at the limit. A null key (no IP, or a code that is not valid) is not limited on that key.
        /// </summary>
        SignupLimit TryAcquire(string? clientIp, string? canonicalNationalId);
    }

    /// <summary>
    /// In-memory sliding windows. No table (no schema change this round), so the limits hold per replica: with N
    /// replicas the effective limit is N times the configured one. Configure SignupRateLimit:PerIp, :PerCode and
    /// :WindowMinutes; defaults 20 per IP and 5 per code in 15 minutes.
    /// </summary>
    public sealed class SignupRateLimiter : ISignupRateLimiter
    {
        private const int MaxKeys = 100_000;   // memory bound: past it, idle windows are pruned before adding

        private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _windows = new(StringComparer.Ordinal);
        private readonly TimeProvider _clock;
        private readonly int _perIp, _perCode;
        private readonly TimeSpan _window;

        public SignupRateLimiter(IConfiguration configuration, TimeProvider? clock = null)
        {
            _clock = clock ?? TimeProvider.System;
            _perIp = Positive(configuration["SignupRateLimit:PerIp"], 20);
            _perCode = Positive(configuration["SignupRateLimit:PerCode"], 5);
            _window = TimeSpan.FromMinutes(Positive(configuration["SignupRateLimit:WindowMinutes"], 15));
        }

        private static int Positive(string? raw, int fallback) => int.TryParse(raw, out var v) && v > 0 ? v : fallback;

        public SignupLimit TryAcquire(string? clientIp, string? canonicalNationalId)
        {
            var now = _clock.GetUtcNow();
            if (_windows.Count > MaxKeys) Prune(now);

            // Both are recorded even when the first refuses, so each window sees every attempt.
            var ipOver = clientIp != null && Hit("ip:" + clientIp, now, _perIp);
            var codeOver = canonicalNationalId != null && Hit("code:" + canonicalNationalId, now, _perCode);
            return ipOver ? SignupLimit.PerIp : codeOver ? SignupLimit.PerCode : SignupLimit.None;
        }

        private bool Hit(string key, DateTimeOffset now, int limit)
        {
            var q = _windows.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
            lock (q)
            {
                while (q.Count > 0 && now - q.Peek() >= _window) q.Dequeue();
                q.Enqueue(now);
                return q.Count > limit;
            }
        }

        private void Prune(DateTimeOffset now)
        {
            foreach (var (key, q) in _windows)
            {
                lock (q)
                {
                    if (q.Count == 0 || now - q.Last() >= _window) _windows.TryRemove(key, out _);
                }
            }
        }
    }
}
