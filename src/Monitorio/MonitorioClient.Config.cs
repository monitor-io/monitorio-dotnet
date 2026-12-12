using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;

namespace Monitorio;

public sealed partial class MonitorioClient
{
    /// <summary>Path used by <see cref="GenerateConfigAsync"/> when no config path is configured.</summary>
    public const string DefaultConfigPath = "./monitorio.yaml";

    internal const string FallbackConfigPath = "./cronitor.yaml";

    /// <summary>
    /// Reads and parses a <c>monitorio.yaml</c> (or fallback <c>cronitor.yaml</c>) file. The path (or, when omitted,
    /// <see cref="MonitorioOptions.ConfigPath"/> or an existing <c>./monitorio.yaml</c> / <c>./cronitor.yaml</c>) is remembered as the config path.
    /// </summary>
    /// <exception cref="ConfigValidationException">No path is available, or the file is missing or invalid.</exception>
    public Dictionary<string, object?> ReadConfig(string? path = null)
    {
        var resolved = ResolveConfigPath(path, Options.ConfigPath);
        if (string.IsNullOrEmpty(resolved))
        {
            throw new ConfigValidationException("Must include a path to config file e.g. client.ReadConfig(\"./monitorio.yaml\")");
        }

        Options.ConfigPath = resolved;

        try
        {
            return Yaml.ParseDocument(File.ReadAllText(resolved!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException)
        {
            throw new ConfigValidationException($"Could not read config file '{resolved}': {ex.Message}", ex);
        }
    }

    /// <summary>Sends the config file to Monitor.io for validation without saving it (<c>rollback: true</c>).</summary>
    /// <returns><c>true</c> when the monitors were validated; <c>false</c> (with an error logged) on any API failure.</returns>
    /// <exception cref="ConfigValidationException">No config path is set.</exception>
    public Task<bool> ValidateConfigAsync(CancellationToken cancellationToken = default) => ApplyConfigAsync(rollback: true, cancellationToken);

    /// <summary>Syncs the monitors of the config file to Monitor.io.</summary>
    /// <returns><c>true</c> when the monitors were synced; <c>false</c> (with an error logged) on any API failure.</returns>
    /// <exception cref="ConfigValidationException">No config path is set.</exception>
    public Task<bool> ApplyConfigAsync(CancellationToken cancellationToken = default) => ApplyConfigAsync(rollback: false, cancellationToken);

    /// <summary>Downloads the account's monitors as YAML and writes them to the config path.</summary>
    /// <exception cref="MonitorioApiException">The API returned an unexpected response.</exception>
    public async Task GenerateConfigAsync(CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrEmpty(Options.ConfigPath) ? DefaultConfigPath : Options.ConfigPath!;
        var yaml = await AsYamlAsync(cancellationToken).ConfigureAwait(false);
        File.WriteAllText(path, yaml);
    }

    internal static string? ResolveConfigPath(string? explicitPath, string? configuredPath, string? baseDirectory = null)
    {
        if (!string.IsNullOrEmpty(explicitPath))
        {
            return explicitPath;
        }

        if (!string.IsNullOrEmpty(configuredPath))
        {
            return configuredPath;
        }

        var primary = baseDirectory is null ? DefaultConfigPath : Path.Combine(baseDirectory, "monitorio.yaml");
        if (File.Exists(primary))
        {
            return primary;
        }

        var fallback = baseDirectory is null ? FallbackConfigPath : Path.Combine(baseDirectory, "cronitor.yaml");
        if (File.Exists(fallback))
        {
            return fallback;
        }

        return null;
    }

    private async Task<bool> ApplyConfigAsync(bool rollback, CancellationToken cancellationToken)
    {
        var resolved = ResolveConfigPath(null, Options.ConfigPath);
        if (string.IsNullOrEmpty(resolved))
        {
            throw new ConfigValidationException("Must set a path to config file e.g. client.Options.ConfigPath = \"./monitorio.yaml\"");
        }

        Options.ConfigPath = resolved;

        try
        {
            var config = ReadConfig();
            var monitors = await PutYamlAsync(config, rollback, cancellationToken).ConfigureAwait(false);
            var total = Count(monitors, "jobs") + Count(monitors, "checks") + Count(monitors, "heartbeats")
                + Count(monitors, "errors");
            SdkLogger.LogInformation("{Count} monitor{Plural} {Outcome}", total, total != 1 ? "s" : string.Empty, rollback ? "validated." : "synced.");
            return true;
        }
        catch (MonitorioException ex)
        {
            SdkLogger.LogError(ex, "{Message}", ex.Message);
            return false;
        }
    }

    private static int Count(Dictionary<string, object?> document, string section) =>
        document.TryGetValue(section, out var value) && value is IDictionary<string, object?> map ? map.Count : 0;
}
