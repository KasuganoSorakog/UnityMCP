using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using UnityEditor;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Handles graceful HTTP/WebSocket bridge teardown before Domain Reload and
    /// resilient automatic reconnection afterward using project-scoped runtime state.
    /// </summary>
    [InitializeOnLoad]
    internal static class HttpBridgeReloadHandler
    {
        private static readonly SynchronizationContext EditorSynchronizationContext;
        private static readonly int[] ReloadRetryDelaysMs = { 500, 1500, 3000, 5000, 8000, 10000 };

        static HttpBridgeReloadHandler()
        {
            EditorSynchronizationContext = SynchronizationContext.Current;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterAssemblyReload;

            // Warm up all main-thread-only caches before any background task runs.
            ServerManagementService.WarmupMainThreadCache();
        }

        internal static bool BatchModeBlocked()
        {
            return UnityEngine.Application.isBatchMode &&
                   string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH"));
        }

        private static void OnBeforeAssemblyReload()
        {
            if (BatchModeBlocked())
            {
                return;
            }

            try
            {
                var transport = MCPServiceLocator.TransportManager;
                bool shouldResume = transport.IsRunning(TransportMode.Http);

                if (shouldResume)
                {
                    McpProjectRuntimeState.SetResumeHttpAfterReload(true);
                    if (McpProjectSettings.GetAutoReconnect())
                    {
                        McpProjectRuntimeState.SetManualReconnectRequired(false);
                    }
                    else
                    {
                        McpProjectRuntimeState.SetManualReconnectRequired(true);
                    }
                }
                else
                {
                    McpProjectRuntimeState.SetResumeHttpAfterReload(false);
                }

                if (shouldResume)
                {
                    RuntimeSamplingService.CompleteForDomainReload();
                    try { TransportCommandDispatcher.CancelAllPending("domain_reload"); } catch { }

                    // Inform the central server this disconnect is an expected domain reload so
                    // incoming AI tool calls briefly wait instead of failing immediately.
                    var stopTask = transport.StopAsync(TransportMode.Http, "domain_reload");
                    try { stopTask.Wait(TimeSpan.FromMilliseconds(900)); } catch { }
                    stopTask.ContinueWith(t =>
                    {
                        if (t.IsFaulted && t.Exception != null)
                        {
                            McpLog.Warn($"Error stopping MCP bridge before reload: {t.Exception.GetBaseException().Message}");
                        }
                    }, TaskScheduler.Default);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to evaluate HTTP bridge reload state: {ex.Message}");
            }
        }

        internal static bool IsSuperseded()
        {
            return McpProjectRuntimeState.GetSuperseded();
        }

        private static void OnAfterAssemblyReload()
        {
            if (BatchModeBlocked())
            {
                return;
            }

            if (IsSuperseded())
            {
                McpLog.Warn("本工程 Session 已被同一工程的另一个 Unity 实例顶替（同项目多开？），跳过域重载后的自动重连，请在 MCP 面板手动连接。");
                return;
            }

            bool useHttp = McpProjectSettings.GetUseHttpTransport();
            bool resume = useHttp && McpProjectRuntimeState.ConsumeResumeHttpAfterReload();
            if (!resume)
            {
                return;
            }

            if (!McpProjectSettings.GetAutoReconnect())
            {
                McpLog.Warn("HTTP MCP bridge stopped for domain reload; 自动重连未开启，请在 MCP 面板手动连接。");
                return;
            }

            McpProjectRuntimeState.SetManualReconnectRequired(false);
            _ = StartHttpAfterReloadAsync();
        }

        private static async Task StartHttpAfterReloadAsync()
        {
            try
            {
                var settings = McpProjectSettings.Load();
                bool allowLaunch = settings.CentralServerEnabled && settings.CentralServerAutoStart;
                const int maxConnectAttempts = 10;
                int attempt = 0;

                while (attempt < maxConnectAttempts)
                {
                    if (IsSuperseded() || !McpProjectSettings.GetAutoReconnect())
                    {
                        return;
                    }

                    // Do not burn retry attempts while Unity is still compiling or importing assets.
                    if (!CentralServerAutoConnect.IsEditorReadyForAutoConnect())
                    {
                        await Task.Delay(1000);
                        continue;
                    }

                    if (MCPServiceLocator.TransportManager.IsRunning(TransportMode.Http))
                    {
                        RunOnEditorThread(MCPForUnityEditorWindow.RequestHealthVerification);
                        return;
                    }

                    attempt++;
                    if (settings.CentralServerEnabled)
                    {
                        bool ready = await CentralServerAutoConnect.EnsureServerReadyWithVersionCheckAsync(allowLaunch: allowLaunch);
                        if (!ready)
                        {
                            int delay = ReloadRetryDelaysMs[Math.Min(attempt - 1, ReloadRetryDelaysMs.Length - 1)];
                            await Task.Delay(delay);
                            continue;
                        }
                    }

                    bool started = await MCPServiceLocator.TransportManager.StartAsync(TransportMode.Http);
                    if (started)
                    {
                        McpLog.Info("UnityMCP 域重载后已自动恢复 Session 连接。");
                        RunOnEditorThread(MCPForUnityEditorWindow.RequestHealthVerification);
                        return;
                    }

                    int retryDelay = ReloadRetryDelaysMs[Math.Min(attempt - 1, ReloadRetryDelaysMs.Length - 1)];
                    await Task.Delay(retryDelay);
                }

                McpLog.Warn("HTTP MCP bridge 域重载后多次自动重连未成功，请在 MCP 面板检查连接状态或手动连接。");
            }
            catch (Exception ex)
            {
                McpLog.Error($"HTTP MCP bridge 自动重连异常：{ex.Message}");
            }
        }

        private static void RunOnEditorThread(Action action)
        {
            if (action == null) return;
            if (EditorSynchronizationContext != null)
            {
                EditorSynchronizationContext.Post(_ => action(), null);
                return;
            }
            action();
        }
    }

    [InitializeOnLoad]
    internal static class CentralServerAutoConnect
    {
        private const int MaxConnectAttempts = 20;
        private const int InitialDelayMs = 800;
        private const int CompileWaitPollMs = 1000;
        private const int RetryDelayMs = 2000;
        private const int ServerReadyPollMs = 500;
        private const int ServerReadyTimeoutMs = 40000;

        private static bool running;

        static CentralServerAutoConnect()
        {
            EditorApplication.delayCall += () => _ = TryAutoConnectAsync();
        }

        private static async Task TryAutoConnectAsync()
        {
            if (HttpBridgeReloadHandler.BatchModeBlocked())
            {
                return;
            }

            if (HttpBridgeReloadHandler.IsSuperseded())
            {
                McpLog.Warn("UnityMCP 自动连接已跳过：本工程 Session 已被同工程另一实例顶替（同项目多开？），需在 MCP 面板手动连接。");
                return;
            }

            if (running)
            {
                return;
            }
            running = true;

            try
            {
                await Task.Delay(InitialDelayMs);

                var settings = McpProjectSettings.Load();
                if (!settings.CentralServerEnabled || !settings.CentralServerAutoStart || !settings.AutoConnect)
                {
                    return;
                }

                if (!settings.AutoReconnect && McpProjectRuntimeState.GetManualReconnectRequired())
                {
                    McpLog.Warn("UnityMCP 自动连接已跳过：上次连接因 reload/断线停止且未开启自动重连，请在 MCP 面板手动连接。");
                    return;
                }

                if (!settings.UseHttpTransport || !string.Equals(settings.HttpTransportScope, "local", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                int connectAttempts = 0;
                while (connectAttempts < MaxConnectAttempts)
                {
                    if (HttpBridgeReloadHandler.IsSuperseded())
                    {
                        return;
                    }

                    // Large VR projects routinely spend 60-150s compiling or importing assets on open.
                    // Wait for editor readiness WITHOUT consuming connection attempt budget.
                    if (!IsEditorReadyForAutoConnect())
                    {
                        await Task.Delay(CompileWaitPollMs);
                        continue;
                    }

                    if (MCPServiceLocator.TransportManager.IsRunning(TransportMode.Http))
                    {
                        McpLog.Info("UnityMCP Session 已连接，跳过自动连接。");
                        return;
                    }

                    connectAttempts++;
                    bool serverReady = await EnsureServerReadyWithVersionCheckAsync(allowLaunch: true);
                    if (!serverReady)
                    {
                        // Stop retrying immediately if a ForeignServer occupies the port (user must change port or stop it).
                        var latestProbe = await MCPServiceLocator.Server.ProbeServerHealthAsync();
                        if (latestProbe.Status == ServerProbeStatus.ForeignServer)
                        {
                            McpLog.Warn($"UnityMCP 自动连接已中止：{latestProbe.Details}。请更换端口或停止冲突服务后重试。");
                            return;
                        }

                        if (connectAttempts < MaxConnectAttempts)
                        {
                            await Task.Delay(RetryDelayMs);
                        }
                        continue;
                    }

                    bool connected = await MCPServiceLocator.TransportManager.StartAsync(TransportMode.Http);
                    if (connected)
                    {
                        McpLog.Info("UnityMCP 已在项目加载完成后自动连接 Session。");
                        MCPForUnityEditorWindow.RequestHealthVerification();
                        return;
                    }

                    if (connectAttempts < MaxConnectAttempts)
                    {
                        await Task.Delay(RetryDelayMs);
                    }
                }

                McpLog.Warn("UnityMCP 自动连接超时：中心 Server 未就绪或 Session 建立失败。");
            }
            catch (Exception ex)
            {
                McpLog.Warn($"UnityMCP 自动连接失败：{ex.Message}");
            }
            finally
            {
                running = false;
            }
        }

        /// <summary>
        /// Flavor-aware health probe + automatic upgrade of older Sora servers + wait-for-ready.
        /// Never downgrades a newer Sora server and never connects to or kills a ForeignServer.
        /// </summary>
        internal static async Task<bool> EnsureServerReadyWithVersionCheckAsync(bool allowLaunch)
        {
            var probe = await MCPServiceLocator.Server.ProbeServerHealthAsync();

            if (probe.Status == ServerProbeStatus.Compatible)
            {
                return true;
            }

            if (probe.Status == ServerProbeStatus.ServerNewer)
            {
                McpLog.Info(probe.Details);
                return true;
            }

            if (probe.Status == ServerProbeStatus.ForeignServer)
            {
                McpLog.Warn($"端口冲突（拒绝假连接）：{probe.Details}");
                return false;
            }

            if (probe.Status == ServerProbeStatus.Unknown)
            {
                // Server may still be starting up; wait briefly before deciding.
                return await WaitForServerReadyAsync(TimeSpan.FromSeconds(8));
            }

            // NotRunning or ServerOlder:
            if (probe.Status == ServerProbeStatus.NotRunning && !allowLaunch)
            {
                return false;
            }

            // StartLocalHttpServerQuiet is thread-safe and handles cross-process locking,
            // auto-upgrading older Sora servers, shared deployment, and detached launch.
            bool launchRequested = await Task.Run(() => MCPServiceLocator.Server.StartLocalHttpServerQuiet());
            if (!launchRequested)
            {
                return false;
            }

            return await WaitForServerReadyAsync();
        }

        internal static bool IsEditorReadyForAutoConnect()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                return false;
            }

            try
            {
                var pipeline = Type.GetType("UnityEditor.Compilation.CompilationPipeline, UnityEditor");
                var prop = pipeline?.GetProperty("isCompiling", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (prop != null && (bool)prop.GetValue(null))
                {
                    return false;
                }
            }
            catch { }

            return true;
        }

        internal static async Task<bool> WaitForServerReadyAsync(TimeSpan? timeoutOverride = null)
        {
            int timeoutMs = timeoutOverride.HasValue
                ? (int)timeoutOverride.Value.TotalMilliseconds
                : ServerReadyTimeoutMs;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                var probe = await MCPServiceLocator.Server.ProbeServerHealthAsync();
                if (probe.Status == ServerProbeStatus.Compatible || probe.Status == ServerProbeStatus.ServerNewer)
                {
                    return true;
                }
                if (probe.Status == ServerProbeStatus.ForeignServer)
                {
                    return false;
                }

                await Task.Delay(ServerReadyPollMs);
            }

            var finalProbe = await MCPServiceLocator.Server.ProbeServerHealthAsync();
            return finalProbe.Status == ServerProbeStatus.Compatible
                || finalProbe.Status == ServerProbeStatus.ServerNewer;
        }
    }
}
