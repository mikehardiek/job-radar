namespace JobRadar.App.Applications;

/// <summary>A tracker rule refused the change (a wrong status move, a row linked to a job, and so on). The message is safe to show.</summary>
public sealed class TrackerRuleException(string message) : InvalidOperationException(message);
