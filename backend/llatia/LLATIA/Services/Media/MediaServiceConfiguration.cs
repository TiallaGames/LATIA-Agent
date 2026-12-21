using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LLATIA.Services.Media
{
    public sealed class MediaServiceDefinition
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string WorkingDirectory { get; set; } = string.Empty;
        public string StartCommand { get; set; } = string.Empty;
        public List<string> Arguments { get; set; } = new();
        public int Port { get; set; }
        public string HealthProbeUrl { get; set; } = string.Empty;
        public string? ReadyRegex { get; set; }

        public MediaServiceDefinition Clone() => new()
        {
            Id = Id ?? string.Empty,
            DisplayName = DisplayName ?? string.Empty,
            Enabled = Enabled,
            WorkingDirectory = WorkingDirectory ?? string.Empty,
            StartCommand = StartCommand ?? string.Empty,
            Arguments = Arguments?.Select(argument => argument ?? string.Empty).ToList()
                ?? new List<string>(),
            Port = Port,
            HealthProbeUrl = HealthProbeUrl ?? string.Empty,
            ReadyRegex = ReadyRegex
        };
    }

    public static class MediaServiceDefaults
    {
        public static List<MediaServiceDefinition> CreateManifest() =>
        [
            new MediaServiceDefinition
            {
                Id = "comfy-gpu",
                DisplayName = "ComfyUI GPU",
                Port = 8188,
                HealthProbeUrl = "http://127.0.0.1:8188/system_stats",
                ReadyRegex = "To see the GUI go to|Starting server"
            },
            new MediaServiceDefinition
            {
                Id = "comfy-cpu",
                DisplayName = "ComfyUI CPU/RAM",
                Port = 8189,
                HealthProbeUrl = "http://127.0.0.1:8189/system_stats",
                ReadyRegex = "To see the GUI go to|Starting server"
            },
            new MediaServiceDefinition
            {
                Id = "gpt-sovits",
                DisplayName = "GPT-SoVITS WebUI",
                Port = 9874,
                HealthProbeUrl = "http://127.0.0.1:9874/",
                ReadyRegex = "Running on (local|public) URL"
            },
            new MediaServiceDefinition
            {
                Id = "gpt-sovits-api",
                DisplayName = "GPT-SoVITS API",
                Port = 9880,
                HealthProbeUrl = "http://127.0.0.1:9880/docs",
                ReadyRegex = "Uvicorn running on"
            },
            new MediaServiceDefinition
            {
                Id = "cosyvoice-web",
                DisplayName = "CosyVoice WebUI",
                Port = 8000,
                HealthProbeUrl = "http://127.0.0.1:8000/",
                ReadyRegex = "Running on (local|public) URL"
            },
            new MediaServiceDefinition
            {
                Id = "cosyvoice-api",
                DisplayName = "CosyVoice API",
                Port = 50000,
                HealthProbeUrl = "http://127.0.0.1:50000/docs",
                ReadyRegex = "Uvicorn running on"
            }
        ];
    }

    public sealed record MediaServiceValidationResult(
        bool IsValid,
        string Message,
        string? ResolvedWorkingDirectory = null,
        string? ResolvedStartCommand = null,
        Uri? HealthProbeUri = null,
        Regex? ReadyPattern = null);

    public static class MediaServiceConfigurationValidator
    {
        private static readonly Regex IdPattern = new(
            "^[a-z0-9][a-z0-9._-]*$",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

        public static MediaServiceValidationResult Validate(
            MediaServiceDefinition? definition,
            bool requireLauncher = true)
        {
            if (definition is null)
                return Invalid("Media service definition is missing.");
            if (!definition.Enabled)
                return Invalid($"{DisplayName(definition)} is disabled in Settings.");

            var id = definition.Id?.Trim() ?? string.Empty;
            if (!IdPattern.IsMatch(id))
                return Invalid("Media service id must use lowercase letters, numbers, '.', '_' or '-'.");
            if (definition.Port is < 1 or > 65535)
                return Invalid($"{DisplayName(definition)} has an invalid port ({definition.Port}).");
            if (!Uri.TryCreate(definition.HealthProbeUrl, UriKind.Absolute, out var probeUri)
                || !string.Equals(probeUri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                || !string.Equals(probeUri.Host, "127.0.0.1", StringComparison.Ordinal)
                || !string.IsNullOrEmpty(probeUri.UserInfo)
                || probeUri.Port != definition.Port)
            {
                return Invalid($"{DisplayName(definition)} health probe must target its configured loopback port.");
            }

            Regex? readyPattern = null;
            if (!string.IsNullOrWhiteSpace(definition.ReadyRegex))
            {
                try
                {
                    readyPattern = new Regex(
                        definition.ReadyRegex,
                        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
                        TimeSpan.FromMilliseconds(250));
                }
                catch (ArgumentException ex)
                {
                    return Invalid($"{DisplayName(definition)} readiness regex is invalid: {ex.Message}");
                }
            }

            if (!requireLauncher)
                return new MediaServiceValidationResult(true, "Loopback endpoint is valid.",
                    HealthProbeUri: probeUri, ReadyPattern: readyPattern);

            if (string.IsNullOrWhiteSpace(definition.WorkingDirectory)
                || string.IsNullOrWhiteSpace(definition.StartCommand))
            {
                return Invalid($"Start {DisplayName(definition)} separately, or configure its working directory and start command.");
            }

            string workingDirectory;
            try
            {
                workingDirectory = Path.GetFullPath(
                    Environment.ExpandEnvironmentVariables(definition.WorkingDirectory.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Invalid($"{DisplayName(definition)} working directory is invalid: {ex.Message}");
            }

            if (!Directory.Exists(workingDirectory))
                return Invalid(
                    $"{DisplayName(definition)} is unavailable: working directory '{workingDirectory}' does not exist.");
            var configuredCommand = Environment.ExpandEnvironmentVariables(definition.StartCommand.Trim());
            var extension = Path.GetExtension(configuredCommand).ToLowerInvariant();
            var requiresFile = Path.IsPathRooted(configuredCommand)
                               || configuredCommand.Contains(Path.DirectorySeparatorChar)
                               || configuredCommand.Contains(Path.AltDirectorySeparatorChar)
                               || extension is ".ps1" or ".cmd" or ".bat";
            string resolvedCommand;
            try
            {
                resolvedCommand = !requiresFile
                    ? configuredCommand
                    : Path.IsPathRooted(configuredCommand)
                        ? Path.GetFullPath(configuredCommand)
                        : Path.GetFullPath(Path.Combine(workingDirectory, configuredCommand));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Invalid($"{DisplayName(definition)} start command is invalid: {ex.Message}");
            }
            if (requiresFile && !File.Exists(resolvedCommand))
                return Invalid(
                    $"{DisplayName(definition)} is unavailable: start command '{resolvedCommand}' does not exist.");

            return new MediaServiceValidationResult(
                true,
                "Configuration is valid.",
                workingDirectory,
                resolvedCommand,
                probeUri,
                readyPattern);
        }

        private static MediaServiceValidationResult Invalid(string message) => new(false, message);

        private static string DisplayName(MediaServiceDefinition definition)
            => string.IsNullOrWhiteSpace(definition.DisplayName)
                ? definition.Id?.Trim() ?? "Media service"
                : definition.DisplayName.Trim();
    }
}
