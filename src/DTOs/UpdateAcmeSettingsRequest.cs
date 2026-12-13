namespace Mendako.DTOs
{
    public sealed record UpdateAcmeSettingsRequest(
        bool Enabled,
        string Environment,
        string ChallengeType,
        string? Email,
        string TargetMode,
        IReadOnlyList<string>? ManualIdentifiers);
}
