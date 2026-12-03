using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Llm.ProviderKit.Catalog;
using Llm.ProviderKit.Models;

namespace Llm.ProviderKit.Inspection;

public sealed partial class ProviderInspectionService
{
    private const int LogPageSize = 50;
    private const int MaxLogPages = 8;
    private const string NewApiLogPath = "/api/log/self";
    private const string NewApiLogSource = "new-api:/api/log/self";
    private static readonly ProviderMetricUnit NewApiLogUnit = ProviderMetricUnit.Provider("quota-units");

    /// <summary>
    /// Reads the New API user's own log endpoint when the caller has explicitly configured that contract
    /// for the active origin. The account credential source is separate from the inference credential source.
    /// </summary>
    public async Task<ProviderUsageHistory> ReadNewApiAccountHistoryAsync(ProviderDescriptor descriptor, string endpointId,
        string baseUrl, long userId, ProviderUsagePeriod period, IProviderCredentialSource? accountCredentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(period);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        cancellationToken.ThrowIfCancellationRequested();
        var records = new Dictionary<string, ProviderUsageRecord>(StringComparer.Ordinal);
        var pagesRead = 0;
        ProviderUsageHistory Snapshot(ProviderMetricAvailability status, ProviderUsageHistoryIssue issue) =>
            new(period, DateTimeOffset.UtcNow, ProviderMetricScope.Account, NewApiLogSource,
                pagesRead > 0 && issue != ProviderUsageHistoryIssue.None ? ProviderMetricAvailability.Partial : status,
                issue, pagesRead, records.Values.OrderBy(record => record.OccurredAt).ThenBy(record => record.Id, StringComparer.Ordinal).ToArray());

        if (accountCredentials is null || userId <= 0)
            return Snapshot(ProviderMetricAvailability.Unsupported, ProviderUsageHistoryIssue.Unsupported);

        var firstSecond = CeilingUnixSecond(period.Start);
        var lastSecond = CeilingUnixSecond(period.End) - 1;
        if (firstSecond <= 0 || lastSecond < firstSecond || period.End - period.Start > TimeSpan.FromDays(31))
            throw new ArgumentOutOfRangeException(nameof(period), "Usage history requires a bounded nonempty period of up to 31 days.");

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var active) || active.Scheme != Uri.UriSchemeHttps ||
            active.UserInfo.Length != 0 || active.Query.Length != 0 || active.Fragment.Length != 0 ||
            !ProviderMatcher.IsHostTrusted(descriptor, active))
        {
            return Snapshot(ProviderMetricAvailability.Unsupported, ProviderUsageHistoryIssue.Unsupported);
        }

        var endpoint = active.GetLeftPart(UriPartial.Authority) + NewApiLogPath;
        var recipe = new ProviderCapabilityRecipe
        {
            Status = CapabilityStatus.Supported,
            Request = new RecipeRequest { Method = "GET", Url = endpoint, Auth = "bearer" },
        };
        var planned = _planner.Plan(descriptor, recipe, baseUrl, "history").Plan;
        if (planned is null || planned.TargetUri.AbsoluteUri != endpoint || planned.Method != "GET" || planned.AuthScheme != "bearer")
            return Snapshot(ProviderMetricAvailability.Unsupported, ProviderUsageHistoryIssue.Unsupported);

        var credential = await accountCredentials.GetAsync(new ProviderCredentialRequest(descriptor.Id, endpointId),
            cancellationToken).ConfigureAwait(false);
        if (credential is null)
            return Snapshot(ProviderMetricAvailability.Unauthorized, ProviderUsageHistoryIssue.Unauthorized);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var issue = ProviderUsageHistoryIssue.None;
        long? expectedTotal = null;
        var rowsSeen = 0;
        try
        {
            for (var page = 1; page <= MaxLogPages; page++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                // New API includes both epoch-second endpoints. Only locally generated numeric query values are allowed.
                var query = FormattableString.Invariant($"p={page}&page_size={LogPageSize}&start_timestamp={firstSecond}&end_timestamp={lastSecond}");
                var plan = planned with
                {
                    TargetUri = new UriBuilder(planned.TargetUri) { Query = query }.Uri,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["New-Api-User"] = userId.ToString(CultureInfo.InvariantCulture),
                    },
                    TransportOptions = new ProviderTransportOptions(MaxRedirects: 0),
                };
                var response = await _transport.SendAsync(plan, descriptor, credential, timeout.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!response.Success || response.StatusCode != 200)
                {
                    var failure = response.StatusCode switch
                    {
                        401 or 403 => ProviderUsageHistoryIssue.Unauthorized,
                        429 => ProviderUsageHistoryIssue.Throttled,
                        404 or 405 => ProviderUsageHistoryIssue.Unsupported,
                        _ => ProviderUsageHistoryIssue.Unavailable,
                    };
                    var status = failure switch
                    {
                        ProviderUsageHistoryIssue.Unauthorized => ProviderMetricAvailability.Unauthorized,
                        ProviderUsageHistoryIssue.Unsupported => ProviderMetricAvailability.Unsupported,
                        _ => ProviderMetricAvailability.Unavailable,
                    };
                    return Snapshot(status, failure);
                }

                if (!TryReadLogPage(response.Json, out var returnedPage, out var total, out var rows))
                    return Snapshot(ProviderMetricAvailability.InvalidResponse, ProviderUsageHistoryIssue.InvalidResponse);
                var requiredRows = Math.Clamp(total - rowsSeen, 0, LogPageSize);
                if (returnedPage != page || (expectedTotal.HasValue && expectedTotal != total) || rows.GetArrayLength() > requiredRows)
                {
                    return Snapshot(ProviderMetricAvailability.InvalidResponse, ProviderUsageHistoryIssue.UnstablePagination);
                }

                expectedTotal = total;
                rowsSeen += rows.GetArrayLength();
                var readIssue = ReadLogRecords(rows, period, userId, records);
                pagesRead++;
                if (readIssue != ProviderUsageHistoryIssue.None) issue = readIssue;
                if (rows.GetArrayLength() < requiredRows)
                    return Snapshot(ProviderMetricAvailability.Partial, ProviderUsageHistoryIssue.UnstablePagination);
                if (rowsSeen == total)
                    return Snapshot(ProviderMetricAvailability.Live, issue);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return Snapshot(ProviderMetricAvailability.Unavailable, ProviderUsageHistoryIssue.Unavailable);
        }

        return Snapshot(ProviderMetricAvailability.Partial, ProviderUsageHistoryIssue.PageLimit);
    }

    private static long CeilingUnixSecond(DateTimeOffset time)
    {
        var seconds = time.ToUnixTimeSeconds();
        return time.UtcTicks % TimeSpan.TicksPerSecond == 0 ? seconds : seconds + 1;
    }

    private static bool TryReadLogPage(JsonElement? response, out long page, out long total, out JsonElement rows)
    {
        page = total = 0;
        rows = default;
        return response is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True &&
            root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            TryReadInt64(data, "page", out page) && TryReadInt64(data, "total", out total) && total >= 0 &&
            TryReadInt64(data, "page_size", out var size) && size == LogPageSize &&
            data.TryGetProperty("items", out rows) && rows.ValueKind == JsonValueKind.Array;
    }

    private static ProviderUsageHistoryIssue ReadLogRecords(JsonElement rows, ProviderUsagePeriod period, long userId,
        Dictionary<string, ProviderUsageRecord> records)
    {
        var issue = ProviderUsageHistoryIssue.None;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !TryReadInt64(row, "type", out var type) ||
                !TryReadInt64(row, "user_id", out var owner) || owner != userId ||
                !TryReadInt64(row, "created_at", out var seconds) || seconds is <= 0 or > 253402300799 ||
                !period.Contains(DateTimeOffset.FromUnixTimeSeconds(seconds)))
            {
                issue = ProviderUsageHistoryIssue.InvalidResponse;
                continue;
            }

            if (type is not (2 or 6)) continue;
            // User logs expose display row numbers. Only request identity is suitable across pages and reads.
            var requestId = ReadIdentifier(row, "request_id", 64);
            if (requestId is null)
            {
                issue = ProviderUsageHistoryIssue.MissingRecordIdentity;
                continue;
            }

            var isRefund = type == 6;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{type}:{requestId}"))));
            var amount = TryReadInt64(row, "quota", out var quota) ? (isRefund ? -Math.Abs((decimal)quota) : quota) : (decimal?)null;
            var keyId = TryReadInt64(row, "token_id", out var key) && key > 0 ? key : (long?)null;
            var record = new ProviderUsageRecord(id, DateTimeOffset.FromUnixTimeSeconds(seconds),
                ReadIdentifier(row, "model_name", 160), keyId, amount, NewApiLogUnit,
                isRefund ? null : ReadCount(row, "prompt_tokens"), isRefund ? null : ReadCount(row, "completion_tokens"), isRefund);
            if (!records.TryAdd(id, record)) issue = ProviderUsageHistoryIssue.UnstablePagination;
        }

        return issue;
    }

    private static bool TryReadInt64(JsonElement row, string field, out long value)
    {
        value = 0;
        return row.TryGetProperty(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }

    private static long? ReadCount(JsonElement row, string field) =>
        TryReadInt64(row, field, out var value) && value >= 0 ? value : null;

    private static string? ReadIdentifier(JsonElement row, string field, int maxLength)
    {
        var name = row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return name is { Length: > 0 } && name.Length <= maxLength && !name.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) &&
            name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':' or '/' or '@')
                ? name
                : null;
    }
}
