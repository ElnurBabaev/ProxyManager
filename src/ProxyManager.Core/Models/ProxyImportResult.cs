namespace ProxyManager.Core.Models;

public sealed class ProxyImportError
{
    public int LineNumber { get; init; }
    public string RawLine { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public sealed class ProxyImportResult
{
    public List<ProxyProfile> Profiles { get; } = new();
    public List<ProxyImportError> Errors { get; } = new();
}
