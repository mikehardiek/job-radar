namespace JobRadar.Data.Entities;

public class ProfileRow
{
    public int Id { get; set; }
    public string Json { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
}
