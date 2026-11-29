using System.Text.Json;
using Arboreal.InferenceRouter.Cli;

namespace Arboreal.InferenceRouter.Tests;

public sealed class ScopedOperatorTests
{
    private const string Ticket = "t00000001-0001";
    private const string Receipt = """
        {"Id":"t00000001-0001","State":"Completed","Engine":"remote",
         "InferenceCost":{"Attempt":"11223344556677889900aabbccddeeff","Route":"remote","Kind":"settled","Currency":"USD",
           "Unit":"microusd","Amount":7,"Estimated":11,"EstimateSource":"configured_provider_rates",
           "RatesAsOf":"2026-01-01T00:00:00Z","ProviderReported":5.25,"ReportedSource":"header"},
         "CommercialLiability":{"Attempt":"11223344-5566-7788-9900-aabbccddeeff","Disposition":"settled",
           "MaximumMicroUsd":22,"SettledMicroUsd":7}}
        """;

    [Fact]
    public void IndependentSourcesSurviveVerifiedSettlement()
    {
        using var document = JsonDocument.Parse(Receipt);
        var result = ScopedOperator.ReadTicket(document.RootElement, Ticket);
        Assert.Equal(11, result.EstimatedMicroUsd);
        Assert.Equal("configured_provider_rates", result.EstimateSource);
        Assert.NotNull(result.RatesAsOf);
        Assert.Equal(5.25m, result.ProviderReportedMicroUsd);
        Assert.Equal("header", result.ReportedSource);
        Assert.Equal(7, result.VerifiedSettlementMicroUsd);
        Assert.Equal(22, result.MaximumMicroUsd);
        Assert.Throws<InvalidDataException>(() => ScopedOperator.ReadTicket(document.RootElement, "t00000002-0001"));
    }

    [Theory]
    [InlineData("\"Route\":\"remote\"", "\"Route\":\"other\"", false, false, true)]
    [InlineData("\"Unit\":\"microusd\"", "\"Unit\":\"USD\"", false, false, true)]
    [InlineData("11223344556677889900aabbccddeeff", "11223344556677889900aabbccddeeee", false, false, true)]
    [InlineData("\"ReportedSource\":\"header\"", "\"ReportedSource\":\"unconfirmed\"", true, false, true)]
    [InlineData("\"Disposition\":\"settled\"", "\"Disposition\":\"unresolved\"", true, true, false)]
    [InlineData("\"SettledMicroUsd\":7", "\"SettledMicroUsd\":23", true, true, false)]
    [InlineData("\"RatesAsOf\"", "\"OtherDate\"", false, true, true)]
    public void UnavailableOrContradictoryEvidenceStaysUnknown(string before, string after, bool estimate, bool reported, bool settled)
    {
        using var document = JsonDocument.Parse(Receipt.Replace(before, after, StringComparison.Ordinal));
        var result = ScopedOperator.ReadTicket(document.RootElement, Ticket);
        Assert.Equal(estimate, result.EstimatedMicroUsd.HasValue);
        Assert.Equal(reported, result.ProviderReportedMicroUsd.HasValue);
        Assert.Equal(settled, result.VerifiedSettlementMicroUsd.HasValue);
    }

    [Theory]
    [InlineData("status", "--server", "https://localhost/")]
    [InlineData("tickets", "t00000001-0001", "--server", "https://localhost/")]
    [InlineData("top", "--ticket", "../secrets")]
    [InlineData("status", "--read-enrollment", "/second")]
    public async Task MixedScopeArgumentsAreRefused(params string[] args)
    {
        Assert.Equal(2, await Cli.Program.Main([.. args, "--read-enrollment", "/fixture"]));
    }
}
