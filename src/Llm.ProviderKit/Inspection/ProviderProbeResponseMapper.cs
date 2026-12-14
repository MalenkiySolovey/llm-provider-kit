using System.Globalization;
using System.Text.Json;
using Llm.ProviderKit.Catalog;
using Llm.ProviderKit.Models;

namespace Llm.ProviderKit.Inspection;

public interface IProviderProbeResponseMapper
{
    (bool Success, List<string>? ModelIds, string? Error) MapModels(ProbeHttpResponse response, string? jsonPath);
    ProviderBillingFacts MapBilling(IReadOnlyDictionary<string, ProbeHttpResponse> responses, RecipeResponseMapping? mapping);
}

public sealed class ProviderProbeResponseMapper : IProviderProbeResponseMapper
{
    public (bool Success, List<string>? ModelIds, string? Error) MapModels(ProbeHttpResponse response, string? jsonPath)
    {
        var result = ReadModels(response, jsonPath);
        return (result.Succeeded, result.Succeeded ? result.ModelIds.ToList() : null, result.Error);
    }

    internal static ModelDiscoveryObservation ReadModels(ProbeHttpResponse response, string? jsonPath,
        ModelMetadataMapping? metadata = null, ModelCapabilityEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!response.Success || response.Json is not { } root)
        {
            return new ModelDiscoveryObservation(false, [], new(), false, response.Error ?? "No JSON response was available.");
        }

        if (!JsonPointerExtractor.TryResolvePointer(root, jsonPath ?? "/data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            return new ModelDiscoveryObservation(false, [], new(), false, "The model response did not contain the declared list.");
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var facts = new Dictionary<string, ProviderModelMetadata>(StringComparer.Ordinal);
        var complete = !HasContinuation(root) && response.StatusCode == 200;
        foreach (var item in data.EnumerateArray())
        {
            var id = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Object => ReadString(item, "/id"),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(id))
            {
                complete = false;
                continue;
            }

            if (!seen.Add(id))
            {
                facts.Remove(id);
                complete = false;
                continue;
            }

            ids.Add(id);
            if (metadata is not null && evidence is not null && ReadMetadata(item, metadata, evidence) is { } model)
            {
                facts.Add(id, model);
            }
        }

        return new ModelDiscoveryObservation(true, ids, facts, complete &&
            (ids.Count > 0 || metadata?.CompleteWhenEmpty == true), null);
    }

    private static ProviderModelMetadata? ReadMetadata(JsonElement item, ModelMetadataMapping mapping,
        ModelCapabilityEvidence evidence)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        long? window = mapping.ContextWindowPointer is { } contextPointer &&
            JsonPointerExtractor.TryResolvePointer(item, contextPointer, out var context) &&
            context.ValueKind == JsonValueKind.Number && context.TryGetInt64(out var tokens) && tokens > 0
            ? tokens
            : null;
        ModelReasoningCapabilities? reasoning = null;
        if (mapping.ReasoningEffortsPointer is { } effortsPointer &&
            JsonPointerExtractor.TryResolvePointer(item, effortsPointer, out var efforts) &&
            efforts.ValueKind == JsonValueKind.Array)
        {
            reasoning = ModelReasoningCapabilities.FromObservation(
                efforts.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : null),
                ReadString(item, mapping.DefaultReasoningEffortPointer), evidence);
        }

        var vision = ReadVision(item, mapping.InputModalitiesPointer, evidence);
        if (window is null && reasoning is null && vision is null) return null;
        var model = new ProviderModelMetadata
        {
            ContextWindow = window,
            ContextEvidence = window is not null ? evidence.Source : null,
            Reasoning = reasoning,
        };
        if (vision is not null) model.Capabilities.Add(ProviderModelMetadata.VisionCapability, vision);
        return model;
    }

    private static ModelCapabilityEvidence? ReadVision(JsonElement item, string? pointer, ModelCapabilityEvidence evidence)
    {
        if (pointer is null || !JsonPointerExtractor.TryResolvePointer(item, pointer, out var modalities) ||
            modalities.ValueKind != JsonValueKind.Array || modalities.GetArrayLength() is < 1 or > 2)
            return null;

        var text = false;
        var image = false;
        foreach (var modality in modalities.EnumerateArray())
        {
            if (modality.ValueKind != JsonValueKind.String) return null;
            if (modality.ValueEquals("text") && !text) text = true;
            else if (modality.ValueEquals("image") && !image) image = true;
            else return null;
        }

        if (!text) return null;
        return image ? evidence : evidence with { State = ModelCapabilityEvidenceState.DeclaredUnsupported };
    }

    private static string? ReadString(JsonElement root, string? pointer) =>
        pointer is not null && JsonPointerExtractor.TryResolvePointer(root, pointer, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasContinuation(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        ((root.TryGetProperty("has_more", out var more) && more.ValueKind != JsonValueKind.False) ||
         (root.TryGetProperty("next_cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null) ||
         (root.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null));

    internal sealed record ModelDiscoveryObservation(bool Succeeded, IReadOnlyList<string> ModelIds,
        Dictionary<string, ProviderModelMetadata> Metadata, bool IsComplete, string? Error);

    public ProviderBillingFacts MapBilling(IReadOnlyDictionary<string, ProbeHttpResponse> responses, RecipeResponseMapping? mapping)
    {
        ArgumentNullException.ThrowIfNull(responses);
        if (mapping is null) return new ProviderBillingFacts();
        var fields = new Dictionary<string, JsonFieldMapping?>(StringComparer.OrdinalIgnoreCase)
        {
            ["balance"] = mapping.Balance,
            ["used"] = mapping.Used,
            ["limit"] = mapping.Limit,
            ["remaining"] = mapping.Remaining,
        };
        var resolved = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, decimal?>();
        foreach (var key in fields.Keys)
        {
            values[key] = TryResolve(key, fields, responses, resolved, visiting, out var value) ? value : null;
        }

        string? currency = mapping.Currency?.Literal?.Trim();
        if (string.IsNullOrEmpty(currency) && mapping.Currency?.JsonPath is { Length: > 0 } jsonPath &&
            TryGetResponse(responses, mapping.Currency.RequestId, out var response) && response.Json is { } json &&
            JsonPointerExtractor.TryExtractString(json, jsonPath, out var extracted)) currency = extracted?.Trim();

        return new ProviderBillingFacts(values["balance"], values["used"], values["limit"], values["remaining"], currency);
    }

    /// <summary>Maps legacy recipe facts into explicit, credential-free provider metrics.</summary>
    public ProviderMetricSnapshot MapMetrics(
        ProviderDescriptor descriptor,
        string capability,
        ProviderCapabilityRecipe recipe,
        IReadOnlyDictionary<string, ProbeHttpResponse> responses,
        DateTimeOffset observedAt,
        string? diagnostic = null,
        string? activeBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(responses);

        if (recipe.Status != CapabilityStatus.Supported)
        {
            var availability = recipe.Status == CapabilityStatus.Unsupported
                ? ProviderMetricAvailability.Unsupported
                : ProviderMetricAvailability.Unknown;
            return CapabilitySnapshot(capability, availability, observedAt, diagnostic);
        }

        if (NewApiTokenUsage.IsStrategy(recipe.Strategy))
        {
            if (responses.Count == 1 && responses.Values.Single() is { Success: true, Json: { } json } &&
                NewApiTokenUsage.Read(json) is { } usage)
            {
                return CapabilitySnapshot(capability, ProviderMetricAvailability.Live, observedAt, diagnostic) with
                {
                    Metrics = usage.ToMetrics(descriptor.Id, observedAt, recipe.QuotaDisplay),
                };
            }

            var status = ClassifyFailure(responses, diagnostic, expectJson: true);
            return CapabilitySnapshot(capability, status, observedAt, diagnostic ?? "The token-usage response was invalid.");
        }

        var mapping = recipe.Outputs ?? recipe.Response;
        if (mapping is null)
        {
            var status = ClassifyFailure(responses, diagnostic, expectJson: true);
            return CapabilitySnapshot(capability, status, observedAt, diagnostic);
        }

        var facts = MapBilling(responses, mapping);
        var failedResponses = responses.Values.Where(response => !response.Success).ToArray();
        var responseFailure = failedResponses.Length == 0
            ? (ProviderMetricAvailability?)null
            : ClassifyFailure(responses, diagnostic, expectJson: true);
        var metrics = new List<ProviderMetric>();
        var expectedFields = new Dictionary<string, JsonFieldMapping?>(StringComparer.OrdinalIgnoreCase)
        {
            ["balance"] = mapping.Balance,
            ["used"] = mapping.Used,
            ["limit"] = mapping.Limit,
            ["remaining"] = mapping.Remaining,
        };
        var values = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase)
        {
            ["balance"] = facts.Balance,
            ["used"] = facts.Used,
            ["limit"] = facts.Limit,
            ["remaining"] = facts.Remaining,
        };

        if (TryMapOpenRouterKey(descriptor, activeBaseUrl, recipe, mapping, facts, observedAt,
                responses, metrics))
        {
            var availability = ResolveMetricAvailability(metrics, responseFailure,
                expectedFields.Values.Any(field => field is not null));
            var normalizedUsageAvailability = CategoryAvailability(metrics, isUsage: true, availability);
            if (normalizedUsageAvailability == ProviderMetricAvailability.Unknown) normalizedUsageAvailability = availability;
            return new ProviderMetricSnapshot
            {
                Metrics = metrics,
                ObservedAt = observedAt,
                Availability = availability,
                BalanceAvailability = ProviderMetricAvailability.Unknown,
                UsageAvailability = normalizedUsageAvailability,
                Diagnostic = diagnostic,
            };
        }

        if (TryMapHeJuUsage(descriptor, activeBaseUrl, capability, recipe, mapping, facts, observedAt,
                responses.Values.Any(response => response.Success), metrics))
        {
            var availability = ResolveMetricAvailability(metrics, responseFailure,
                expectedFields.Values.Any(field => field is not null));
            var normalizedUsageAvailability = CategoryAvailability(metrics, isUsage: true, availability);
            if (normalizedUsageAvailability == ProviderMetricAvailability.Unknown) normalizedUsageAvailability = availability;
            return new ProviderMetricSnapshot
            {
                Metrics = metrics,
                ObservedAt = observedAt,
                Availability = availability,
                BalanceAvailability = ProviderMetricAvailability.Unknown,
                UsageAvailability = normalizedUsageAvailability,
                Diagnostic = diagnostic,
            };
        }

        foreach (var (name, field) in expectedFields)
        {
            if (field is null) continue;
            if (field.Metric is { } definition)
            {
                var metric = MapExplicitMetric(name, field, definition, values[name], responses, facts.Currency, observedAt, descriptor.Id);
                metrics.Add(metric);
                continue;
            }

            if (values[name] is { } value)
            {
                var unit = TryCurrencyUnit(facts.Currency, out var currencyUnit)
                    ? currencyUnit
                    : ProviderMetricUnit.Unknown;
                metrics.Add(new ProviderMetric
                {
                    Id = $"unclassified-{name}",
                    Kind = ProviderMetricKind.Unknown,
                    Value = value,
                    Scope = ProviderMetricScope.Unknown,
                    Unit = unit,
                    Availability = ProviderMetricAvailability.Live,
                    ObservedAt = observedAt,
                    Source = descriptor.Id,
                });
            }
        }

        var hasExpectedFields = expectedFields.Values.Any(field => field is not null);
        var snapshotAvailability = ResolveMetricAvailability(metrics, responseFailure, hasExpectedFields);
        var balanceAvailability = CategoryAvailability(metrics, isUsage: false, snapshotAvailability);
        var usageAvailability = CategoryAvailability(metrics, isUsage: true, snapshotAvailability);
        if (metrics.Count == 0 && responseFailure.HasValue)
        {
            if (capability.Equals("balance", StringComparison.OrdinalIgnoreCase)) balanceAvailability = responseFailure.Value;
            if (capability.Equals("usage", StringComparison.OrdinalIgnoreCase)) usageAvailability = responseFailure.Value;
        }
        else if (metrics.Count == 0 && hasExpectedFields && snapshotAvailability == ProviderMetricAvailability.InvalidResponse)
        {
            if (capability.Equals("balance", StringComparison.OrdinalIgnoreCase)) balanceAvailability = snapshotAvailability;
            if (capability.Equals("usage", StringComparison.OrdinalIgnoreCase)) usageAvailability = snapshotAvailability;
        }

        return new ProviderMetricSnapshot
        {
            Metrics = metrics,
            ObservedAt = observedAt,
            Availability = snapshotAvailability,
            BalanceAvailability = balanceAvailability,
            UsageAvailability = usageAvailability,
            Diagnostic = diagnostic,
        };
    }

    private static ProviderMetric MapExplicitMetric(
        string name,
        JsonFieldMapping field,
        ProviderMetricDefinition definition,
        decimal? value,
        IReadOnlyDictionary<string, ProbeHttpResponse> responses,
        string? mappedCurrency,
        DateTimeOffset observedAt,
        string source)
    {
        var hasResponse = TryGetResponse(responses, field.RequestId, out var response);
        var responseAvailable = hasResponse && response.Success && response.Json.HasValue;
        var status = value.HasValue
            ? ProviderMetricAvailability.Live
            : responseAvailable ? ProviderMetricAvailability.InvalidResponse :
                response?.StatusCode is 401 or 403 ? ProviderMetricAvailability.Unauthorized :
                response is not null && (response.StatusCode == 429 || response.StatusCode >= 500 || response.StatusCode == 0)
                    ? ProviderMetricAvailability.Unavailable
                    : ProviderMetricAvailability.Unavailable;
        var code = string.IsNullOrWhiteSpace(definition.UnitCode) ? mappedCurrency : definition.UnitCode;
        var unit = CreateUnit(definition.UnitKind, code, out var unitValid);
        if (!unitValid) status = ProviderMetricAvailability.InvalidResponse;
        if (value < 0m && !definition.AllowsNegative && KindRequiresNonNegative(definition.Kind))
            status = ProviderMetricAvailability.InvalidResponse;

        DateTimeOffset? periodStart = null;
        DateTimeOffset? periodEnd = null;
        DateTimeOffset? resetAt = null;
        if (responseAvailable && response is { Json: JsonElement json })
        {
            periodStart = ReadDate(json, definition.PeriodStartPointer);
            periodEnd = ReadDate(json, definition.PeriodEndPointer);
            resetAt = ReadDate(json, definition.ResetAtPointer);
        }

        return new ProviderMetric
        {
            Id = $"{name}-metric",
            Kind = definition.Kind,
            Value = status == ProviderMetricAvailability.InvalidResponse ? null : value,
            Scope = definition.Scope,
            Unit = unit,
            Availability = status,
            ObservedAt = observedAt,
            Period = NormalizePeriod(definition.Period),
            PeriodSemantics = definition.PeriodSemantics,
            PeriodStartAt = periodStart,
            PeriodEndAt = periodEnd,
            ResetAt = resetAt,
            Source = source,
            AllowsNegative = definition.AllowsNegative,
        };
    }

    private static bool TryMapOpenRouterKey(ProviderDescriptor descriptor, string? activeBaseUrl, ProviderCapabilityRecipe recipe,
        RecipeResponseMapping mapping, ProviderBillingFacts facts, DateTimeOffset observedAt,
        IReadOnlyDictionary<string, ProbeHttpResponse> responses,
        List<ProviderMetric> metrics)
    {
        if (!descriptor.Id.Equals("openrouter", StringComparison.OrdinalIgnoreCase) ||
            !IsExactRequest(descriptor, activeBaseUrl, recipe, "openrouter.ai", "/api/v1/key", exactPath: true) ||
            mapping.Used?.JsonPath != "/data/usage" || mapping.Limit?.JsonPath != "/data/limit" ||
            !string.Equals(mapping.Currency?.Literal, "USD", StringComparison.OrdinalIgnoreCase)) return false;

        var response = responses.Count == 1 ? responses.Values.Single() : null;
        var data = response is { Success: true, Json: { ValueKind: JsonValueKind.Object } json } &&
            json.TryGetProperty("data", out var payload) && payload.ValueKind == JsonValueKind.Object
                ? payload
                : default;
        var unit = ProviderMetricUnit.Currency("USD");
        const string source = "openrouter:/api/v1/key";
        AddKnownMetric(metrics, "api-key-spending", ProviderMetricKind.Spending, facts.Used,
            ProviderMetricScope.ApiKey, unit, observedAt, source, response?.Success == true);
        var expiresAt = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("expires_at", out var expiry) &&
            expiry.ValueKind == JsonValueKind.String && expiry.TryGetDateTimeOffset(out var timestamp)
                ? timestamp
                : (DateTimeOffset?)null;
        var unlimited = facts.Used.HasValue && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Null;
        if (facts.Limit.HasValue || unlimited)
            metrics.Add(KeyMetric("api-key-allowance", ProviderMetricKind.QuotaLimit, facts.Limit) with { IsUnlimited = unlimited });
        if (!unlimited && ReadValue("limit_remaining") is { } remaining)
            metrics.Add(KeyMetric("api-key-quota-remaining", ProviderMetricKind.QuotaRemaining, remaining));

        AddPeriod("usage_daily", "daily", ProviderMetricPeriodSemantics.CalendarDay);
        AddPeriod("usage_weekly", "weekly", ProviderMetricPeriodSemantics.CalendarWeek);
        AddPeriod("usage_monthly", "monthly", ProviderMetricPeriodSemantics.CalendarMonth);
        return true;

        decimal? ReadValue(string field) => data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(field, out var value) && ProviderMetricNormalizer.TryParseDecimal(value, out var number)
                ? number
                : null;

        ProviderMetric KeyMetric(string id, ProviderMetricKind kind, decimal? value) => new()
        {
            Id = id,
            Kind = kind,
            Value = value,
            Availability = ProviderMetricAvailability.Live,
            Scope = ProviderMetricScope.ApiKey,
            Unit = unit,
            Source = source,
            ObservedAt = observedAt,
            ExpiresAt = expiresAt,
        };

        void AddPeriod(string field, string period, ProviderMetricPeriodSemantics semantics)
        {
            if (ReadValue(field) is { } value)
                metrics.Add(KeyMetric($"api-key-spending-{period}", ProviderMetricKind.Spending, value) with
                {
                    Period = period,
                    PeriodSemantics = semantics,
                });
        }
    }

    private static bool TryMapHeJuUsage(ProviderDescriptor descriptor, string? activeBaseUrl, string capability, ProviderCapabilityRecipe recipe,
        RecipeResponseMapping mapping, ProviderBillingFacts facts, DateTimeOffset observedAt, bool hasSuccessfulResponse,
        ICollection<ProviderMetric> metrics)
    {
        if (!descriptor.Id.Equals("hejuapi", StringComparison.OrdinalIgnoreCase) ||
            !capability.Equals("usage", StringComparison.OrdinalIgnoreCase) ||
            !IsExactRequest(descriptor, activeBaseUrl, recipe, "www.hejuapi.com", "/dashboard/billing/usage", exactPath: false) ||
            mapping.Used?.JsonPath != "/total_usage" ||
            !string.Equals(mapping.Used.Transform, "centsToUnits", StringComparison.OrdinalIgnoreCase) ||
            mapping.Currency is not null) return false;

        AddKnownMetric(metrics, "heju-provider-usage", ProviderMetricKind.ProviderSpecificUsage, facts.Used,
            ProviderMetricScope.Unknown, ProviderMetricUnit.Provider("heju-display-units"), observedAt,
            "hejuapi:/dashboard/billing/usage", hasSuccessfulResponse);
        return true;
    }

    private static bool IsExactRequest(ProviderDescriptor descriptor, string? activeBaseUrl,
        ProviderCapabilityRecipe recipe, string host, string path, bool exactPath)
    {
        var requests = recipe.Requests is { Count: > 0 } ? recipe.Requests : recipe.Request is null ? [] : [recipe.Request];
        if (requests.Count != 1) return false;
        var request = requests[0];
        var target = !string.IsNullOrWhiteSpace(request.Url)
            ? request.Url
            : !string.IsNullOrWhiteSpace(activeBaseUrl)
                ? new ProviderProbePlanner().JoinBaseUrlAndPath(activeBaseUrl, request.Path, recipe.Strategy)
                : null;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !ProviderMatcher.IsHostTrusted(descriptor, uri)) return false;
        var hostMatches = host.Equals("www.hejuapi.com", StringComparison.OrdinalIgnoreCase)
            ? uri.Host.Equals("www.hejuapi.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("hk.hejuapi.com", StringComparison.OrdinalIgnoreCase)
            : uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
        var pathMatches = exactPath
            ? uri.AbsolutePath.Equals(path, StringComparison.Ordinal)
            : uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal);
        return hostMatches && pathMatches;
    }

    private static void AddKnownMetric(ICollection<ProviderMetric> metrics, string id, ProviderMetricKind kind,
        decimal? value, ProviderMetricScope scope, ProviderMetricUnit unit, DateTimeOffset observedAt, string source,
        bool hasSuccessfulResponse)
    {
        if (!value.HasValue && !hasSuccessfulResponse) return;
        metrics.Add(new ProviderMetric
        {
            Id = id,
            Kind = kind,
            Value = value,
            Scope = scope,
            Unit = unit,
            Availability = value.HasValue ? ProviderMetricAvailability.Live : ProviderMetricAvailability.InvalidResponse,
            ObservedAt = observedAt,
            Source = source,
        });
    }

    private static ProviderMetricUnit CreateUnit(ProviderMetricUnitKind kind, string? code, out bool valid)
    {
        valid = true;
        try
        {
            return kind switch
            {
                ProviderMetricUnitKind.Currency when !string.IsNullOrWhiteSpace(code) => ProviderMetricUnit.Currency(code),
                ProviderMetricUnitKind.ProviderSpecific when !string.IsNullOrWhiteSpace(code) => ProviderMetricUnit.Provider(code),
                ProviderMetricUnitKind.Requests when string.IsNullOrWhiteSpace(code) => ProviderMetricUnit.Requests,
                ProviderMetricUnitKind.Tokens when string.IsNullOrWhiteSpace(code) => ProviderMetricUnit.Tokens,
                ProviderMetricUnitKind.Unknown when string.IsNullOrWhiteSpace(code) => ProviderMetricUnit.Unknown,
                _ => InvalidUnit(out valid),
            };
        }
        catch (ArgumentException)
        {
            return InvalidUnit(out valid);
        }
    }

    private static ProviderMetricUnit InvalidUnit(out bool valid)
    {
        valid = false;
        return ProviderMetricUnit.Unknown;
    }

    private static bool KindRequiresNonNegative(ProviderMetricKind kind) => kind is
        ProviderMetricKind.AvailableBalance or ProviderMetricKind.AllocatedCredits or ProviderMetricKind.PurchasedCredits or
        ProviderMetricKind.QuotaLimit or ProviderMetricKind.QuotaRemaining or ProviderMetricKind.ProviderCredits or
        ProviderMetricKind.RequestCount or ProviderMetricKind.RequestAllowance or ProviderMetricKind.TokenCount or
        ProviderMetricKind.TokenAllowance;

    private static DateTimeOffset? ReadDate(JsonElement root, string? pointer) =>
        !string.IsNullOrWhiteSpace(pointer) && JsonPointerExtractor.TryExtractString(root, pointer, out var text) &&
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value)
            ? value
            : null;

    private static string? NormalizePeriod(string? period) =>
        string.IsNullOrWhiteSpace(period) ? null : period.Trim();

    private static ProviderMetricAvailability ResolveMetricAvailability(
        IReadOnlyCollection<ProviderMetric> metrics,
        ProviderMetricAvailability? responseFailure,
        bool expectedFields)
    {
        var valid = metrics.Any(metric => metric.Value.HasValue && metric.Availability == ProviderMetricAvailability.Live);
        var invalid = metrics.Any(metric => metric.Availability == ProviderMetricAvailability.InvalidResponse);
        if (valid) return responseFailure.HasValue || invalid ? ProviderMetricAvailability.Partial : ProviderMetricAvailability.Live;
        if (responseFailure.HasValue) return responseFailure.Value;
        return expectedFields ? ProviderMetricAvailability.InvalidResponse : ProviderMetricAvailability.Unknown;
    }

    private static ProviderMetricAvailability CategoryAvailability(
        IReadOnlyCollection<ProviderMetric> metrics,
        bool isUsage,
        ProviderMetricAvailability fallback)
    {
        var category = metrics.Where(metric => isUsage ? IsUsageMetric(metric.Kind) : IsBalanceMetric(metric.Kind)).ToArray();
        if (category.Any(metric => metric.Value.HasValue && metric.Availability == ProviderMetricAvailability.Live))
            return category.Any(metric => metric.Availability == ProviderMetricAvailability.InvalidResponse)
                ? ProviderMetricAvailability.Partial
                : fallback == ProviderMetricAvailability.Partial ? fallback : ProviderMetricAvailability.Live;
        if (category.Any(metric => metric.Availability == ProviderMetricAvailability.Unauthorized))
            return ProviderMetricAvailability.Unauthorized;
        if (category.Any(metric => metric.Availability == ProviderMetricAvailability.Unavailable))
            return ProviderMetricAvailability.Unavailable;
        if (category.Any(metric => metric.Availability == ProviderMetricAvailability.InvalidResponse))
            return ProviderMetricAvailability.InvalidResponse;
        return ProviderMetricAvailability.Unknown;
    }

    private static bool IsBalanceMetric(ProviderMetricKind kind) => kind is ProviderMetricKind.AvailableBalance or
        ProviderMetricKind.AllocatedCredits or ProviderMetricKind.PurchasedCredits;

    private static bool IsUsageMetric(ProviderMetricKind kind) => kind is ProviderMetricKind.Spending or
        ProviderMetricKind.QuotaLimit or ProviderMetricKind.QuotaRemaining or ProviderMetricKind.ProviderCredits or
        ProviderMetricKind.ProviderSpecificUsage or ProviderMetricKind.RequestCount or ProviderMetricKind.RequestAllowance or
        ProviderMetricKind.TokenCount or ProviderMetricKind.TokenAllowance;

    private static ProviderMetricSnapshot CapabilitySnapshot(string capability, ProviderMetricAvailability availability,
        DateTimeOffset observedAt, string? diagnostic) => new()
        {
            ObservedAt = observedAt,
            Availability = availability,
            BalanceAvailability = capability.Equals("balance", StringComparison.OrdinalIgnoreCase)
            ? availability
            : ProviderMetricAvailability.Unknown,
            UsageAvailability = capability.Equals("usage", StringComparison.OrdinalIgnoreCase)
            ? availability
            : ProviderMetricAvailability.Unknown,
            Diagnostic = diagnostic,
        };

    private static ProviderMetricAvailability ClassifyFailure(
        IReadOnlyDictionary<string, ProbeHttpResponse> responses, string? diagnostic, bool expectJson)
    {
        var response = responses.Values.FirstOrDefault(item => !item.Success);
        if (response is not null)
        {
            if (response.StatusCode is 401 or 403) return ProviderMetricAvailability.Unauthorized;
            if (response.StatusCode == 429 || response.StatusCode >= 500 || response.StatusCode == 0)
                return ProviderMetricAvailability.Unavailable;
            if (response.Error?.Contains("malformed JSON", StringComparison.OrdinalIgnoreCase) == true)
                return ProviderMetricAvailability.InvalidResponse;
            return ProviderMetricAvailability.Unavailable;
        }

        if (!string.IsNullOrWhiteSpace(diagnostic))
        {
            if (diagnostic.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                diagnostic.Contains("403", StringComparison.OrdinalIgnoreCase)) return ProviderMetricAvailability.Unauthorized;
            if (diagnostic.Contains("malformed", StringComparison.OrdinalIgnoreCase) ||
                diagnostic.Contains("invalid", StringComparison.OrdinalIgnoreCase)) return ProviderMetricAvailability.InvalidResponse;
            return ProviderMetricAvailability.Unavailable;
        }
        if (expectJson && responses.Count == 0) return ProviderMetricAvailability.Unknown;
        return ProviderMetricAvailability.InvalidResponse;
    }

    private static bool TryCurrencyUnit(string? code, out ProviderMetricUnit unit)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            unit = ProviderMetricUnit.Unknown;
            return false;
        }

        try
        {
            unit = ProviderMetricUnit.Currency(code);
            return true;
        }
        catch (ArgumentException)
        {
            unit = ProviderMetricUnit.Unknown;
            return false;
        }
    }

    private static bool TryResolve(string name, IReadOnlyDictionary<string, JsonFieldMapping?> fields,
        IReadOnlyDictionary<string, ProbeHttpResponse> responses, IDictionary<string, decimal> resolved,
        ISet<string> visiting, out decimal value)
    {
        value = 0m;
        if (resolved.TryGetValue(name, out value)) return true;
        if (!fields.TryGetValue(name, out var mapping) || mapping is null || !visiting.Add(name)) return false;
        try
        {
            var operation = string.IsNullOrWhiteSpace(mapping.Operation) ? "direct" : mapping.Operation.Trim().ToLowerInvariant();
            var sources = mapping.Sources ?? [];
            if (operation == "direct")
            {
                if (sources.Count != 0 || !TryGetResponse(responses, mapping.RequestId, out var response) || response.Json is not { } json ||
                    !JsonPointerExtractor.TryExtractDecimal(json, mapping, out value)) return false;
            }
            else if (operation == "scale")
            {
                decimal source;
                if (sources.Count == 1)
                {
                    if (!TryResolve(sources[0], fields, responses, resolved, visiting, out source)) return false;
                }
                else if (sources.Count == 0 && TryGetResponse(responses, mapping.RequestId, out var sourceResponse) && sourceResponse.Json is { } sourceJson &&
                         JsonPointerExtractor.TryExtractDecimal(sourceJson, mapping, out source)) { }
                else return false;
                value = checked(source * (mapping.ScaleFactor ?? 1m));
            }
            else if (operation is "add" or "subtract")
            {
                if (sources.Count != 2 || !TryResolve(sources[0], fields, responses, resolved, visiting, out var left) ||
                    !TryResolve(sources[1], fields, responses, resolved, visiting, out var right)) return false;
                value = operation == "add" ? checked(left + right) : checked(left - right);
            }
            else return false;

            resolved[name] = value;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
        finally
        {
            visiting.Remove(name);
        }
    }

    private static bool TryGetResponse(IReadOnlyDictionary<string, ProbeHttpResponse> responses, string? requestId, out ProbeHttpResponse response)
    {
        response = default!;
        if (!string.IsNullOrWhiteSpace(requestId))
            return responses.TryGetValue(requestId, out response!) && response.Success && response.Json.HasValue;
        if (responses.Count != 1) return false;
        response = responses.Values.First();
        return response.Success && response.Json.HasValue;
    }
}

public sealed record ProviderBillingFacts(decimal? Balance = null, decimal? Used = null, decimal? Limit = null, decimal? Remaining = null, string? Currency = null);
