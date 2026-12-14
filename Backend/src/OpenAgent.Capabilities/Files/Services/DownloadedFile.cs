namespace OpenAgent.Capabilities.Files.Services;

internal sealed record DownloadedFile(
    string FileName,
    string MediaType,
    byte[] Content);
