using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Host.Endpoints.Admin;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public sealed class ConfigurationRedactorTests
{
    [Fact]
    public void RedactOpenCode_PreservesInlineModelModalityAndClearsApiKey()
    {
        // 管理端读-改-写工作流依赖脱敏结果保留全部非密钥字段；
        // 模态一旦在脱敏时丢失，视觉 Agent 的内嵌模型会退回 Text 并静默丢弃图片。
        OpenCodeConfig config = new()
        {
            DefaultLlmProfileId = "profile-1",
            Model = new OpenCodeModelConfig
            {
                ModelId = "glm-5.3",
                Endpoint = "https://open.bigmodel.test/api/paas/v4",
                ApiKey = "secret-key",
                Format = ApiFormat.OpenAIChatCompletions,
                Temperature = 0.1,
                ContextTokens = 32_768,
                Modality = ModelModality.Multimodal
            }
        };

        OpenCodeConfig redacted = ConfigurationRedactor.RedactOpenCode(config);

        Assert.Equal(string.Empty, redacted.Model!.ApiKey);
        Assert.Equal("profile-1", redacted.DefaultLlmProfileId);
        Assert.Equal(ModelModality.Multimodal, redacted.Model.Modality);
        Assert.Equal("glm-5.3", redacted.Model.ModelId);
        Assert.Equal(0.1, redacted.Model.Temperature);
        Assert.Equal(32_768, redacted.Model.ContextTokens);
    }

    [Fact]
    public void RedactOpenCode_WithoutModel_KeepsOnlyDefaultProfile()
    {
        OpenCodeConfig redacted = ConfigurationRedactor.RedactOpenCode(new OpenCodeConfig { DefaultLlmProfileId = "profile-1" });

        Assert.Null(redacted.Model);
        Assert.Equal("profile-1", redacted.DefaultLlmProfileId);
    }
}
