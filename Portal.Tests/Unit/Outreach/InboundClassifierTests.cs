using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 27.2: classification of inbound messages (R34.10 to R34.16). Only delivery status reports and automatic
/// replies lead to an automatic outcome; anything else is a plain reply and no outcome is ever inferred.
/// </summary>
public class InboundClassifierTests
{
    private static InboundMessageFacts Facts(Action<InboundMessageFactsBuilder>? change = null)
    {
        var builder = new InboundMessageFactsBuilder();
        change?.Invoke(builder);
        return builder.Build();
    }

    [Theory]
    [InlineData("<a@x.example>", new[] { "a@x.example" })]
    [InlineData("<a@x.example> <b@y.example>", new[] { "a@x.example", "b@y.example" })]
    [InlineData("a@x.example", new[] { "a@x.example" })]
    [InlineData("  ", new string[0])]
    [InlineData(null, new string[0])]
    [InlineData("no id here", new string[0])]
    public void ExtractMessageIds_ReturnsTheIdsWithoutBrackets(string? header, string[] expected)
    {
        Assert.Equal(expected, InboundClassifier.ExtractMessageIds(header));
    }

    [Fact]
    public void AnOrdinaryMessage_IsAReply_WithNoOutcome_AndTheThreadIdsAsCandidates()
    {
        var result = InboundClassifier.Classify(Facts(f =>
        {
            f.InReplyTo = "<sent.1@pro.example>";
            f.References = new[] { "first.0@pro.example", "sent.1@pro.example" };
        }));

        Assert.Equal(InboundClassification.Reply, result.Classification);
        Assert.Equal(InboundAutoOutcome.None, result.AutoOutcome);
        Assert.Equal(new[] { "sent.1@pro.example", "first.0@pro.example" }, result.CandidateMessageIds);
    }

    [Theory]
    [InlineData("I want to unsubscribe, please stop")]
    [InlineData("Yes, interested! Call me")]
    [InlineData("What does this cost?")]
    public void TheTextOfAMessageIsNeverUsed_SoNoOptOutOrSentimentIsInferred(string ignoredBodyText)
    {
        // The classifier has no body input at all; the same headers always give the same result.
        var result = InboundClassifier.Classify(Facts(f => f.InReplyTo = "<sent.1@pro.example>"));

        Assert.NotEmpty(ignoredBodyText);
        Assert.Equal(InboundClassification.Reply, result.Classification);
        Assert.Equal(InboundAutoOutcome.None, result.AutoOutcome);
    }

    [Theory]
    [InlineData("auto-replied")]
    [InlineData("auto-generated")]
    [InlineData("Auto-Replied")]
    public void AutoSubmittedOtherThanNo_IsAnAutoReply_AndAnOutOfOfficeOutcome(string value)
    {
        var result = InboundClassifier.Classify(Facts(f => f.AutoSubmitted = value));

        Assert.Equal(InboundClassification.AutoReply, result.Classification);
        Assert.Equal(InboundAutoOutcome.OutOfOffice, result.AutoOutcome);
        Assert.StartsWith("Auto-Submitted", result.Evidence);
    }

    [Theory]
    [InlineData("no")]
    [InlineData("No")]
    [InlineData(null)]
    public void AutoSubmittedNo_IsNotAnAutoReply(string? value)
    {
        var result = InboundClassifier.Classify(Facts(f => f.AutoSubmitted = value));

        Assert.Equal(InboundClassification.Reply, result.Classification);
    }

    [Theory]
    [InlineData("auto_reply")]
    [InlineData("junk")]
    public void APrecedenceOfAutoReply_IsAnAutoReply(string precedence)
    {
        Assert.Equal(InboundClassification.AutoReply, InboundClassifier.Classify(Facts(f => f.Precedence = precedence)).Classification);
    }

    [Fact]
    public void BulkPrecedence_AloneIsNotAnAutoReply()
    {
        Assert.Equal(InboundClassification.Reply, InboundClassifier.Classify(Facts(f => f.Precedence = "bulk")).Classification);
    }

    [Fact]
    public void AnAutoReplyHeader_IsAnAutoReply()
    {
        Assert.Equal(InboundClassification.AutoReply, InboundClassifier.Classify(Facts(f => f.HasAutoReplyHeader = true)).Classification);
    }

    [Theory]
    [InlineData("failed", "5.1.1")]
    [InlineData("Failed", "5.7.1")]
    [InlineData("failed", "5.0.0")]
    public void AFailedReportWithAClass5Status_IsAHardBounce_WithTheStatusAsEvidence_AndMatchedByTheReturnedId(string action, string status)
    {
        var result = InboundClassifier.Classify(Facts(f =>
        {
            f.DeliveryStatus = new InboundDeliveryStatus(action, status, "550 no such user");
            f.ReturnedMessageIds = new[] { "sent.1@pro.example" };
            f.InReplyTo = "<other@x.example>";
        }));

        Assert.Equal(InboundClassification.FailedDsn, result.Classification);
        Assert.Equal(InboundAutoOutcome.HardBounce, result.AutoOutcome);
        Assert.Equal(status, result.Evidence);
        Assert.True(result.IsDeliveryEvidence);
        Assert.Equal(new[] { "sent.1@pro.example" }, result.CandidateMessageIds);
    }

    [Fact]
    public void TheDiagnosticText_NeverReachesTheEvidence()
    {
        var result = InboundClassifier.Classify(Facts(f =>
            f.DeliveryStatus = new InboundDeliveryStatus("failed", "5.1.1", "550 jane.doe@acme.example does not exist")));

        Assert.DoesNotContain("jane", result.Evidence);
    }

    [Theory]
    [InlineData("delayed", "4.4.1", InboundAutoOutcome.TemporaryDeliveryFailure)]
    [InlineData("delayed", null, InboundAutoOutcome.TemporaryDeliveryFailure)]
    [InlineData("failed", "4.2.2", InboundAutoOutcome.TemporaryDeliveryFailure)]
    [InlineData("failed", null, InboundAutoOutcome.TemporaryDeliveryFailure)]
    public void ADelayedReport_OrAClass4Status_IsATemporaryFailure_NeverAHardBounce(string action, string? status, InboundAutoOutcome expected)
    {
        var result = InboundClassifier.Classify(Facts(f => f.DeliveryStatus = new InboundDeliveryStatus(action, status, null)));

        Assert.Equal(InboundClassification.DelayedDsn, result.Classification);
        Assert.Equal(expected, result.AutoOutcome);
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("relayed")]
    [InlineData("expanded")]
    public void ADeliveredReport_IsEvidenceOfDelivery_ButNoOutcome(string action)
    {
        var result = InboundClassifier.Classify(Facts(f => f.DeliveryStatus = new InboundDeliveryStatus(action, "2.0.0", null)));

        Assert.Equal(InboundAutoOutcome.None, result.AutoOutcome);
        Assert.True(result.IsDeliveryEvidence);
    }

    [Fact]
    public void AReportWithoutReturnedIds_FallsBackToTheThreadHeaders()
    {
        var result = InboundClassifier.Classify(Facts(f =>
        {
            f.DeliveryStatus = new InboundDeliveryStatus("failed", "5.1.1", null);
            f.InReplyTo = "<sent.1@pro.example>";
        }));

        Assert.Equal(new[] { "sent.1@pro.example" }, result.CandidateMessageIds);
    }

    [Fact]
    public void AReport_WinsOverTheAutoSubmittedHeaderItCarries()
    {
        var result = InboundClassifier.Classify(Facts(f =>
        {
            f.AutoSubmitted = "auto-replied";
            f.DeliveryStatus = new InboundDeliveryStatus("failed", "5.1.1", null);
        }));

        Assert.Equal(InboundClassification.FailedDsn, result.Classification);
    }

    [Theory]
    [InlineData("5.1.1", 5)]
    [InlineData("4.4.2", 4)]
    [InlineData("2.0.0", 2)]
    [InlineData("3.0.0", null)]
    [InlineData("x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void StatusClass_IsTheFirstDigitOfAKnownClass(string? status, int? expected)
    {
        Assert.Equal(expected, InboundClassifier.StatusClass(status));
    }

    [Fact]
    public void TheEvidence_IsNeverLongerThan200Characters()
    {
        var result = InboundClassifier.Classify(Facts(f => f.AutoSubmitted = new string('x', 500)));

        Assert.True(result.Evidence!.Length <= 200);
    }

    /// <summary>Mutable builder so the tests read as a list of headers.</summary>
    private sealed class InboundMessageFactsBuilder
    {
        public string? InReplyTo { get; set; }
        public string[] References { get; set; } = Array.Empty<string>();
        public string? AutoSubmitted { get; set; }
        public string? Precedence { get; set; }
        public bool HasAutoReplyHeader { get; set; }
        public InboundDeliveryStatus? DeliveryStatus { get; set; }
        public string[] ReturnedMessageIds { get; set; } = Array.Empty<string>();

        public InboundMessageFacts Build() => new()
        {
            InReplyTo = InReplyTo,
            References = References,
            AutoSubmitted = AutoSubmitted,
            Precedence = Precedence,
            HasAutoReplyHeader = HasAutoReplyHeader,
            DeliveryStatus = DeliveryStatus,
            ReturnedMessageIds = ReturnedMessageIds
        };
    }
}
