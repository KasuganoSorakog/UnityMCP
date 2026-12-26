import argparse
import asyncio
from contextlib import asynccontextmanager
import hmac
import json
import logging
import os
import socket
import sys
import time
from datetime import datetime, timezone
from typing import AsyncIterator, Any
from urllib.parse import urlparse

# Workaround for environments where tool signature evaluation runs with a globals
# dict that does not include common `typing` names (e.g. when annotations are strings
# and evaluated via `eval()` during schema generation).
# Making these names available in builtins avoids `NameError: Annotated/Literal/... is not defined`.
try:  # pragma: no cover - startup safety guard
    import builtins
    import typing as _typing

    _typing_names = (
        "Annotated",
        "Literal",
        "Any",
        "Union",
        "Optional",
        "Dict",
        "List",
        "Tuple",
        "Set",
        "FrozenSet",
    )
    for _name in _typing_names:
        if not hasattr(builtins, _name) and hasattr(_typing, _name):
            # type: ignore[attr-defined]
            setattr(builtins, _name, getattr(_typing, _name))
except Exception:
    pass

from fastmcp import FastMCP
from core.logging_config import configure_server_logging
from starlette.requests import Request
from starlette.responses import JSONResponse
from starlette.routing import WebSocketRoute

from core.config import config
from services.custom_tool_service import CustomToolService
from transport.plugin_hub import PluginHub
from transport.plugin_registry import PluginRegistry
from services.state.connection_journal import ConnectionJournal
from services.resources import register_all_resources
from core.telemetry import get_package_version
from services.tools import register_all_tools
from transport.legacy.unity_connection import get_unity_connection_pool, UnityConnectionPool
from transport.unity_instance_middleware import (
    UnityInstanceMiddleware,
    get_unity_instance_middleware
)

# Configure logging using settings from config
logging.basicConfig(
    level=getattr(logging, config.log_level),
    format=config.log_format,
    stream=None,  # None -> defaults to sys.stderr; avoid stdout used by MCP stdio
    force=True    # Ensure our handler replaces any prior stdout handlers
)
logger = logging.getLogger("mcp-for-unity-server")

# Also write logs to a rotating file so logs are available when launched via stdio
try:
    configure_server_logging(logger, config.log_format, getattr(logging, config.log_level))
except Exception as exc:
    # Never let logging setup break startup
    logger.debug("Failed to configure main logger file handler", exc_info=exc)
# Quieten noisy third-party loggers to avoid clutter during stdio handshake
for noisy in ("httpx", "urllib3", "mcp.server.lowlevel.server"):
    try:
        logging.getLogger(noisy).setLevel(
            max(logging.WARNING, getattr(logging, config.log_level)))
        logging.getLogger(noisy).propagate = False
    except Exception:
        pass

# Global connection pool
_unity_connection_pool: UnityConnectionPool | None = None
_plugin_registry: PluginRegistry | None = None

# In-memory custom tool service initialized after MCP construction
custom_tool_service: CustomToolService | None = None


@asynccontextmanager
async def server_lifespan(server: FastMCP) -> AsyncIterator[dict[str, Any]]:
    """Handle server startup and shutdown."""
    global _unity_connection_pool
    logger.info("MCP for Unity Server starting up")

    # Register custom tool management endpoints with FastMCP
    # Routes are declared globally below after FastMCP initialization

    # Note: When using HTTP transport, FastMCP handles the HTTP server
    # Tool registration will be handled through FastMCP endpoints
    enable_http_server = os.environ.get(
        "UNITY_MCP_ENABLE_HTTP_SERVER", "").lower() in ("1", "true", "yes", "on")
    if enable_http_server:
        http_host = os.environ.get("UNITY_MCP_HTTP_HOST", "127.0.0.1")
        http_port = int(os.environ.get("UNITY_MCP_HTTP_PORT", "18080"))
        logger.info(
            f"HTTP tool registry will be available on http://{http_host}:{http_port}")

    global _plugin_registry
    if _plugin_registry is None:
        _plugin_registry = PluginRegistry(journal=ConnectionJournal())
        loop = asyncio.get_running_loop()
        PluginHub.configure(_plugin_registry, loop)
    # Start the stale-session sweeper (idempotent; harmless in stdio mode
    # where the registry simply stays empty).
    PluginHub.start_session_sweeper()

    try:
        skip_connect = os.environ.get(
            "UNITY_MCP_SKIP_STARTUP_CONNECT", "").lower() in ("1", "true", "yes", "on")
        if skip_connect:
            logger.info(
                "Skipping Unity connection on startup (UNITY_MCP_SKIP_STARTUP_CONNECT=1)")
        else:
            # Initialize connection pool and discover instances
            _unity_connection_pool = get_unity_connection_pool()
            instances = _unity_connection_pool.discover_all_instances()

            if instances:
                logger.info(
                    f"Discovered {len(instances)} Unity instance(s): {[i.id for i in instances]}")

                # Try to connect to default instance
                try:
                    _unity_connection_pool.get_connection()
                    logger.info(
                        "Connected to default Unity instance on startup")
                except Exception as e:
                    logger.warning(
                        f"Could not connect to default Unity instance: {e}")
            else:
                logger.warning("No Unity instances found on startup")

    except ConnectionError as e:
        logger.warning(f"Could not connect to Unity on startup: {e}")
    except Exception as e:
        logger.warning(f"Unexpected error connecting to Unity on startup: {e}")

    try:
        # Yield shared state for lifespan consumers (e.g., middleware)
        yield {
            "pool": _unity_connection_pool,
            "plugin_registry": _plugin_registry,
        }
    finally:
        await PluginHub.stop_session_sweeper()
        if _plugin_registry is not None:
            _plugin_registry.close_journal()
        if _unity_connection_pool:
            _unity_connection_pool.disconnect_all()
        logger.info("MCP for Unity Server shut down")

# Initialize MCP server
mcp = FastMCP(
    name="mcp-for-unity-server",
    version=get_package_version(),
    lifespan=server_lifespan,
    instructions="""
This server provides tools to interact with the Unity Game Engine Editor.

I have a dynamic tool system. Always check the mcpforunity://custom-tools resource first to see what special capabilities are available for the current project.

Targeting Unity instances:
- Use the resource mcpforunity://instances to list active Unity sessions (Name@hash).
- When multiple instances are connected, the server automatically matches your client's workspace root when available; otherwise call set_active_instance with the exact Name@hash, or pass unity_instance="Name@hash" explicitly on any tool call.
- If a Unity Editor is reloading its domain, calls briefly wait for reconnection automatically. If an Editor was closed (`unity_editor_closed`), do not blindly retry — switch to another online instance or ask the user to reopen that project.

Health, leases and long operations:
- Call `health` once at the start of a session instead of probing with "hello": it reports project paths, package/server version skew, compilation and Play state, command queues, write leases and recent disconnect reasons per instance.
- Single write tool calls automatically acquire a call-scoped lock (released immediately when the call completes so reconnecting HTTP/hub clients never self-lock). Before performing a multi-step mutation workflow on a shared project, call `claim_instance(action="claim", owner="task name")` and release it when done. Blocked writes return `unity_instance_busy` with the holder; read-only tools always work.
- `manage_editor(action="play"|"stop", wait_for_completion=true)` waits for the state change to land. If the request is cut off by a client timeout or a domain reload, query it with `manage_editor(action="operation_status", operation_id=...)` — never re-send play/stop.
- `sample_runtime` only samples an existing Play session and never enters Play itself. If Play exits or Unity reloads, it returns `partial=true`; fetch the saved frames later with `action="result"` and the returned `sample_id`.
- Screenshots (`capture_view`, `manage_scene(action="screenshot")`) are written to `<project>/Library/MCPScreenshots/` and returned as absolute paths. They are not imported into `Assets/`. Read the returned file before claiming a capture succeeded.
- Read probe output with `read_console(filter_text="[Probe]", since_timestamp=<time Play started>)` plus `types` and paging, instead of pulling the whole console. `since_timestamp` is served from an in-editor timestamped mirror, so it only covers logs after the last domain reload (`coverage_start_utc` / `possibly_incomplete` say how far back it reaches). `regex` (max 200 chars, 1s per-match guard) is supported on `read_console` and `manage_asset(action="search")`.

Important Workflows:

Resources vs Tools:
- Use RESOURCES to read editor state (editor_state, project_info, project_tags, tests, etc)
- Use TOOLS to perform actions and mutations (manage_editor for play mode control, tag/layer management, etc)
- Always check related resources before modifying the engine state with tools

Script Management:
- After creating or modifying scripts (by your own tools or the `manage_script` tool) use `read_console` to check for compilation errors before proceeding
- Only after successful compilation can new components/types be used
- You can poll the `editor_state` resource's `compilation.is_compiling` and
  `compilation.is_domain_reload_pending` fields to check whether a domain reload is done

Scene Setup:
- Always include a Camera and main Light (Directional Light) in new scenes
- Create prefabs with `manage_asset` for reusable GameObjects
- Use `manage_scene` to load, save, and query scene information

Path Conventions:
- Unless specified otherwise, all paths are relative to the project's `Assets/` folder
- Use forward slashes (/) in paths for cross-platform compatibility

Console Monitoring:
- Check `read_console` regularly to catch errors, warnings, and compilation status
- Filter by log type (Error, Warning, Log) to focus on specific issues

Menu Items:
- Use `execute_menu_item` when you have read the menu items resource
- This lets you interact with Unity's menu system and third-party tools

Payload sizing & paging (important):
- Many Unity queries can return very large JSON. Prefer **paged + summary-first** calls.
- `manage_scene(action="get_hierarchy")`:
  - Use `page_size` + `cursor` and follow `next_cursor` until null.
  - `page_size` is **items per page**; recommended starting point: **50**.
- `mcpforunity://scene/gameobject/{instanceID}/components`:
  - Start with `include_properties=false` (metadata-only) and small `page_size` (e.g. **10-25**).
  - Only request `include_properties=true` when needed; keep `page_size` small (e.g. **3-10**) to bound payloads.
- `manage_asset(action="search")`:
  - Use paging (`page_size`, `page_number`) and keep `page_size` modest (e.g. **25-50**) to avoid token-heavy responses.
  - Keep `generate_preview=false` unless you explicitly need thumbnails (previews may include large base64 payloads).
"""
)

SERVER_FLAVOR = "sora-unity-mcp"
PROTOCOL_VERSION = 2
DEFAULT_HTTP_HOST = "127.0.0.1"
DEFAULT_HTTP_PORT = 18080
DEFAULT_HTTP_URL = f"http://{DEFAULT_HTTP_HOST}:{DEFAULT_HTTP_PORT}"

_active_uvicorn_server: Any = None
_server_runtime_info: dict[str, Any] = {
    "host": DEFAULT_HTTP_HOST,
    "port": DEFAULT_HTTP_PORT,
    "server_dir": None,
}

custom_tool_service = CustomToolService(mcp)


@mcp.custom_route("/health", methods=["GET"])
async def health_http(_: Request) -> JSONResponse:
    return JSONResponse({
        "status": "healthy",
        "server_flavor": SERVER_FLAVOR,
        "version": get_package_version(),
        "protocol_version": PROTOCOL_VERSION,
        "pid": os.getpid(),
        "host": _server_runtime_info.get("host"),
        "port": _server_runtime_info.get("port"),
        "timestamp": time.time(),
        "message": "Sora MCP for Unity server is running",
    })


@mcp.custom_route("/admin/shutdown", methods=["POST"])
async def admin_shutdown_route(request: Request) -> JSONResponse:
    client_host = (request.client.host if request.client else "").strip().lower()
    if client_host not in {"127.0.0.1", "::1", "localhost"}:
        return JSONResponse(
            {"success": False, "error": "Shutdown is restricted to loopback clients."},
            status_code=403,
        )
    expected_token = os.environ.get("UNITY_MCP_INSTANCE_TOKEN", "").strip()
    provided_token = (request.headers.get("X-Unity-MCP-Token") or "").strip()
    if not expected_token or not provided_token or not hmac.compare_digest(provided_token, expected_token):
        return JSONResponse(
            {"success": False, "error": "Invalid or missing shutdown token."},
            status_code=403,
        )
    server = _active_uvicorn_server
    if server is None:
        return JSONResponse(
            {"success": False, "error": "HTTP server controller is unavailable."},
            status_code=503,
        )
    logger.info("Received authenticated loopback shutdown request; stopping server gracefully")
    server.should_exit = True
    return JSONResponse({"success": True, "status": "shutting_down", "pid": os.getpid()})


@mcp.custom_route("/plugin/sessions", methods=["GET"])
async def plugin_sessions_route(_: Request) -> JSONResponse:
    data = await PluginHub.get_sessions()
    return JSONResponse(data.model_dump())


@mcp.custom_route("/plugin/diagnostics", methods=["GET"])
async def plugin_diagnostics_route(_: Request) -> JSONResponse:
    data = await PluginHub.get_diagnostics(server_version=get_package_version())
    data["server_flavor"] = SERVER_FLAVOR
    data["protocol_version"] = PROTOCOL_VERSION
    data["pid"] = os.getpid()
    data["timestamp"] = time.time()
    return JSONResponse(data)


# Initialize and register middleware for session-based Unity instance routing
# Using the singleton getter ensures we use the same instance everywhere
unity_middleware = get_unity_instance_middleware()
mcp.add_middleware(unity_middleware)
logger.info("Registered Unity instance middleware for session-based routing")

# Mount plugin websocket hub at /hub/plugin when HTTP transport is active
existing_routes = [
    route for route in mcp._get_additional_http_routes()
    if isinstance(route, WebSocketRoute) and route.path == "/hub/plugin"
]
if not existing_routes:
    mcp._additional_http_routes.append(
        WebSocketRoute("/hub/plugin", PluginHub))

# Register all tools
register_all_tools(mcp)

# Register all resources
register_all_resources(mcp)


_LOOPBACK_HOSTS = frozenset({"localhost", "127.0.0.1", "::1"})


def _warn_if_remote_host(host: str | None) -> None:
    """Warn when the unauthenticated plugin hub binds off-loopback.

    Remote binding is an explicit opt-in feature, so this only warns.
    """
    normalized = (host or "").strip().lower()
    if not normalized or normalized in _LOOPBACK_HOSTS:
        return
    logger.warning(
        "MCP for Unity Server 绑定到非 loopback 地址 %s：/hub/plugin WebSocket hub 无认证，"
        "局域网内任意客户端可注册伪造工程会话并接收/执行 Unity 命令，请仅在受信网络使用。",
        host,
    )


def _create_loopback_sockets(host: str, port: int) -> list[socket.socket] | None:
    """Bind both IPv4 127.0.0.1 and (best-effort) IPv6 ::1 for loopback hosts.

    Prevents Windows IPv4/IPv6 localhost split-brain where Unity connects to ::1
    while an AI client connects to 127.0.0.1 (or hits another process bound to
    the opposite stack). Returns None for non-loopback hosts so uvicorn binds
    normally.
    """
    normalized = (host or "").strip().lower()
    if normalized not in _LOOPBACK_HOSTS:
        return None

    sockets: list[socket.socket] = []
    # 1) IPv4 127.0.0.1 is mandatory for loopback mode.
    sock_v4 = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        if os.name != "nt":
            sock_v4.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        elif hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            sock_v4.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        sock_v4.bind(("127.0.0.1", port))
        sock_v4.listen(2048)
        sock_v4.setblocking(False)
        sockets.append(sock_v4)
    except Exception:
        sock_v4.close()
        raise

    # 2) Best-effort IPv6 ::1 so clients resolving localhost -> ::1 connect with 0ms delay.
    if socket.has_ipv6:
        sock_v6 = socket.socket(socket.AF_INET6, socket.SOCK_STREAM)
        try:
            sock_v6.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
            if os.name != "nt":
                sock_v6.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            elif hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                sock_v6.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            sock_v6.bind(("::1", port))
            sock_v6.listen(2048)
            sock_v6.setblocking(False)
            sockets.append(sock_v6)
        except OSError as exc:
            sock_v6.close()
            logger.debug("Optional IPv6 loopback [::1]:%s bind skipped: %s", port, exc)
        except Exception:
            sock_v6.close()

    return sockets


def _install_windows_proactor_exception_filter(loop: asyncio.AbstractEventLoop) -> None:
    """Suppress noisy benign WinError 10054 tracebacks when HTTP clients drop abruptly."""
    if sys.platform != "win32":
        return
    default_handler = loop.get_exception_handler()

    def _handler(target_loop: asyncio.AbstractEventLoop, context: dict[str, Any]) -> None:
        exc = context.get("exception")
        message = str(context.get("message") or "")
        if (
            isinstance(exc, ConnectionResetError)
            and getattr(exc, "winerror", None) == 10054
            and "_call_connection_lost" in message
        ):
            return
        if default_handler is not None:
            default_handler(target_loop, context)
        else:
            target_loop.default_exception_handler(context)

    loop.set_exception_handler(_handler)


def _write_state_file(state_file: str, host: str, port: int, token: str | None) -> None:
    state_dir = os.path.dirname(state_file)
    if state_dir:
        os.makedirs(state_dir, exist_ok=True)
    payload = {
        "pid": os.getpid(),
        "host": host,
        "port": port,
        "version": get_package_version(),
        "server_flavor": SERVER_FLAVOR,
        "protocol_version": PROTOCOL_VERSION,
        "token": token or "",
        "started_utc": datetime.now(timezone.utc).isoformat(),
    }
    tmp_path = f"{state_file}.{os.getpid()}.tmp"
    with open(tmp_path, "w", encoding="utf-8") as handle:
        json.dump(payload, handle, indent=2)
    os.replace(tmp_path, state_file)


def _remove_state_file_if_owned(state_file: str | None) -> None:
    if not state_file:
        return
    try:
        if not os.path.exists(state_file):
            return
        with open(state_file, "r", encoding="utf-8") as handle:
            data = json.load(handle)
        if isinstance(data, dict) and data.get("pid") == os.getpid():
            os.remove(state_file)
    except Exception:
        pass


def _run_http_server(host: str, port: int) -> None:
    global _active_uvicorn_server
    import uvicorn

    app = mcp.http_app(transport="http")
    sockets = _create_loopback_sockets(host, port)
    bind_host = DEFAULT_HTTP_HOST if host.strip().lower() in _LOOPBACK_HOSTS else host
    uvicorn_cfg = uvicorn.Config(
        app,
        host=bind_host,
        port=port,
        ws_max_size=64 * 1024 * 1024,
        ws_ping_interval=25.0,
        ws_ping_timeout=35.0,
    )
    server = uvicorn.Server(uvicorn_cfg)
    _active_uvicorn_server = server

    async def _serve() -> None:
        _install_windows_proactor_exception_filter(asyncio.get_running_loop())
        await server.serve(sockets=sockets)

    try:
        asyncio.run(_serve())
    finally:
        _active_uvicorn_server = None
        if sockets:
            for sock in sockets:
                try:
                    sock.close()
                except Exception:
                    pass


def main():
    """Entry point for uvx and console scripts."""
    parser = argparse.ArgumentParser(
        description="MCP for Unity Server",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="""
Environment Variables:
  UNITY_MCP_DEFAULT_INSTANCE   Default Unity instance to target (project name, hash, or 'Name@hash')
  UNITY_MCP_SKIP_STARTUP_CONNECT   Skip initial Unity connection attempt (set to 1/true/yes/on)
  UNITY_MCP_TRANSPORT   Transport protocol: stdio or http (default: stdio)
  UNITY_MCP_HTTP_URL   HTTP server URL (default: http://127.0.0.1:18080)
  UNITY_MCP_HTTP_HOST   HTTP server host (overrides URL host)
  UNITY_MCP_HTTP_PORT   HTTP server port (overrides URL port)

Examples:
  # Use specific Unity project as default
  python -m src.server --default-instance "MyProject"

  # Start with HTTP transport
  python -m src.server --transport http --http-url http://127.0.0.1:18080

  # Start with stdio transport (default)
  python -m src.server --transport stdio

  # Use environment variable for transport
  UNITY_MCP_TRANSPORT=http UNITY_MCP_HTTP_URL=http://127.0.0.1:18080 python -m src.server
        """
    )
    parser.add_argument(
        "--default-instance",
        type=str,
        metavar="INSTANCE",
        help="Default Unity instance to target (project name, hash, or 'Name@hash'). "
             "Overrides UNITY_MCP_DEFAULT_INSTANCE environment variable."
    )
    parser.add_argument(
        "--transport",
        type=str,
        choices=["stdio", "http"],
        default="stdio",
        help="Transport protocol to use: stdio or http (default: stdio). "
             "Overrides UNITY_MCP_TRANSPORT environment variable."
    )
    parser.add_argument(
        "--http-url",
        type=str,
        default=DEFAULT_HTTP_URL,
        metavar="URL",
        help=f"HTTP server URL (default: {DEFAULT_HTTP_URL}). "
             "Can also set via UNITY_MCP_HTTP_URL environment variable."
    )
    parser.add_argument(
        "--http-host",
        type=str,
        default=None,
        metavar="HOST",
        help="HTTP server host (overrides URL host). "
             "Overrides UNITY_MCP_HTTP_HOST environment variable."
    )
    parser.add_argument(
        "--http-port",
        type=int,
        default=None,
        metavar="PORT",
        help="HTTP server port (overrides URL port). "
             "Overrides UNITY_MCP_HTTP_PORT environment variable."
    )
    parser.add_argument(
        "--unity-instance-token",
        type=str,
        default=None,
        metavar="TOKEN",
        help="Optional per-launch token set by Unity for deterministic lifecycle management. "
             "Used by Unity to validate it is stopping the correct process."
    )
    parser.add_argument(
        "--pidfile",
        type=str,
        default=None,
        metavar="PATH",
        help="Optional path where the server will write its PID on startup. "
             "Used by Unity to stop the exact process it launched when running in a terminal."
    )
    parser.add_argument(
        "--state-file",
        type=str,
        default=None,
        metavar="PATH",
        help="Optional JSON file path where the server writes machine-wide runtime metadata "
             "(PID, port, version, flavor, shutdown token) for cross-project upgrades."
    )

    args = parser.parse_args()

    # Set environment variables from command line args
    if args.default_instance:
        os.environ["UNITY_MCP_DEFAULT_INSTANCE"] = args.default_instance
        logger.info(
            f"Using default Unity instance from command-line: {args.default_instance}")

    # Set transport mode
    transport_mode = args.transport or os.environ.get(
        "UNITY_MCP_TRANSPORT", "stdio")
    os.environ["UNITY_MCP_TRANSPORT"] = transport_mode
    logger.info(f"Transport mode: {transport_mode}")

    http_url = os.environ.get("UNITY_MCP_HTTP_URL", args.http_url)
    parsed_url = urlparse(http_url)

    # Allow individual host/port to override URL components
    http_host = args.http_host or os.environ.get(
        "UNITY_MCP_HTTP_HOST") or parsed_url.hostname or DEFAULT_HTTP_HOST
    http_port = args.http_port or (int(os.environ.get("UNITY_MCP_HTTP_PORT")) if os.environ.get(
        "UNITY_MCP_HTTP_PORT") else None) or parsed_url.port or DEFAULT_HTTP_PORT

    os.environ["UNITY_MCP_HTTP_HOST"] = http_host
    os.environ["UNITY_MCP_HTTP_PORT"] = str(http_port)

    # Optional lifecycle handshake for Unity-managed launches
    if args.unity_instance_token:
        os.environ["UNITY_MCP_INSTANCE_TOKEN"] = args.unity_instance_token
    if args.pidfile:
        try:
            pid_dir = os.path.dirname(args.pidfile)
            if pid_dir:
                os.makedirs(pid_dir, exist_ok=True)
            with open(args.pidfile, "w", encoding="ascii") as f:
                f.write(str(os.getpid()))
        except Exception as exc:
            logger.warning(
                "Failed to write pidfile '%s': %s", args.pidfile, exc)

    if args.http_url != DEFAULT_HTTP_URL:
        logger.info(f"HTTP URL set to: {http_url}")
    if args.http_host:
        logger.info(f"HTTP host override: {http_host}")
    if args.http_port:
        logger.info(f"HTTP port override: {http_port}")

    # Determine transport mode
    if transport_mode == 'http':
        host = http_host
        port = http_port
        _server_runtime_info["host"] = DEFAULT_HTTP_HOST if host.strip().lower() in _LOOPBACK_HOSTS else host
        _server_runtime_info["port"] = port
        if args.state_file:
            try:
                _write_state_file(
                    args.state_file,
                    _server_runtime_info["host"],
                    port,
                    args.unity_instance_token or os.environ.get("UNITY_MCP_INSTANCE_TOKEN"),
                )
            except Exception as exc:
                logger.warning("Failed to write state file '%s': %s", args.state_file, exc)
        _warn_if_remote_host(host)
        logger.info(f"Starting FastMCP with HTTP transport on {host}:{port}")
        try:
            _run_http_server(host, port)
        finally:
            _remove_state_file_if_owned(args.state_file)
    else:
        # Use stdio transport for traditional MCP
        logger.info("Starting FastMCP with stdio transport")
        mcp.run(transport='stdio')


# Run the server
if __name__ == "__main__":
    main()
