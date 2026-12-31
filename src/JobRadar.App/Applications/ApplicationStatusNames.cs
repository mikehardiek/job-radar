using JobRadar.Data.Entities;

namespace JobRadar.App.Applications;

/// <summary>The status names the tracker format and the automatic status notes use.</summary>
public static class ApplicationStatusNames
{
    public static string Of(ApplicationStatus s) => s switch
    {
        ApplicationStatus.NoResponse => "no_response",
        ApplicationStatus.JobFilled => "job_filled",
        ApplicationStatus.NotSubmitted => "not_submitted",
        _ => s.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Reads a status name from text a person or a model typed: case does not matter, and space, dash and underscore are the same
    /// ("No Response", "no-response", "no_response"). False for anything else, including null and blank text.
    /// </summary>
    public static bool TryParse(string? text, out ApplicationStatus status)
    {
        status = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var key = text.Trim().Replace(' ', '_').Replace('-', '_');
        foreach (var s in Enum.GetValues<ApplicationStatus>())
        {
            if (!string.Equals(Of(s), key, StringComparison.OrdinalIgnoreCase)) continue;
            status = s;
            return true;
        }
        return false;
    }

    /// <summary>The note written when a status changes: "Status: old to new".</summary>
    public static string Note(ApplicationStatus from, ApplicationStatus to) => $"Status: {Of(from)} to {Of(to)}";
}
