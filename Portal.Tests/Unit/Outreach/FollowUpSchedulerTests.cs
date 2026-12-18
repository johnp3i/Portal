using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 22.2: the follow-up dates (R14.16, R22.9, R22.12). The due date is the delay in business
/// days after the local day of acceptance, weekends skipped; it is due from the start of that local
/// day; a review approval expires at 23:59:59 of the sender's local day. Pure functions.
/// </summary>
public class FollowUpSchedulerTests
{
    private const string London = "Europe/London";

    [Fact]
    public void DueDate_SkipsWeekends()
    {
        // Friday 4 Dec 2026, 10:15 London (UTC in winter): seven business days later is Tuesday 15 Dec.
        var accepted = new DateTime(2026, 12, 4, 10, 15, 0, DateTimeKind.Utc);

        Assert.Equal(new DateOnly(2026, 12, 15), FollowUpScheduler.ComputeDueDate(accepted, London, 7));
        Assert.Equal(new DateOnly(2026, 12, 7), FollowUpScheduler.ComputeDueDate(accepted, London, 1));
    }

    [Fact]
    public void DueDate_AcceptedAtTheWeekend_CountsFromMonday()
    {
        var saturday = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateOnly(2026, 12, 7), FollowUpScheduler.ComputeDueDate(saturday, London, 1));
    }

    [Fact]
    public void DueDate_UsesTheSendersLocalDay()
    {
        // 23:30 UTC on Tuesday 30 June is already Wednesday 1 July in London (summer time).
        var lateEvening = new DateTime(2026, 6, 30, 23, 30, 0, DateTimeKind.Utc);

        Assert.Equal(new DateOnly(2026, 7, 2), FollowUpScheduler.ComputeDueDate(lateEvening, London, 1));
        Assert.Equal(new DateOnly(2026, 7, 1), FollowUpScheduler.ComputeDueDate(lateEvening, "UTC", 1));
    }

    [Fact]
    public void IsDue_FromTheStartOfTheLocalDueDate()
    {
        var due = new DateOnly(2026, 12, 15);

        Assert.False(FollowUpScheduler.IsDue(due, new DateTime(2026, 12, 14, 23, 59, 0, DateTimeKind.Utc), London));
        Assert.True(FollowUpScheduler.IsDue(due, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc), London));
        Assert.True(FollowUpScheduler.IsDue(due, new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc), London));
    }

    [Fact]
    public void ApprovalExpiry_IsTheEndOfTheSendersLocalDay()
    {
        // Winter: London is UTC. Summer: London is UTC+1, so 23:59:59 local is 22:59:59 UTC.
        Assert.Equal(new DateTime(2026, 12, 15, 23, 59, 59, DateTimeKind.Utc),
            FollowUpScheduler.ApprovalExpiresAtUtc(new DateTime(2026, 12, 15, 9, 30, 0, DateTimeKind.Utc), London));
        Assert.Equal(new DateTime(2026, 7, 1, 22, 59, 59, DateTimeKind.Utc),
            FollowUpScheduler.ApprovalExpiresAtUtc(new DateTime(2026, 7, 1, 8, 0, 0, DateTimeKind.Utc), London));
    }

    [Fact]
    public void UnknownTimeZone_FallsBackToUtc()
    {
        Assert.Equal(new DateTime(2026, 12, 15, 23, 59, 59, DateTimeKind.Utc),
            FollowUpScheduler.ApprovalExpiresAtUtc(new DateTime(2026, 12, 15, 9, 30, 0, DateTimeKind.Utc), "Not/AZone"));
    }
}
