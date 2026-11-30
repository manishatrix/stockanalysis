using System.Text.Json;
using System.Text.RegularExpressions;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IUserProfilePersistenceService
{
    Task<List<UserProfileSummary>> ListUsersAsync(CancellationToken ct = default);
    Task<UserProfileData> SelectOrCreateUserAsync(string displayName, CancellationToken ct = default);
    Task<UserProfileData?> GetUserAsync(string userId, CancellationToken ct = default);
    Task<UserProfileData> SaveUserAsync(string userId, UserProfileData data, CancellationToken ct = default);
}

/// <summary>
/// Persists per-user portfolio positions, risk settings, paper trades, trade journal, and alerts
/// on the local server disk under data/users/{userId}.json so data syncs across all devices/browsers.
/// </summary>
public class UserProfilePersistenceService : IUserProfilePersistenceService
{
    private readonly string _usersDir;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private static readonly Regex SafeSlugRegex = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    public UserProfilePersistenceService(IHostEnvironment environment)
    {
        _usersDir = Path.Combine(environment.ContentRootPath, "data", "users");
        Directory.CreateDirectory(_usersDir);
    }

    public static string NormalizeUserId(string rawName)
    {
        string trimmed = (rawName ?? string.Empty).Trim().ToLowerInvariant();
        string slug = SafeSlugRegex.Replace(trimmed, "_").Trim('_');
        if (slug.Length > 48) slug = slug[..48].Trim('_');
        return slug;
    }

    public async Task<List<UserProfileSummary>> ListUsersAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var list = new List<UserProfileSummary>();
            if (!Directory.Exists(_usersDir)) return list;

            foreach (var file in Directory.GetFiles(_usersDir, "*.json"))
            {
                try
                {
                    var json = await ReadFileSharedAsync(file, ct);
                    var profile = JsonSerializer.Deserialize<UserProfileData>(json, JsonOpts);
                    if (profile == null || string.IsNullOrWhiteSpace(profile.UserId)) continue;
                    list.Add(new UserProfileSummary
                    {
                        UserId = profile.UserId,
                        DisplayName = string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.UserId : profile.DisplayName,
                        PositionCount = profile.PortfolioPositions?.Count ?? 0,
                        PaperTradeCount = profile.PaperTrades?.Count ?? 0,
                        AlertCount = profile.Alerts?.Count ?? 0,
                        LastUpdatedUtc = profile.LastUpdatedUtc
                    });
                }
                catch
                {
                    // Skip unreadable file safely
                }
            }

            return list.OrderByDescending(u => u.LastUpdatedUtc).ToList();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<UserProfileData> SelectOrCreateUserAsync(string displayName, CancellationToken ct = default)
    {
        string cleanName = (displayName ?? string.Empty).Trim();
        string userId = NormalizeUserId(cleanName);
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("Please enter a valid name with letters or numbers.", nameof(displayName));
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            string path = GetUserFilePath(userId);
            if (File.Exists(path))
            {
                var json = await ReadFileSharedAsync(path, ct);
                var existing = JsonSerializer.Deserialize<UserProfileData>(json, JsonOpts);
                if (existing != null)
                {
                    existing.UserId = userId;
                    if (string.IsNullOrWhiteSpace(existing.DisplayName)) existing.DisplayName = cleanName;
                    existing.PortfolioPositions ??= new();
                    NormalizePortfolioPositions(existing.PortfolioPositions);
                    existing.RiskSettings ??= new();
                    existing.PaperTrades ??= new();
                    existing.JournalEntries ??= new();
                    existing.Alerts ??= new();
                    return existing;
                }
            }

            var created = new UserProfileData
            {
                UserId = userId,
                DisplayName = cleanName,
                CreatedAtUtc = DateTime.UtcNow,
                LastUpdatedUtc = DateTime.UtcNow
            };
            await WriteProfileInternalAsync(path, created, ct);
            return created;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<UserProfileData?> GetUserAsync(string userId, CancellationToken ct = default)
    {
        string norm = NormalizeUserId(userId);
        if (string.IsNullOrWhiteSpace(norm)) return null;

        await _ioLock.WaitAsync(ct);
        try
        {
            string path = GetUserFilePath(norm);
            if (!File.Exists(path)) return null;
            var json = await ReadFileSharedAsync(path, ct);
            var loaded = JsonSerializer.Deserialize<UserProfileData>(json, JsonOpts);
            if (loaded != null)
            {
                loaded.PortfolioPositions ??= new();
                NormalizePortfolioPositions(loaded.PortfolioPositions);
            }
            return loaded;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<UserProfileData> SaveUserAsync(string userId, UserProfileData data, CancellationToken ct = default)
    {
        string norm = NormalizeUserId(userId);
        if (string.IsNullOrWhiteSpace(norm))
        {
            throw new ArgumentException("Invalid user ID.", nameof(userId));
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            string path = GetUserFilePath(norm);
            DateTime createdAt = data.CreatedAtUtc == default ? DateTime.UtcNow : data.CreatedAtUtc;
            string displayName = string.IsNullOrWhiteSpace(data.DisplayName) ? norm : data.DisplayName.Trim();

            if (File.Exists(path))
            {
                try
                {
                    var oldJson = await ReadFileSharedAsync(path, ct);
                    var existing = JsonSerializer.Deserialize<UserProfileData>(oldJson, JsonOpts);
                    if (existing != null)
                    {
                        if (existing.CreatedAtUtc != default) createdAt = existing.CreatedAtUtc;
                        if (string.IsNullOrWhiteSpace(data.DisplayName) && !string.IsNullOrWhiteSpace(existing.DisplayName))
                        {
                            displayName = existing.DisplayName;
                        }
                    }
                }
                catch
                {
                    // Proceed with incoming payload
                }
            }

            data.UserId = norm;
            data.DisplayName = displayName;
            data.CreatedAtUtc = createdAt;
            data.LastUpdatedUtc = DateTime.UtcNow;
            data.PortfolioPositions ??= new();
            NormalizePortfolioPositions(data.PortfolioPositions);
            data.RiskSettings ??= new();
            data.PaperTrades ??= new();
            data.JournalEntries ??= new();
            data.Alerts ??= new();

            await WriteProfileInternalAsync(path, data, ct);
            return data;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public static void NormalizePortfolioPositions(List<UserPortfolioPosition> positions)
    {
        foreach (var p in positions)
        {
            p.Style = string.Equals(p.Style, "positional", StringComparison.OrdinalIgnoreCase)
                ? "positional"
                : "swing";

            if (p.MaxHoldDays <= 0)
            {
                p.MaxHoldDays = p.Style == "positional" ? 45 : 15;
            }

            if (p.InitialStopLoss < 0) p.InitialStopLoss = 0;
            if (p.TrailingStopLoss < 0) p.TrailingStopLoss = 0;
            if (p.Target1 < 0) p.Target1 = 0;
            if (p.Target2 < 0) p.Target2 = 0;

            // Ratchet invariant: active trailing stop can NEVER be lower than the frozen initial stop-loss
            if (p.InitialStopLoss > 0 && p.TrailingStopLoss < p.InitialStopLoss)
            {
                p.TrailingStopLoss = p.InitialStopLoss;
            }

            if (p.BuyPrice > 0 && p.HighestPriceSeen < p.BuyPrice)
            {
                p.HighestPriceSeen = p.BuyPrice;
            }

            if (!p.PlanLocked && p.InitialStopLoss > 0 && p.Target1 > 0)
            {
                p.PlanLocked = true;
            }
        }
    }

    private string GetUserFilePath(string normalizedUserId)
    {
        string full = Path.GetFullPath(Path.Combine(_usersDir, $"{normalizedUserId}.json"));
        string root = Path.GetFullPath(_usersDir);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Invalid user profile path.");
        }
        return full;
    }

    private static async Task<string> ReadFileSharedAsync(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384, useAsync: true);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task WriteProfileInternalAsync(string targetPath, UserProfileData profile, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(profile, JsonOpts);
        string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, json, ct);
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    File.Move(tmpPath, targetPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < 5 && ex is UnauthorizedAccessException or IOException)
                {
                    await Task.Delay(50 * attempt, ct);
                }
            }

            await using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, 16384, useAsync: true);
            await using var writer = new StreamWriter(fs);
            await writer.WriteAsync(json.AsMemory(), ct);
            await writer.FlushAsync(ct);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }
}
