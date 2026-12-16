using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 14.2a: the next send-window opening and the "why it has not been sent yet" lines. The
/// check result is built directly, so these tests cover only the formatter's order and wording.
/// </summary>
public class OutreachWaitingReasonsTests
{
    private const byte MondayToFriday = 0b0011111;
    private const string London = "Europe/London";

    // 15 Dec 2026 is a Tuesday; London is on GMT (UTC+0) in December.
    private static readonly DateTime TuesdayEvening = new(2026, 12, 15, 19, 26, 0, DateTimeKind.Utc);

    [Fact]
    public void NextWindow_AfterTheEnd_IsTomorrowAtTheStart()
    {
        var next = OutreachSchedule.NextWindowOpeningUtc(TuesdayEvening, MondayToFriday, new TimeOnly(9, 0), new TimeOnly(16, 0), London);
        Assert.Equal(new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextWindow_FridayEvening_SkipsTheWeekend()
    {
        var fridayEvening = new DateTime(2026, 12, 18, 17, 0, 0, DateTimeKind.Utc);
        var next = OutreachSchedule.NextWindowOpeningUtc(fridayEvening, MondayToFriday, new TimeOnly(9, 0), new TimeOnly(16, 0), London);
        Assert.Equal(new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextWindow_EarlyMorning_IsTodayAtTheStart()
    {
        var earlyMorning = new DateTime(2026, 12, 16, 5, 54, 0, DateTimeKind.Utc);
        var next = OutreachSchedule.NextWindowOpeningUtc(earlyMorning, MondayToFriday, new TimeOnly(9, 0), new TimeOnly(16, 0), London);
        Assert.Equal(new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextWindow_InsideTheWindow_IsNow()
    {
        var inside = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(inside, OutreachSchedule.NextWindowOpeningUtc(inside, MondayToFriday, new TimeOnly(9, 0), new TimeOnly(16, 0), London));
    }

    [Fact]
    public void NextWindow_InSummer_UsesLondonSummerTime()
    {
        // 1 Jul 2026 is a Wednesday; London is UTC+1, so 09:00 local is 08:00 UTC.
        var summerEvening = new DateTime(2026, 7, 1, 18, 0, 0, DateTimeKind.Utc);
        var next = OutreachSchedule.NextWindowOpeningUtc(summerEvening, MondayToFriday, new TimeOnly(9, 0), new TimeOnly(16, 0), London);
        Assert.Equal(new DateTime(2026, 7, 2, 8, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void NextWindow_NoSendDay_IsNull()
    {
        Assert.Null(OutreachSchedule.NextWindowOpeningUtc(TuesdayEvening, 0, new TimeOnly(9, 0), new TimeOnly(16, 0), London));
    }

    [Fact]
    public void OutsideTheWindow_NamesTheNextOpening_InLocalAndUtc()
    {
        var status = OutreachWaitingReasons.Describe(Input());

        Assert.False(status.IsReady);
        var line = Assert.Single(status.Lines);
        Assert.Contains("outside the send window", line);
        Assert.Contains("Wed 16 Dec, 09:00 Europe/London (09:00 UTC)", line);
    }

    [Fact]
    public void NothingBlocking_IsReady()
    {
        var status = OutreachWaitingReasons.Describe(Input(now: new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc)));

        Assert.True(status.IsReady);
        Assert.StartsWith("Ready:", Assert.Single(status.Lines));
    }

    [Fact]
    public void DispatcherOff_ComesFirst_AndEveryBlockerIsListed()
    {
        var check = new DispatchCheckResult(new[]
        {
            new DispatchCheckFailure(DispatchCheckNames.GoLiveComplete, false),
            new DispatchCheckFailure(DispatchCheckNames.AssistantEnabled, false)
        }, Array.Empty<string>(), false);

        var status = OutreachWaitingReasons.Describe(Input(dispatcherOn: false, check: check));

        Assert.Equal(4, status.Lines.Count);
        Assert.Contains("dispatcher is switched off", status.Lines[0]);
        Assert.Contains("outside the send window", status.Lines[1]);
        Assert.Contains("Cold Outreach assistant", status.Lines[2]);
        Assert.Contains("go-live checklist", status.Lines[3]);
    }

    [Fact]
    public void PermanentBlocker_SaysTheEmailWillBeCancelled()
    {
        var check = new DispatchCheckResult(new[] { new DispatchCheckFailure(DispatchCheckNames.NotSuppressed, true) }, Array.Empty<string>(), false);

        var status = OutreachWaitingReasons.Describe(Input(now: new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc), check: check));

        Assert.StartsWith("Blocked:", status.Lines[0]);
        Assert.Contains("cancelled", status.Lines[^1]);
    }

    [Fact]
    public void ChangedTextOnly_SaysItGoesBackToDraft()
    {
        var check = new DispatchCheckResult(new[] { new DispatchCheckFailure(DispatchCheckNames.ContentUnchanged, true) }, Array.Empty<string>(), true);

        var status = OutreachWaitingReasons.Describe(Input(now: new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc), check: check));

        Assert.Contains("back to Draft", status.Lines[^1]);
    }

    [Fact]
    public void PendingSender_IsNamedWithItsStatus()
    {
        var check = new DispatchCheckResult(new[] { new DispatchCheckFailure(DispatchCheckNames.SenderActive, false) }, Array.Empty<string>(), false);
        var input = Input(now: new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc), check: check);
        input.Sender!.Status = SenderAccountStatus.PendingApproval;

        var status = OutreachWaitingReasons.Describe(input);

        Assert.Contains("johnny@chaplin.example is Pending approval", Assert.Single(status.Lines));
    }

    [Fact]
    public void HeldQueuedMessage_ShowsUntilWhenAndTheRecordedReason()
    {
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        var input = Input(now: now);
        input.Message.Status = OutreachMessageStatus.Queued;
        input.Message.NextAttemptAtUtc = now.AddMinutes(5);
        input.Message.StatusReason = "Waiting: Daily limit reached";

        var line = Assert.Single(OutreachWaitingReasons.Describe(input).Lines);

        Assert.Contains("held until Wed 16 Dec, 10:05 Europe/London", line);
        Assert.Contains("Daily limit reached", line);
    }

    private static OutreachWaitingInput Input(DateTime? now = null, bool dispatcherOn = true, DispatchCheckResult? check = null) => new()
    {
        Message = new OutreachMessage
        {
            Id = 7,
            BusinessId = 1,
            ProspectCampaignId = 4,
            ProspectId = 31,
            MessageSequence = 1,
            SenderAccountId = 1,
            RecipientAddress = "info@prospect.example",
            Subject = "Subject",
            Body = "Body",
            OptOutToken = "token",
            Status = OutreachMessageStatus.Approved
        },
        Sender = new SenderAccount
        {
            Id = 1,
            BusinessId = 1,
            Host = "mail.example",
            Port = 587,
            Username = "johnny@chaplin.example",
            FromAddress = "johnny@chaplin.example",
            DisplayName = "Johnny",
            DailyCap = 5,
            SendDaysMask = MondayToFriday,
            SendWindowStartLocal = new TimeOnly(9, 0),
            SendWindowEndLocal = new TimeOnly(16, 0),
            TimeZoneId = London,
            Status = SenderAccountStatus.Active,
            ApprovedByUserId = "admin-1"
        },
        IsDispatcherEnabled = dispatcherOn,
        Check = check ?? new DispatchCheckResult(Array.Empty<DispatchCheckFailure>(), Array.Empty<string>(), false),
        MarketCode = "UK",
        NowUtc = now ?? TuesdayEvening
    };
}
