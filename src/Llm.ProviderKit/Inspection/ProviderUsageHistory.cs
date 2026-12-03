using System.Text.Json.Serialization;

namespace Llm.ProviderKit.Inspection;

/// <summary>Requested history window. Records at the start are included; records at the end are excluded.</summary>
public sealed record ProviderUsagePeriod(DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset timestamp) => timestamp >= Start && timestamp < End;
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderUsageHistoryIssue>))]
public enum ProviderUsageHistoryIssue
{
    None,
    Unsupported,
    Unauthorized,
    Throttled,
    Unavailable,
    InvalidResponse,
    UnstablePagination,
    MissingRecordIdentity,
    PageLimit,
}

/// <summary>A provider-reported billing record. The identifier is a digest, never the raw log identifier.</summary>
public sealed record ProviderUsageRecord(string Id, DateTimeOffset OccurredAt, string? ModelId, long? ProviderKeyId,
    decimal? Amount, ProviderMetricUnit AmountUnit, long? InputTokens, long? OutputTokens, bool IsRefund);

/// <summary>Coverage applies to the exposed logs within this period, including an empty verified result.</summary>
public sealed record ProviderUsageHistory(ProviderUsagePeriod Period, DateTimeOffset ObservedAt,
    ProviderMetricScope Scope, string Source, ProviderMetricAvailability Availability, ProviderUsageHistoryIssue Issue,
    int PagesRead, IReadOnlyList<ProviderUsageRecord> Records);

public sealed record ProviderUsageAmount(ProviderMetricUnit Unit, decimal NetAmount);

public sealed record ProviderUsageTotals(int UsageRecords, int RefundRecords, decimal? InputTokens, decimal? OutputTokens,
    IReadOnlyList<ProviderUsageAmount> Amounts);

/// <summary>Summarizes one source and scope without turning missing values into zeros or combining units.</summary>
public static class ProviderUsageAggregation
{
    public static ProviderUsageTotals Sum(IEnumerable<ProviderUsageRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var counts = records.DistinctBy(record => record.Id, StringComparer.Ordinal).ToArray();
        var consumption = counts.Where(record => !record.IsRefund).ToArray();
        var amounts = counts.GroupBy(record => record.AmountUnit)
            .Where(group => group.Key.Kind != ProviderMetricUnitKind.Unknown && group.All(record => record.Amount.HasValue))
            .Select(group => new ProviderUsageAmount(group.Key, group.Sum(record => record.Amount!.Value)))
            .OrderBy(amount => amount.Unit.Kind).ThenBy(amount => amount.Unit.Code, StringComparer.Ordinal)
            .ToArray();
        return new ProviderUsageTotals(consumption.Length, counts.Length - consumption.Length,
            SumTokens(consumption, record => record.InputTokens), SumTokens(consumption, record => record.OutputTokens), amounts);
    }

    private static decimal? SumTokens(IEnumerable<ProviderUsageRecord> records, Func<ProviderUsageRecord, long?> selector)
    {
        decimal total = 0;
        foreach (var record in records)
        {
            if (selector(record) is not { } value) return null;
            total += value;
        }

        return total;
    }
}
