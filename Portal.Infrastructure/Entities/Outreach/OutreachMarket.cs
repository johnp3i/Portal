namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// A market of the cold email outreach module (migration 243). Campaigns, compliance policies and
/// evaluation groups store its two-letter <see cref="Code"/>. The list is edited in the database:
/// a market that is switched off (<see cref="IsActive"/> = false) can no longer be chosen, but
/// stays valid on the rows that already use it. Schema: [outreach].[Market].
/// </summary>
public class OutreachMarket
{
    public int Id { get; set; }

    /// <summary>Two uppercase letters. The United Kingdom is "UK", not the ISO "GB".</summary>
    public string Code { get; set; } = null!;

    public string Name { get; set; } = null!;
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
