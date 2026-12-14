namespace AsteriskZoho
{
    internal record AmiSettings
    {
        public string? Host { get; init; } = "127.0.0.1";
        public int Port { get; init; } = 51389;
        public string? Username { get; init; }
        public string? Password { get; init; }
        public string? EventMask { get; init; } = "on";
        public bool UseMD5Authentication { get; init; } = true;
        public string DefaultContext { get; init; } = "from-internal";
        public string DefaultPriority { get; init; } = "1";
    }

    public class ZohoSettings
    {
        public string ClientId { get; init; } = "";
        public string ClientSecret { get; init; } = "";
        public string RedirectUri { get; init; } = "";
        public string ReturnUrl { get; init; } = "";
        public string AuthUrl { get; init; } = "https://accounts.zoho.com/oauth/v2/auth";
        public string TokenUrl { get; init; } = "https://accounts.zoho.com/oauth/v2/token";
        public string ApiUrl { get; init; } = "https://www.zohoapis.com/phonebridge/v3/";
        public string Scope { get; init; } = "PhoneBridge.call.log,PhoneBridge.zohoone.search";
        public string TokenFilePath { get; init; } = "/opt/zoho/zoho_tokens.json";

        public ZohoSecurity Security { get; init; } = new();

        // optional buffer/retry config
        public int TokenRefreshBufferSeconds { get; init; } = 300;
        public int RefreshRetries { get; init; } = 3;
        public int RetryDelayMs { get; init; } = 1000;
    }

    public class ZohoSecurity
    {
        /// <summary>
        /// Absolute path for the click-to-dial master key. Keep under the app install
        /// dir (/opt/zoho) so deploys are a single-tree copy and regeneration writes next to the binary.
        /// </summary>
        public string UsersMasterKeyPath { get; init; } = "/opt/zoho/usersMasterKey.json";
    }

    public record CallRecord(
        string PbxCallId,
        string InternalNumber,
        string ExternalNumber,
        string Direction,
        DateTime CallStart,
        int DurationSec,
        int IsRecorded,
        string DownloadStatus,
        string Status
    );


public class CallStartTime
{
    public bool IsIncoming { get; set; }
    public string Caller { get; set; } = string.Empty;
    public string Connected { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public string StartTimeStr { get; set; } = string.Empty;
	public string?  InitialBridgeId { get; set; }
}
    public record VoicemailRecord(
        string Id,
        string PbxCallId,
        byte[] AudioData,
        DateTime CreatedAt
    );

    public record ZohoNotification(
        Dictionary<string, string> Fields,
        string RelativePath
    );

    public record TokenResponse
    {
        public string? AccessToken { get; init; }
        public string? RefreshToken { get; init; }
        public long ExpiresIn { get; init; }
        public DateTime IssuedAt { get; init; }
        public string? AccountCode { get; init; }

        /// <summary>OAuth redirect <c>location</c> (us, eu, in, au, …).</summary>
        public string? Location { get; init; }

        /// <summary>Accounts host from serverinfo / <c>accounts-server</c> (e.g. https://accounts.zoho.eu).</summary>
        public string? AccountsUrl { get; init; }

        /// <summary>Token response <c>api_domain</c> (e.g. https://www.zohoapis.eu). PhoneBridge/CRM base.</summary>
        public string? ApiDomain { get; init; }
    }

    public enum CallErrorCode
    {
        Busy,
        Invalid,
        Blocked,
        NotAvailable,
        NoAnswer,
        Rejected,
        Generic,
    }
}
