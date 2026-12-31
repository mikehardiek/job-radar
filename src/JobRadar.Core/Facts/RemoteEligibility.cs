namespace JobRadar.Core.Facts;

public static class RemoteEligibility
{
    /// <summary>
    /// Whether a remote role is closed to the home state. The description scope decides alone when present;
    /// otherwise the location scope. No home state, or no scope, never excludes.
    /// </summary>
    public static (bool Excluded, string? Reason) Check(RemoteScope? fromDescription, RemoteScope? fromLocations, string? homeState)
    {
        if (homeState is null) return (false, null);
        var scope = fromDescription ?? fromLocations;
        if (scope is null) return (false, null);
        if (scope.ExcludedStates.Contains(homeState, StringComparer.Ordinal))
            return (true, $"remote excludes {homeState}");
        if (!scope.AnyUs && scope.AllowedStates.Count > 0 && !scope.AllowedStates.Contains(homeState, StringComparer.Ordinal))
        {
            var list = string.Join(", ", scope.AllowedStates.Order(StringComparer.Ordinal));
            return (true, $"remote limited to {list}; home state {homeState}");
        }
        return (false, null);
    }
}
