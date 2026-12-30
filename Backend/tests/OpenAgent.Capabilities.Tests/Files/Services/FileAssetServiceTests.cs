using OpenAgent.Capabilities.Tests.TestDoubles;
using System.Text;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Capabilities.Files.Services;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Files;

public class FileAssetServiceTests
{
    [Fact]
    public async Task UploadAsync_StoresAssetBeforeItIsReferencedByAConversationMessage()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("# Hello"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest
            {
                FileName = "notes.md",
                MediaType = "text/markdown",
                Source = FileAssetSource.UserUpload
            },
            content,
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.Equal("tenant-a", asset.TenantId);
        Assert.Equal("user-a", asset.OwnerUserId);
        Assert.Equal(TenantObjectKey(asset.FileId), asset.ObjectKey);
        Assert.Equal("tenant-a", objects.LastRequest?.TenantId);
        Assert.Equal("user-a", objects.LastRequest?.UserId);
        Assert.Equal("# Hello", System.Text.Encoding.UTF8.GetString(objects.LastContent));
        Assert.Empty(repository.References);
    }

    [Fact]
    public async Task UploadAsync_WithNonzeroStreamPosition_StoresOnlyRemainingBytes()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        using MemoryStream content = new([1, 2, 3, 4]);
        content.Position = 2;

        FileAsset asset = await service.UploadAsync(new() { FileName = "output.bin", Source = FileAssetSource.Agent },
            content, Scope("conversation-a"), default);

        Assert.Equal(2, asset.Length);
        Assert.Equal(new byte[] { 3, 4 }, objects.LastContent);
        Assert.Equal(4, content.Position);
    }

    [Theory]
    [InlineData("report.docx")]
    [InlineData("report.doc")]
    [InlineData("report.xls")]
    [InlineData("report.xlsx")]
    [InlineData("photo.PNG")]
    public async Task UploadAsync_AcceptsCataloguedOfficeAndImageTypes(string fileName)
    {
        var service = CreateService(new RecordingFileAssetRepository(), new RecordingFileObjectStore());
        await using var content = new MemoryStream("x"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest { FileName = fileName, Source = FileAssetSource.UserUpload },
            content,
            new FileAssetScope { TenantId = "t", UserId = "u", ConversationId = "c" },
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.NotEqual("application/octet-stream", asset.MediaType);
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("script.sh")]
    [InlineData("noextension")]
    [InlineData("trailing.")]
    public async Task UploadAsync_RejectsExtensionsOutsideTheCatalog(string fileName)
    {
        // Admission control: before this check an unknown extension was stored under whatever
        // type the caller declared, and the file reached the runtime workspace.
        var service = CreateService(new RecordingFileAssetRepository(), new RecordingFileObjectStore());
        await using var content = new MemoryStream("x"u8.ToArray());

        AgentException error = await Assert.ThrowsAsync<AgentException>(() => service.UploadAsync(
            new FileAssetCreateRequest { FileName = fileName, Source = FileAssetSource.UserUpload },
            content,
            new FileAssetScope { TenantId = "t", UserId = "u", ConversationId = "c" },
            CancellationToken.None));

        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
        Assert.Contains("not supported", error.Message);
    }

    [Fact]
    public async Task PrepareDownloadAsync_RequiresReferenceAndStreamsWithSnapshotLimitAndCancellation()
    {
        var repository = new RecordingFileAssetRepository();
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        var objects = new Mock<IFileObjectStore>(MockBehavior.Strict);
        IFileAssetService service = CreateService(repository, objects.Object);
        FileAssetScope scope = Scope("conversation-a");

        var missing = await Assert.ThrowsAsync<AgentException>(() => service.PrepareDownloadAsync(asset.FileId, scope, default));
        Assert.Equal(AgentErrorCode.NotFound, missing.ErrorCode);
        repository.References.Add($"conversation-a:{asset.FileId}");
        FileDownload download = await service.PrepareDownloadAsync(asset.FileId, scope, default);
        objects.VerifyNoOtherCalls();
        Assert.Equal(asset.Length, download.Length);
        using var cancellation = new CancellationTokenSource();
        objects.Setup(o => o.CopyToAsync(asset.ObjectKey, Stream.Null, asset.Length, cancellation.Token))
            .Returns(Task.CompletedTask).Verifiable();
        await download.CopyToAsync(Stream.Null, cancellation.Token);
        objects.Verify();
    }

    [Fact]
    public async Task CopyObjectToAsync_RejectsOtherTenantsAndCannotExceedConfiguredLimit()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = new byte[1025] };
        IFileAssetService service = CreateService(repository, objects);
        FileAssetScope scope = Scope("conversation-a");
        string foreign = $"files/tenants/{FileObjectTenantScope.CreatePartition("foreign")}/file-a";
        await using var output = new MemoryStream();

        await Assert.ThrowsAsync<TenantDataIsolationException>(() => service.CopyObjectToAsync(foreign, scope, output, default));
        var overLimit = await Assert.ThrowsAsync<AgentException>(() =>
            service.CopyObjectToAsync(TenantObjectKey("file-a"), scope, output, default, maxBytes: 2048));
        Assert.Equal(AgentErrorCode.InvalidRequest, overLimit.ErrorCode);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task ReadAsync_NoConversationReference_RejectsWithoutReadingObject()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        IFileAssetService service = CreateService(repository, objects);

        // 作用域外/未引用的文件按 NotFound（404）语义拒绝，避免存在性泄露。
        var exception = await Assert.ThrowsAsync<OpenAgent.Contracts.Security.AgentException>(() => service.ReadAsync(
            asset.FileId,
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None));

        Assert.Equal(OpenAgent.Contracts.Requests.AgentErrorCode.NotFound, exception.ErrorCode);
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task ReadAsync_MissingFile_ThrowsNotFound()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        IFileAssetService service = CreateService(repository, objects);

        var exception = await Assert.ThrowsAsync<OpenAgent.Contracts.Security.AgentException>(() => service.ReadAsync(
            "missing-file-id",
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None));

        Assert.Equal(OpenAgent.Contracts.Requests.AgentErrorCode.NotFound, exception.ErrorCode);
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task GetReferencedAsync_ReturnsMetadataWithoutReadingObject()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        repository.References.Add($"conversation-a:{asset.FileId}");
        IFileAssetService service = CreateService(repository, objects);

        FileAsset? result = await service.GetReferencedAsync(
            asset.FileId,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(asset.FileId, result.FileId);
        Assert.Equal(0, objects.ReadCount);
    }

    [Theory]
    [InlineData("tenant-b", "user-a")]
    [InlineData("tenant-a", "user-b")]
    public async Task ReadAsync_NotOwner_RejectsEvenWithReference(string tenantId, string userId)
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        repository.References.Add($"conversation-a:{asset.FileId}");
        IFileAssetService service = CreateService(repository, objects);

        var exception = await Assert.ThrowsAsync<OpenAgent.Contracts.Security.AgentException>(() => service.ReadAsync(
            asset.FileId,
            new FileAssetScope
            {
                TenantId = tenantId,
                UserId = userId,
                ConversationId = "conversation-a"
            },
            CancellationToken.None));

        Assert.Equal(OpenAgent.Contracts.Requests.AgentErrorCode.NotFound, exception.ErrorCode);
        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task ReadTextAsync_NonTextFile_RejectsModelFunctionRead()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        FileAsset asset = CreateAsset("image.png", "image/png");
        repository.Assets[asset.FileId] = asset;
        repository.References.Add($"conversation-a:{asset.FileId}");
        IFileAssetService service = CreateService(repository, objects);

        await Assert.ThrowsAsync<OpenAgent.Contracts.Security.AgentException>(() => service.ReadTextAsync(
            asset.FileId,
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None));
    }

    [Fact]
    public async Task EnsureReferencesAsync_OnlyAssociatesOwnedFiles()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        FileAsset mine = CreateAsset("notes.md", "text/markdown");
        FileAsset other = new()
        {
            FileId = "file-other",
            TenantId = "tenant-b",
            OwnerUserId = "user-a",
            FileName = "other.md",
            MediaType = "text/markdown",
            Length = 3,
            Sha256 = "sha",
            ObjectKey = "files/other",
            Source = FileAssetSource.UserUpload,
            State = FileAssetState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        };
        repository.Assets[mine.FileId] = mine;
        repository.Assets[other.FileId] = other;
        IFileAssetService service = CreateService(repository, objects);

        await service.EnsureReferencesAsync(
            [mine.FileId, other.FileId],
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None);

        Assert.Contains($"conversation-a:{mine.FileId}", repository.References);
        Assert.DoesNotContain($"conversation-a:{other.FileId}", repository.References);
    }

    [Fact]
    public async Task GetAsync_DifferentTenant_ReturnsNotFound()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        IFileAssetService service = CreateService(repository, objects);

        FileAsset? result = await service.GetAsync(
            asset.FileId,
            new FileAssetScope
            {
                TenantId = "tenant-b",
                UserId = "user-a"
            },
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task EnsureReferencesAsync_IsIdempotent()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        FileAsset asset = CreateAsset("notes.md", "text/markdown");
        repository.Assets[asset.FileId] = asset;
        IFileAssetService service = CreateService(repository, objects);
        FileAssetScope scope = new()
        {
            TenantId = "tenant-a",
            UserId = "user-a",
            ConversationId = "conversation-a"
        };

        await service.EnsureReferencesAsync([asset.FileId], scope, CancellationToken.None);
        await service.EnsureReferencesAsync([asset.FileId], scope, CancellationToken.None);

        Assert.Single(repository.References);
        Assert.Contains($"conversation-a:{asset.FileId}", repository.References);

    }

    [Fact]
    public async Task UploadAsync_DrawioFile_StoresEditableDiagram()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = new FileAssetService(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxFunctionReadBytes = 128
            }));
        await using var content = new MemoryStream("<mxfile><diagram /></mxfile>"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest
            {
                FileName = "circuit.drawio",
                MediaType = "application/vnd.jgraph.mxfile",
                Source = FileAssetSource.Agent
            },
            content,
            new FileAssetScope
            {
                TenantId = "tenant-a",
                UserId = "user-a",
                ConversationId = "conversation-a"
            },
            CancellationToken.None);

        Assert.Equal("circuit.drawio", asset.FileName);
        Assert.Equal("application/vnd.jgraph.mxfile", asset.MediaType);
        Assert.Equal("<mxfile><diagram /></mxfile>", System.Text.Encoding.UTF8.GetString(objects.LastContent));
    }

    [Theory]
    [InlineData("doc.xml", "application/xml")]
    [InlineData("doc.xml", "text/xml")]
    [InlineData("logo.svg", "image/svg+xml")]
    [InlineData("circuit.drawio", "application/vnd.jgraph.mxfile")]
    [InlineData("photo.jps", "image/jpeg")]
    [InlineData("data.json", "text/json")]
    public async Task UploadAsync_CatalogFormats_AcceptedWithCanonicalTypes(string fileName, string mediaType)
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("payload"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest
            {
                FileName = fileName,
                MediaType = mediaType,
                Source = FileAssetSource.UserUpload
            },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.Equal(fileName, asset.FileName);
        Assert.Equal(mediaType, asset.MediaType);
    }

    [Theory]
    [InlineData("data.json", null, "application/json")]
    [InlineData("data.json", "application/octet-stream", "application/json")]
    [InlineData("doc.xml", "application/octet-stream", "application/xml")]
    [InlineData("logo.svg", "application/octet-stream", "image/svg+xml")]
    [InlineData("circuit.drawio", "application/octet-stream", "application/vnd.jgraph.mxfile")]
    [InlineData("photo.jps", "application/octet-stream", "image/jpeg")]
    [InlineData("bundle.zip", "application/x-zip-compressed", "application/zip")]
    public async Task UploadAsync_GenericClientMediaType_InfersCanonicalTypeFromExtension(
        string fileName,
        string? requestedMediaType,
        string expectedMediaType)
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("payload"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest
            {
                FileName = fileName,
                MediaType = requestedMediaType,
                Source = FileAssetSource.UserUpload
            },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.Equal(expectedMediaType, asset.MediaType);
    }

    [Theory]
    [InlineData("macro.xlsm", "application/octet-stream")]
    [InlineData("script.py", null)]
    [InlineData("script.py", "text/x-python")]
    [InlineData("app.js", "application/octet-stream")]
    [InlineData("run.sh", null)]
    public async Task UploadAsync_ExtensionsOutsideCatalog_AreRejectedRegardlessOfDeclaredType(
        string fileName,
        string? requestedMediaType)
    {
        // Contract reversed by request: an extension outside the catalog used to be accepted under
        // whatever type the caller declared. Admission is now enforced on the extension, so a
        // declared type cannot smuggle an unknown file into the runtime workspace.
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("payload"u8.ToArray());

        AgentException error = await Assert.ThrowsAsync<AgentException>(() => service.UploadAsync(
            new FileAssetCreateRequest
            {
                FileName = fileName,
                MediaType = requestedMediaType,
                Source = FileAssetSource.UserUpload
            },
            content,
            Scope("conversation-a"),
            CancellationToken.None));

        Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
        Assert.Null(objects.LastRequest);
    }

    [Fact]
    public async Task UploadAsync_AgentOutputWithAnyExtensionIsStillAccepted()
    {
        // Admission control is for user uploads only: an agent must be able to emit .py/.sh/.bin
        // or the platform could not produce code. Reuse the existing output.bin case as the guard.
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(new RecordingFileAssetRepository(), objects);
        await using var content = new MemoryStream("print(1)"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest { FileName = "script.py", Source = FileAssetSource.Agent },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.NotNull(objects.LastRequest);
    }

    [Theory]
    [InlineData("doc.xml", "application/xml")]
    [InlineData("logo.svg", "image/svg+xml")]
    [InlineData("circuit.drawio", "application/vnd.jgraph.mxfile")]
    public async Task ReadTextAsync_XmlLikeTextFormats_ReturnsContent(string fileName, string mediaType)
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        FileAsset asset = CreateAsset(fileName, mediaType);
        objects.ContentsByKey[asset.ObjectKey] = "<payload>ok</payload>"u8.ToArray();
        repository.Assets[asset.FileId] = asset;
        repository.References.Add($"conversation-a:{asset.FileId}");
        IFileAssetService service = CreateService(repository, objects);

        string text = await service.ReadTextAsync(asset.FileId, Scope("conversation-a"), CancellationToken.None);

        Assert.Equal("<payload>ok</payload>", text);
    }

    [Fact]
    public async Task ReadObjectTextAsync_TenantScopedKey_ReturnsDecodedText()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        objects.ContentsByKey[TenantObjectKey("reports/notes.md")] = "# Hello"u8.ToArray();
        IFileAssetService service = CreateService(repository, objects);

        string content = await service.ReadObjectTextAsync(
            TenantObjectKey("reports/notes.md"),
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal("# Hello", content);
    }

    [Fact]
    public async Task ReadObjectTextAsync_ForeignTenantPartition_RejectsBeforeReading()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = "# secret"u8.ToArray() };
        IFileAssetService service = CreateService(repository, objects);
        string foreignKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-b")}" +
            "/users/user-a/notes.md";

        await Assert.ThrowsAsync<TenantDataIsolationException>(() => service.ReadObjectTextAsync(
            foreignKey,
            Scope("conversation-a"),
            CancellationToken.None));

        Assert.Equal(0, objects.ReadCount);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("reports/../secret.txt")]
    public async Task ReadObjectTextAsync_InvalidKeySegments_Rejects(string objectKey)
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = "# secret"u8.ToArray() };
        IFileAssetService service = CreateService(repository, objects);

        await Assert.ThrowsAsync<AgentException>(() => service.ReadObjectTextAsync(
            objectKey,
            Scope("conversation-a"),
            CancellationToken.None));

        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task ReadObjectTextAsync_NonUtf8Bytes_Rejects()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore
        {
            ContentsByKey =
            {
                [TenantObjectKey("notes.md")] = [0xFF, 0xFE, 0xFF, 0xFE]
            }
        };
        IFileAssetService service = CreateService(repository, objects);

        await Assert.ThrowsAsync<AgentException>(() => service.ReadObjectTextAsync(
            TenantObjectKey("notes.md"),
            Scope("conversation-a"),
            CancellationToken.None));
    }

    [Fact]
    public async Task ReadObjectTextAsync_OversizeContent_Rejects()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore
        {
            ContentsByKey = { [TenantObjectKey("big.log")] = new byte[256] }
        };
        IFileAssetService service = CreateService(repository, objects);

        await Assert.ThrowsAsync<AgentException>(() => service.ReadObjectTextAsync(
            TenantObjectKey("big.log"),
            Scope("conversation-a"),
            CancellationToken.None));

        Assert.Equal(0, objects.ReadCount);
    }

    [Fact]
    public async Task UploadAsync_HtmlWithoutMediaType_InfersCanonicalType()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("<h1>hi</h1>"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest { FileName = "report.html", Source = FileAssetSource.Agent },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.Equal("text/html", asset.MediaType);
    }

    [Fact]
    public async Task UploadAsync_CssWithCanonicalMediaType_Succeeds()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("body{}"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest { FileName = "site.css", MediaType = "text/css", Source = FileAssetSource.Agent },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal("text/css", asset.MediaType);
    }

    [Fact]
    public async Task UploadAsync_DeclaredConcreteMediaType_WinsOverCatalogInference()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore();
        IFileAssetService service = CreateService(repository, objects);
        await using var content = new MemoryStream("<h1>hi</h1>"u8.ToArray());

        FileAsset asset = await service.UploadAsync(
            new FileAssetCreateRequest { FileName = "report.html", MediaType = "text/plain", Source = FileAssetSource.Agent },
            content,
            Scope("conversation-a"),
            CancellationToken.None);

        Assert.Equal(FileAssetState.Ready, asset.State);
        Assert.Equal("text/plain", asset.MediaType);
    }

    [Fact]
    public void ValidateFileNameLength_CountsRunesRatherThanUtf16CodeUnits()
    {
        FileAssetService.ValidateFileNameLength(new string('a', FileAsset.MaxFileNameLength));
        FileAssetService.ValidateFileNameLength(string.Concat(Enumerable.Range(0, FileAsset.MaxFileNameLength).Select(_ => "🚀")));

        Assert.Equal(AgentErrorCode.InvalidRequest, Assert.Throws<AgentException>(() =>
            FileAssetService.ValidateFileNameLength(new string('a', FileAsset.MaxFileNameLength + 1))).ErrorCode);
        Assert.Equal(AgentErrorCode.InvalidRequest, Assert.Throws<AgentException>(() =>
            FileAssetService.ValidateFileNameLength(string.Concat(Enumerable.Range(0, FileAsset.MaxFileNameLength + 1).Select(_ => "🚀")))).ErrorCode);
    }

    [Fact]
    public async Task ReadObjectAsync_NormalizesBackslashesAndRejectsDotOrEmptySegments()
    {
        var repository = new RecordingFileAssetRepository();
        var objects = new RecordingFileObjectStore { Content = [1, 2, 3] };
        IFileAssetService service = CreateService(repository, objects);
        string key = TenantObjectKey("dir/a.txt");

        byte[] data = await service.ReadObjectAsync("/" + key.Replace('/', '\\') + "\\", Scope("conversation-a"), default);
        Assert.Equal(new byte[] { 1, 2, 3 }, data);

        foreach (string invalid in new[] { "a//b", "a/./b", "a/../b", "..", "a/..", "//" })
        {
            AgentException error = await Assert.ThrowsAsync<AgentException>(() =>
                service.ReadObjectAsync(invalid, Scope("conversation-a"), default));
            Assert.Equal(AgentErrorCode.InvalidRequest, error.ErrorCode);
            Assert.Equal("Object storage key is invalid.", error.Message);
        }
    }

    private static FileAssetScope Scope(string conversationId) => new()
    {
        TenantId = "tenant-a",
        UserId = "user-a",
        ConversationId = conversationId
    };

    private static string TenantObjectKey(string tail) =>
        $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}/users/user-a/{tail}";

    private static IFileAssetService CreateService(
        RecordingFileAssetRepository repository,
        IFileObjectStore objects) => new FileAssetService(
            repository,
            objects,
            Options.Create(new FileAssetOptions
            {
                Enabled = true,
                MaxFileSizeBytes = 1024,
                MaxFunctionReadBytes = 128
            }));

    private static FileAsset CreateAsset(string fileName, string mediaType) => new()
    {
        FileId = "file-a",
        TenantId = "tenant-a",
        OwnerUserId = "user-a",
        FileName = fileName,
        MediaType = mediaType,
        Length = 3,
        Sha256 = "sha",
        ObjectKey = $"files/tenants/{FileObjectTenantScope.CreatePartition("tenant-a")}" +
            "/users/user-a/file-a",
        Source = FileAssetSource.UserUpload,
        State = FileAssetState.Ready,
        CreatedAt = DateTimeOffset.UtcNow
    };
}
