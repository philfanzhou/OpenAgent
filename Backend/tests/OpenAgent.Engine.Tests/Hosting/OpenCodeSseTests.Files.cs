using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>文件场景：上传、读取、导出、下载、内容一致、租户/用户/会话隔离与清理。</summary>
public sealed partial class OpenCodeSseTests
{
    private static Task<ScenarioHost> StartFileHostAsync(ScenarioModel model) =>
        StartScenarioHostAsync(model, options: new(EnableFiles: true));

    private static JsonElement JsonObject(string toolText) =>
        JsonSerializer.Deserialize<JsonElement>(toolText.TrimStart().StartsWith("```")
            ? toolText[(toolText.IndexOf('{', StringComparison.Ordinal))..]
            : toolText);

    [ScenarioFact]
    [Trait("TestCategory", "file"), Trait("Scenario", "FILE-01")]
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
                    Assert.Null(call.TryTool("export_file"));
                    Assert.Null(call.TryTool("import_file"));
                    Assert.NotNull(call.TryTool("write_file"));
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
        ScenarioIdentity member = Grant(host, "member");
        JsonElement uploaded = await host.UploadAsync(member, "notes.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes(content));
        fileId = uploaded.GetProperty("fileId").GetString()!;

        SseResult result = await host.StreamAsync(member, "file-upload", "FILE-01", fileIds: [fileId]);

        AssertCompleted(result, host);
        Assert.Equal("file-upload", host.FindRecord(ScenarioWorld.TenantA, "file-upload")!.ConversationId);
        Assert.Equal(fileId, host.FindRecord(ScenarioWorld.TenantA, "file-upload")!.Messages[0].FileIds.Single());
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

    [ScenarioTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("TestCategory", "file"), Trait("Scenario", "FILE-02")]
    public async Task Scenario_File_WrittenFileIsPublishedDownloadableAndInvisibleToOtherUsers(bool nativeWrite)
    {
        const string content = "Summary for download.";
        string? writtenId = null;
        string publishResult = string.Empty;
        async Task Respond(ModelCall call)
        {
            if (call.ToolResults.Length == 0)
            {
                if (nativeWrite)
                {
                    Assert.Null(call.TryTool("write_file"));
                    await call.CallAsync(call.Tool("write"), new { path = "outputs/summary.txt", content });
                }
                else
                {
                    await call.CallAsync(call.Tool("write_file"), new { fileName = "summary.txt", content });
                }
                return;
            }
            if (call.ToolResults.Length == 1)
            {
                if (nativeWrite)
                {
                    await call.CallAsync(call.Tool("publish_files"), new { paths = new[] { "outputs/summary.txt" } });
                }
                else
                {
                    writtenId = JsonObject(ScenarioScripts.ToolText(call.LastToolResult)).GetProperty("fileId").GetString()!;
                    await call.CallAsync(call.Tool("publish_files"), new { fileIds = new[] { writtenId } });
                }
                return;
            }
            publishResult = ScenarioScripts.ToolText(call.LastToolResult);
            await call.TextAsync("file-published");
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model, options: new(EnableFiles: true, EnableWrite: nativeWrite));
        ScenarioIdentity member = Grant(host, "member");
        ScenarioIdentity eve = Grant(host, "eve");
        ScenarioIdentity mallory = Grant(host, "mallory", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);

        SseResult result = await host.StreamAsync(member, "file-written", "FILE-02");

        AssertCompleted(result, host);
        string fileId = Assert.Single(JsonObject(publishResult).GetProperty("files").EnumerateArray())
            .GetProperty("fileId").GetString()!;
        if (!nativeWrite) Assert.Equal(writtenId, fileId);
        ConversationMessage assistant = host.FindRecord(ScenarioWorld.TenantA, "file-written")!.Messages.Last(message => message.Role == "assistant");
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
    [Trait("TestCategory", "file"), Trait("Scenario", "FILE-03")]
    public async Task Scenario_File_OnlyFinishedOutputsAreExported_AndOnlyWhileTheTurnIsAlive()
    {
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            switch (call.ToolResults.Length)
            {
                case 0:
                    Assert.Null(call.TryTool("export_file"));
                    Assert.NotNull(call.TryTool("import_file"));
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
                    await call.CallAsync(call.Tool("publish_files"), new { paths = new[] { "work/scratch.txt" } });
                    break;
                default:
                    seen.AddRange(call.ToolResults.Select(ScenarioScripts.ToolText));
                    await call.TextAsync("file-exported");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        ScenarioHost host = await StartScenarioHostAsync(model,
            options: new(EnableFiles: true, EnableBash: true, NoKeepAlive: true));
        await using (host)
        {
            ScenarioIdentity member = Grant(host, "member");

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
    [Trait("TestCategory", "file"), Trait("Scenario", "FILE-08")]
    [InlineData("empty")]
    [InlineData("no-file")]
    [InlineData("multiple")]
    [InlineData("not-form")]
    [InlineData("missing-boundary")]
    public async Task Scenario_File_UploadRequiresExactlyOneFile(string input)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("unused"));
        await using ScenarioHost host = await StartFileHostAsync(model);
        ScenarioIdentity member = Grant(host, "member");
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
