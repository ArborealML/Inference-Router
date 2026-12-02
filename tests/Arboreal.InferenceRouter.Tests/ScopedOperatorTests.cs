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
    [InlineData("status", "--read-enrollment=/second")]
    [InlineData("status", "--read-enrollment=")]
    [InlineData("status", "--read-enrollment=relative")]
    public async Task MixedScopeArgumentsAreRefused(params string[] args)
    {
        Assert.Equal(2, await Cli.Program.Main([.. args, "--read-enrollment", "/fixture"]));
    }
    [Fact]
    public async Task EqualsFormSelectsScopedReaderAndRejectsOverride()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Equal(1, await Cli.Program.Main(["status", "--read-enrollment=" + file]));
        Assert.Equal(2, await Cli.Program.Main(["status", "--read-enrollment=" + file, "--server", "https://localhost/"]));
    }

    [Fact]
    public void FinancialStatusDistinguishesWriterLossQuarantineAndMissingEvidence()
    {
        using var status = JsonDocument.Parse("""
            {"CommercialLiability":{"ProvisionalMicroUsd":0,"LimitMicroUsd":25,"UnresolvedMicroUsd":14,
             "WriterCurrent":false,"HeldAttempts":0,"UncertainAccounts":1,"QuarantinedAttempts":2}}
            """);
        var ledger = ScopedOperator.ReadFunding(status.RootElement);
        Assert.Equal(new GroupFunding(25, 0, 14, null, false, 0, 1, 2), ledger);
        var output = ScopedOperator.Display(new(Guid.Empty, "group", ledger, null));
        Assert.Contains("Writer current no  Held attempts 0", output, StringComparison.Ordinal);
        Assert.Contains("Quarantined attempts 2", output, StringComparison.Ordinal);
        Assert.Contains("Settled unknown", output, StringComparison.Ordinal);
        using var empty = JsonDocument.Parse("""{"CommercialLiability":{}}""");
        Assert.Equal(new GroupFunding(null, null, null, null, null, null, null, null), ScopedOperator.ReadFunding(empty.RootElement));
        using var ticket = JsonDocument.Parse(Receipt);
        using var withheld = JsonDocument.Parse("""{"Policy":{},"Engines":[]}""");
        var plainReader = new OperatorReadback(Guid.Empty, "group", ScopedOperator.ReadFunding(withheld.RootElement),
            ScopedOperator.ReadTicket(ticket.RootElement, Ticket));
        Assert.Null(plainReader.CommercialLiability);
        Assert.Contains("Writer current unknown", ScopedOperator.Display(plainReader), StringComparison.Ordinal);
        Assert.Contains("Verified journal settlement 7", ScopedOperator.Display(plainReader), StringComparison.Ordinal);
        var receipt = ScopedOperator.Display(plainReader, receiptFirst: true);
        Assert.StartsWith($"Ticket {Ticket}  Completed", receipt, StringComparison.Ordinal);
        Assert.Contains("Verified journal settlement 7", receipt.Split('\n')[3], StringComparison.Ordinal);
        Assert.Contains("Writer current unknown", receipt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("t00000002-0001", null)]
    [InlineData(null, "selected-model")]
    [InlineData(null, null)] // Esc clears the selected ticket.
    public void SelectingDuringRefreshCannotDisplayOrOpenThePreviousActivity(string? target, string? model)
    {
        var view = new ScopedOperator.MonitorView(Ticket);
        var old = view.Selected;
        var row = new TopRow("1", "Event", Ticket, "old ticket", Ticket: Ticket);
        var prior = view.Current with { Caption = $"AIR | Ticket {Ticket} | Scoped group group",
            Events = new(["Ticket"], [row]), Rows = new(null, [], [row]), TicketDetail = row.Detail };
        view.Publish(old, prior);
        Assert.Equal(Ticket, view.Current.Events.At(0)?.Ticket);
        view.Select(target, model);
        var selected = view.Selected;
        var pending = view.Current;
        Assert.Equal(target is not null || model is not null, pending.Filtered);
        Assert.DoesNotContain(Ticket, pending.Caption, StringComparison.Ordinal);
        Assert.Null(pending.Events.At(0));
        Assert.Empty(pending.Rows.Activity);
        Assert.Null(pending.TicketDetail);
        view.Publish(old, prior);
        Assert.Same(pending, view.Current);
        view.Revoke();
        var revoked = view.Current;
        view.Publish(selected, prior);
        Assert.Same(revoked, view.Current);
        Assert.Null(revoked.TicketDetail);
    }

}
