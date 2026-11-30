using FsCheck;
using FsCheck.Xunit;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.PropertyBased.Outreach;

/// <summary>
/// Task 7.3: SMTP outcome classification and response redaction.
/// Validates: Requirements 16.3, 16.7, 16.10, 33.6.
/// </summary>
public class SmtpOutcomePropertyTests
{
    private static SendStep Step(int seed) => (SendStep)(1 + Math.Abs(seed % 6));

    private static int? Reply(int seed) => (Math.Abs(seed) % 4) switch
    {
        0 => null,
        1 => 421,
        2 => 550,
        _ => 250
    };

    [Property(MaxTest = 500)]
    public bool FailureAtOrAfterData_IsNeverRetried_AndWithoutReplyIsAmbiguous(int stepSeed, int replySeed, bool auth)
    {
        var step = Step(stepSeed) < SendStep.Data ? SendStep.Data : Step(stepSeed);
        var reply = Reply(replySeed);
        var outcome = SmtpOutcomeClassifier.Classify(new SmtpAttemptResult(step, false, reply, "lost", auth));

        var definite = reply is >= 400 and <= 599;
        var expectedKind = definite ? SmtpOutcomeKind.Rejected : SmtpOutcomeKind.Ambiguous;
        return !outcome.IsRetryPermitted && outcome.Kind == expectedKind;
    }

    [Property(MaxTest = 500)]
    public bool FailureBeforeData_IsDemonstrablyUnaccepted(int stepSeed, int replySeed)
    {
        var step = (SendStep)(1 + Math.Abs(stepSeed % 4)); // Connect .. Recipient
        var reply = Reply(replySeed);
        var outcome = SmtpOutcomeClassifier.Classify(new SmtpAttemptResult(step, false, reply, "refused"));

        return outcome.IsRetryPermitted
               && outcome.Kind is SmtpOutcomeKind.Unaccepted or SmtpOutcomeKind.Rejected
               && outcome.Kind != SmtpOutcomeKind.Ambiguous;
    }

    [Property(MaxTest = 200)]
    public bool Success_IsAccepted(int stepSeed) =>
        SmtpOutcomeClassifier.Classify(new SmtpAttemptResult(Step(stepSeed), true, 250, "250 OK queued")).Kind == SmtpOutcomeKind.Accepted;

    [Fact]
    public void ConnectFailureWithoutReply_IsUnaccepted()
    {
        var outcome = SmtpOutcomeClassifier.Classify(new SmtpAttemptResult(SendStep.Connect, false, null, "Connection refused"));

        Assert.Equal(SmtpOutcomeKind.Unaccepted, outcome.Kind);
        Assert.True(outcome.IsRetryPermitted);
    }

    [Fact]
    public void AuthenticationFailureWithoutReply_IsTreatedAs535()
    {
        var outcome = SmtpOutcomeClassifier.Classify(
            new SmtpAttemptResult(SendStep.Authenticate, false, null, "Authentication failed", IsAuthenticationFailure: true));

        Assert.Equal(SmtpOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(535, outcome.SmtpReplyCode);
    }

    [Fact]
    public void TimeoutDuringData_IsAmbiguous()
    {
        var outcome = SmtpOutcomeClassifier.Classify(new SmtpAttemptResult(SendStep.Data, false, null, "The operation has timed out."));

        Assert.Equal(SmtpOutcomeKind.Ambiguous, outcome.Kind);
        Assert.False(outcome.IsRetryPermitted);
    }

    [Theory]
    [InlineData("535 Authentication failed for password=Sup3rSecret!", "Sup3rSecret!")]
    [InlineData("AUTH PLAIN dXNlckBleGFtcGxlLmNvbQB1c2VyQGV4YW1wbGUuY29tAHNlY3JldA== rejected", "dXNlckBleGFtcGxlLmNvbQB1c2VyQGV4YW1wbGUuY29tAHNlY3JldA")]
    [InlineData("token: abc123def456 invalid", "abc123def456")]
    public void Redact_RemovesSecrets(string text, string secret)
    {
        var redacted = SmtpOutcomeClassifier.Redact(text)!;

        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("[redacted]", redacted);
    }

    [Property(MaxTest = 200)]
    public bool Redact_NeverExceeds500Characters_AndHasNoLineBreaks(string? text)
    {
        var redacted = SmtpOutcomeClassifier.Redact(text);
        return redacted == null || (redacted.Length <= SmtpOutcomeClassifier.MaxResponseLength && !redacted.Contains('\n') && !redacted.Contains('\r'));
    }

    [Fact]
    public void Redact_KeepsOrdinaryServerText()
    {
        Assert.Equal("550 5.1.1 User unknown", SmtpOutcomeClassifier.Redact("550 5.1.1 User unknown\r\n"));
    }
}

/// <summary>
/// Task 7.3: the allowed Outreach_Message status transitions.
/// Validates: Requirements 12.11, 16.9, 33.13.
/// </summary>
public class MessageStateGuardPropertyTests
{
    private static readonly OutreachMessageStatus[] Terminal =
    {
        OutreachMessageStatus.Accepted, OutreachMessageStatus.Failed, OutreachMessageStatus.Unknown, OutreachMessageStatus.Cancelled
    };

    private static readonly OutreachMessageStatus[] Live =
    {
        OutreachMessageStatus.Draft, OutreachMessageStatus.Approved, OutreachMessageStatus.Queued, OutreachMessageStatus.Sending
    };

    private static readonly OutreachMessageStatus[] All = Enum.GetValues<OutreachMessageStatus>();

    private static readonly MessageTransitionKind[] Kinds = Enum.GetValues<MessageTransitionKind>();

    [Property(MaxTest = 500)]
    public bool FromTerminal_ToLive_OnlyThroughNamedOperatorActions(NonNegativeInt from, NonNegativeInt to, NonNegativeInt kind)
    {
        var source = Terminal[from.Get % Terminal.Length];
        var target = Live[to.Get % Live.Length];
        var transition = Kinds[kind.Get % Kinds.Length];

        var allowed = MessageStateGuard.IsAllowed(source, target, transition);
        var isNamedAction =
            (transition == MessageTransitionKind.Resend && source == OutreachMessageStatus.Failed && target == OutreachMessageStatus.Draft)
            || (transition == MessageTransitionKind.Retry && source == OutreachMessageStatus.Failed && target == OutreachMessageStatus.Queued);

        return allowed == isNamedAction;
    }

    [Property(MaxTest = 500)]
    public bool OnlyQueued_LeadsIntoSending(NonNegativeInt from, NonNegativeInt kind)
    {
        var source = All[from.Get % All.Length];
        var transition = Kinds[kind.Get % Kinds.Length];
        var allowed = MessageStateGuard.IsAllowed(source, OutreachMessageStatus.Sending, transition);

        return allowed == (source == OutreachMessageStatus.Queued && transition == MessageTransitionKind.Normal);
    }

    [Fact]
    public void NormalFlow_FollowsTheStateDiagram()
    {
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Draft, OutreachMessageStatus.Approved));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Approved, OutreachMessageStatus.Queued));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Queued, OutreachMessageStatus.Sending));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Sending, OutreachMessageStatus.Accepted));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Sending, OutreachMessageStatus.Unknown));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Sending, OutreachMessageStatus.Queued));
        Assert.False(MessageStateGuard.IsAllowed(OutreachMessageStatus.Draft, OutreachMessageStatus.Queued));
        Assert.False(MessageStateGuard.IsAllowed(OutreachMessageStatus.Sending, OutreachMessageStatus.Cancelled));
    }

    [Fact]
    public void UnknownReconciliation_GoesOnlyToAcceptedOrFailed()
    {
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Unknown, OutreachMessageStatus.Accepted, MessageTransitionKind.Reconcile));
        Assert.True(MessageStateGuard.IsAllowed(OutreachMessageStatus.Unknown, OutreachMessageStatus.Failed, MessageTransitionKind.Reconcile));
        Assert.False(MessageStateGuard.IsAllowed(OutreachMessageStatus.Unknown, OutreachMessageStatus.Queued, MessageTransitionKind.Reconcile));
        Assert.False(MessageStateGuard.IsAllowed(OutreachMessageStatus.Failed, OutreachMessageStatus.Accepted, MessageTransitionKind.Reconcile));
    }

    [Fact]
    public void EnsureAllowed_ThrowsForATerminalSource()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MessageStateGuard.EnsureAllowed(new[] { OutreachMessageStatus.Accepted }, OutreachMessageStatus.Cancelled));
    }
}
