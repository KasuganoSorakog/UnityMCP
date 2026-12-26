using System.Threading.Tasks;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Classification of the local HTTP endpoint probed via GET /health (+ legacy diagnostics fallback).
    /// </summary>
    public enum ServerProbeStatus
    {
        /// <summary>Nothing is accepting HTTP connections on the configured port.</summary>
        NotRunning,
        /// <summary>A Sora Unity MCP server is running and matches this package version.</summary>
        Compatible,
        /// <summary>A Sora Unity MCP server is running with a strictly newer version (reuse, never downgrade).</summary>
        ServerNewer,
        /// <summary>A Sora Unity MCP server is running with an older version (eligible for seamless auto-upgrade).</summary>
        ServerOlder,
        /// <summary>A non-Sora server (e.g., upstream CoplayDev unity-mcp or another local web service) occupies this port.</summary>
        ForeignServer,
        /// <summary>Probe timed out or server is still initializing.</summary>
        Unknown
    }

    public sealed class ServerProbeResult
    {
        public ServerProbeStatus Status { get; set; } = ServerProbeStatus.NotRunning;
        public string ServerFlavor { get; set; }
        public string ServerVersion { get; set; }
        public int? ServerPid { get; set; }
        public int ProtocolVersion { get; set; }
        public string Details { get; set; }

        public bool IsSoraServerRunning =>
            Status == ServerProbeStatus.Compatible
            || Status == ServerProbeStatus.ServerNewer
            || Status == ServerProbeStatus.ServerOlder;
    }

    /// <summary>
    /// Interface for server management operations.
    /// </summary>
    public interface IServerManagementService
    {
        bool ClearUvxCache();
        bool StartLocalHttpServer();
        bool StartLocalHttpServerQuiet();
        bool StopLocalHttpServer();
        bool StopManagedLocalHttpServer();
        bool IsLocalHttpServerRunning();
        ServerVersionCheck CheckRunningServerVersion();
        ServerProbeResult ProbeServerHealth();
        Task<ServerProbeResult> ProbeServerHealthAsync();
        bool IsRunningServerOwnedByThisProject();
        bool TryGetLocalHttpServerCommand(out string command, out string error);
        bool IsLocalUrl();
        bool CanStartLocalServer();
    }
}
