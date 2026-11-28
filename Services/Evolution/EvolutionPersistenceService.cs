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
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public EvolutionPersistenceService(IHostEnvironment environment)
    {
        var root = Path.Combine(environment.ContentRootPath, "data", "evolution");
        _experimentsDir = Path.Combine(root, "experiments");
        _approvedRegistryPath = Path.Combine(root, "approved_registry.json");
        Directory.CreateDirectory(_experimentsDir);
    }

    public async Task SaveExperimentAsync(EvolutionExperimentRecord record, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            string path = Path.Combine(_experimentsDir, $"{record.ExperimentId}.json");
            string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
            string json = JsonSerializer.Serialize(record, JsonOpts);
            await File.WriteAllTextAsync(tmpPath, json, ct);
            File.Move(tmpPath, path, overwrite: true);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<EvolutionExperimentRecord?> LoadExperimentAsync(string experimentId, CancellationToken ct = default)
    {
        string path = Path.Combine(_experimentsDir, $"{experimentId}.json");
        if (!File.Exists(path)) return null;
        var json = await File.ReadAllTextAsync(path, ct);
        return JsonSerializer.Deserialize<EvolutionExperimentRecord>(json);
    }

    public async Task<EvolutionExperimentRecord?> LoadLatestExperimentAsync(CancellationToken ct = default)
    {
        var list = await ListExperimentsAsync(ct);
        return list.OrderByDescending(e => e.StartedAtUtc).FirstOrDefault();
    }

    public async Task<List<EvolutionExperimentRecord>> ListExperimentsAsync(CancellationToken ct = default)
    {
        var list = new List<EvolutionExperimentRecord>();
        if (!Directory.Exists(_experimentsDir)) return list;

        foreach (var file in Directory.GetFiles(_experimentsDir, "*.json"))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var json = await reader.ReadToEndAsync(ct);
                var rec = JsonSerializer.Deserialize<EvolutionExperimentRecord>(json);
                if (rec != null) list.Add(rec);
            }
            catch
            {
                // Skip unreadable file safely
            }
        }

        return list.OrderByDescending(e => e.StartedAtUtc).ToList();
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
                await File.WriteAllTextAsync(_approvedRegistryPath, json, ct);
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

    private async Task<List<ApprovedAlgorithmRecord>> LoadApprovedRegistryInternalAsync(CancellationToken ct)
    {
        if (!File.Exists(_approvedRegistryPath)) return new List<ApprovedAlgorithmRecord>();
        try
        {
            var json = await File.ReadAllTextAsync(_approvedRegistryPath, ct);
            return JsonSerializer.Deserialize<List<ApprovedAlgorithmRecord>>(json) ?? new List<ApprovedAlgorithmRecord>();
        }
        catch
        {
            return new List<ApprovedAlgorithmRecord>();
        }
    }
}
