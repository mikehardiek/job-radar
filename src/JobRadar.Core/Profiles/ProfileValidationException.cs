namespace JobRadar.Core.Profiles;

public sealed class ProfileValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public ProfileValidationException(IReadOnlyList<string> errors)
        : base("Profile is invalid: " + string.Join("; ", errors))
        => Errors = errors;
}
