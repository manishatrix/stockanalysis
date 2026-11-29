using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IEvolutionPersistenceService
{
    Task SaveExperimentAsync(EvolutionExperimentRecord record, CancellationToken ct = default);
    Task<EvolutionExperimentRecord?> LoadExperimentAsync(string experimentId, CancellationToken ct = default);
    Task<EvolutionExperimentRecord?> LoadLatestExperimentAsync(CancellationToken ct = default);
    Task<List<EvolutionExperimentRecord>> ListExperimentsAsync(CancellationToken ct = default);
    Task SaveApprovedAlgorithmAsync(ApprovedAlgorithmRecord approved, CancellationToken ct = default);
    Task<List<ApprovedAlgorithmRecord>> LoadApprovedRegistryAsync(CancellationToken ct = default);
}

public class EvolutionPersistenceService : IEvolutionPersistenceService
{
    private readonly string _experimentsDir;
    private readonly string _approvedRegistryPath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Dictionary<string, EvolutionExperimentRecord> _experimentCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _cacheLoaded;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public EvolutionPersistenceService(IHostEnvironment environment)
    {
        var root = Path.Combine(environment.ContentRootPath, "data", "evolution");
        _experimentsDir = Path.Combine(root, "experiments");
        _approvedRegistryPath = Path.Combine(root, "approved_registry.json");
        Directory.CreateDirectory(_experimentsDir);
        CleanupOrphanedTempFiles();
    }

    public async Task SaveExperimentAsync(EvolutionExperimentRecord record, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            string path = Path.Combine(_experimentsDir, $"{record.ExperimentId}.json");
            string json = JsonSerializer.Serialize(record, JsonOpts);
            await WriteFileAtomicallyWithRetryAsync(path, json, ct);

            // Keep in-memory cache synchronized so polling ListExperimentsAsync avoids disk contention
            var snapshot = JsonSerializer.Deserialize<EvolutionExperimentRecord>(json);
            if (snapshot != null)
            {
                _experimentCache[record.ExperimentId] = snapshot;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<EvolutionExperimentRecord?> LoadExperimentAsync(string experimentId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            string path = Path.Combine(_experimentsDir, $"{experimentId}.json");
            if (!File.Exists(path)) return null;
            var json = await ReadFileSharedAsync(path, ct);
            return JsonSerializer.Deserialize<EvolutionExperimentRecord>(json);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<EvolutionExperimentRecord?> LoadLatestExperimentAsync(CancellationToken ct = default)
    {
        var list = await ListExperimentsAsync(ct);
        return list.OrderByDescending(e => e.StartedAtUtc).FirstOrDefault();
    }

    public async Task<List<EvolutionExperimentRecord>> ListExperimentsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            if (!_cacheLoaded)
            {
                await LoadCacheFromDiskInternalAsync(ct);
                _cacheLoaded = true;
            }

            return _experimentCache.Values
                .OrderByDescending(e => e.StartedAtUtc)
                .ToList();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveApprovedAlgorithmAsync(ApprovedAlgorithmRecord approved, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var registry = await LoadApprovedRegistryInternalAsync(ct);
            // Append permanently — never overwrite/delete previously validated algorithms!
            if (!registry.Any(r => r.ExperimentId == approved.ExperimentId && r.Genome.Id == approved.Genome.Id))
            {
                registry.Insert(0, approved);
                string json = JsonSerializer.Serialize(registry, JsonOpts);
                await WriteFileAtomicallyWithRetryAsync(_approvedRegistryPath, json, ct);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<ApprovedAlgorithmRecord>> LoadApprovedRegistryAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await LoadApprovedRegistryInternalAsync(ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task LoadCacheFromDiskInternalAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_experimentsDir)) return;

        foreach (var file in Directory.GetFiles(_experimentsDir, "*.json"))
        {
            try
            {
                var json = await ReadFileSharedAsync(file, ct);
                var rec = JsonSerializer.Deserialize<EvolutionExperimentRecord>(json);
                if (rec != null && !string.IsNullOrWhiteSpace(rec.ExperimentId))
                {
                    _experimentCache[rec.ExperimentId] = rec;
                }
            }
            catch
            {
                // Skip unreadable file safely
            }
        }
    }

    private async Task<List<ApprovedAlgorithmRecord>> LoadApprovedRegistryInternalAsync(CancellationToken ct)
    {
        if (!File.Exists(_approvedRegistryPath)) return new List<ApprovedAlgorithmRecord>();
        try
        {
            var json = await ReadFileSharedAsync(_approvedRegistryPath, ct);
            return JsonSerializer.Deserialize<List<ApprovedAlgorithmRecord>>(json) ?? new List<ApprovedAlgorithmRecord>();
        }
        catch
        {
            return new List<ApprovedAlgorithmRecord>();
        }
    }

    private static async Task<string> ReadFileSharedAsync(string path, CancellationToken ct)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            useAsync: true);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task WriteFileAtomicallyWithRetryAsync(string targetPath, string content, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, content, ct);

            const int maxMoveAttempts = 6;
            for (int attempt = 1; attempt <= maxMoveAttempts; attempt++)
            {
                try
                {
                    File.Move(tmpPath, targetPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    if (attempt == maxMoveAttempts) break;
                    await Task.Delay(50 * attempt, ct);
                }
            }

            // Fallback when Windows AV / indexer transiently blocks MoveFileEx overwrite on targetPath
            const int maxDirectAttempts = 4;
            for (int attempt = 1; attempt <= maxDirectAttempts; attempt++)
            {
                try
                {
                    await using var stream = new FileStream(
                        targetPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.Read | FileShare.Delete,
                        bufferSize: 65536,
                        useAsync: true);
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteAsync(content.AsMemory(), ct);
                    await writer.FlushAsync(ct);
                    return;
                }
                catch (Exception ex) when (attempt < maxDirectAttempts && ex is UnauthorizedAccessException or IOException)
                {
                    await Task.Delay(100 * attempt, ct);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    private void CleanupOrphanedTempFiles()
    {
        try
        {
            if (!Directory.Exists(_experimentsDir)) return;
            foreach (var tmp in Directory.GetFiles(_experimentsDir, "*.tmp"))
            {
                try
                {
                    File.Delete(tmp);
                }
                catch
                {
                    // Ignore locked temp file
                }
            }
        }
        catch
        {
            // Ignore directory enumeration issues
        }
    }
}
