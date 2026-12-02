using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MultiTenancy;

public sealed class CentralApiOptions
{
    /// <summary>Base URL of the central catalog endpoint, for example https://catalog.example.com/catalog.</summary>
    public string Url { get; set; } = "";

    /// <summary>Bearer token of this deployment. It carries the cell claim; keep it in a secrets manager.</summary>
    public string? AccessToken { get; set; }

    /// <summary>
    /// Where the last good catalog is stored. Use a path that survives restarts (a mounted volume).
    /// Empty = no local copy: the deployment cannot start while the central catalog is down.
    /// </summary>
    public string? SnapshotPath { get; set; }

    public int TimeoutSeconds { get; set; } = 5;
}

/// <summary>
/// Catalog of a dedicated deployment (tier 3). The central catalog is the source of truth: this source
/// asks the central endpoint for the version of its cell and downloads only that cell when it changes.
/// Every good download is written to a local snapshot file, so the deployment keeps working, and can
/// restart, while the central infrastructure is down.
/// </summary>
internal sealed class CentralApiCatalogSource(
    HttpClient http,
    CentralApiOptions options,
    ILogger<CentralApiCatalogSource> log) : ICatalogSource
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private CatalogDocument? _fromSnapshot;

    public async Task<long> GetVersionAsync(CancellationToken ct)
    {
        try
        {
            using var request = Request("version");
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<VersionResponse>(Json, ct);
            _fromSnapshot = null;
            return body!.Version;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Central catalog unreachable. If nothing is loaded yet (startup), fall back to the local copy.
            var snapshot = await ReadSnapshotAsync(ct);
            if (snapshot is null) throw;

            log.LogWarning(ex, "Central catalog unreachable; using the local copy (version {Version})", snapshot.Version);
            _fromSnapshot = snapshot;
            return snapshot.Version;
        }
    }

    public async Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
    {
        if (_fromSnapshot is not null) return _fromSnapshot.ToSnapshot();

        using var request = Request("");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadFromJsonAsync<CatalogDocument>(Json, ct)
            ?? throw new InvalidDataException("The central catalog returned an empty body.");

        await WriteSnapshotAsync(document, ct);
        return document.ToSnapshot();
    }

    private HttpRequestMessage Request(string path)
    {
        var url = options.Url.TrimEnd('/') + (path.Length > 0 ? "/" + path : "");
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(options.AccessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);
        return request;
    }

    private async Task<CatalogDocument?> ReadSnapshotAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(options.SnapshotPath) || !File.Exists(options.SnapshotPath)) return null;
        try
        {
            await using var file = File.OpenRead(options.SnapshotPath);
            return await JsonSerializer.DeserializeAsync<CatalogDocument>(file, Json, ct);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            log.LogError(ex, "The local catalog copy at {Path} could not be read", options.SnapshotPath);
            return null;
        }
    }

    // Write to a temporary file and move it, so a crash never leaves a half-written copy.
    private async Task WriteSnapshotAsync(CatalogDocument document, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(options.SnapshotPath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.SnapshotPath))!);
            var temporary = options.SnapshotPath + ".tmp";
            await using (var file = File.Create(temporary))
                await JsonSerializer.SerializeAsync(file, document, Json, ct);
            File.Move(temporary, options.SnapshotPath, overwrite: true);
        }
        catch (IOException ex)
        {
            // Not fatal: the catalog in memory is fine; only the fallback copy is stale.
            log.LogError(ex, "The local catalog copy could not be written to {Path}", options.SnapshotPath);
        }
    }

    internal sealed record VersionResponse(long Version);
}
