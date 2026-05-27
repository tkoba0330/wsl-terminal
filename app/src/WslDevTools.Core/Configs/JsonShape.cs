using System.Text.Json.Serialization;

namespace WslDevTools.Core.Configs;

/// <summary>
/// PowerShell ConvertTo-Json から流れてくる中間 JSON を受けるための DTO。
/// PascalCase で受け取れるよう PsRunner の deserialize は CaseInsensitive にしてある。
/// 各プロパティは PowerShell で値が無いと null になり得るので nullable を許容する。
/// </summary>
internal static class JsonShape
{
    internal sealed class DistroDto
    {
        public string? Name { get; set; }
        public string? TargetSystem { get; set; }
        public string? Purpose { get; set; }
        public string? Repository { get; set; }
    }

    internal sealed class TokenContractDto
    {
        public string? Distro { get; set; }
        public string? Description { get; set; }
        public List<string>? Repos { get; set; }

        // ConvertTo-Json は hashtable を { "Key": "value" } で吐く。
        public Dictionary<string, string>? Permissions { get; set; }

        public int ExpirationDays { get; set; }
    }

    internal sealed class TokenStateRoot
    {
        [JsonPropertyName("comment")]
        public string? Comment { get; set; }

        [JsonPropertyName("tokens")]
        public Dictionary<string, TokenStateDto>? Tokens { get; set; }
    }

    internal sealed class TokenStateDto
    {
        [JsonPropertyName("issuedOn")]
        public string? IssuedOn { get; set; }

        [JsonPropertyName("expiresOn")]
        public string? ExpiresOn { get; set; }

        [JsonPropertyName("verifiedOn")]
        public string? VerifiedOn { get; set; }

        // 契約 (github.config.psd1) が編集された日付 (yyyy-MM-dd)。
        // 値があれば「contract が変わったが Re-setup PAT がまだ走っていない」状態を示す。
        // Re-setup 成功時に null クリア。
        [JsonPropertyName("contractEditedOn")]
        public string? ContractEditedOn { get; set; }
    }
}
