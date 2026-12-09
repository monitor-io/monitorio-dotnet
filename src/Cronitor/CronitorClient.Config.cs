using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;

namespace Cronitor;

public sealed partial class CronitorClient
{
    /// <summary>Path used by <see cref="GenerateConfigAsync"/> when no config path is configured.</summary>
    public const string DefaultConfigPath = "./cronitor.yaml";

    /// <summary>
    /// Reads and parses a <c>cronitor.yaml</c> file. The path (or, when omitted,
    /// <see cref="CronitorOptions.ConfigPath"/>) is remembered as the config path.
    /// </summary>
    /// <exception cref="ConfigValidationException">No path is available, or the file is missing or invalid.</exception>
    public Dictionary<string, object?> ReadConfig(string? path = null)
    {
        Options.ConfigPath = path ?? Options.ConfigPath;
        if (string.IsNullOrEmpty(Options.ConfigPath))
        {
            throw new ConfigValidationException("Must include a path to config file e.g. client.ReadConfig(\"./cronitor.yaml\")");
        }

        try
        {
            return Yaml.ParseDocument(File.ReadAllText(Options.ConfigPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlException)
        {
            throw new ConfigValidationException($"Could not read config file '{Options.ConfigPath}': {ex.Message}", ex);
        }
    }

    /// <summary>Sends the config file to Cronitor for validation without saving it (<c>rollback: true</c>).</summary>
    /// <returns><c>true</c> when the monitors were validated; <c>false</c> (with an error logged) on any API failure.</returns>
    /// <exception cref="ConfigValidationException">No config path is set.</exception>
    public Task<bool> ValidateConfigAsync(CancellationToken cancellationToken = default) => ApplyConfigAsync(rollback: true, cancellationToken);

    /// <summary>Syncs the monitors of the config file to Cronitor.</summary>
    /// <returns><c>true</c> when the monitors were synced; <c>false</c> (with an error logged) on any API failure.</returns>
    /// <exception cref="ConfigValidationException">No config path is set.</exception>
    public Task<bool> ApplyConfigAsync(CancellationToken cancellationToken = default) => ApplyConfigAsync(rollback: false, cancellationToken);

    /// <summary>Downloads the account's monitors as YAML and writes them to the config path.</summary>
    /// <exception cref="CronitorApiException">The API returned an unexpected response.</exception>
    public async Task GenerateConfigAsync(CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrEmpty(Options.ConfigPath) ? DefaultConfigPath : Options.ConfigPath!;
        var yaml = await AsYamlAsync(cancellationToken).ConfigureAwait(false);
        File.WriteAllText(path, yaml);
    }

    private async Task<bool> ApplyConfigAsync(bool rollback, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(Options.ConfigPath))
        {
            throw new ConfigValidationException("Must set a path to config file e.g. client.Options.ConfigPath = \"./cronitor.yaml\"");
        }

        try
        {
            var config = ReadConfig();
            var monitors = await PutYamlAsync(config, rollback, cancellationToken).ConfigureAwait(false);
            var total = Count(monitors, "jobs") + Count(monitors, "checks") + Count(monitors, "heartbeats")
                + Count(monitors, "errors");
            SdkLogger.LogInformation("{Count} monitor{Plural} {Outcome}", total, total != 1 ? "s" : string.Empty, rollback ? "validated." : "synced.");
            return true;
        }
        catch (CronitorException ex)
        {
            SdkLogger.LogError(ex, "{Message}", ex.Message);
            return false;
        }
    }

    private static int Count(Dictionary<string, object?> document, string section) =>
        document.TryGetValue(section, out var value) && value is IDictionary<string, object?> map ? map.Count : 0;
}
