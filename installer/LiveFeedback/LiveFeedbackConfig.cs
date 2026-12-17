using System;
using System.IO;
using System.Text.Json;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class LiveFeedbackConfig
    {
        public const int DefaultPort = 18922;
        public const int DefaultVolume = 70;
        public const double DefaultMaxLossS = 0.5;

        public bool Enabled { get; set; } = false;
        public int Port { get; set; } = DefaultPort;
        public int Volume { get; set; } = DefaultVolume;
        public double MaxLossS { get; set; } = DefaultMaxLossS;

        public static string GetDefaultConfigPath()
        {
            return Path.Combine(
                InstallManager.GetDefaultDaemonInstallDirectory(),
                "live_feedback_config.json");
        }

        public void Normalize()
        {
            if (Port < 1 || Port > 65535)
                Port = DefaultPort;
            Volume = Math.Max(0, Math.Min(100, Volume));
            if (!double.IsFinite(MaxLossS))
                MaxLossS = DefaultMaxLossS;
            MaxLossS = Math.Max(0.05, Math.Min(5.0, Math.Round(MaxLossS, 3)));
        }

        public static LiveFeedbackConfig Load(string configPath = null)
        {
            string path = string.IsNullOrWhiteSpace(configPath) ? GetDefaultConfigPath() : configPath;
            var cfg = new LiveFeedbackConfig();
            if (!File.Exists(path))
                return cfg;

            try
            {
                string raw = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return cfg;

                var root = doc.RootElement;
                if (TryGetPropertyCaseInsensitive(root, "enabled", out var enabledEl) &&
                    (enabledEl.ValueKind == JsonValueKind.True || enabledEl.ValueKind == JsonValueKind.False))
                {
                    cfg.Enabled = enabledEl.GetBoolean();
                }
                if (TryGetPropertyCaseInsensitive(root, "port", out var portEl) &&
                    portEl.ValueKind == JsonValueKind.Number && portEl.TryGetInt32(out int portVal))
                {
                    cfg.Port = portVal;
                }
                if (TryGetPropertyCaseInsensitive(root, "volume", out var volEl) &&
                    volEl.ValueKind == JsonValueKind.Number && volEl.TryGetInt32(out int volVal))
                {
                    cfg.Volume = volVal;
                }
                if (TryGetPropertyCaseInsensitive(root, "max_loss_s", out var maxLossEl) &&
                    maxLossEl.ValueKind == JsonValueKind.Number && maxLossEl.TryGetDouble(out double maxLossVal))
                {
                    cfg.MaxLossS = maxLossVal;
                }
            }
            catch
            {
                // Fall back to safe defaults if config is corrupted.
            }

            cfg.Normalize();
            return cfg;
        }

        public void Save(string configPath = null)
        {
            Normalize();
            string path = string.IsNullOrWhiteSpace(configPath) ? GetDefaultConfigPath() : configPath;
            string parent = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("enabled", Enabled);
                writer.WriteNumber("port", Port);
                writer.WriteNumber("volume", Volume);
                writer.WriteNumber("max_loss_s", MaxLossS);
                writer.WriteEndObject();
            }
            File.WriteAllBytes(path, stream.ToArray());
        }

        private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.TryGetProperty(name, out value))
                return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }
    }
}
