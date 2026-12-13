namespace Mendako.DTOs
{
    public sealed record ScriptSignatureParameterDto(
        string Label,
        string? Documentation);

    public sealed record ScriptSignatureInformationDto(
        string Label,
        string? Documentation,
        IReadOnlyList<ScriptSignatureParameterDto> Parameters);

    public sealed record ScriptSignatureHelpDto(
        IReadOnlyList<ScriptSignatureInformationDto> Signatures,
        int ActiveSignature,
        int ActiveParameter);
}
