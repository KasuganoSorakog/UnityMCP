from __future__ import annotations

import asyncio
import json
import os
import socket
import sys
import unittest
from types import SimpleNamespace
from unittest.mock import patch


def _import_real_transport():
    for module_name in (
        "core.config",
        "models.models",
        "transport.plugin_hub",
        "transport.unity_instance_middleware",
    ):
        mod = sys.modules.get(module_name)
        if mod is not None and not getattr(mod, "__file__", None):
            sys.modules.pop(module_name, None)
    from transport.models import RegisterMessage
    from transport.plugin_hub import PluginHub
    from transport.plugin_registry import PluginRegistry
    from transport.unity_instance_middleware import UnityInstanceMiddleware
    return RegisterMessage, PluginHub, PluginRegistry, UnityInstanceMiddleware


class _FakeWebSocket:
    def __init__(self):
        self.sent: list[dict] = []
        self.closed_codes: list[int] = []

    async def send_json(self, payload):
        self.sent.append(payload)

    async def close(self, code=1000):
        self.closed_codes.append(code)


class _StateContext(SimpleNamespace):
    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.state = {}

    def set_state(self, key, value):
        self.state[key] = value

    def get_state(self, key):
        return self.state.get(key)


class StabilityHardeningHubTests(unittest.IsolatedAsyncioTestCase):
    @classmethod
    def setUpClass(cls):
        (
            cls.RegisterMessage,
            cls.PluginHub,
            cls.PluginRegistry,
            cls.UnityInstanceMiddleware,
        ) = _import_real_transport()

    async def asyncSetUp(self):
        self.registry = self.PluginRegistry()
        self.PluginHub.configure(self.registry, asyncio.get_running_loop())
        self.PluginHub._connections = {}
        self.PluginHub._pending = {}
        self.hub = self.PluginHub.__new__(self.PluginHub)

    async def asyncTearDown(self):
        await self.PluginHub.stop_session_sweeper()
        self.PluginHub._connections = {}
        self.PluginHub._pending = {}

    async def test_bidirectional_pong_ack_and_unregistered_session_invalid(self):
        ws = _FakeWebSocket()
        await self.hub._handle_register(
            ws,
            self.RegisterMessage(
                project_name="ProjectA",
                project_hash="aaaa1111bbbb2222",
                project_path="F:/ProjectA",
            ),
        )
        sid = await self.registry.get_session_id_by_hash("aaaa1111bbbb2222")
        ws.sent.clear()

        await self.hub.on_receive(
            ws,
            {"type": "pong", "session_id": sid, "seq": 7, "expect_ack": True},
        )
        self.assertEqual(len(ws.sent), 1)
        self.assertEqual(ws.sent[0]["type"], "pong_ack")
        self.assertEqual(ws.sent[0]["session_id"], sid)
        self.assertEqual(ws.sent[0]["seq"], 7)
        self.assertTrue(ws.sent[0]["alive"])

        stranger = _FakeWebSocket()
        await self.hub.on_receive(
            stranger,
            {"type": "pong", "session_id": "dead-sid", "seq": 9, "expect_ack": True},
        )
        self.assertEqual(len(stranger.sent), 1)
        self.assertEqual(stranger.sent[0]["type"], "session_invalid")
        self.assertEqual(stranger.sent[0]["seq"], 9)

    async def test_goodbye_records_domain_reload_and_wait_for_reconnect_succeeds(self):
        old_ws = _FakeWebSocket()
        await self.hub._handle_register(
            old_ws,
            self.RegisterMessage(
                project_name="YueMaHuChenVR",
                project_hash="1111222233334444",
                project_path="F:/YueMaHuChenVR",
            ),
        )
        sid = await self.registry.get_session_id_by_hash("1111222233334444")
        await self.hub.on_receive(
            old_ws,
            {"type": "goodbye", "session_id": sid, "reason": "domain_reload"},
        )
        await self.hub.on_disconnect(old_ws, 1000)

        disconnected = await self.registry.get_disconnected("1111222233334444")
        self.assertIsNotNone(disconnected)
        self.assertEqual(disconnected.last_disconnect_reason, "domain_reload")

        async def reconnect_soon():
            await asyncio.sleep(0.05)
            new_ws = _FakeWebSocket()
            await self.hub._handle_register(
                new_ws,
                self.RegisterMessage(
                    project_name="YueMaHuChenVR",
                    project_hash="1111222233334444",
                    project_path="F:/YueMaHuChenVR",
                ),
            )

        reconnector = asyncio.create_task(reconnect_soon())
        try:
            recovered_sid = await self.PluginHub.wait_for_reconnect(
                "YueMaHuChenVR@1111222233334444",
                timeout_s=2.0,
            )
            self.assertIsNotNone(recovered_sid)
            self.assertNotEqual(recovered_sid, sid)
        finally:
            await reconnector

    async def test_editor_shutdown_fails_fast_with_online_instances(self):
        ws_a = _FakeWebSocket()
        ws_b = _FakeWebSocket()
        await self.hub._handle_register(
            ws_a,
            self.RegisterMessage(
                project_name="ProjectA",
                project_hash="aaaa111122223333",
                project_path="F:/ProjectA",
            ),
        )
        await self.hub._handle_register(
            ws_b,
            self.RegisterMessage(
                project_name="ProjectB",
                project_hash="bbbb111122223333",
                project_path="F:/ProjectB",
            ),
        )
        sid_a = await self.registry.get_session_id_by_hash("aaaa111122223333")
        await self.hub.on_receive(
            ws_a,
            {"type": "goodbye", "session_id": sid_a, "reason": "editor_shutdown"},
        )
        await self.hub.on_disconnect(ws_a, 1000)

        loop = asyncio.get_running_loop()
        started = loop.time()
        resp = await self.PluginHub.send_command_for_instance(
            "ProjectA@aaaa111122223333", "manage_scene", {"action": "get_active"}
        )
        elapsed = loop.time() - started

        self.assertLess(elapsed, 1.0)
        self.assertFalse(resp["success"])
        self.assertEqual(resp["code"], "unity_editor_closed")
        self.assertFalse(resp["retryable"])
        self.assertEqual(resp["hint"], "select_instance")
        online = resp["data"]["online_instances"]
        self.assertEqual([item["instance"] for item in online], ["ProjectB@bbbb111122223333"])

    async def test_workspace_matching_auto_selects_among_multiple_projects(self):
        ws_a = _FakeWebSocket()
        ws_b = _FakeWebSocket()
        await self.hub._handle_register(
            ws_a,
            self.RegisterMessage(
                project_name="WZRY_VR",
                project_hash="aaaa000011112222",
                project_path=r"F:\WZRY_VR",
            ),
        )
        await self.hub._handle_register(
            ws_b,
            self.RegisterMessage(
                project_name="YueMaHuChenVR",
                project_hash="bbbb000011112222",
                project_path=r"F:\YueMaHuChenVR",
            ),
        )

        # Case-insensitive + slash-normalized + subdirectory match.
        matches = await self.PluginHub.match_sessions_by_workspace(["f:/yuemahuchenvr/Assets/SoraTools"])
        self.assertEqual(matches, ["YueMaHuChenVR@bbbb000011112222"])

        middleware = self.UnityInstanceMiddleware()
        middleware._is_http_transport = lambda: True

        async def fake_list_roots():
            return SimpleNamespace(roots=[SimpleNamespace(uri="file:///F:/WZRY_VR")])

        ctx = _StateContext(
            client_id="paseo-client",
            session_id="s-1",
            request_context=None,
            session=SimpleNamespace(list_roots=fake_list_roots),
        )
        with patch("transport.unity_instance_middleware.PluginHub", self.PluginHub):
            selected = await middleware._maybe_autoselect_instance(ctx)
        self.assertEqual(selected, "WZRY_VR@aaaa000011112222")

    async def test_explicit_unity_instance_bypasses_stale_stored_selection(self):
        ws_b = _FakeWebSocket()
        await self.hub._handle_register(
            ws_b,
            self.RegisterMessage(
                project_name="ProjectB",
                project_hash="bbbb000011112222",
                project_path="F:/ProjectB",
            ),
        )
        middleware = self.UnityInstanceMiddleware()
        middleware._is_http_transport = lambda: True
        ctx = _StateContext(client_id="client-x", session_id=None, request_context=None)
        middleware.set_active_instance(ctx, "DeadProject@dead0000dead0000")

        context = SimpleNamespace(
            fastmcp_context=ctx,
            message=SimpleNamespace(
                name="manage_scene",
                arguments={"action": "get_active", "unity_instance": "ProjectB@bbbb000011112222"},
            ),
        )
        with patch("transport.unity_instance_middleware.PluginHub", self.PluginHub):
            await middleware._inject_unity_instance(context)
        self.assertEqual(ctx.state["unity_instance"], "ProjectB@bbbb000011112222")

    async def test_auto_selected_shutdown_project_switches_cleanly_to_remaining_project(self):
        ws_a = _FakeWebSocket()
        ws_b = _FakeWebSocket()
        await self.hub._handle_register(
            ws_a,
            self.RegisterMessage(project_name="ProjectA", project_hash="aaaa111111111111", project_path="F:/A"),
        )
        middleware = self.UnityInstanceMiddleware()
        middleware._is_http_transport = lambda: True
        ctx = _StateContext(client_id="client-auto", session_id=None, request_context=None)

        with patch("transport.unity_instance_middleware.PluginHub", self.PluginHub):
            # Auto-select sole ProjectA.
            await middleware._inject_unity_instance(
                SimpleNamespace(fastmcp_context=ctx, message=SimpleNamespace(name="manage_scene", arguments={}))
            )
            self.assertEqual(middleware.get_active_instance(ctx), "ProjectA@aaaa111111111111")

            # Close ProjectA cleanly and open ProjectB.
            sid_a = await self.registry.get_session_id_by_hash("aaaa111111111111")
            await self.hub.on_receive(ws_a, {"type": "goodbye", "session_id": sid_a, "reason": "editor_shutdown"})
            await self.hub.on_disconnect(ws_a, 1000)
            await self.hub._handle_register(
                ws_b,
                self.RegisterMessage(project_name="ProjectB", project_hash="bbbb222222222222", project_path="F:/B"),
            )

            # Next call transparently clears auto-selected closed ProjectA and binds ProjectB.
            await middleware._inject_unity_instance(
                SimpleNamespace(fastmcp_context=ctx, message=SimpleNamespace(name="manage_scene", arguments={}))
            )
            self.assertEqual(ctx.state["unity_instance"], "ProjectB@bbbb222222222222")

    async def test_stateless_client_without_session_key_can_still_execute_write_tool(self):
        ws = _FakeWebSocket()
        await self.hub._handle_register(
            ws,
            self.RegisterMessage(project_name="ProjectA", project_hash="aaaa111111111111", project_path="F:/A"),
        )
        middleware = self.UnityInstanceMiddleware()
        middleware._is_http_transport = lambda: True
        ctx = _StateContext(client_id=None, session_id=None, request_context=None)
        context = SimpleNamespace(
            fastmcp_context=ctx,
            message=SimpleNamespace(name="manage_scene", arguments={"action": "save"}),
        )

        async def call_next(_):
            return {"success": True}

        with patch("transport.unity_instance_middleware.PluginHub", self.PluginHub):
            res = await middleware.on_call_tool(context, call_next)
        self.assertEqual(res, {"success": True})


class MainServerEndpointsAndSocketsTests(unittest.IsolatedAsyncioTestCase):
    @classmethod
    def setUpClass(cls):
        for module_name in (
            "core.config",
            "models.models",
            "transport.plugin_hub",
        ):
            sys.modules.pop(module_name, None)
        import main as main_module
        cls.main = main_module

    async def test_health_endpoint_reports_sora_flavor_and_version(self):
        resp = await self.main.health_http(None)
        body = json.loads(resp.body.decode("utf-8"))
        self.assertEqual(body["status"], "healthy")
        self.assertEqual(body["server_flavor"], "sora-unity-mcp")
        self.assertEqual(body["protocol_version"], 2)
        self.assertEqual(body["pid"], os.getpid())
        self.assertTrue(body["version"])

    async def test_admin_shutdown_requires_loopback_and_valid_token(self):
        fake_server = SimpleNamespace(should_exit=False)
        req_bad_host = SimpleNamespace(
            client=SimpleNamespace(host="192.168.1.5"),
            headers={"X-Unity-MCP-Token": "secret-token"},
        )
        req_bad_token = SimpleNamespace(
            client=SimpleNamespace(host="127.0.0.1"),
            headers={"X-Unity-MCP-Token": "wrong"},
        )
        req_ok = SimpleNamespace(
            client=SimpleNamespace(host="127.0.0.1"),
            headers={"X-Unity-MCP-Token": "secret-token"},
        )
        with patch.dict(os.environ, {"UNITY_MCP_INSTANCE_TOKEN": "secret-token"}), patch.object(
            self.main, "_active_uvicorn_server", fake_server
        ):
            self.assertEqual((await self.main.admin_shutdown_route(req_bad_host)).status_code, 403)
            self.assertFalse(fake_server.should_exit)
            self.assertEqual((await self.main.admin_shutdown_route(req_bad_token)).status_code, 403)
            self.assertFalse(fake_server.should_exit)
            ok_resp = await self.main.admin_shutdown_route(req_ok)
            self.assertEqual(ok_resp.status_code, 200)
            self.assertTrue(fake_server.should_exit)

    def test_create_loopback_sockets_binds_ipv4_and_optional_ipv6(self):
        # Probe an ephemeral free port first.
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
        probe.close()

        sockets = self.main._create_loopback_sockets("localhost", port)
        try:
            self.assertIsNotNone(sockets)
            self.assertGreaterEqual(len(sockets), 1)
            self.assertEqual(sockets[0].family, socket.AF_INET)
            self.assertEqual(sockets[0].getsockname()[0], "127.0.0.1")
        finally:
            for sock in sockets or ():
                sock.close()

        self.assertIsNone(self.main._create_loopback_sockets("0.0.0.0", port))


if __name__ == "__main__":
    unittest.main()
