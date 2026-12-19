using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.ScenarioFactAttribute;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>文件场景：上传、读取、导出、下载、内容一致、租户/用户/会话隔离与清理。</summary>
public sealed partial class OpenCodeSseTests
{
    private const string Files = "file";

    private static async Task<ScenarioHost> StartFileHostAsync(ScenarioModel model, bool nativeTools = false)
    {
        ScenarioHost host = await ScenarioHost.StartAsync(new ScenarioOptions
        {
            EnableFiles = true, NativeTools = nativeTools ? ["bash"] : []
        });
        host.World.AddModel(model.Profile(ScenarioWorld.TenantA, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantA, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        return host;
    }

    private static JsonElement JsonObject(string toolText) =>
        JsonSerializer.Deserialize<JsonElement>(toolText.TrimStart().StartsWith("```")
            ? toolText[(toolText.IndexOf('{', StringComparison.Ordinal))..]
            : toolText);

    [ScenarioFact]
    [Trait(CategoryTrait, Files)]
    [Trait(IdTrait, "FILE-01")]
    public async Task Scenario_File_UploadIsReadableByToolsAndSentToTheModelAsAWorkspaceFile()
    {
        const string content = "Quarterly notes: target is 120% of last year.\n";
        List<string> seen = [];
        string fileId = string.Empty;
        string raw = string.Empty;
        async Task Respond(ModelCall call)
        {
            switch (call.ToolResults.Length)
            {
                case 0:
                    raw = call.Raw;
                    await call.CallAsync(call.Tool("list_files"), new { });
                    break;
                case 1:
                    await call.CallAsync(call.Tool("read_file"), new { fileId });
                    break;
                default:
                    seen.AddRange(call.ToolResults.Select(ScenarioScripts.ToolText));
                    await call.TextAsync("file-read");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartFileHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        JsonElement uploaded = await host.UploadAsync(member, "notes.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(content));
        fileId = uploaded.GetProperty("fileId").GetString()!;

        SseResult result = await host.StreamAsync(member, "file-upload", "FILE-01", fileIds: [fileId]);

        AssertCompleted(result, host);
        Assert.Equal("file-upload", host.RecordAsync(ScenarioWorld.TenantA, "file-upload")!.ConversationId);
        Assert.Equal(fileId, host.RecordAsync(ScenarioWorld.TenantA, "file-upload")!.Messages[0].FileIds.Single());
        JsonElement listed = JsonObject(seen[0]).GetProperty("files")[0];
        Assert.Equal(fileId, listed.GetProperty("fileId").GetString());
        Assert.Equal("notes.txt", listed.GetProperty("fileName").GetString());
        Assert.Equal("UserUpload", listed.GetProperty("source").GetString());
        // read_file 返回的是存储里的原始字节解码结果；运行时提示里则把原件路径交给了原生工具。
        Assert.Equal(content, JsonObject(seen[1]).GetProperty("content").GetString());
        Assert.Contains("inputs/" + fileId, raw, StringComparison.Ordinal);
        using HttpResponseMessage downloaded = await host.SendAsync(member, HttpMethod.Get,
            $"/api/v1/agent/files/{fileId}/download?conversationId=file-upload");
        Assert.Equal(content, await downloaded.Content.ReadAsStringAsync());
        Assert.Equal("notes.txt", downloaded.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal("nosniff", Assert.Single(downloaded.Headers.GetValues("X-Content-Type-Options")));
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Files)]
    [Trait(IdTrait, "FILE-02")]
    public async Task Scenario_File_WrittenFileIsPublishedDownloadableAndInvisibleToOtherUsers()
    {
        const string content = "Summary written through the platform file tool.";
        string fileId = string.Empty;
        string publishResult = string.Empty;
        async Task Respond(ModelCall call)
        {
            if (call.ToolResults.Length == 0)
            {
                await call.CallAsync(call.Tool("write_file"), new { fileName = "summary.txt", content });
                return;
            }
            if (call.ToolResults.Length == 1)
            {
                fileId = JsonObject(ScenarioScripts.ToolText(call.LastToolResult)).GetProperty("fileId").GetString()!;
                await call.CallAsync(call.Tool("publish_files"), new { fileIds = new[] { fileId } });
                return;
            }
            publishResult = ScenarioScripts.ToolText(call.LastToolResult);
            await call.TextAsync("file-published");
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartFileHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        ScenarioIdentity eve = Grant(host, "eve", ScenarioIdentity.FullScopes);
        ScenarioIdentity mallory = Grant(host, "mallory", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);

        SseResult result = await host.StreamAsync(member, "file-written", "FILE-02");

        AssertCompleted(result, host);
        Assert.Equal(fileId, Assert.Single(JsonObject(publishResult).GetProperty("files").EnumerateArray())
            .GetProperty("fileId").GetString());
        ConversationMessage assistant = host.RecordAsync(ScenarioWorld.TenantA, "file-written")!.Messages.Last(message => message.Role == "assistant");
        string[] published = [fileId];
        Assert.Equal(published, assistant.FileIds);
        Assert.Equal("summary.txt", Assert.Single(assistant.Metadata!.Files!).FileName);
        using HttpResponseMessage own = await host.SendAsync(member, HttpMethod.Get,
            $"/api/v1/agent/files/{fileId}/download?conversationId=file-written");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(content, await own.Content.ReadAsStringAsync());
        // 同租户其他用户、其他租户都拿不到；对象键落在租户分区里。
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(eve, HttpMethod.Get,
            $"/api/v1/agent/files/{fileId}/download?conversationId=file-written")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.SendAsync(mallory, HttpMethod.Get,
            $"/api/v1/agent/files/{fileId}/download?conversationId=file-written")).StatusCode);
        FileAsset asset = host.World.FileAssets.Assets[fileId];
        Assert.Contains("/tenants/" + FileObjectTenantScope.CreatePartition(ScenarioWorld.TenantA) + "/", asset.ObjectKey, StringComparison.Ordinal);
        Assert.Equal(FileAssetSource.Agent, asset.Source);
        Assert.Equal(FileAssetState.Ready, asset.State);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Files)]
    [Trait(IdTrait, "FILE-03")]
    public async Task Scenario_File_OnlyFinishedOutputsAreExported_AndOnlyWhileTheTurnIsAlive()
    {
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            switch (call.ToolResults.Length)
            {
                case 0:
                    await call.CallAsync(call.Tool("shell"), new
                    {
                        command = "mkdir -p outputs work && printf 'exported result\\n' > outputs/result.txt && printf 'scratch\\n' > work/scratch.txt"
                    });
                    break;
                case 1:
                    await call.CallAsync(call.Tool("publish_files"), new { paths = new[] { "outputs/result.txt" } });
                    break;
                case 2:
                    // outputs/ 之外的工作文件不能导出：中间产物不会进入会话存储。
                    await call.CallAsync(call.Tool("export_file"), new { path = "work/scratch.txt" });
                    break;
                default:
                    seen.AddRange(call.ToolResults.Select(ScenarioScripts.ToolText));
                    await call.TextAsync("file-exported");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        ScenarioHost host = await ScenarioHost.StartAsync(new ScenarioOptions
        {
            EnableFiles = true, NativeTools = ["bash"], NoKeepAlive = true
        });
        await using (host)
        {
            host.World.AddModel(model.Profile(ScenarioWorld.TenantA, "default-model"));
            host.World.SeedAgent(ScenarioWorld.TenantA, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
            ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

            SseResult result = await host.StreamAsync(member, "file-export", "FILE-03");

            AssertCompleted(result, host);
            string fileId = JsonObject(seen[1]).GetProperty("files")[0].GetProperty("fileId").GetString()!;
            using HttpResponseMessage downloaded = await host.SendAsync(member, HttpMethod.Get,
                $"/api/v1/agent/files/{fileId}/download?conversationId=file-export");
            Assert.Equal("exported result\n", await downloaded.Content.ReadAsStringAsync());
            Assert.Contains("outputs/result.txt", host.World.FileAssets.Assets[fileId].RuntimeOutputPath, StringComparison.Ordinal);
            Assert.DoesNotContain(host.World.FileAssets.Assets.Values, asset => asset.FileName == "scratch.txt");
            Assert.Contains("error", seen[2], StringComparison.Ordinal);
            // 已提交会话的原生工作区按设计保留在归属目录内（供后续轮次续用）；中间文件只存在于那里。
            string[] workspaces = Directory.GetDirectories(Path.Combine(host.Root, "sessions"), "workspace", SearchOption.AllDirectories);
            string workspace = Assert.Single(workspaces);
            Assert.Equal("exported result\n", await File.ReadAllTextAsync(Path.Combine(workspace, "outputs", "result.txt")));
            Assert.Equal("scratch\n", await File.ReadAllTextAsync(Path.Combine(workspace, "work", "scratch.txt")));
        }
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Files)]
    [Trait(IdTrait, "FILE-08")]
    [InlineData("empty")]
    [InlineData("no-file")]
    [InlineData("multiple")]
    [InlineData("not-form")]
    [InlineData("missing-boundary")]
    public async Task Scenario_File_UploadRequiresExactlyOneFile(string input)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("unused"));
        await using ScenarioHost host = await StartFileHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        using HttpRequestMessage request = host.CreateRequest(member, HttpMethod.Post, "/api/v1/agent/files");
        using MultipartFormDataContent form = new();
        if (input == "multiple")
        {
            form.Add(new ByteArrayContent("x"u8.ToArray()), "file", "first.txt");
            form.Add(new ByteArrayContent("y"u8.ToArray()), "file", "second.txt");
        }
        if (input == "no-file") form.Add(new StringContent("note"), "description");
        request.Content = input switch
        {
            "not-form" => new StringContent("text"),
            "missing-boundary" => new StringContent("not a valid form", System.Text.Encoding.UTF8, "multipart/form-data"),
            _ => form
        };

        using HttpResponseMessage response = await host.Client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, body);
        Assert.Contains("Exactly one file is required", body, StringComparison.Ordinal);
        Assert.Empty(host.World.FileAssets.Assets);
        Assert.Empty(model.Requests);
    }
}
