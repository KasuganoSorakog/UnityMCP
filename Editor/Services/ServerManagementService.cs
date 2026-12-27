using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Tri-state compatibility enum preserved for existing callers.
    /// Prefer <see cref="ServerProbeResult"/> / <see cref="ServerProbeStatus"/> for rich diagnostics.
    /// </summary>
    public enum ServerVersionCheck
    {
        Compatible,
        Mismatch,
        Unknown
    }

    /// <summary>
    /// Manages the machine-wide shared Sora Unity MCP HTTP server lifecycle:
    /// - Fast non-blocking HTTP /health flavor &amp; version probing (never confuses upstream CoplayDev or unrelated services).
    /// - Machine-wide RunState JSON + authenticated loopback /admin/shutdown for clean cross-project auto-upgrades.
    /// - Detached OS-level file-redirected server launch (no managed stdout/stderr pipes that deadlock on Unity Domain Reload).
    /// - Thread-safe: all Unity main-thread-only values are cached at [InitializeOnLoad].
    /// </summary>
    [InitializeOnLoad]
    public class ServerManagementService : IServerManagementService
    {
        internal const string ExpectedServerFlavor = "sora-unity-mcp";
        private const string LaunchMutexName = "Local\\SoraUnityMCP.LaunchLock";
        private const int OfflineDepCheckTimeoutMs = 30000;
        private const int OnlineDepInitTimeoutMs = 15 * 60 * 1000;
        private const long MaxLaunchLogBytes = 1024 * 1024;
        private static readonly string BundledWheelhouseRelativePath = Path.Combine("offline", "wheels");
        private static readonly IReadOnlyDictionary<string, string> UvCommandEnvironment =
            new Dictionary<string, string>
            {
                ["UV_LINK_MODE"] = "copy"
            };

        private static readonly Regex LegacySoraDateVersionRegex = new(@"^\d{8}\.\d+", RegexOptions.Compiled);

        private static readonly string[] RequiredServerPythonModules =
        {
            "fastmcp",
            "mcp",
            "pydantic",
            "fastapi",
            "uvicorn",
            "httpx"
        };

        private static readonly HttpClient LoopbackHealthHttpClient = new(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        private static readonly HttpClient HealthHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(2)
        };

        private static readonly HttpClient AdminHttpClient = new(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(3)
        };

        private static HttpClient GetHealthClient(string baseUrl) =>
            HttpEndpointUtility.IsLoopbackUrl(baseUrl) ? LoopbackHealthHttpClient : HealthHttpClient;

        private static string s_cachedUvxPath;

        private sealed class SharedServerState
        {
            [JsonProperty("pid")] public int Pid { get; set; }
            [JsonProperty("host")] public string Host { get; set; }
            [JsonProperty("port")] public int Port { get; set; }
            [JsonProperty("version")] public string Version { get; set; }
            [JsonProperty("server_flavor")] public string ServerFlavor { get; set; }
            [JsonProperty("protocol_version")] public int ProtocolVersion { get; set; }
            [JsonProperty("token")] public string Token { get; set; }
            [JsonProperty("server_dir")] public string ServerDir { get; set; }
            [JsonProperty("started_utc")] public string StartedUtc { get; set; }
        }

        static ServerManagementService()
        {
            WarmupMainThreadCache();
        }

        internal static void WarmupMainThreadCache()
        {
            McpProjectSettings.WarmupMainThreadCache();
            ServerDeploymentService.WarmupMainThreadCache();
            _ = AssetPathUtility.GetPackageVersion();
            RefreshCachedUvxPath();
        }

        internal static void RefreshCachedUvxPath()
        {
            try
            {
                s_cachedUvxPath = MCPServiceLocator.Paths.GetUvxPath();
            }
            catch
            {
                s_cachedUvxPath = PathResolverService.ResolveUvxFromSystem() ?? "uvx";
            }
        }

        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool IsOSX => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        private static string GetCachedWorkingDirectory()
        {
            return McpProjectSettings.CachedProjectRootPath;
        }

        private static string GetCachedUvxPath()
        {
            if (!string.IsNullOrWhiteSpace(s_cachedUvxPath))
            {
                return s_cachedUvxPath;
            }
            return PathResolverService.ResolveUvxFromSystem() ?? "uvx";
        }

        private static string QuoteIfNeeded(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.IndexOf(' ') >= 0 ? $"\"{s}\"" : s;
        }

        private static string QuoteArgument(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            return $"\"{s.Replace("\"", "\\\"")}\"";
        }

        private static string GetSharedStateFilePath(int port)
        {
            string dir = ServerDeploymentService.GetSharedRunStateDirectory();
            return Path.Combine(dir, $"server_{port}.json");
        }

        private static bool TryReadSharedServerState(int port, out SharedServerState state)
        {
            state = null;
            try
            {
                string path = GetSharedStateFilePath(port);
                if (!File.Exists(path)) return false;
                string json = File.ReadAllText(path);
                state = JsonConvert.DeserializeObject<SharedServerState>(json);
                return state != null;
            }
            catch
            {
                state = null;
                return false;
            }
        }

        private static void WriteSharedServerState(int port, SharedServerState state)
        {
            try
            {
                string path = GetSharedStateFilePath(port);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(state, Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch { }
        }

        private static void DeleteSharedServerState(int port)
        {
            try
            {
                string path = GetSharedStateFilePath(port);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private static string GetSharedLaunchLogPath(int port)
        {
            string dir = ServerDeploymentService.GetSharedLogDirectory();
            return Path.Combine(dir, $"server-launch-{port}.log");
        }

        private static void RotateLogIfOversized(string logPath)
        {
            try
            {
                if (!File.Exists(logPath)) return;
                var info = new FileInfo(logPath);
                if (info.Length < MaxLaunchLogBytes) return;
                string backup = logPath + ".1";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(logPath, backup);
            }
            catch { }
        }

        public bool ClearUvxCache()
        {
            try
            {
                string uvxPath = GetCachedUvxPath();
                string uvCommand = BuildUvPathFromUvx(uvxPath);
                string args = "cache clean mcp-for-unity";

                if (ExecuteUvCommand(uvCommand, args, OfflineDepCheckTimeoutMs, out string stdout, out string stderr))
                {
                    McpLog.Debug($"uv cache cleared successfully: {stdout}");
                    return true;
                }

                string combinedOutput = string.Join(
                    Environment.NewLine,
                    new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                McpLog.Error($"Failed to clear uv cache using '{uvCommand} {args}'. Details: {combinedOutput}");
                return false;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Error clearing uv cache: {ex.Message}");
                return false;
            }
        }

        private bool ExecuteUvCommand(
            string uvCommand,
            string args,
            int timeoutMs,
            out string stdout,
            out string stderr,
            string workingDirectoryOverride = null)
        {
            stdout = null;
            stderr = null;

            string workingDir = !string.IsNullOrWhiteSpace(workingDirectoryOverride) && Directory.Exists(workingDirectoryOverride)
                ? workingDirectoryOverride
                : GetCachedWorkingDirectory();
            string extraPathPrepend = GetPlatformSpecificPathPrepend();

            // Pass UV_LINK_MODE=copy via ProcessStartInfo.EnvironmentVariables (never via
            // Windows cmd.exe `set VAR=val && ...`, where cmd captures the trailing space before &&).
            if (IsWindows)
            {
                if (File.Exists(uvCommand) && uvCommand.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return ExecPath.TryRun(
                        uvCommand,
                        args,
                        workingDir,
                        out stdout,
                        out stderr,
                        timeoutMs,
                        extraPathPrepend,
                        UvCommandEnvironment);
                }

                string command = $"{QuoteIfNeeded(uvCommand)} {args}";
                return ExecPath.TryRun(
                    "cmd.exe",
                    $"/c \"{command}\"",
                    workingDir,
                    out stdout,
                    out stderr,
                    timeoutMs,
                    extraPathPrepend,
                    UvCommandEnvironment);
            }

            string shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
            if (!string.IsNullOrEmpty(shell) && File.Exists(shell))
            {
                string command = $"{QuoteIfNeeded(uvCommand)} {args}";
                string escaped = command.Replace("\"", "\\\"");
                return ExecPath.TryRun(
                    shell,
                    $"-lc \"{escaped}\"",
                    workingDir,
                    out stdout,
                    out stderr,
                    timeoutMs,
                    extraPathPrepend,
                    UvCommandEnvironment);
            }

            return ExecPath.TryRun(
                uvCommand,
                args,
                workingDir,
                out stdout,
                out stderr,
                timeoutMs,
                extraPathPrepend,
                UvCommandEnvironment);
        }

        private static string BuildUvPathFromUvx(string uvxPath)
        {
            if (string.IsNullOrWhiteSpace(uvxPath)) return uvxPath;
            string directory = Path.GetDirectoryName(uvxPath);
            string extension = Path.GetExtension(uvxPath);
            string uvFileName = "uv" + extension;
            return string.IsNullOrEmpty(directory) ? uvFileName : Path.Combine(directory, uvFileName);
        }

        private static string GetPlatformSpecificPathPrepend()
        {
            if (IsOSX)
            {
                return string.Join(Path.PathSeparator.ToString(), new[]
                {
                    "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin"
                });
            }

            if (!IsWindows)
            {
                return string.Join(Path.PathSeparator.ToString(), new[]
                {
                    "/usr/local/bin", "/usr/bin", "/bin"
                });
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.Join(Path.PathSeparator.ToString(), new[]
            {
                !string.IsNullOrEmpty(userProfile) ? Path.Combine(userProfile, ".local", "bin") : null,
                !string.IsNullOrEmpty(localAppData) ? Path.Combine(localAppData, "Programs", "uv") : null,
                !string.IsNullOrEmpty(programFiles) ? Path.Combine(programFiles, "uv") : null
            }.Where(p => !string.IsNullOrEmpty(p)).ToArray());
        }

        // ------------------------------------------------------------------
        // Fast HTTP /health probing (flavor + version + PID)
        // ------------------------------------------------------------------
        public ServerProbeResult ProbeServerHealth()
        {
            try
            {
                return Task.Run(ProbeServerHealthAsync).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.Unknown,
                    Details = ex.Message
                };
            }
        }

        public async Task<ServerProbeResult> ProbeServerHealthAsync()
        {
            string baseUrl = HttpEndpointUtility.GetLoopbackProbeBaseUrl();
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.NotRunning,
                    Details = $"无效的 HTTP 地址: {baseUrl}"
                };
            }

            try
            {
                var client = GetHealthClient(baseUrl);
                using var response = await client.GetAsync($"{baseUrl}/health").ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return new ServerProbeResult
                    {
                        Status = ServerProbeStatus.ForeignServer,
                        Details = $"端口上存在非 Sora Unity MCP 服务（GET /health 返回 HTTP {(int)response.StatusCode}）"
                    };
                }

                JObject payload;
                try
                {
                    payload = JObject.Parse(body);
                }
                catch
                {
                    return new ServerProbeResult
                    {
                        Status = ServerProbeStatus.ForeignServer,
                        Details = "端口上运行着非 Sora Unity MCP 的 HTTP 服务（/health 非 JSON 响应）"
                    };
                }

                string flavor = payload["server_flavor"]?.ToString();
                string version = payload["version"]?.ToString();
                int? pid = payload["pid"]?.Value<int?>();
                int protocolVersion = payload["protocol_version"]?.Value<int?>() ?? 0;

                if (string.Equals(flavor, ExpectedServerFlavor, StringComparison.OrdinalIgnoreCase))
                {
                    return ClassifySoraVersion(version, flavor, pid, protocolVersion);
                }

                // Backward-compatibility probe for older Sora UnityMCP servers (e.g. 20260921.x / 20261028.0.0)
                // that did not yet emit server_flavor in /health, vs upstream CoplayDev (returns 404 on /plugin/diagnostics).
                try
                {
                    using var diagResp = await client.GetAsync($"{baseUrl}/plugin/diagnostics").ConfigureAwait(false);
                    if (diagResp.IsSuccessStatusCode)
                    {
                        string diagBody = await diagResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var diagJson = JObject.Parse(diagBody);
                        string diagVersion = diagJson["server"]?["version"]?.ToString();
                        if (!string.IsNullOrEmpty(diagVersion) && LegacySoraDateVersionRegex.IsMatch(diagVersion))
                        {
                            return ClassifySoraVersion(diagVersion, "sora-unity-mcp-legacy", pid, 1);
                        }
                    }
                }
                catch
                {
                    // Fall through to ForeignServer classification.
                }

                string foreignDesc = !string.IsNullOrEmpty(version)
                    ? $"端口被其他服务占用（检测到非 Sora Unity MCP 服务，version={version}，可能是上游 CoplayDev unity-mcp）"
                    : "端口被其他非 Sora Unity MCP 服务占用";
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.ForeignServer,
                    ServerFlavor = flavor ?? "foreign",
                    ServerVersion = version,
                    ServerPid = pid,
                    Details = foreignDesc
                };
            }
            catch (TaskCanceledException)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.Unknown,
                    Details = "健康探测超时（Server 可能正在启动或高负载）"
                };
            }
            catch (HttpRequestException)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.NotRunning,
                    Details = "中心 Server 未运行"
                };
            }
            catch (Exception ex)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.Unknown,
                    Details = ex.Message
                };
            }
        }

        private static ServerProbeResult ClassifySoraVersion(string serverVersion, string flavor, int? pid, int protocolVersion)
        {
            string packageVersion = AssetPathUtility.GetPackageVersion();
            if (string.IsNullOrEmpty(serverVersion) || string.IsNullOrEmpty(packageVersion) || packageVersion == "unknown")
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.Compatible,
                    ServerFlavor = flavor,
                    ServerVersion = serverVersion,
                    ServerPid = pid,
                    ProtocolVersion = protocolVersion,
                    Details = $"Sora Unity MCP Server 运行中（{serverVersion ?? "unknown"}）"
                };
            }

            // Older legacy Sora servers without protocol v2 should be upgraded even if the semver string matches.
            if (protocolVersion < 2 && string.Equals(
                ServerDeploymentService.StripVersionSuffix(serverVersion),
                ServerDeploymentService.StripVersionSuffix(packageVersion),
                StringComparison.OrdinalIgnoreCase))
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.ServerOlder,
                    ServerFlavor = flavor,
                    ServerVersion = serverVersion,
                    ServerPid = pid,
                    ProtocolVersion = protocolVersion,
                    Details = $"运行中的中心 Server 为旧协议版本（v{serverVersion}, protocol={protocolVersion}），可自动升级到 v{packageVersion}"
                };
            }

            int cmp = ServerDeploymentService.CompareVersions(serverVersion, packageVersion);
            if (cmp == 0)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.Compatible,
                    ServerFlavor = flavor,
                    ServerVersion = serverVersion,
                    ServerPid = pid,
                    ProtocolVersion = protocolVersion,
                    Details = $"Sora Unity MCP Server v{serverVersion} 运行正常"
                };
            }

            if (cmp > 0)
            {
                return new ServerProbeResult
                {
                    Status = ServerProbeStatus.ServerNewer,
                    ServerFlavor = flavor,
                    ServerVersion = serverVersion,
                    ServerPid = pid,
                    ProtocolVersion = protocolVersion,
                    Details = $"共享中心 Server 版本较新（运行中 v{serverVersion}，当前包 v{packageVersion}），复用新版不降级"
                };
            }

            return new ServerProbeResult
            {
                Status = ServerProbeStatus.ServerOlder,
                ServerFlavor = flavor,
                ServerVersion = serverVersion,
                ServerPid = pid,
                ProtocolVersion = protocolVersion,
                Details = $"中心 Server 版本过旧（运行中 v{serverVersion}，当前包 v{packageVersion}），需升级重启"
            };
        }

        public bool IsLocalHttpServerRunning()
        {
            try
            {
                string httpUrl = HttpEndpointUtility.GetBaseUrl();
                if (!IsLocalUrl(httpUrl)) return false;
                var probe = ProbeServerHealth();
                return probe.IsSoraServerRunning;
            }
            catch
            {
                return false;
            }
        }

        public ServerVersionCheck CheckRunningServerVersion()
        {
            var probe = ProbeServerHealth();
            return probe.Status switch
            {
                ServerProbeStatus.Compatible => ServerVersionCheck.Compatible,
                ServerProbeStatus.ServerNewer => ServerVersionCheck.Compatible,
                ServerProbeStatus.ServerOlder => ServerVersionCheck.Mismatch,
                _ => ServerVersionCheck.Unknown
            };
        }

        public bool IsRunningServerOwnedByThisProject()
        {
            // In shared machine-wide runtime mode, any Sora Unity MCP server whose version is
            // strictly older than this package can be cleanly upgraded via authenticated shutdown.
            var probe = ProbeServerHealth();
            return probe.IsSoraServerRunning;
        }

        // ------------------------------------------------------------------
        // Start / Auto-Upgrade / Stop
        // ------------------------------------------------------------------
        public bool StartLocalHttpServer() => StartLocalHttpServerInternal(quiet: false);

        public bool StartLocalHttpServerQuiet() => StartLocalHttpServerInternal(quiet: true);

        private bool StartLocalHttpServerInternal(bool quiet)
        {
            Mutex mutex = null;
            bool lockTaken = false;
            try
            {
                try
                {
                    mutex = new Mutex(false, LaunchMutexName);
                    try { lockTaken = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
                    catch (AbandonedMutexException) { lockTaken = true; }
                }
                catch { lockTaken = false; }

                return StartLocalHttpServerLocked(quiet);
            }
            finally
            {
                if (lockTaken && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }

        private bool StartLocalHttpServerLocked(bool quiet)
        {
            var probe = ProbeServerHealth();
            if (probe.Status == ServerProbeStatus.Compatible)
            {
                McpLog.Info($"共享中心 MCP Server 已运行（v{probe.ServerVersion}），直接复用。");
                return true;
            }

            if (probe.Status == ServerProbeStatus.ServerNewer)
            {
                McpLog.Info(probe.Details);
                return true;
            }

            if (probe.Status == ServerProbeStatus.ForeignServer)
            {
                string httpUrl = HttpEndpointUtility.GetBaseUrl();
                string msg =
                    $"{probe.Details}。\n\n" +
                    $"当前地址：{httpUrl}\n" +
                    "Sora Unity MCP 不会终止或冒连其他服务。请在 Unity MCP 面板将 HTTP 地址修改为空闲端口（推荐默认 http://127.0.0.1:18080），或先停止占用该端口的进程。";
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("端口被其他服务占用", msg, "确定");
                }
                else
                {
                    McpLog.Warn(msg);
                }
                return false;
            }

            if (probe.Status == ServerProbeStatus.ServerOlder)
            {
                McpLog.Warn($"检测到旧版中心 Server（v{probe.ServerVersion}），正在自动平滑升级到 v{AssetPathUtility.GetPackageVersion()}...");
                if (!StopLocalHttpServerInternal(quiet: true, allowNonLocalUrl: true))
                {
                    McpLog.Warn("未能停止旧版中心 Server，本次暂继续复用现有 Server；如需立即升级请手动停止占用进程后重启。");
                    return true;
                }
            }

            if (!TryGetLocalHttpServerCommandParts(
                    out string fileName,
                    out string arguments,
                    out string displayCommand,
                    out string serverDirectory,
                    out string error))
            {
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("无法启动中心 MCP Server", error ?? "当前配置无法生成 Server 启动命令。", "确定");
                }
                else
                {
                    McpLog.Warn(error ?? "当前配置无法生成 Server 启动命令。");
                }
                return false;
            }

            AssetPathUtility.CleanLocalServerBuildArtifacts();

            // Always allow online initialization when .venv is missing (so first-time users get
            // zero-click setup even during automatic startup).
            bool venvMissing = !Directory.Exists(Path.Combine(serverDirectory, ".venv"));
            if (!TryEnsureServerDependencies(fileName, serverDirectory, allowOnlineInitialize: !quiet || venvMissing, out error))
            {
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("Server Runtime 未就绪", error, "确定");
                }
                else
                {
                    McpLog.Warn(error);
                }
                return false;
            }

            string baseUrl = HttpEndpointUtility.GetBaseUrl();
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
            {
                McpLog.Warn($"无效的 HTTP 地址: {baseUrl}");
                return false;
            }

            int port = uri.Port;
            var remaining = GetListeningProcessIdsForPort(port);
            if (remaining.Count > 0)
            {
                // Re-probe once in case a sibling Unity editor finished starting Sora Server while we prepared deps.
                var secondProbe = ProbeServerHealth();
                if (secondProbe.Status == ServerProbeStatus.Compatible || secondProbe.Status == ServerProbeStatus.ServerNewer)
                {
                    McpLog.Info($"共享中心 MCP Server 已就绪（v{secondProbe.ServerVersion}），直接复用。");
                    return true;
                }

                string message =
                    $"无法启动中心 MCP Server，端口 {port} 已被以下 PID 占用：{string.Join(", ", remaining)}\n\n" +
                    "请先停止占用端口的进程，或在 Unity MCP 面板修改 HTTP URL。";
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("端口已被占用", message, "确定");
                }
                else
                {
                    McpLog.Warn(message);
                }
                return false;
            }

            string instanceToken = Guid.NewGuid().ToString("N");
            string stateFilePath = GetSharedStateFilePath(port);
            string launchArguments =
                $"{arguments} --unity-instance-token {instanceToken} --state-file {QuoteArgument(stateFilePath)}";
            string launchCommand = $"{QuoteIfNeeded(fileName)} {launchArguments}";

            bool hideServerWindow = quiet || McpProjectSettings.ShouldHideServerWindow();
            bool shouldStart = hideServerWindow || EditorUtility.DisplayDialog(
                "启动本地 HTTP Server",
                $"即将以 HTTP 模式启动共享中心 MCP Server：\n\n{displayCommand}\n\n是否继续？",
                "启动 Server",
                "取消");

            if (!shouldStart) return false;

            try
            {
                DeleteSharedServerState(port);

                // Pre-write tentative state so other editors can discover token/dir immediately;
                // the Python server overwrites this file with its exact PID on startup.
                WriteSharedServerState(port, new SharedServerState
                {
                    Pid = 0,
                    Host = uri.Host,
                    Port = port,
                    Version = AssetPathUtility.GetPackageVersion(),
                    ServerFlavor = ExpectedServerFlavor,
                    ProtocolVersion = 2,
                    Token = instanceToken,
                    ServerDir = serverDirectory,
                    StartedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                });

                var startInfo = hideServerWindow
                    ? CreateDetachedHiddenProcessStartInfo(fileName, launchArguments, port)
                    : CreateTerminalProcessStartInfo(launchCommand, port);

                System.Diagnostics.Process.Start(startInfo);
                McpLog.Info($"已启动共享中心 MCP Server（{baseUrl}，日志：{GetSharedLaunchLogPath(port)}）。");
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Error($"启动中心 MCP Server 失败: {ex.Message}");
                if (!quiet)
                {
                    EditorUtility.DisplayDialog("启动失败", $"中心 MCP Server 启动失败：{ex.Message}", "确定");
                }
                return false;
            }
        }

        public bool StopLocalHttpServer() => StopLocalHttpServerInternal(quiet: false);

        public bool StopManagedLocalHttpServer() => StopLocalHttpServerInternal(quiet: true, allowNonLocalUrl: true);

        private bool StopLocalHttpServerInternal(bool quiet, int? portOverride = null, bool allowNonLocalUrl = false)
        {
            string httpUrl = HttpEndpointUtility.GetBaseUrl();
            if (!allowNonLocalUrl && !IsLocalUrl(httpUrl))
            {
                if (!quiet) McpLog.Warn("Cannot stop server: URL is not local.");
                return false;
            }

            try
            {
                int port = portOverride ?? new Uri(httpUrl).Port;
                if (port <= 0) return false;

                var probe = ProbeServerHealth();
                if (probe.Status == ServerProbeStatus.ForeignServer)
                {
                    if (!quiet)
                    {
                        McpLog.Warn($"拒绝停止端口 {port}：{probe.Details}。");
                    }
                    return false;
                }

                if (probe.Status == ServerProbeStatus.NotRunning && GetListeningProcessIdsForPort(port).Count == 0)
                {
                    DeleteSharedServerState(port);
                    if (!quiet) McpLog.Info($"端口 {port} 当前没有运行中的中心 Server。");
                    return false;
                }

                TryReadSharedServerState(port, out var state);

                // 1) Preferred path: authenticated loopback graceful shutdown via POST /admin/shutdown.
                if (state != null && !string.IsNullOrEmpty(state.Token))
                {
                    if (TryRequestGracefulShutdown(HttpEndpointUtility.GetLoopbackProbeBaseUrl(), state.Token))
                    {
                        if (WaitForPortFree(port, TimeSpan.FromSeconds(6)))
                        {
                            DeleteSharedServerState(port);
                            if (!quiet) McpLog.Info($"已优雅停止中心 MCP Server（端口 {port}）。");
                            return true;
                        }
                    }
                }

                // 2) Fallback: terminate verified Sora server PID (from /health pid or shared state or listening cmdline).
                var targetPids = new List<int>();
                if (probe.ServerPid.HasValue && probe.ServerPid.Value > 0)
                {
                    targetPids.Add(probe.ServerPid.Value);
                }
                if (state != null && state.Pid > 0 && !targetPids.Contains(state.Pid))
                {
                    targetPids.Add(state.Pid);
                }

                var listeners = GetListeningProcessIdsForPort(port);
                foreach (int listenerPid in listeners)
                {
                    if (listenerPid <= 0 || listenerPid == GetCurrentProcessIdSafe()) continue;
                    if (!targetPids.Contains(listenerPid) && LooksLikeSoraMcpServerProcess(listenerPid))
                    {
                        targetPids.Add(listenerPid);
                    }
                }

                bool anyTerminated = false;
                foreach (int pid in targetPids)
                {
                    if (pid <= 0 || pid == GetCurrentProcessIdSafe()) continue;
                    if (listeners.Count > 0 && !listeners.Contains(pid) && probe.ServerPid != pid) continue;
                    if (TerminateProcess(pid))
                    {
                        anyTerminated = true;
                    }
                }

                if (!anyTerminated)
                {
                    if (!quiet) McpLog.Warn($"无法停止端口 {port} 上的 Server（未找到可确认归属的 Sora Unity MCP 进程）。");
                    return false;
                }

                if (!WaitForPortFree(port, TimeSpan.FromSeconds(8)))
                {
                    if (!quiet) McpLog.Warn($"端口 {port} 仍在监听中，停止操作超时。");
                    return false;
                }

                DeleteSharedServerState(port);
                if (!quiet) McpLog.Info($"已停止中心 MCP Server（端口 {port}）。");
                return true;
            }
            catch (Exception ex)
            {
                if (!quiet) McpLog.Error($"停止中心 Server 失败: {ex.Message}");
                return false;
            }
        }

        private static bool TryRequestGracefulShutdown(string baseUrl, string token)
        {
            try
            {
                return Task.Run(async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/admin/shutdown");
                    req.Headers.Add("X-Unity-MCP-Token", token);
                    using var resp = await AdminHttpClient.SendAsync(req).ConfigureAwait(false);
                    return resp.IsSuccessStatusCode;
                }).GetAwaiter().GetResult();
            }
            catch
            {
                return false;
            }
        }

        private bool WaitForPortFree(int port, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (GetListeningProcessIdsForPort(port).Count == 0)
                {
                    return true;
                }
                Thread.Sleep(150);
            }
            return GetListeningProcessIdsForPort(port).Count == 0;
        }

        // ------------------------------------------------------------------
        // Command building & dependency verification
        // ------------------------------------------------------------------
        public bool TryGetLocalHttpServerCommand(out string command, out string error)
        {
            command = null;
            error = null;
            if (!TryGetLocalHttpServerCommandParts(out _, out _, out string displayCommand, out _, out error))
            {
                return false;
            }
            command = displayCommand;
            return true;
        }

        private bool TryGetLocalHttpServerCommandParts(
            out string fileName,
            out string arguments,
            out string displayCommand,
            out string serverDirectory,
            out string error)
        {
            fileName = null;
            arguments = null;
            displayCommand = null;
            serverDirectory = null;
            error = null;

            if (!McpProjectSettings.GetUseHttpTransport())
            {
                error = "HTTP 连接方式未启用。请先在 UnityMCP 面板中启用 HTTP 本机模式。";
                return false;
            }

            string httpUrl = HttpEndpointUtility.GetBaseUrl();
            if (!IsLocalUrl(httpUrl))
            {
                error = $"当前 HTTP 地址 ({httpUrl}) 不是本机地址。本地 Server 启动仅支持 127.0.0.1/localhost/0.0.0.0/::1。";
                return false;
            }

            string uvxPath = GetCachedUvxPath();
            if (string.IsNullOrEmpty(uvxPath))
            {
                error = "没有找到 uv/uvx。请安装 uv，或在高级设置中指定 uvx 路径。";
                return false;
            }

            string uvPath = BuildUvPathFromUvx(uvxPath);
            string packageName = "mcp-for-unity";

            serverDirectory = AssetPathUtility.GetLocalServerPath();
            if (string.IsNullOrWhiteSpace(serverDirectory))
            {
                serverDirectory = ServerDeploymentService.GetSharedServerPath();
            }

            bool isSharedTarget = McpConfigurationHelper.PathsEqual(serverDirectory, ServerDeploymentService.GetSharedServerPath());
            bool isProjectTarget = McpConfigurationHelper.PathsEqual(serverDirectory, ServerDeploymentService.GetProjectServerPath());

            if (isSharedTarget || isProjectTarget)
            {
                bool deployed = ServerDeploymentService.EnsureServerDeployed(
                    serverDirectory,
                    allowDowngrade: isProjectTarget,
                    out string deployMessage);
                if (!deployed)
                {
                    if (ServerDeploymentService.HasRunnableServer(serverDirectory))
                    {
                        McpLog.Warn($"MCP Server 同步失败，继续使用现有运行时：{deployMessage}");
                    }
                    else
                    {
                        error = deployMessage;
                        return false;
                    }
                }
            }

            if (!AssetPathUtility.TryGetPrivateServerSource(out _, out error))
            {
                return false;
            }

            string args = $"run --project {QuoteArgument(serverDirectory)} --frozen {packageName} --transport http --http-url {httpUrl}";
            fileName = uvPath;
            arguments = args;
            displayCommand = $"{QuoteIfNeeded(uvPath)} {args}";
            return true;
        }

        private bool TryEnsureServerDependencies(string uvPath, string serverDirectory, bool allowOnlineInitialize, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(uvPath))
            {
                error = "没有找到 uv。请安装 uv，或在高级设置中指定 uvx 路径。";
                return false;
            }

            if (TryVerifyServerDependenciesOffline(uvPath, serverDirectory, out error))
            {
                return true;
            }

            string wheelhouse = Path.Combine(serverDirectory, BundledWheelhouseRelativePath);
            string wheelhouseError;
            if (Directory.Exists(wheelhouse) && Directory.EnumerateFiles(wheelhouse, "*.whl").Any())
            {
                McpLog.Info($"检测到包内离线依赖，优先执行离线安装：{wheelhouse}");
                if (TryInstallServerDependenciesFromWheelhouse(uvPath, serverDirectory, wheelhouse, out wheelhouseError))
                {
                    if (TryVerifyServerDependenciesOffline(uvPath, serverDirectory, out error))
                    {
                        return true;
                    }

                    wheelhouseError = error;
                }
                else
                {
                    McpLog.Warn($"包内离线依赖安装失败，将尝试联网初始化：{wheelhouseError}");
                }
            }
            else
            {
                wheelhouseError = $"未找到包内离线依赖目录: {wheelhouse}";
            }

            if (!allowOnlineInitialize)
            {
                error =
                    "共享 MCP Server 的本地依赖不完整，且无法完成离线安装。\n\n" +
                    $"Server 目录: {serverDirectory}\n\n{wheelhouseError}";
                return false;
            }

            McpLog.Info($"正在联网初始化共享 MCP Server Python 运行时与依赖（最长等待 15 分钟）：{serverDirectory}");
            string initArgs = $"run --project {QuoteArgument(serverDirectory)} --frozen python -c {QuoteArgument("import fastmcp")}";
            if (!ExecuteUvCommand(uvPath, initArgs, OnlineDepInitTimeoutMs, out string initStdout, out string initStderr, serverDirectory))
            {
                string combinedInitOutput = string.Join(
                    Environment.NewLine,
                    new[] { initStderr, initStdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                if (string.IsNullOrWhiteSpace(combinedInitOutput))
                {
                    combinedInitOutput = "uv 初始化共享 MCP Server 超时或失败，未返回详细输出。";
                }

                error =
                    "共享 MCP Server 依赖初始化失败。请检查网络、uv 或镜像源配置（如 UV_DEFAULT_INDEX / UV_PYTHON_INSTALL_MIRROR）。\n\n" +
                    $"Server 目录: {serverDirectory}\n\n" +
                    $"包内离线依赖: {wheelhouseError}\n\n" +
                    combinedInitOutput;
                return false;
            }

            return TryVerifyServerDependenciesOffline(uvPath, serverDirectory, out error);
        }

        private bool TryInstallServerDependenciesFromWheelhouse(
            string uvPath,
            string serverDirectory,
            string wheelhouse,
            out string error)
        {
            error = null;
            string venvPath = Path.Combine(serverDirectory, ".venv");
            string venvPython = GetVirtualEnvironmentPythonPath(venvPath);

            if (!File.Exists(venvPython))
            {
                string venvArgs = $"venv --allow-existing {QuoteArgument(venvPath)}";
                if (!ExecuteUvCommand(uvPath, venvArgs, OnlineDepInitTimeoutMs, out string venvStdout, out string venvStderr, serverDirectory))
                {
                    error = BuildUvFailure("uv 创建虚拟环境失败", venvStdout, venvStderr);
                    return false;
                }

                if (!File.Exists(venvPython))
                {
                    error = $"uv 创建虚拟环境后未找到 Python: {venvPython}";
                    return false;
                }
            }

            // uv sync --frozen uses exact PyPI URLs in uv.lock and ignores --find-links.
            // uv pip install resolves locked versions directly from the bundled offline wheelhouse.
            string args =
                $"pip install --python {QuoteArgument(venvPython)} --offline " +
                $"--find-links {QuoteArgument(wheelhouse)} --no-progress -e {QuoteArgument(serverDirectory)}";

            if (ExecuteUvCommand(uvPath, args, OnlineDepInitTimeoutMs, out string stdout, out string stderr, serverDirectory))
            {
                return true;
            }

            error = BuildUvFailure("uv 离线安装失败", stdout, stderr);
            return false;
        }

        private static string GetVirtualEnvironmentPythonPath(string venvPath)
        {
            return IsWindows
                ? Path.Combine(venvPath, "Scripts", "python.exe")
                : Path.Combine(venvPath, "bin", "python");
        }

        private static string BuildUvFailure(string prefix, string stdout, string stderr)
        {
            string output = string.Join(
                Environment.NewLine,
                new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
            return string.IsNullOrWhiteSpace(output)
                ? $"{prefix}，但没有返回详细输出。"
                : $"{prefix}：\n\n{output}";
        }

        private bool TryVerifyServerDependenciesOffline(string uvPath, string serverDirectory, out string error)
        {
            error = null;
            string importStatement = string.Join("; ", RequiredServerPythonModules.Select(module => $"import {module}"));
            string args = $"run --project {QuoteArgument(serverDirectory)} --frozen --offline python -c {QuoteArgument(importStatement)}";

            if (ExecuteUvCommand(uvPath, args, OfflineDepCheckTimeoutMs, out string stdout, out string stderr))
            {
                return true;
            }

            string combinedOutput = string.Join(
                Environment.NewLine,
                new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
            if (string.IsNullOrWhiteSpace(combinedOutput))
            {
                combinedOutput = "uv 离线依赖检查失败。";
            }

            error =
                "共享 MCP Server 的本地 Python 依赖不完整。\n\n" +
                $"Server 目录: {serverDirectory}\n\n" +
                combinedOutput;
            return false;
        }

        // ------------------------------------------------------------------
        // Detached OS-level file-redirected process launch (zero managed pipes)
        // ------------------------------------------------------------------
        private System.Diagnostics.ProcessStartInfo CreateDetachedHiddenProcessStartInfo(string fileName, string arguments, int port)
        {
            string logPath = GetSharedLaunchLogPath(port);
            RotateLogIfOversized(logPath);
            string runStateDir = ServerDeploymentService.GetSharedRunStateDirectory();

            if (IsWindows)
            {
                // Write a clean .cmd wrapper with OS-level file redirection (< NUL >> log 2>&1).
                // Never use RedirectStandardOutput/Error pipes owned by Unity's reloadable AppDomain!
                string scriptPath = Path.Combine(runStateDir, $"launch-server-{port}.cmd");
                string scriptBody =
                    "@echo off\r\n" +
                    "chcp 65001 > NUL 2>&1\r\n" +
                    "set \"UV_LINK_MODE=copy\"\r\n" +
                    $"\"{fileName}\" {arguments} < NUL >> \"{logPath}\" 2>&1\r\n";
                File.WriteAllText(scriptPath, scriptBody, new UTF8Encoding(false));

                return new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"\"{scriptPath}\"\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                    WorkingDirectory = runStateDir
                };
            }

            string shScriptPath = Path.Combine(runStateDir, $"launch-server-{port}.sh");
            string shBody =
                "#!/bin/sh\n" +
                "export UV_LINK_MODE=copy\n" +
                $"exec \"{fileName}\" {arguments} </dev/null >>\"{logPath}\" 2>&1\n";
            File.WriteAllText(shScriptPath, shBody, new UTF8Encoding(false));
            ExecPath.TryRun("/bin/chmod", $"+x \"{shScriptPath}\"", runStateDir, out _, out _, 3000);

            return new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = $"\"{shScriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                WorkingDirectory = runStateDir
            };
        }

        private System.Diagnostics.ProcessStartInfo CreateTerminalProcessStartInfo(string command, int port)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("Command cannot be empty", nameof(command));

            command = command.Replace("\r", "").Replace("\n", "");
            string scriptsDir = ServerDeploymentService.GetSharedRunStateDirectory();

            if (IsOSX)
            {
                string scriptPath = Path.Combine(scriptsDir, $"mcp-terminal-{port}.command");
                File.WriteAllText(scriptPath, $"#!/bin/bash\nset -e\nexport UV_LINK_MODE=copy\nclear\n{command}\n");
                ExecPath.TryRun("/bin/chmod", $"+x \"{scriptPath}\"", scriptsDir, out _, out _, 3000);
                return new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    Arguments = $"-a Terminal \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }

            if (IsWindows)
            {
                string scriptPath = Path.Combine(scriptsDir, $"mcp-terminal-{port}.cmd");
                File.WriteAllText(
                    scriptPath,
                    "@echo off\r\n" +
                    "chcp 65001 > NUL 2>&1\r\n" +
                    "set \"UV_LINK_MODE=copy\"\r\n" +
                    "cls\r\n" +
                    command + "\r\n",
                    new UTF8Encoding(false));
                return new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c start \"Sora Unity MCP Server ({port})\" cmd.exe /k \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }

            string escaped = command.Replace("'", "'\\''");
            string bashCmdArgs = $"bash -c \"'UV_LINK_MODE=copy {escaped}; exec bash'\"";
            return new System.Diagnostics.ProcessStartInfo
            {
                FileName = "xterm",
                Arguments = $"-hold -e {bashCmdArgs}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        // ------------------------------------------------------------------
        // Port & process inspection (no wmic; thread-safe)
        // ------------------------------------------------------------------
        private List<int> GetListeningProcessIdsForPort(int port)
        {
            var results = new List<int>();
            try
            {
                string workingDir = GetCachedWorkingDirectory();
                if (IsWindows)
                {
                    ExecPath.TryRun("netstat.exe", "-ano", workingDir, out string stdout, out _);
                    if (!string.IsNullOrEmpty(stdout))
                    {
                        string portSuffix = $":{port}";
                        var lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (string line in lines)
                        {
                            if (line.Contains("LISTENING") && line.Contains(portSuffix))
                            {
                                var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 5 && parts[1].EndsWith(portSuffix, StringComparison.Ordinal)
                                    && int.TryParse(parts[parts.Length - 1], out int pid))
                                {
                                    results.Add(pid);
                                }
                            }
                        }
                    }
                }
                else
                {
                    string lsofPath = File.Exists("/usr/sbin/lsof") ? "/usr/sbin/lsof" : "lsof";
                    if (ExecPath.TryRun(lsofPath, $"-nP -iTCP:{port} -sTCP:LISTEN -t", workingDir, out string stdout, out _)
                        && !string.IsNullOrWhiteSpace(stdout))
                    {
                        foreach (string pidStr in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (int.TryParse(pidStr.Trim(), out int pid)) results.Add(pid);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"检查端口 {port} 占用时异常: {ex.Message}");
            }
            return results.Distinct().ToList();
        }

        private bool TryGetProcessCommandLine(int pid, out string commandLine)
        {
            commandLine = null;
            if (pid <= 0) return false;
            try
            {
                string workingDir = GetCachedWorkingDirectory();
                bool ok;
                if (IsWindows)
                {
                    string ps = "(Get-CimInstance Win32_Process -Filter 'ProcessId=" + pid + "').CommandLine";
                    ok = ExecPath.TryRun("powershell", $"-NoProfile -Command \"{ps}\"", workingDir, out commandLine, out _, 5000);
                }
                else
                {
                    string psPath = File.Exists("/bin/ps") ? "/bin/ps" : "ps";
                    ok = ExecPath.TryRun(psPath, $"-p {pid} -ww -o args=", workingDir, out commandLine, out _, 5000);
                }
                commandLine = commandLine?.Trim();
                return ok && !string.IsNullOrEmpty(commandLine);
            }
            catch
            {
                commandLine = null;
                return false;
            }
        }

        private bool LooksLikeSoraMcpServerProcess(int pid)
        {
            if (!TryGetProcessCommandLine(pid, out string cmdLine)) return false;
            string lower = cmdLine.ToLowerInvariant();
            bool hasStateOrDir = lower.Contains("soraunitymcp")
                || lower.Contains("mcpforunityserver")
                || lower.Contains("--state-file");
            bool hasEntrypoint = lower.Contains("mcp-for-unity") || lower.Contains("mcpforunityserver");
            // Never mistake upstream CoplayDev uvx (`--from mcpforunityserver==...`) for Sora's managed server.
            bool isUpstreamUvx = lower.Contains("mcpforunityserver==") || lower.Contains("--project-scoped-tools");
            return hasEntrypoint && hasStateOrDir && !isUpstreamUvx;
        }

        private bool TerminateProcess(int pid)
        {
            try
            {
                string workingDir = GetCachedWorkingDirectory();
                if (IsWindows)
                {
                    bool ok = ExecPath.TryRun("taskkill", $"/PID {pid} /T", workingDir, out _, out _);
                    if (!ok) ok = ExecPath.TryRun("taskkill", $"/F /PID {pid} /T", workingDir, out _, out _);
                    return ok;
                }

                string killPath = File.Exists("/bin/kill") ? "/bin/kill" : "kill";
                ExecPath.TryRun(killPath, $"-15 {pid}", workingDir, out _, out _);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    if (!ProcessExistsUnix(pid)) return true;
                    Thread.Sleep(100);
                }
                ExecPath.TryRun(killPath, $"-9 {pid}", workingDir, out _, out _);
                return !ProcessExistsUnix(pid);
            }
            catch (Exception ex)
            {
                McpLog.Error($"终止进程 {pid} 失败: {ex.Message}");
                return false;
            }
        }

        private bool ProcessExistsUnix(int pid)
        {
            try
            {
                string psPath = File.Exists("/bin/ps") ? "/bin/ps" : "ps";
                ExecPath.TryRun(psPath, $"-p {pid} -o pid=", GetCachedWorkingDirectory(), out string stdout, out _, 2000);
                return !string.IsNullOrWhiteSpace(stdout) && stdout.Any(char.IsDigit);
            }
            catch
            {
                return true;
            }
        }

        private static int GetCurrentProcessIdSafe()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().Id; }
            catch { return -1; }
        }

        public bool IsLocalUrl() => IsLocalUrl(HttpEndpointUtility.GetBaseUrl());

        private static bool IsLocalUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            try
            {
                var uri = new Uri(url);
                string host = uri.Host.ToLowerInvariant();
                return host == "localhost" || host == "127.0.0.1" || host == "0.0.0.0" || host == "::1";
            }
            catch
            {
                return false;
            }
        }

        public bool CanStartLocalServer() => McpProjectSettings.GetUseHttpTransport() && IsLocalUrl();
    }
}
