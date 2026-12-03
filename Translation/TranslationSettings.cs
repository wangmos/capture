using System.Security.Cryptography;
using System.Text;

namespace WeCapture.Translation;

public sealed record ApiPreset(string Id, string Name, string BaseUrl, string Model)
{
    public static IReadOnlyList<ApiPreset> All { get; } = new[]
    {
        new ApiPreset("deepseek", "DeepSeek", "https://api.deepseek.com", "deepseek-flash"),
        new ApiPreset("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4.1-mini"),
        new ApiPreset("qwen", "通义千问（百炼）", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"),
        new ApiPreset("moonshot", "Kimi / Moonshot", "https://api.moonshot.cn/v1", "kimi-k3.1-pro"),
        new ApiPreset("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1", "deepseek-ai/DeepSeek-V4-Flash"),
        new ApiPreset("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-4-hydrogen"),
        new ApiPreset("custom", "自定义（OpenAI 兼容 / 本地模型）", "http://localhost:11434/v1", "")
    };
}

public sealed class ApiProfile
{
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProtectedKey { get; set; } = "";

    public string ReadKey()
    {
        if (string.IsNullOrEmpty(ProtectedKey)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey),
                null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new InvalidOperationException("无法解密 API Key，请在当前 Windows 账户下重新填写。", ex);
        }
    }

    public void WriteKey(string key) => ProtectedKey = string.IsNullOrWhiteSpace(key) ? "" :
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null,
            DataProtectionScope.CurrentUser));
}

public sealed class TranslationSettings
{
    public string Provider { get; set; } = "deepseek";
    public string TargetLanguage { get; set; } = "简体中文";
    public Dictionary<string, ApiProfile> Profiles { get; set; } = new();

    public ApiProfile CurrentProfile()
    {
        Profiles ??= new();
        if (!Profiles.TryGetValue(Provider, out var profile) || profile == null)
        {
            var preset = ApiPreset.All.FirstOrDefault(p => p.Id == Provider) ?? ApiPreset.All[0];
            profile = new ApiProfile { BaseUrl = preset.BaseUrl, Model = preset.Model };
            Profiles[Provider] = profile;
        }
        return profile;
    }

    public void Validate()
    {
        var profile = CurrentProfile();
        _ = TranslationClient.Endpoint(profile.BaseUrl);
        if (string.IsNullOrWhiteSpace(profile.Model)) throw new InvalidOperationException("请填写模型名称。");
        if (string.IsNullOrWhiteSpace(TargetLanguage) || TargetLanguage.Length > 80)
            throw new InvalidOperationException("请填写目标语言（不超过 80 个字符）。");
        if (Provider != "custom" && string.IsNullOrWhiteSpace(profile.ReadKey()))
            throw new InvalidOperationException("请先填写此服务的 API Key。");
    }
}
