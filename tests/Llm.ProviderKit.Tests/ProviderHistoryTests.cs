using System.Net;
using System.Text.Json;
using Llm.ProviderKit.Catalog;
using Llm.ProviderKit.Inspection;
using Xunit;

namespace Llm.ProviderKit.Tests;

public sealed class ProviderHistoryTests
{
    private const string BaseUrl = "https://relay.example/v1";
    private const long Start = 1796256000;
    private static readonly ProviderUsagePeriod Period = new(DateTimeOffset.FromUnixTimeSeconds(Start).ToOffset(TimeSpan.FromHours(3)),
        DateTimeOffset.FromUnixTimeSeconds(Start + 60));
    private static readonly InMemoryProviderCredentialSource Account = new([("relay", "endpoint", "synthetic-user-token")]);

    [Fact]
    public async Task HistoryUsesAccountAuthorizationAndPreservesRefundsDatesAndGroups()
    {
        using var handler = new HistoryHandler((page, request) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/log/self", request.RequestUri!.AbsolutePath);
            Assert.Contains($"start_timestamp={Start}&end_timestamp={Start + 59}", request.RequestUri.Query, StringComparison.Ordinal);
            Assert.Equal("42", Assert.Single(request.Headers.GetValues("New-Api-User")));
            Assert.Equal("synthetic-user-token", request.Headers.Authorization?.Parameter);
            return page == 1
                ? (HttpStatusCode.OK, Page(1, 52, FullPage(Row("request-a", Start + 59, quota: 95))))
                : (HttpStatusCode.OK, Page(2, 52,
                    [Row("request-a", Start + 2, type: 6, quota: 15), Row("request-b", Start, key: 12, model: "model-b", quota: 25)]));
        });
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);

        var result = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, Account);

        Assert.Equal(ProviderMetricAvailability.Live, result.Availability);
        Assert.Equal(ProviderUsageHistoryIssue.None, result.Issue);
        Assert.Equal(ProviderMetricScope.Account, result.Scope);
        Assert.Equal(2, result.PagesRead);
        Assert.Equal(Period.Start, result.Records[0].OccurredAt);
        Assert.Equal(3, result.Records.Count);
        var usage = ProviderUsageAggregation.Sum(result.Records.Concat(result.Records));
        Assert.Equal(2, usage.UsageRecords);
        Assert.Equal(1, usage.RefundRecords);
        Assert.Equal(16m, usage.InputTokens);
        Assert.Equal(6m, usage.OutputTokens);
        Assert.Equal(new ProviderUsageAmount(ProviderMetricUnit.Provider("quota-units"), 105m), Assert.Single(usage.Amounts));
        var byKeyAndModel = result.Records.GroupBy(record => (record.ProviderKeyId, record.ModelId))
            .ToDictionary(group => group.Key, group => Assert.Single(ProviderUsageAggregation.Sum(group).Amounts).NetAmount);
        Assert.Equal(80m, byKeyAndModel[(11, "model-a")]);
        Assert.Equal(25m, byKeyAndModel[(12, "model-b")]);
        Assert.DoesNotContain("request-a", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("fixtureprivatecontent", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("throttle", ProviderUsageHistoryIssue.Throttled)]
    [InlineData("repeated-page", ProviderUsageHistoryIssue.UnstablePagination)]
    [InlineData("duplicate", ProviderUsageHistoryIssue.UnstablePagination)]
    [InlineData("boundary", ProviderUsageHistoryIssue.InvalidResponse)]
    [InlineData("missing-id", ProviderUsageHistoryIssue.MissingRecordIdentity)]
    [InlineData("short", ProviderUsageHistoryIssue.UnstablePagination)]
    public async Task HistoryKeepsOnlyVerifiedRecordsWhenCoverageIsPartial(string mode, ProviderUsageHistoryIssue issue)
    {
        using var handler = new HistoryHandler((page, _) => page == 1
            ? (HttpStatusCode.OK, Page(1, 51, FullPage(Row("first", Start, quota: 20))))
            : mode switch
            {
                "throttle" => (HttpStatusCode.TooManyRequests, "{}"),
                "repeated-page" => (HttpStatusCode.OK, Page(1, 51, [Row("second", Start)])),
                "duplicate" => (HttpStatusCode.OK, Page(2, 51, [Row("first", Start, quota: 20)])),
                "boundary" => (HttpStatusCode.OK, Page(2, 51, [Row("outside", Start + 60)])),
                "missing-id" => (HttpStatusCode.OK, Page(2, 51, [Row(null, Start)])),
                _ => (HttpStatusCode.OK, Page(2, 51, [])),
            });
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);

        var result = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, Account);

        Assert.Equal(ProviderMetricAvailability.Partial, result.Availability);
        Assert.Equal(issue, result.Issue);
        Assert.Equal(20m, Assert.Single(result.Records).Amount);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task MissingAuthorizationAndWrongOriginDoNotSendRequests()
    {
        using var handler = new HistoryHandler((_, _) => (HttpStatusCode.OK, Page(1, 0, [])));
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);
        var unconfigured = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, null);
        var wrongHost = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", "https://elsewhere.example/v1", 42, Period, Account);
        var missing = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "other", BaseUrl, 42, Period, Account);
        Assert.Equal(ProviderMetricAvailability.Unsupported, unconfigured.Availability);
        Assert.Equal(ProviderMetricAvailability.Unsupported, wrongHost.Availability);
        Assert.Equal(ProviderMetricAvailability.Unauthorized, missing.Availability);
        Assert.Equal(0, handler.Calls);

        var empty = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, Account);
        Assert.Equal(ProviderMetricAvailability.Live, empty.Availability);
        Assert.Empty(empty.Records);
        Assert.Equal(1, empty.PagesRead);
    }

    [Fact]
    public async Task HistoryIsBoundedAndCancellationStopsTheSequence()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new HistoryHandler((page, _) =>
        {
            if (page == 2 && !cancellation.IsCancellationRequested) cancellation.Cancel();
            return (HttpStatusCode.OK, Page(page, 600, FullPage(Row($"req-{page}", Start))));
        });
        using var client = new HttpClient(handler);
        using var inspector = CreateInspector(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, Account, cancellation.Token));
        Assert.Equal(2, handler.Calls);

        var bounded = await inspector.ReadNewApiAccountHistoryAsync(Descriptor(), "endpoint", BaseUrl, 42, Period, Account);
        Assert.Equal(8, bounded.PagesRead);
        Assert.Equal(ProviderUsageHistoryIssue.PageLimit, bounded.Issue);
        Assert.Equal(ProviderMetricAvailability.Partial, bounded.Availability);
        Assert.Equal(8, bounded.Records.Count);
    }

    [Fact]
    public void AggregationPreservesMixedCurrenciesAndUnknownTokens()
    {
        var first = new ProviderUsageRecord("a", Period.Start, null, null, 2.123m, ProviderMetricUnit.Currency("USD"), 2, null, false);
        var second = first with { Id = "b", Amount = 9.125m, AmountUnit = ProviderMetricUnit.Currency("CNY"), InputTokens = 5 };
        var total = ProviderUsageAggregation.Sum([first, second]);
        Assert.Equal(7m, total.InputTokens);
        Assert.Null(total.OutputTokens);
        Assert.Equal([9.125m, 2.123m], total.Amounts.Select(amount => amount.NetAmount));
    }

    private static ProviderInspectionService CreateInspector(HttpClient client) => new(new ProviderProbePlanner(),
        new SafeProviderHttpTransport(client), new ProviderProbeResponseMapper(),
        new InMemoryProviderCredentialSource([("relay", "endpoint", "synthetic-inference-only")]));

    private static ProviderDescriptor Descriptor() => new() { Id = "relay", TrustedHosts = ["relay.example"] };

    private static object Row(string? request, long at, int type = 2, int quota = 1, int key = 11, string model = "model-a") =>
        new
        {
            request_id = request,
            created_at = at,
            type,
            quota,
            user_id = 42,
            token_id = key,
            model_name = model,
            prompt_tokens = 8,
            completion_tokens = 3,
            content = "fixtureprivatecontent",
        };

    private static object[] FullPage(object record) => [record, .. Enumerable.Repeat(Row(null, Start, type: 3), 49)];

    private static string Page(int page, int total, object[] items) =>
        JsonSerializer.Serialize(new { success = true, data = new { page, page_size = 50, total, items } });

    private sealed class HistoryHandler(Func<int, HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var pagination = request.RequestUri!.Query.Split('&')[0][3..];
            var page = int.Parse(pagination, System.Globalization.CultureInfo.InvariantCulture);
            var (status, body) = respond(page, request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
