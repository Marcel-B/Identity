namespace Identity.Server.Options;

/// <summary>API that lists and creates clients (section <c>ClientApi</c>, ADR-0022 of the platform).</summary>
public sealed class ClientApiOptions
{
    public const string SectionName = "ClientApi";

    /// <summary>SHA-256 of the API key, 64 hexadecimal digits. Empty means: the API does not exist.</summary>
    public string? KeyHash { get; set; }
}
