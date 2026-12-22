using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OwlAgents.Api.Endpoints;

/// <summary>
/// Consulta de la cuota de suscripción de Grok. No usa tokens de sesión, no refresca OAuth y
/// nunca incluye credenciales ni respuestas crudas del proveedor en el resultado o en logs.
/// El endpoint CLI-proxy es privado/no documentado: los formatos desconocidos se tratan como
/// unavailable y NO se confunden con cero por ciento consumido.
/// </summary>
public sealed class GrokQuotaService(HttpClient client)
{
    private const string BillingUrl = "https://cli-chat-proxy.grok.com/v1/billing";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim gate = new(1, 1);
    private GrokQuotaResult? cached;
    private DateTimeOffset cachedAt;

    public async Task<GrokQuotaResult> GetAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && cached is not null && DateTimeOffset.UtcNow - cachedAt < CacheDuration)
            return cached with { Freshness = "cached" };
        await gate.WaitAsync(ct);
        try
        {
            // Even refresh=true cannot hammer the private endpoint; a manual refresh within
            // 30 seconds reuses the last result.
            if (cached is not null && DateTimeOffset.UtcNow - cachedAt <
                (refresh ? TimeSpan.FromSeconds(30) : CacheDuration))
                return cached with { Freshness = "cached" };

            var credentials = ReadCredentials();
            if (credentials.Count == 0)
                return Store(Unknown("auth_required", "Sign in to Grok Build or Pi xAI OAuth."));
            foreach (var credential in credentials)
            {
                var result = await FetchAsync(credential, ct);
                if (result.Status == "auth_required") continue;
                return Store(result);
            }
            return Store(Unknown("auth_required", "The local Grok OAuth credentials were rejected or expired."));
        }
        finally { gate.Release(); }
    }

    private GrokQuotaResult Store(GrokQuotaResult result)
    {
        cached = result;
        cachedAt = DateTimeOffset.UtcNow;
        return result;
    }

    private async Task<GrokQuotaResult> FetchAsync(string access, CancellationToken ct)
    {
        GrokQuotaResult? weeklyWithoutPercent = null;
        foreach (var credits in new[] { true, false })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                credits ? BillingUrl + "?format=credits" : BillingUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            request.Headers.Add("x-xai-token-auth", "xai-grok-cli");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return Unknown("auth_required", "Grok rejected the OAuth credential.");
                if (!response.IsSuccessStatusCode)
                    return Unknown("unavailable", "Grok billing did not return a successful response.");
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct);
                if (Parse(doc.RootElement) is { } parsed)
                {
                    if (parsed.Status == "partial") weeklyWithoutPercent = parsed;
                    else return parsed;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Unknown("unavailable", "Grok billing request timed out.");
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or IOException)
            {
                return Unknown("unavailable", "Grok billing is unreachable or returned invalid data.");
            }
        }
        return weeklyWithoutPercent ?? Unknown("unavailable", "Grok billing returned an unrecognised quota format.");
    }

    public static GrokQuotaResult? Parse(JsonElement root)
    {
        var now = DateTimeOffset.UtcNow;
        var data = At(root, "config");
        if (data.ValueKind != JsonValueKind.Object) data = root;
        if (data.ValueKind != JsonValueKind.Object) return null;

        var period = At(data, "currentPeriod");
        var start = Timestamp(At(period, "start"));
        var end = Timestamp(At(period, "end"));
        var kind = String(At(period, "type"));
        if (start is { } s && end is { } e && e > s &&
            kind?.Contains("WEEK", StringComparison.OrdinalIgnoreCase) == true)
        {
            var used = Percent(At(data, "creditUsagePercent"));
            // Omitted usage means unknown, not a fabricated 0%.
            var products = new List<GrokProductQuota>();
            var productArray = At(data, "productUsage");
            if (productArray.ValueKind == JsonValueKind.Array)
                foreach (var item in productArray.EnumerateArray())
                {
                    var name = String(At(item, "product"));
                    var value = Percent(At(item, "usagePercent"));
                    if (!string.IsNullOrWhiteSpace(name) && value.HasValue)
                        products.Add(new GrokProductQuota(name, value.Value));
                }

            return new GrokQuotaResult("grok", used is null ? "partial" : "ok",
                "weekly", used, used is null ? null : 100 - used, s, e,
                products, "grok-cli-billing", now, "fresh",
                used is null ? "Weekly period is known, but usage percentage was not provided." : null,
                Number(At(data, "onDemandCap")), Number(At(data, "onDemandUsed")));
        }

        // Unified-billing subscriptions can supply only a monthly allowance.
        start = Timestamp(At(data, "billingPeriodStart"));
        end = Timestamp(At(data, "billingPeriodEnd"));
        var limit = Number(At(data, "monthlyLimit"));
        var consumed = Number(At(data, "used"));
        if (start is { } monthlyStart && end is { } monthlyEnd && monthlyEnd > monthlyStart &&
            limit is > 0 && consumed is >= 0)
        {
            var usedPercent = Math.Clamp(100 * consumed.Value / limit.Value, 0, 100);
            return new GrokQuotaResult("grok", "ok", "monthly", usedPercent,
                100 - usedPercent, monthlyStart, monthlyEnd, [],
                "grok-cli-billing", now, "fresh",
                "Unified billing reports monthly allowance; no weekly quota is exposed.",
                Number(At(data, "onDemandCap")), Number(At(data, "onDemandUsed")));
        }
        return null;
    }

    private static List<string> ReadCredentials()
    {
        var result = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            var path = Path.Combine(home, ".grok", "auth.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var entry in doc.RootElement.EnumerateObject())
                {
                    var auth = entry.Value;
                    if (String(At(auth, "auth_mode")) != "oidc" ||
                        Expired(Timestamp(At(auth, "expires_at")))) continue;
                    Add(result, String(At(auth, "key")));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }

        try
        {
            var path = Path.Combine(home, ".pi", "agent", "auth.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var provider in new[] { "xai", "xai-oauth" })
                {
                    var credential = At(doc.RootElement, provider);
                    if (String(At(credential, "type")) != "oauth") continue;
                    var expires = Number(At(credential, "expires"));
                    if (expires is { } millis && millis > 0 &&
                        DateTimeOffset.FromUnixTimeMilliseconds((long)millis) <= DateTimeOffset.UtcNow.AddMinutes(1))
                        continue;
                    Add(result, String(At(credential, "access")));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentOutOfRangeException) { }
        return result;
    }

    private static void Add(List<string> list, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token) && !list.Contains(token)) list.Add(token);
    }
    private static bool Expired(DateTimeOffset? time) =>
        time is null || time <= DateTimeOffset.UtcNow.AddMinutes(1);
    private static JsonElement At(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var result)
            ? result : default;
    private static string? String(JsonElement json) => json.ValueKind == JsonValueKind.String
        ? json.GetString() : null;
    private static decimal? Number(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Object) return Number(At(json, "val"));
        if (json.ValueKind == JsonValueKind.Number && json.TryGetDecimal(out var num)) return num;
        return json.ValueKind == JsonValueKind.String &&
            decimal.TryParse(json.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }
    private static decimal? Percent(JsonElement json)
    {
        var num = Number(json);
        return num is >= 0 and <= 100 ? num : null;
    }
    private static DateTimeOffset? Timestamp(JsonElement json) =>
        DateTimeOffset.TryParse(String(json), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    private static GrokQuotaResult Unknown(string status, string detail) =>
        new("grok", status, "unknown", null, null, null, null, [],
            "grok-cli-billing", DateTimeOffset.UtcNow, "fresh", detail);
}

public sealed record GrokProductQuota(string Product, decimal UsagePercent);
public sealed record GrokQuotaResult(
    string Provider, string Status, string Window, decimal? UsedPercent, decimal? RemainingPercent,
    DateTimeOffset? PeriodStart, DateTimeOffset? ResetsAt, IReadOnlyList<GrokProductQuota> ProductUsage,
    string Source, DateTimeOffset ObservedAt, string Freshness, string? Detail,
    decimal? OnDemandCap = null, decimal? OnDemandUsed = null);
