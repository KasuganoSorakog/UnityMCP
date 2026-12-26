using System;
using System.IO;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Helper methods for managing HTTP endpoint URLs used by the MCP bridge.
    /// Ensures the stored value is always the base URL (without trailing path),
    /// and provides convenience accessors for specific endpoints.
    /// </summary>
    public static class HttpEndpointUtility
    {
        private const string PrefKey = EditorPrefKeys.HttpBaseUrl;
        internal const string DefaultBaseUrl = "http://127.0.0.1:18080";
        private static string testRpcUrlOverride;

        public static void OverrideHttpRpcUrlForTesting(string rpcUrl)
        {
            testRpcUrlOverride = string.IsNullOrWhiteSpace(rpcUrl) ? null : rpcUrl.Trim();
        }

        public static void ResetHttpRpcUrlOverrideForTesting()
        {
            testRpcUrlOverride = null;
        }

        /// <summary>
        /// Returns the normalized base URL currently stored for this project.
        /// </summary>
        public static string GetBaseUrl()
        {
            string stored = McpProjectSettings.GetHttpBaseUrl();
            return NormalizeBaseUrl(stored);
        }

        /// <summary>
        /// Saves a user-provided URL after normalizing it to a base form.
        /// </summary>
        public static void SaveBaseUrl(string userValue)
        {
            string normalized = NormalizeBaseUrl(userValue);
            McpProjectSettings.SetHttpBaseUrl(normalized);
            try { EditorPrefs.SetString(PrefKey, normalized); } catch { }
        }

        /// <summary>
        /// Returns true if the URL points to a local loopback host (127.0.0.1, localhost, ::1, 0.0.0.0).
        /// Used to bypass Windows/macOS system HTTP proxies (e.g. Clash/V2Ray) for local traffic.
        /// </summary>
        internal static bool IsLoopbackUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }
            if (uri.IsLoopback)
            {
                return true;
            }
            string host = (uri.Host ?? string.Empty).Trim('[', ']');
            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns a probe-friendly loopback URL: rewrites "localhost" to "127.0.0.1"
        /// so local HTTP probes avoid Windows IPv6/IPv4 resolution delays or mismatches.
        /// </summary>
        internal static string GetLoopbackProbeBaseUrl()
        {
            string baseUrl = GetBaseUrl();
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                && string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(uri) { Host = "127.0.0.1" };
                return builder.Uri.ToString().TrimEnd('/');
            }
            return baseUrl.TrimEnd('/');
        }

        /// <summary>
        /// Builds the JSON-RPC endpoint used by FastMCP clients (base + /mcp).
        /// </summary>
        public static string GetMcpRpcUrl()
        {
            return testRpcUrlOverride ?? AppendPathSegment(GetBaseUrl(), "mcp");
        }

        /// <summary>
        /// Builds the endpoint used when POSTing custom-tool registration payloads.
        /// </summary>
        public static string GetRegisterToolsUrl()
        {
            return AppendPathSegment(GetBaseUrl(), "register-tools");
        }

        /// <summary>
        /// Normalizes a URL so that we consistently store just the base (no trailing slash/path).
        /// </summary>
        private static string NormalizeBaseUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return DefaultBaseUrl;
            }

            string trimmed = value.Trim();

            // Ensure scheme exists; default to http:// if user omitted it.
            if (!trimmed.Contains("://"))
            {
                trimmed = $"http://{trimmed}";
            }

            // Remove trailing slash segments.
            trimmed = trimmed.TrimEnd('/');

            // Strip trailing "/mcp" (case-insensitive) if provided.
            if (trimmed.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^4];
            }

            return trimmed;
        }

        private static string AppendPathSegment(string baseUrl, string segment)
        {
            return $"{baseUrl.TrimEnd('/')}/{segment}";
        }
    }

    /// <summary>
    /// Project-scoped MCP settings. EditorPrefs remain as migration/default fallback.
    /// Kept in this compiled helper file so Unity-generated project files pick it up immediately.
    /// </summary>
    [InitializeOnLoad]
    internal sealed class McpProjectSettings
    {
        private const string SettingsPath = "ProjectSettings/MCPForUnitySettings.json";
        private const string DefaultBaseUrl = HttpEndpointUtility.DefaultBaseUrl;
        private const string SharedRuntimeMigrationMarker = "Migrated to shared central runtime (v2).";

        public bool UseHttpTransport = true;
        public string HttpTransportScope = "local";
        public string HttpBaseUrl = DefaultBaseUrl;
        public bool CentralServerEnabled = true;
        public bool CentralServerAutoStart = true;
        public bool CentralServerHideWindow = true;
        public string ServerSourceMode = "shared-local";
        public string CustomServerSource = "";
        public bool AutoConnect = true;
        public bool AutoReconnect = true;
        public string Language = "zh-CN";
        public string MigrationStatus = "";

        private static readonly object SettingsLock = new();
        private static McpProjectSettings cached;
        private static string s_cachedProjectRootPath;
        private static string s_cachedAssetsPath;

        static McpProjectSettings()
        {
            WarmupMainThreadCache();
        }

        internal static void WarmupMainThreadCache()
        {
            try
            {
                string dataPath = Application.dataPath;
                if (!string.IsNullOrEmpty(dataPath))
                {
                    s_cachedAssetsPath = dataPath;
                    s_cachedProjectRootPath = Path.GetFullPath(Path.Combine(dataPath, ".."));
                }
            }
            catch { }
        }

        internal static string CachedAssetsPath
        {
            get
            {
                if (!string.IsNullOrEmpty(s_cachedAssetsPath))
                {
                    return s_cachedAssetsPath;
                }
                WarmupMainThreadCache();
                return !string.IsNullOrEmpty(s_cachedAssetsPath)
                    ? s_cachedAssetsPath
                    : Path.Combine(Directory.GetCurrentDirectory(), "Assets");
            }
        }

        internal static string CachedProjectRootPath
        {
            get
            {
                if (!string.IsNullOrEmpty(s_cachedProjectRootPath))
                {
                    return s_cachedProjectRootPath;
                }
                WarmupMainThreadCache();
                return !string.IsNullOrEmpty(s_cachedProjectRootPath)
                    ? s_cachedProjectRootPath
                    : Directory.GetCurrentDirectory();
            }
        }

        private static string AbsoluteSettingsPath =>
            Path.Combine(CachedProjectRootPath, SettingsPath.Replace('/', Path.DirectorySeparatorChar));

        private static string ProjectRootPath => CachedProjectRootPath;

        public static McpProjectSettings Load()
        {
            lock (SettingsLock)
            {
                if (cached != null)
                {
                    return cached;
                }

                try
                {
                    string path = AbsoluteSettingsPath;
                    if (File.Exists(path))
                    {
                        string json = File.ReadAllText(path);
                        cached = JsonConvert.DeserializeObject<McpProjectSettings>(json) ?? new McpProjectSettings();
                        string previousMigrationStatus = cached.MigrationStatus;
                        cached.Normalize();
                        if (!string.Equals(previousMigrationStatus, cached.MigrationStatus, StringComparison.Ordinal))
                        {
                            cached.Save();
                        }
                        return cached;
                    }
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Failed to read project MCP settings: {ex.Message}");
                }

                cached = CreateMigratedDefaults();
                cached.Save();
                return cached;
            }
        }

        public void Save()
        {
            lock (SettingsLock)
            {
                Normalize();
                cached = this;
                try
                {
                    string path = AbsoluteSettingsPath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string json = JsonConvert.SerializeObject(this, Formatting.Indented);
                    File.WriteAllText(path, json);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Failed to write project MCP settings: {ex.Message}");
                }
            }
        }

        public static bool GetUseHttpTransport()
        {
            return Load().UseHttpTransport;
        }

        public static void SetUseHttpTransport(bool value)
        {
            var settings = Load();
            settings.UseHttpTransport = value;
            settings.Save();
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, value);
        }

        public static string GetHttpTransportScope()
        {
            return Load().HttpTransportScope;
        }

        public static void SetHttpTransportScope(string value)
        {
            var settings = Load();
            settings.HttpTransportScope = NormalizeScope(value);
            settings.Save();
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, settings.HttpTransportScope);
        }

        public static string GetHttpBaseUrl()
        {
            return NormalizeBaseUrl(Load().HttpBaseUrl);
        }

        public static void SetHttpBaseUrl(string value)
        {
            var settings = Load();
            settings.HttpBaseUrl = NormalizeBaseUrl(value);
            settings.Save();
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, settings.HttpBaseUrl);
        }

        public static bool ShouldHideServerWindow()
        {
            return Load().CentralServerHideWindow;
        }

        public static bool GetAutoReconnect()
        {
            return Load().AutoReconnect;
        }

        public static void SetAutoReconnect(bool value)
        {
            var settings = Load();
            settings.AutoReconnect = value;
            settings.Save();

            if (value)
            {
                McpProjectRuntimeState.SetManualReconnectRequired(false);
            }
        }

        public static string GetServerPackageSource(Func<string> fallbackFactory)
        {
            var settings = Load();
            string mode = (settings.ServerSourceMode ?? "").Trim().ToLowerInvariant();

            if (mode == "custom" && !string.IsNullOrWhiteSpace(settings.CustomServerSource))
            {
                return settings.CustomServerSource.Trim();
            }

            if (mode == "project-local")
            {
                // Must be returned even before first deployment: the server directory is
                // created by ServerDeploymentService, which runs after source resolution.
                return GetProjectLocalServerPath();
            }

            if (mode == "shared-local" || string.IsNullOrEmpty(mode))
            {
                return ServerDeploymentService.GetSharedServerPath();
            }

            return fallbackFactory?.Invoke() ?? ServerDeploymentService.GetSharedServerPath();
        }

        public static void SetCustomServerSource(string customSource)
        {
            var settings = Load();
            string trimmed = customSource?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                settings.ServerSourceMode = "shared-local";
                settings.CustomServerSource = string.Empty;
            }
            else
            {
                settings.ServerSourceMode = "custom";
                settings.CustomServerSource = trimmed;
            }
            settings.Save();
        }

        public static string GetProjectLocalServerPath()
        {
            return Path.Combine(ProjectRootPath, "Tools", "MCPForUnityServer");
        }

        private static McpProjectSettings CreateMigratedDefaults()
        {
            var settings = new McpProjectSettings();
            try
            {
                settings.UseHttpTransport = true;
                settings.HttpTransportScope = "local";
                settings.HttpBaseUrl = DefaultBaseUrl;
                settings.AutoConnect = true;
                settings.AutoReconnect = true;

                string overrideSource = string.Empty;
                try { overrideSource = EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride, ""); } catch { }
                if (!string.IsNullOrWhiteSpace(overrideSource))
                {
                    settings.ServerSourceMode = "custom";
                    settings.CustomServerSource = overrideSource.Trim();
                }
                else
                {
                    settings.ServerSourceMode = "shared-local";
                }

                settings.MigrationStatus = SharedRuntimeMigrationMarker;
            }
            catch (Exception ex)
            {
                settings.MigrationStatus = $"Created with shared defaults after migration read failed: {ex.Message}";
            }

            settings.Normalize();
            return settings;
        }

        private void Normalize()
        {
            HttpTransportScope = NormalizeScope(HttpTransportScope);
            HttpBaseUrl = NormalizeBaseUrl(HttpBaseUrl);
            ServerSourceMode = string.IsNullOrWhiteSpace(ServerSourceMode) ? "shared-local" : ServerSourceMode.Trim();
            if (string.Equals(ServerSourceMode, "pypi-pinned", StringComparison.OrdinalIgnoreCase))
            {
                ServerSourceMode = "shared-local";
            }
            CustomServerSource = CustomServerSource?.Trim() ?? "";
            Language = string.IsNullOrWhiteSpace(Language) ? "zh-CN" : Language.Trim();
            ApplySharedRuntimeMigration();
        }

        private void ApplySharedRuntimeMigration()
        {
            bool alreadyMigrated = string.Equals(MigrationStatus, SharedRuntimeMigrationMarker, StringComparison.Ordinal);
            if (alreadyMigrated)
            {
                return;
            }

            bool isLegacyManagedSettings =
                string.IsNullOrWhiteSpace(MigrationStatus) ||
                string.Equals(MigrationStatus, "Created from EditorPrefs/defaults.", StringComparison.Ordinal) ||
                string.Equals(MigrationStatus, "Created with private project-local defaults.", StringComparison.Ordinal) ||
                string.Equals(MigrationStatus, "Upgraded to private project-local defaults.", StringComparison.Ordinal) ||
                string.Equals(MigrationStatus, "Created by Codex central-server migration.", StringComparison.Ordinal) ||
                MigrationStatus.StartsWith("Created with defaults", StringComparison.Ordinal);

            if (!isLegacyManagedSettings)
            {
                return;
            }

            CentralServerEnabled = true;
            CentralServerAutoStart = true;
            CentralServerHideWindow = true;
            AutoConnect = true;
            AutoReconnect = true;

            if (string.Equals(ServerSourceMode, "project-local", StringComparison.OrdinalIgnoreCase))
            {
                ServerSourceMode = "shared-local";
            }

            // Migrate legacy default http://localhost:8080 (which collides with upstream CoplayDev
            // and Windows IPv4/IPv6 dual-stack localhost) to dedicated 127.0.0.1:18080.
            if (string.Equals(HttpBaseUrl, "http://localhost:8080", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(HttpBaseUrl, "http://127.0.0.1:8080", StringComparison.OrdinalIgnoreCase))
            {
                HttpBaseUrl = DefaultBaseUrl;
            }

            MigrationStatus = SharedRuntimeMigrationMarker;
        }

        private static string NormalizeScope(string value)
        {
            return string.Equals(value, "remote", StringComparison.OrdinalIgnoreCase) ? "remote" : "local";
        }

        private static string NormalizeBaseUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return DefaultBaseUrl;
            }

            string trimmed = value.Trim();
            if (!trimmed.Contains("://"))
            {
                trimmed = $"http://{trimmed}";
            }

            trimmed = trimmed.TrimEnd('/');
            if (trimmed.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^4];
            }

            return trimmed;
        }
    }

    /// <summary>
    /// Thread-safe, project-scoped runtime state persisted under Library/MCPForUnity/RunState.
    /// Replaces machine-global EditorPrefs keys (ResumeHttpAfterReload, ManualReconnectRequired,
    /// Superseded) so background WebSocket threads never call main-thread-only EditorPrefs APIs
    /// and multiple open Unity projects never overwrite each other's reload flags.
    /// </summary>
    internal static class McpProjectRuntimeState
    {
        private sealed class StateData
        {
            public bool ResumeHttpAfterReload;
            public bool ManualReconnectRequired;
            public bool Superseded;
        }

        private static readonly object FileLock = new();

        private static string StateFilePath =>
            Path.Combine(McpProjectSettings.CachedProjectRootPath, "Library", "MCPForUnity", "RunState", "client_state.json");

        private static StateData ReadUnsafe()
        {
            try
            {
                string path = StateFilePath;
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    return JsonConvert.DeserializeObject<StateData>(json) ?? new StateData();
                }
            }
            catch { }
            return new StateData();
        }

        private static void WriteUnsafe(StateData data)
        {
            try
            {
                string path = StateFilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(data, Formatting.Indented));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                File.Move(tmp, path);
            }
            catch { }
        }

        internal static bool GetResumeHttpAfterReload()
        {
            lock (FileLock)
            {
                return ReadUnsafe().ResumeHttpAfterReload;
            }
        }

        internal static void SetResumeHttpAfterReload(bool value)
        {
            lock (FileLock)
            {
                var data = ReadUnsafe();
                data.ResumeHttpAfterReload = value;
                WriteUnsafe(data);
            }
        }

        internal static bool ConsumeResumeHttpAfterReload()
        {
            lock (FileLock)
            {
                var data = ReadUnsafe();
                bool current = data.ResumeHttpAfterReload;
                if (current)
                {
                    data.ResumeHttpAfterReload = false;
                    WriteUnsafe(data);
                }
                return current;
            }
        }

        internal static bool GetManualReconnectRequired()
        {
            lock (FileLock)
            {
                return ReadUnsafe().ManualReconnectRequired;
            }
        }

        internal static void SetManualReconnectRequired(bool value)
        {
            lock (FileLock)
            {
                var data = ReadUnsafe();
                data.ManualReconnectRequired = value;
                WriteUnsafe(data);
            }
        }

        internal static bool GetSuperseded()
        {
            lock (FileLock)
            {
                return ReadUnsafe().Superseded;
            }
        }

        internal static void SetSuperseded(bool value)
        {
            lock (FileLock)
            {
                var data = ReadUnsafe();
                data.Superseded = value;
                WriteUnsafe(data);
            }
        }
    }
}
