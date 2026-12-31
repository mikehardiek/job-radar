namespace JobRadar.Core.Screening;

/// <summary>
/// The prefilter audit's reading of request A's local base range against the profile's salary rules:
/// <c>Below</c> the floor, <c>Above</c> the max bottom, <c>Within</c>, or <c>None</c> when no USD local base range with a
/// verified quote could be read.
/// </summary>
public enum SalaryReading { None, Within, Below, Above }
