using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace WarehousePacking.Services;

/// Месячная сумма Seller Hub для одного нашего сотрудника.
/// employee_id там совпадает с id пользователя склада и приходит строкой.
public sealed class SellerHubEarnings
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, decimal>> _months = new(StringComparer.Ordinal);
    private readonly Queue<DateTime> _calls = new();

    public async Task<SellerHubMine> ForUserAsync(string token, int userId, int year, int month)
    {
        var key = $"{year:0000}-{month:00}";
        var rawToken = (token ?? "").Trim();
        if (rawToken.Length == 0 || userId <= 0)
            return SellerHubMine.Skip;

        Dictionary<string, decimal>? cached;
        lock (_gate)
            _months.TryGetValue(key, out cached);

        if (!AllowCall())
            return FromCache(cached, userId, stale: cached != null, note: cached != null ? "Seller Hub не обновлялся: лимит запросов" : "");

        try
        {
            var url = $"https://mp.cu7.ru/api/integration/v1/earnings?year={year.ToString(CultureInfo.InvariantCulture)}&month={month.ToString(CultureInfo.InvariantCulture)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-Integration-Token", rawToken);
            req.Headers.UserAgent.ParseAdd("warehouse-packing-app");
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return FromCache(cached, userId, true, "Токен Seller Hub недействителен");
            if ((int)resp.StatusCode == 429)
                return FromCache(cached, userId, true, "Seller Hub ограничил запросы");
            if ((int)resp.StatusCode >= 500)
                return FromCache(cached, userId, true, "Seller Hub временно недоступен");
            if (!resp.IsSuccessStatusCode)
                return FromCache(cached, userId, true, "Seller Hub не ответил");

            var body = await resp.Content.ReadAsStringAsync();
            var parsed = Parse(body, key);
            if (parsed == null)
                return FromCache(cached, userId, true, "Seller Hub вернул другой месяц");
            lock (_gate)
                _months[key] = parsed;
            return FromCache(parsed, userId, false, "");
        }
        catch
        {
            return FromCache(cached, userId, true, "Seller Hub недоступен");
        }
    }

    private bool AllowCall()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            while (_calls.Count > 0 && now - _calls.Peek() > TimeSpan.FromMinutes(1))
                _calls.Dequeue();
            if (_calls.Count >= 5)
                return false;
            _calls.Enqueue(now);
            return true;
        }
    }

    private static Dictionary<string, decimal>? Parse(string json, string monthKey)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("month", out var monthEl) || monthEl.GetString() != monthKey)
            return null;
        var map = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (!root.TryGetProperty("employees", out var employees) || employees.ValueKind != JsonValueKind.Array)
            return map;
        foreach (var row in employees.EnumerateArray())
        {
            var id = row.TryGetProperty("employee_id", out var idEl) ? JsonText(idEl) : "";
            var amountText = row.TryGetProperty("amount", out var amountEl) ? JsonText(amountEl) : "";
            if (id.Length == 0)
                continue;
            if (!decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                continue;
            if (amount > 0)
                map[id] = amount;
        }
        return map;
    }

    private static string JsonText(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        return (text ?? "").Trim();
    }

    private static SellerHubMine FromCache(
        Dictionary<string, decimal>? cached,
        int userId,
        bool stale,
        string note)
    {
        if (cached != null && cached.TryGetValue(userId.ToString(CultureInfo.InvariantCulture), out var amount) && amount > 0)
            return new SellerHubMine(amount, true, stale, note);
        return new SellerHubMine(0, false, stale, note);
    }
}

public sealed record SellerHubMine(decimal Amount, bool HasAmount, bool Stale, string Note)
{
    public static SellerHubMine Skip { get; } = new(0, false, false, "");
}
