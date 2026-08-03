namespace WDAS.Application.Options;

public class PushOptions
{
    public const string SectionName = "Push";

    public bool Enabled { get; set; }

    /// <summary>Expo Push https API (used for Expo / React Native tokens).</summary>
    public string ExpoApiUrl { get; set; } = "https://exp.host/--/api/v2/push/send";

    /// <summary>
    /// Firebase Cloud Messaging (https v1 via Admin SDK).
    /// Provide either <see cref="FcmCredentialsPath"/> or <see cref="FcmCredentialsJson"/>.
    /// </summary>
    public string? FcmProjectId { get; set; }

    /// <summary>Absolute or content-root-relative path to the Firebase service-account JSON file.</summary>
    public string? FcmCredentialsPath { get; set; }

    /// <summary>Inline Firebase service-account JSON (prefer path in production).</summary>
    public string? FcmCredentialsJson { get; set; }
}
