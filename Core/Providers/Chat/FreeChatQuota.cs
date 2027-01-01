using System.Globalization;
using System.Net;
using System.Net.Http;

namespace VPetLLM.Core.Providers.Chat;

// 同一 Steam 账号的所有 Free 节点共用结算结果。请求发出时取账号，迟到的响应不能写入新账号。
internal static class FreeChatQuota
{
    internal sealed record Balance(long? Limit, decimal? Remaining, DateTimeOffset ResetAt);
    private static readonly Dictionary<ulong, Balance> Accounts = new();
    private static readonly System.Threading.Timer Expiry = new(_ => Expire());
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    internal static ulong Account => VPetLLM.Instance?.MW?.SteamID ?? 0;
    internal static Balance? Current
    {
        get
        {
            var account = Account;
            lock (Accounts)
                return Accounts.TryGetValue(account, out var balance) && balance.ResetAt > DateTimeOffset.UtcNow
                    ? balance : null;
        }
    }

    public static decimal? Remaining => Current?.Remaining;
    public static long? Limit => Current?.Limit;
    public static event Action? Changed;
    // 只有旧网关明确拒绝每日用量时才会保存没有数值的记录。
    internal static bool Exhausted => Current is { Remaining: null or <= 0 };

    internal static string Message(string? language) =>
        language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) != false
            ? "Free 今日额度已用完，将于次日 00:00（UTC+8）重置。"
            : "Free quota used up. Resets at midnight (UTC+8).";

    // 成功的尾单即使余额为负也须完整交付。只有被拒的请求当场停止。
    internal static async Task<bool> ReadResponseAsync(ulong account, HttpResponseMessage response, CancellationToken token)
    {
        bool rejected = response.StatusCode == HttpStatusCode.TooManyRequests;
        if (!rejected && !response.IsSuccessStatusCode) return false;

        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        if (long.TryParse(Header("X-VPet-Quota-Limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) &&
            decimal.TryParse(Header("X-VPet-Quota-Remaining"), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var remaining) &&
            long.TryParse(Header("X-VPet-Quota-Reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset))
            return Update(account, limit, remaining, reset) && rejected && remaining <= 0;

        if (!rejected) return false;
        // 旧网关也会因输入过长且余额仍为正返回 daily，不能锁到次日。
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("code", out var code) ||
                code.ValueKind != JsonValueKind.String || !code.ValueEquals("free_daily_token_limit"u8)) return false;
            long? legacyLimit = error.TryGetProperty("daily_tokens", out var daily) && daily.ValueKind == JsonValueKind.Number &&
                daily.TryGetInt64(out var n) && n > 0 ? n : null;
            decimal? legacyLeft = null;
            if (error.TryGetProperty("remaining_tokens", out var left))
            {
                if (left.ValueKind != JsonValueKind.Number || !left.TryGetDecimal(out remaining)) return false;
                legacyLeft = remaining;
            }
            reset = Midnight().ToUnixTimeSeconds();
            if (error.TryGetProperty("reset_at", out var at) && at.ValueKind == JsonValueKind.Number &&
                at.TryGetInt64(out var timestamp)) reset = timestamp;
            return Update(account, legacyLimit, legacyLeft, reset) && legacyLeft is null or <= 0;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    internal static bool ReadFrame(ulong account, JsonElement quota)
    {
        return quota.ValueKind == JsonValueKind.Object &&
            quota.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Number && limit.TryGetInt64(out var n) &&
            quota.TryGetProperty("remaining", out var left) && left.ValueKind == JsonValueKind.Number && left.TryGetDecimal(out var remaining) &&
            quota.TryGetProperty("reset", out var reset) && reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out var unix) &&
            Update(account, n, remaining, unix);
    }

    private static DateTimeOffset Midnight() => new(DateTimeOffset.UtcNow.ToOffset(Offset).Date.AddDays(1), Offset);

    private static bool Update(ulong account, long? limit, decimal? remaining, long reset)
    {
        if (limit <= 0 || remaining > limit || reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            reset > Midnight().ToUnixTimeSeconds()) return false;
        var next = new Balance(limit, remaining, DateTimeOffset.FromUnixTimeSeconds(reset).ToOffset(Offset));
        lock (Accounts)
        {
            // 同日已结算用量不会因调整上限而减少。丢弃迟到的旧用量，允许提额恢复。
            if (Accounts.TryGetValue(account, out var old))
            {
                if (old.ResetAt > next.ResetAt || old == next) return true;
                if (old.ResetAt == next.ResetAt && (old.Limit - old.Remaining > limit - remaining ||
                    old.Limit == limit && old.Remaining <= 0 && remaining > old.Remaining)) return true;
            }
            Accounts[account] = next;
            ScheduleExpiry();
        }
        Notify();
        return true;
    }

    // 只在有余额时安排一次到期通知，让已打开的设置页也能跨日刷新。
    private static void ScheduleExpiry()
    {
        if (Accounts.Count == 0) return;
        var delay = Accounts.Values.Min(b => b.ResetAt) - DateTimeOffset.UtcNow;
        Expiry.Change(delay > TimeSpan.Zero ? delay + TimeSpan.FromMilliseconds(1) : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private static void Expire()
    {
        bool changed = false;
        lock (Accounts)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in Accounts)
                if (pair.Value.ResetAt <= now) changed |= Accounts.Remove(pair.Key);
            ScheduleExpiry();
        }
        if (changed) Notify();
    }

    private static void Notify()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Logger.Log($"Free 余额刷新失败: {ex.Message}"); }
    }
}

internal sealed class FreeQuotaExceededException(string? language)
    : SummarizeFailedException(FreeChatQuota.Message(language));
