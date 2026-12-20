using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

public sealed class SettingsService : ISettingsService
{
    private const string SettingsKey = "AppSettingsJson";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IGameRepository _repository;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AppSettings Current { get; private set; } = new();

    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(IGameRepository repository)
    {
        _repository = repository;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = await _repository.GetSettingAsync(SettingsKey, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    if (JsonNode.Parse(json) is not JsonObject doc) throw new JsonException("Invalid settings.");
                    var deserialized = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (deserialized != null && doc["ProtectedSteamKey"]?.GetValue<string>() is string encrypted)
                    {
                        try
                        {
                            deserialized.SteamWebApiKey = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                                Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser));
                        }
                        catch (Exception e) when (e is CryptographicException or FormatException)
                        {
                            deserialized.SteamWebApiKey = null;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(deserialized?.SteamWebApiKey) && doc["SteamWebApiKey"] != null)
                        await _repository.SetSettingAsync(SettingsKey, SerializeProtected(deserialized), cancellationToken).ConfigureAwait(false);
                    if (deserialized is not null)
                    {
                        deserialized.ScanDirectories ??= AppSettings.CreateDefaultScanDirectories();
                        deserialized.ExcludedDirectories ??= AppSettings.CreateDefaultExcludedDirectories();
                        deserialized.BackgroundSweepExceptions ??= AppSettings.CreateDefaultBackgroundSweepExceptions();
                        // Migration: ensure existing users upgrading from older versions get HideToTrayOnGameLaunch = true
                        // unless they explicitly changed the toggle themselves.
                        if (!deserialized.HideToTrayOnGameLaunchUserSet)
                        {
                            deserialized.HideToTrayOnGameLaunch = true;
                        }
                        Current = deserialized;
                        return Current;
                    }
                }
                catch (JsonException)
                {
                    // Fall back to defaults if corrupted JSON
                }
            }

            Current = new AppSettings();
            return Current;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string SerializeProtected(AppSettings settings)
    {
        var obj = JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();
        obj.Remove(nameof(AppSettings.SteamWebApiKey));
        if (!string.IsNullOrWhiteSpace(settings.SteamWebApiKey))
            obj["ProtectedSteamKey"] = Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(settings.SteamWebApiKey), null, DataProtectionScope.CurrentUser));
        return obj.ToJsonString(JsonOptions);
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            settings.ScanDirectories = settings.ScanDirectories
                .Where(static d => !string.IsNullOrWhiteSpace(d))
                .Select(static d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            settings.ExcludedDirectories = settings.ExcludedDirectories
                .Where(static d => !string.IsNullOrWhiteSpace(d))
                .Select(static d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            settings.BackgroundSweepExceptions = (settings.BackgroundSweepExceptions ?? [])
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Select(static e => e.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var json = SerializeProtected(settings);
            await _repository.SetSettingAsync(SettingsKey, json, cancellationToken).ConfigureAwait(false);
            Current = settings;
        }
        finally
        {
            _lock.Release();
        }

        SettingsChanged?.Invoke(this, Current);
    }
}
