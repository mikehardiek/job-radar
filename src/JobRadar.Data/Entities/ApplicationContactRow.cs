namespace JobRadar.Data.Entities;

/// <summary>A person connected to an application (recruiter, interviewer, referral).</summary>
public class ApplicationContactRow
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    public string Name { get; set; } = "";
    public string? Role { get; set; }
    /// <summary>One of <see cref="ContactRelationships.All"/>.</summary>
    public string Relationship { get; set; } = ContactRelationships.Other;
    public string? Email { get; set; }
    public string? LinkedInUrl { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>When the row was removed (UTC); null while it is present. Removed rows are hidden by the query filters.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
