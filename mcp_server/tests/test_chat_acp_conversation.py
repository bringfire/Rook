from __future__ import annotations

import asyncio
import json
import ntpath
import os
import platform
import sys
import uuid
import threading
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace

import pytest
from acp import PROTOCOL_VERSION
from acp.schema import ImageContentBlock, PromptResponse, TextContentBlock

from rook.agent.chat import acp_conversation
from rook.agent.chat.acp_client import RookChatAcpClient
from rook.agent.chat.acp_images import ValidatedImage
from rook.agent.chat.acp_conversation import (
    REBOUND_DOCUMENT_NOTICE,
    ActivePromptSupervisor,
    AcpConversationManager,
    CloseResult,
    ConversationBusy,
    ConversationNotOpen,
    CreateConversationRequest,
    DirectAcpProcessFactory,
    InvalidPrompt,
    PromptInput,
    PromptResult,
    ReopenConversationRequest,
)
from rook.agent.chat.acp_presentation import PresentationCache, ProjectedEvent, PromptGeneration
from rook.agent.chat.acp_process import InitializedAcp, RetirementResult
from rook.agent.chat.acp_storage import (
    AssociationStore,
    DocumentChangeNotSaved,
    OpenClaim,
    RookBinding,
    SessionRecoveryRequired,
    SessionUnavailable,
)
from rook.agent.chat.prime_runtime import PrimeLaunchError, PrimeRuntimeContract, RuntimeUnavailable
from rook.runtime_paths import AcpDataPaths, RuntimePaths


@pytest.mark.asyncio
@pytest.mark.skipif(os.name != 'nt', reason='Windows storage admission')
@pytest.mark.parametrize('reopen', [False, True])
@pytest.mark.parametrize('commit', ['c2055d6aff5891b918a24accf584a76852676445', 'dacbeab26b705e7d07b55ae6f8cd3e95ceb5458b'])
async def test_privacy_refusal_releases_prechild_claim(tmp_path, monkeypatch, reopen, commit):
    from .test_chat_configuration_storage import storage, set_acl
    s = storage()
    contract = replace(_contract(tmp_path), compatibility_patch_commit=commit)
    paths = _paths(tmp_path)
    data = tmp_path / 'data'
    provisional = AssociationStore(paths).reserve_provisional(binding=_binding(), runtime_id=contract.runtime_id,
        working_directory=tmp_path, requested_model=None, requested_reasoning=None)
    prepared = DirectAcpProcessFactory({'ROOK_DATA_DIR':str(data)}).prepare(contract, provisional, reopen)
    root = data / 'prime-config'
    assert not root.exists()  # launch preparation is pure
    root.mkdir()
    sid = s._Windows().user_sid
    set_acl(root, f'D:P(A;OICI;FA;;;{sid})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;FR;;;WD)')
    called = []
    async def forbidden(*args, **kwargs):
        called.append(True)
        raise AssertionError('privacy refusal must precede SDK acquisition')
    monkeypatch.setattr('rook.agent.chat.acp_conversation.OwnedAcpProcess.start', forbidden)
    claim = OpenClaim.acquire(paths.claims_root, provisional.session_path)
    with pytest.raises(s.ConfigurationStorageRefused):
        await prepared.start(claim, launch_generation=1)
    assert not called and not claim.path.exists()
    assert root.exists()


@pytest.mark.asyncio
@pytest.mark.parametrize("reopen", [False, True])
@pytest.mark.parametrize("schema_version", [1, 2])
async def test_other_settings_set_aside_are_named_in_the_chat_and_nothing_starts(
    tmp_path, monkeypatch, schema_version, reopen
):
    from aiohttp.test_utils import TestClient, TestServer
    from rook.agent.chat import server
    from rook.agent.chat.configuration_storage import admit_configuration_storage

    data = tmp_path / "data"
    data.mkdir()
    config = data / "prime-config"
    admit_configuration_storage(config)
    config.mkdir(exist_ok=True)
    kept = config / f".models-{'a' * 32}.0.old"
    for path, port in ((config / "models.json", 11434), (kept, 1234)):
        path.write_text(json.dumps({"providers": {"p": {"baseUrl": f"http://localhost:{port}/v1"}}}), encoding="utf-8")

    launched = []

    async def launch(*args, **kwargs):
        launched.append(True)
        raise RuntimeError("stop here")

    monkeypatch.setattr("rook.agent.chat.acp_conversation.OwnedAcpProcess.start", launch)
    daemon = SimpleNamespace(data_root=data, ensure_running=launch, register_exit_callback=lambda _callback: None)
    contract = replace(
        _contract(tmp_path),
        schema_version=schema_version,
        compatibility_patch_commit="c2055d6aff5891b918a24accf584a76852676445",
    )
    paths = _paths(tmp_path)
    route = ""
    if reopen:
        earlier = AcpConversationManager(
            AssociationStore(paths), FakeRuntimeCatalog(contract), FakeProcessFactory(), PresentationCache(paths.presentation_root)
        )
        view = await earlier.create(CreateConversationRequest(_binding(), str(tmp_path), None, None))
        await (await earlier.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())).result_task
        await earlier.close(view.conversation_id)
        route = f"/{view.conversation_id}/reopen"
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(contract),
        DirectAcpProcessFactory({"ROOK_DATA_DIR": str(data)}, daemon_manager=daemon),
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
    )
    binding = _binding()
    client = TestClient(TestServer(server.create_chat_app(manager, expected_nonce="set-aside")))
    await client.start_server()
    try:
        response = await client.post(
            "/agent/chat/conversations" + route,
            json={
                **({} if reopen else {"profile": binding.profile}),
                "hostGenerationId": binding.host_generation_id,
                "documentSerialNumber": binding.rhino_document_serial,
                "routeProcessId": binding.route_process_id,
            },
            headers={"X-Rook-Session": "set-aside"},
        )
        error = (await response.json())["error"]
    finally:
        await client.close()
    assert not launched
    # The panel shows this message in the conversation.
    assert (response.status, error["code"]) == (409, "settings_set_aside")
    assert kept.name in error["message"] and str(config) in error["message"]
    assert not list(paths.claims_root.glob("*"))


def test_settings_that_could_not_be_checked_are_explained_in_the_chat(tmp_path):
    from rook.agent.chat import server
    from rook.agent.chat.local_replay import SettingsNotChecked

    response = server._exception_response(SettingsNotChecked("It is in use.", tmp_path))
    error = json.loads(response.text)["error"]
    assert (response.status, error["code"]) == (409, "settings_not_checked")
    assert str(tmp_path) in error["message"]


def _paths(tmp_path: Path) -> AcpDataPaths:
    runtime = RuntimePaths(
        mode="dev",
        install_root=tmp_path / "app",
        data_root=tmp_path / "data",
        logs_root=tmp_path / "logs",
        runtime_root=tmp_path,
        mcp_server_dir=tmp_path / "app/mcp_server",
        repo_root=tmp_path / "app",
    )
    paths = AcpDataPaths.from_runtime_paths(runtime)
    paths.create_roots()
    return paths


def _contract(tmp_path: Path, runtime_id: str = "A" * 64) -> PrimeRuntimeContract:
    executable = tmp_path / "prime.exe"
    executable.write_bytes(b"prime")
    goal = tmp_path / "goal"
    rook = tmp_path / "rook-full"
    goal.mkdir(exist_ok=True)
    rook.mkdir(exist_ok=True)
    uv = tmp_path / "tools/uv/uv.exe"
    uv.parent.mkdir(parents=True, exist_ok=True)
    uv.write_bytes(b"fixture uv")
    return PrimeRuntimeContract(
        schema_version=1,
        runtime_id=runtime_id,
        platform=platform.system().lower(),
        architecture=platform.machine().lower(),
        upstream_commit="upstream",
        compatibility_patch_commit="patch",
        manifest_sha256=runtime_id,
        acp_protocol_version=PROTOCOL_VERSION,
        python_acp_sdk_version="0.12.1",
        executable_path=executable,
        goal_skill_path=goal,
        rook_skill_path=rook,
        rook_skill_manifest_sha256="B" * 64,
        rook_skill_system_prompt="# Rook\n",
        uv_version="0.12.3",
        uv_executable_path=uv,
        prime_agent_runtime_path=tmp_path / "dist/prime-agent-runtime",
        prime_agent_runtime_manifest_sha256="C" * 64,
        claim_key_version=1,
    )


class FakeRuntimeCatalog:
    def __init__(self, contract: PrimeRuntimeContract, events: list[str] | None = None) -> None:
        self.contract = contract
        self.latest_calls = 0
        self.events = events

    def latest(self) -> PrimeRuntimeContract:
        self.latest_calls += 1
        return self.contract

    def get(self, runtime_id: str) -> PrimeRuntimeContract:
        if self.events is not None:
            self.events.append("runtime")
        assert runtime_id == self.contract.runtime_id
        return self.contract


class NullSink:
    def __init__(self, *, drain_result: bool = True) -> None:
        self.events: list[ProjectedEvent] = []
        self.drain_result = drain_result

    async def write(self, event: ProjectedEvent) -> None:
        self.events.append(event)

    async def drain(self, deadline_seconds: float) -> bool:
        assert deadline_seconds > 0
        return self.drain_result


class FakeOwnedProcess:
    def __init__(self, association, claim, factory: "FakeProcessFactory", generation: int) -> None:
        self.association = association
        self.claim = claim
        self.factory = factory
        self.launch_generation = generation
        self.session_id = f"acp-{factory.launch_count}"
        self.image_supported = factory.image_supported
        self.client = RookChatAcpClient()
        self.client.reset_for_session(launch_generation=generation, acp_session_id=self.session_id)
        self.prompt_count = 0
        self.cancel_count = 0
        self.prompt_started = asyncio.Event()
        self.release_prompt = asyncio.Event()
        self.cancelled = asyncio.Event()
        self.initialize_started = asyncio.Event()
        self.release_initialize = asyncio.Event()
        self.new_session_started = asyncio.Event()
        self.release_new_session = asyncio.Event()
        self.retire_started = asyncio.Event()
        self.retire_finished = asyncio.Event()
        self.release_retire = asyncio.Event()
        if not factory.block_initialize:
            self.release_initialize.set()
        if not factory.block_new_session:
            self.release_new_session.set()
        self.release_retire.set()
        self.transport_failure = asyncio.Event()
        self.new_session_calls = 0
        self.mcp_cwd = None
        self.mcp_env: dict[str, str] = {}
        self.prompts: list[list] = []
        self.retire_send_close: list[bool] = []
        self.retire_error: Exception | None = None
        self.child_exit_observed = False

    async def initialize(self) -> InitializedAcp:
        self.initialize_started.set()
        await self.release_initialize.wait()
        return InitializedAcp(image_supported=self.image_supported)

    async def new_session(self, *, cwd, mcp_servers) -> str:
        self.new_session_started.set()
        await self.release_new_session.wait()
        assert str(Path(cwd).resolve()) == self.association.working_directory
        assert [server.name for server in mcp_servers] == ["rook"]
        self.mcp_cwd = cwd
        self.mcp_env = {item.name: item.value for item in mcp_servers[0].env}
        self.new_session_calls += 1
        return self.session_id

    async def prompt(self, content_blocks, *, generation, projection) -> PromptResponse:
        self.prompt_count += 1
        self.prompts.append(list(content_blocks))
        self.prompt_started.set()
        if self.factory.raise_prompt:
            raise ConnectionError("fixture ACP transport failure")
        for ordinal in range(self.factory.updates_before_wait):
            await projection.accept_source_update(
                ordinal,
                ProjectedEvent(ordinal, "tool_call_update", f"tool-{ordinal}", None, {"status": "running"}),
                generation=generation,
            )
        if self.factory.block_prompt:
            cancel_wait = asyncio.create_task(self.cancelled.wait())
            release_wait = asyncio.create_task(self.release_prompt.wait())
            done, pending = await asyncio.wait(
                {cancel_wait, release_wait}, return_when=asyncio.FIRST_COMPLETED
            )
            for task in pending:
                task.cancel()
            if self.factory.raise_after_wait:
                raise ConnectionError("fixture ACP transport failure after cancellation")
            stop_reason = "cancelled" if cancel_wait in done else self.factory.stop_reason
        else:
            stop_reason = self.factory.stop_reason
        path = Path(self.association.session_path)
        if self.factory.materialize and not path.exists():  # Prime never rewrites the header
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(
                json.dumps(
                    {
                        "type": "session",
                        "version": 3,
                        "id": self.factory.prime_session_id,
                        "cwd": self.association.working_directory,
                    },
                    separators=(",", ":"),
                )
                + "\n",
                encoding="utf-8",
            )
        if not self.factory.updates_before_wait:
            await projection.accept_source_update(
                0,
                ProjectedEvent(0, "agent_message_chunk", "answer", "answer", None),
                generation=generation,
            )
        return PromptResponse(stop_reason=stop_reason)

    async def cancel(self) -> None:
        self.cancel_count += 1
        self.cancelled.set()

    async def retire(self, *, send_close: bool = True, release_claim: bool = True) -> RetirementResult:
        self.retire_send_close.append(send_close)
        self.retire_started.set()
        await self.release_retire.wait()
        if self.retire_error is not None:
            self.retire_finished.set()
            raise self.retire_error
        if release_claim:
            self.claim.release_after_observed_exit()
        self.child_exit_observed = True
        self.retire_finished.set()
        return RetirementResult(
            clean=send_close,
            child_exit_observed=True,
            stderr_total_bytes=0,
            stderr_truncated=False,
            stderr_failure_code=None,
        )


class FakeProcessFactory:
    def __init__(
        self,
        *,
        materialize: bool = True,
        block_prompt: bool = False,
        stop_reason: str = "end_turn",
        events: list[str] | None = None,
        raise_prompt: bool = False,
        raise_after_wait: bool = False,
        updates_before_wait: int = 0,
        block_initialize: bool = False,
        block_new_session: bool = False,
        image_supported: bool = True,
    ) -> None:
        self.materialize = materialize
        self.block_prompt = block_prompt
        self.stop_reason = stop_reason
        self.prime_session_id = "durable-prime-session"
        self.launch_count = 0
        self.processes: list[FakeOwnedProcess] = []
        self.process_created = asyncio.Event()
        self.events = events
        self.raise_prompt = raise_prompt
        self.raise_after_wait = raise_after_wait
        self.updates_before_wait = updates_before_wait
        self.block_initialize = block_initialize
        self.block_new_session = block_new_session
        self.image_supported = image_supported

    def prepare(self, contract, association, reopen):
        del contract, reopen
        return FakePreparedLaunch(self, association)


class FakePreparedLaunch:
    def __init__(self, factory: FakeProcessFactory, association) -> None:
        self.factory = factory
        self.association = association

    async def start(self, claim, *, launch_generation):
        factory = self.factory
        association = self.association
        if factory.events is not None:
            factory.events.append("launch")
        factory.launch_count += 1
        process = FakeOwnedProcess(association, claim, factory, launch_generation)
        factory.processes.append(process)
        factory.process_created.set()
        return process


def _binding() -> RookBinding:
    return RookBinding(
        profile="full",
        host_generation_id=str(uuid.UUID("a66f624c-cc08-4c76-a8f9-cd999b11b7a4")),
        rhino_document_serial=17,
        route_process_id=4242,
    )


def _reopen(binding: RookBinding = _binding(), folder: str | None = None) -> ReopenConversationRequest:
    return ReopenConversationRequest(
        host_generation_id=binding.host_generation_id,
        rhino_document_serial=binding.rhino_document_serial,
        route_process_id=binding.route_process_id,
        saved_document_directory=folder,
    )


def _manager(tmp_path: Path, *, factory: FakeProcessFactory | None = None):
    paths = _paths(tmp_path)
    store = AssociationStore(paths)
    contract = _contract(tmp_path)
    catalog = FakeRuntimeCatalog(contract)
    process_factory = factory or FakeProcessFactory()
    manager = AcpConversationManager(
        store,
        catalog,
        process_factory,
        PresentationCache(paths.presentation_root),
    )
    return manager, store, catalog, process_factory, paths


@pytest.mark.asyncio
async def test_task7_idle_snapshot_reaches_next_prompt_without_durable_settings(tmp_path):
    from .test_chat_acp_client import _settings_update
    manager, store, _, factory, paths = _manager(tmp_path)
    try:
        view = await manager.create(CreateConversationRequest(_binding(), None, "requested/b", "high"))
        assert getattr(view, "effective_settings", None) == {"provider": None, "model": None, "reasoning": None}
        process = factory.processes[0]
        latest = {"provider": "actual", "model": "c", "reasoning": "off"}
        await process.client.session_update(process.session_id, _settings_update(latest))
        sink = NullSink()
        supervisor = await manager.start_prompt(view.conversation_id, PromptInput("hello", ()), sink)
        result = await supervisor.result_task
        assert result.outcome == "settled"
        assert sink.events[0].kind == "session_status"
        assert sink.events[0].effective_settings == latest
        record = store.get(view.conversation_id)
        assert record.requested_initial_model == "requested/b"
        assert not hasattr(record, "effective_settings")
        history = PresentationCache(paths.presentation_path(view.conversation_id)).load()
        assert "effectiveSettings" not in json.dumps(history.turns)
        await manager.close(view.conversation_id)
        reopened = await manager.reopen(view.conversation_id, _reopen())
        assert reopened.effective_settings == dict.fromkeys(latest)
    finally:
        await manager.shutdown()


@pytest.mark.asyncio
async def test_first_prompt_is_the_only_provisional_turn(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True)
    manager, store, catalog, _, paths = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    assert store.list() == ()
    assert catalog.latest_calls == 1

    first = await manager.start_prompt(view.conversation_id, PromptInput("hello", ()), NullSink())
    await factory.processes[0].prompt_started.wait()
    with pytest.raises(ConversationBusy):
        await manager.start_prompt(view.conversation_id, PromptInput("second", ()), NullSink())
    factory.processes[0].release_prompt.set()
    result = await first.result_task

    assert result.outcome == "settled"
    assert store.get(view.conversation_id).prime_session_id == factory.prime_session_id
    assert PresentationCache(paths.presentation_path(view.conversation_id)).load().turns[0]["assistantText"] == "answer"


@pytest.mark.asyncio
async def test_failed_first_publication_is_never_adopted_or_replayed(tmp_path: Path):
    factory = FakeProcessFactory(materialize=False)
    manager, store, _, _, paths = _manager(tmp_path, factory=factory)
    view = await manager.create(CreateConversationRequest(_binding(), None, None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("hello", ()), NullSink())
    result = await supervisor.result_task

    assert result.outcome == "error"
    assert store.list() == ()
    assert factory.processes[0].prompt_count == 1
    assert PresentationCache(paths.presentation_path(view.conversation_id)).load().turns == ()
    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(view.conversation_id, PromptInput("again", ()), NullSink())


@pytest.mark.asyncio
async def test_valid_materialization_with_failed_registry_publication_is_not_cached_or_adopted(tmp_path: Path):
    paths = _paths(tmp_path)

    class FailingPublishStore(AssociationStore):
        def publish(self, provisional, header):
            raise RuntimeError("injected publication failure")

    store = FailingPublishStore(paths)
    factory = FakeProcessFactory()
    manager = AcpConversationManager(
        store,
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
    )
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())

    assert (await supervisor.result_task).outcome == "error"
    assert store.list() == ()
    assert PresentationCache(paths.presentation_path(view.conversation_id)).load().turns == ()
    assert factory.processes[0].retire_send_close == [True]
    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(view.conversation_id, PromptInput("again", ()), NullSink())


@pytest.mark.asyncio
async def test_unsaved_working_directory_is_exact_product_workspace(tmp_path: Path):
    manager, store, _, factory, paths = _manager(tmp_path)
    view = await manager.create(CreateConversationRequest(_binding(), None, None, None))
    expected = paths.workspace_path(view.conversation_id).resolve()
    assert expected.is_dir()
    assert Path(factory.processes[0].association.working_directory) == expected
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("hello", ()), NullSink())
    await supervisor.result_task
    assert Path(store.get(view.conversation_id).working_directory) == expected


@pytest.mark.asyncio
async def test_saved_working_directory_must_be_absolute_and_present(tmp_path: Path):
    manager, _, _, _, _ = _manager(tmp_path)
    with pytest.raises(Exception, match="working_directory_unavailable"):
        await manager.create(CreateConversationRequest(_binding(), "relative", None, None))
    with pytest.raises(Exception, match="working_directory_unavailable"):
        await manager.create(CreateConversationRequest(_binding(), str(tmp_path / "missing"), None, None))


@pytest.mark.asyncio
async def test_create_requires_target_before_runtime_selection_or_launch(tmp_path: Path):
    paths = _paths(tmp_path)
    store = AssociationStore(paths)
    catalog = FakeRuntimeCatalog(_contract(tmp_path))
    factory = FakeProcessFactory()
    manager = AcpConversationManager(
        store,
        catalog,
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: False,
    )

    with pytest.raises(RuntimeError, match="target_unavailable"):
        await manager.create(CreateConversationRequest(_binding(), str(tmp_path), None, None))

    assert catalog.latest_calls == 0
    assert factory.launch_count == 0
    assert store.list() == ()


@pytest.mark.asyncio
async def test_stop_cancels_current_prompt_but_preserves_prime_goal_projection(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    process = factory.processes[0]
    process.client.observe_prime_meta({"goal": {"status": "active", "objective": "repair"}})
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    await process.prompt_started.wait()

    assert await manager.request_cancel(view.conversation_id, "panel_stop")
    assert not await manager.request_cancel(view.conversation_id, "duplicate")
    result = await supervisor.result_task

    assert result.outcome == "cancelled"
    assert process.cancel_count == 1
    assert manager.goal_projection(view.conversation_id) == {"status": "active", "objective": "repair"}


@pytest.mark.asyncio
async def test_cancelled_observer_does_not_cancel_service_owned_prompt(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    await factory.processes[0].prompt_started.wait()

    observer = asyncio.ensure_future(supervisor.result_task)
    observer.cancel()
    with pytest.raises(asyncio.CancelledError):
        await observer
    with pytest.raises(ConversationBusy):
        await manager.start_prompt(view.conversation_id, PromptInput("too early", ()), NullSink())

    factory.processes[0].release_prompt.set()
    assert (await supervisor.result_task).outcome == "settled"


@pytest.mark.asyncio
async def test_projection_overflow_uses_the_prompt_owner_cancel_path(tmp_path: Path, monkeypatch):
    from rook.agent.chat import acp_conversation
    from rook.agent.chat.acp_presentation import BoundedPromptProjection, PresentationQueue

    monkeypatch.setattr(
        acp_conversation,
        "PresentationQueue",
        lambda: PresentationQueue(max_events=1, max_utf8_bytes=4096),
    )
    monkeypatch.setattr(
        acp_conversation,
        "BoundedPromptProjection",
        lambda **kwargs: BoundedPromptProjection(**kwargs, callback_deadline_seconds=0.05),
    )
    monkeypatch.setattr(acp_conversation, "PRESENTATION_DRAIN_SECONDS", 0.05)
    factory = FakeProcessFactory(block_prompt=True, updates_before_wait=3)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()

    class SlowSink(NullSink):
        async def write(self, event):
            await asyncio.sleep(0.2)

    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), SlowSink())
    result = await asyncio.wait_for(supervisor.result_task, timeout=1.0)

    assert result.outcome == "cancelled"
    assert result.presentation_outcome == "stream_failed"
    assert factory.processes[0].cancel_count == 1


@pytest.mark.asyncio
async def test_panel_disconnect_uses_the_prompt_owner_cancel_path(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True, updates_before_wait=1)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()

    class DisconnectedSink(NullSink):
        async def write(self, event):
            raise ConnectionError("panel disconnected")

    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), DisconnectedSink())
    result = await asyncio.wait_for(supervisor.result_task, timeout=1.0)

    assert result.outcome == "cancelled"
    assert result.presentation_outcome == "stream_failed"
    assert factory.processes[0].cancel_count == 1


@pytest.mark.asyncio
async def test_close_detaches_before_waiting_for_prompt_or_retirement(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    process = factory.processes[0]
    process.release_retire.clear()
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    await process.prompt_started.wait()
    close_task = asyncio.create_task(manager.close(view.conversation_id))
    await process.cancelled.wait()
    await process.retire_started.wait()

    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(view.conversation_id, PromptInput("late", ()), NullSink())
    process.release_retire.set()
    close_result = await close_task
    prompt_result = await supervisor.result_task
    assert close_result == CloseResult("clean", True)
    assert prompt_result.outcome == "cancelled"
    assert process.cancel_count == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("blocked_stage", ["initialize", "new_session"])
async def test_cancelled_create_retires_claimed_process(tmp_path: Path, blocked_stage: str):
    factory = FakeProcessFactory(
        block_initialize=blocked_stage == "initialize",
        block_new_session=blocked_stage == "new_session",
    )
    manager, _, _, _, paths = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    create_task = asyncio.create_task(
        manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    )
    await factory.process_created.wait()
    process = factory.processes[0]
    stage_started = process.initialize_started if blocked_stage == "initialize" else process.new_session_started
    stage_release = process.release_initialize if blocked_stage == "initialize" else process.release_new_session
    await stage_started.wait()

    create_task.cancel()
    stage_release.set()
    with pytest.raises(asyncio.CancelledError):
        await create_task

    await asyncio.wait_for(process.retire_finished.wait(), timeout=0.2)
    assert process.retire_send_close == [False]
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["create", "reopen"])
@pytest.mark.parametrize("after_insert", [False, True])
async def test_cancelled_resident_publication_retires_exact_process(
    tmp_path: Path,
    operation: str,
    after_insert: bool,
):
    manager, _, _, factory, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    conversation_id = None
    if operation == "reopen":
        view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
        prompt = await manager.start_prompt(view.conversation_id, PromptInput("materialize", ()), NullSink())
        await prompt.result_task
        await manager.close(view.conversation_id)
        conversation_id = view.conversation_id

    inserted = asyncio.Event()
    if after_insert:
        original_insert = manager._insert_resident

        async def insert_then_block(resident):
            await original_insert(resident)
            inserted.set()
            await asyncio.Event().wait()

        manager._insert_resident = insert_then_block
    else:
        await manager._admission_lock.acquire()

    factory.process_created.clear()
    task = asyncio.create_task(
        manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
        if operation == "create"
        else manager.reopen(conversation_id, _reopen())
    )
    await factory.process_created.wait()
    process = factory.processes[-1]
    while process.new_session_calls == 0:
        await asyncio.sleep(0)
    if after_insert:
        await inserted.wait()

    task.cancel()
    if not after_insert:
        manager._admission_lock.release()
    with pytest.raises(asyncio.CancelledError):
        await task

    await asyncio.wait_for(process.retire_finished.wait(), timeout=0.2)
    assert process.retire_send_close == [True]
    assert not manager._resident
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_invalid_creation_launch_is_refused_before_claim_acquisition(tmp_path: Path, monkeypatch):
    paths = _paths(tmp_path)
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        DirectAcpProcessFactory({"PATH": "C:/approved", "ROOK_DATA_DIR": str(tmp_path / "data")}),
        PresentationCache(paths.presentation_root),
    )
    saved = tmp_path / "saved"
    saved.mkdir()
    claim_attempted = False

    def unexpected_claim(*_args, **_kwargs):
        nonlocal claim_attempted
        claim_attempted = True
        raise AssertionError("invalid launch reached claim acquisition")

    monkeypatch.setattr(OpenClaim, "acquire", unexpected_claim)

    with pytest.raises(PrimeLaunchError, match="invalid_reasoning"):
        await manager.create(CreateConversationRequest(_binding(), str(saved), None, "none"))
    assert not claim_attempted


@pytest.mark.asyncio
@pytest.mark.parametrize("invalid_source", ["argv_nul", "environment_name", "environment_value"])
async def test_deterministically_invalid_launch_refuses_before_claim_acquisition(
    tmp_path: Path,
    monkeypatch,
    invalid_source: str,
):
    paths = _paths(tmp_path)
    contract = _contract(tmp_path)
    environment = {"PATH": "C:/approved"}
    if invalid_source == "argv_nul":
        contract = replace(contract, rook_skill_system_prompt="valid\0invalid")
    elif invalid_source == "environment_name":
        environment = {"INVALID=NAME": "value"}
    else:
        environment = {"PATH": "valid\0invalid"}
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(contract),
        DirectAcpProcessFactory(environment),
        PresentationCache(paths.presentation_root),
    )
    saved = tmp_path / "saved"
    saved.mkdir()
    claim_attempted = False

    def unexpected_claim(*_args, **_kwargs):
        nonlocal claim_attempted
        claim_attempted = True
        raise AssertionError("invalid launch reached claim acquisition")

    monkeypatch.setattr(OpenClaim, "acquire", unexpected_claim)

    with pytest.raises(PrimeLaunchError):
        await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    assert not claim_attempted


@pytest.mark.asyncio
async def test_image_prompt_refuses_before_session_prompt_when_capability_is_absent(tmp_path: Path):
    factory = FakeProcessFactory(image_supported=False)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    image = ValidatedImage(
        file_name="one.png",
        mime_type="image/png",
        binary_bytes=8,
        width=1,
        height=1,
        sha256="A" * 64,
        acp_block=ImageContentBlock(type="image", data="iVBORw0KGgo=", mime_type="image/png"),
    )

    with pytest.raises(RuntimeError, match="image_unsupported"):
        await manager.start_prompt(view.conversation_id, PromptInput("inspect", (image,)), NullSink())
    assert factory.processes[0].prompt_count == 0
    await manager.close(view.conversation_id)


@pytest.mark.asyncio
async def test_close_retirement_continues_after_close_waiter_is_cancelled(tmp_path: Path):
    manager, _, _, factory, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    process = factory.processes[0]
    process.release_retire.clear()

    close_task = asyncio.create_task(manager.close(view.conversation_id))
    await process.retire_started.wait()
    close_task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await close_task

    process.release_retire.set()
    await asyncio.wait_for(process.retire_finished.wait(), timeout=0.2)
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_reopen_uses_fresh_acp_session_without_prompt(tmp_path: Path):
    manager, store, catalog, factory, _ = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await supervisor.result_task
    original_session = factory.processes[0].session_id
    factory.processes[0].client.observe_prime_meta({"goal": {"status": "active"}})
    await manager.close(view.conversation_id)

    reopened = await manager.reopen(view.conversation_id, _reopen())

    assert reopened.durable
    assert factory.processes[-1].session_id != original_session
    assert factory.processes[-1].prompt_count == 0
    assert manager.goal_projection(view.conversation_id) is None
    assert catalog.latest_calls == 1
    assert store.get(view.conversation_id).runtime_id == catalog.contract.runtime_id


@pytest.mark.asyncio
async def test_reopen_claim_precedes_authoritative_revalidation_and_launch(tmp_path: Path):
    manager, _, _, factory, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    prompt = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await prompt.result_task
    await manager.close(view.conversation_id)
    events: list[str] = []

    class TrackingStore(AssociationStore):
        def locate_session(self, conversation_id: str) -> str:
            events.append("locate")
            return super().locate_session(conversation_id)

        def get(self, conversation_id: str):
            events.append("get")
            session_path = self.locate_session(conversation_id)
            digest = __import__("hashlib").sha256(session_path.encode("utf-8")).hexdigest()
            assert (self.paths.claims_root / f"{digest}.open.claim").exists()
            return super().get(conversation_id)

    tracking_factory = FakeProcessFactory(events=events)
    reopened = AcpConversationManager(
        TrackingStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path), events),
        tracking_factory,
        PresentationCache(paths.presentation_root),
    )
    await reopened.reopen(view.conversation_id, _reopen())
    assert events[:4] == ["locate", "get", "locate", "runtime"]
    assert events[-1] == "launch"
    await reopened.close(view.conversation_id)


@pytest.mark.asyncio
@pytest.mark.parametrize("reopen", [False, True])
async def test_prepared_launch_carries_association_cwd_through_real_sdk(tmp_path, monkeypatch, reopen):
    contract = _contract(tmp_path)
    paths = _paths(tmp_path)
    saved = tmp_path / "association-working-directory"
    saved.mkdir()
    provisional = AssociationStore(paths).reserve_provisional(
        binding=_binding(), runtime_id=contract.runtime_id, working_directory=saved,
        requested_model=None, requested_reasoning=None)
    output = tmp_path / "observed-cwd.txt"
    # Replace only the executable behavior; retain factory -> prepared launch -> SDK subprocess.
    argv = (sys.executable, "-I", "-c",
            f"from pathlib import Path; Path({str(output)!r}).write_text(str(Path.cwd()), encoding='utf-8')")
    monkeypatch.setattr("rook.agent.chat.acp_conversation.build_prime_argv", lambda *_, **__: argv)
    prepared = DirectAcpProcessFactory({"PATH": str(Path(sys.executable).parent),
        "ROOK_DATA_DIR": str(tmp_path / "data")}).prepare(contract, provisional, reopen)
    claim = OpenClaim.acquire(paths.claims_root, provisional.session_path)
    process = await prepared.start(claim, launch_generation=2 if reopen else 1)
    try:
        await asyncio.wait_for(process.process.wait(), timeout=5)
        assert output.read_text(encoding="utf-8") == str(saved.resolve())
    finally:
        result = await process.retire(send_close=False)
        assert result.child_exit_observed
        assert not claim.path.exists()


@pytest.mark.asyncio
async def test_v2_prepared_reopen_names_the_association_folder(tmp_path: Path, monkeypatch):
    from .test_chat_prime_runtime import _v2_contract

    contract = _v2_contract(tmp_path, {})
    paths = _paths(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    provisional = AssociationStore(paths).reserve_provisional(
        binding=_binding(), runtime_id=contract.runtime_id, working_directory=saved,
        requested_model=None, requested_reasoning=None)

    async def ensure_running(_contract):
        return SimpleNamespace(daemon_socket="fixture", daemon_state_dir=tmp_path / "state",
                               daemon_cache_dir=tmp_path / "cache", generation_id=1)

    observed = {}

    async def fake_start(launch, received_claim, *, launch_generation):
        observed["argv"] = launch.argv
        received_claim.release_no_child_created()
        return object()

    monkeypatch.setattr("rook.agent.chat.acp_conversation.OwnedAcpProcess.start", fake_start)
    factory = DirectAcpProcessFactory(
        {"PATH": "C:/approved"},
        daemon_manager=SimpleNamespace(data_root=tmp_path / "data", ensure_running=ensure_running))
    claim = OpenClaim.acquire(paths.claims_root, provisional.session_path)
    await factory.prepare(contract, provisional, True).start(claim, launch_generation=2)

    argv = observed["argv"]
    assert argv[argv.index("--cwd") + 1] == provisional.working_directory


@pytest.mark.asyncio
async def test_direct_factory_reopen_drops_creation_time_model_overrides(tmp_path: Path, monkeypatch):
    contract = _contract(tmp_path)
    paths = _paths(tmp_path)
    store = AssociationStore(paths)
    saved = tmp_path / "saved"
    saved.mkdir()
    provisional = store.reserve_provisional(
        binding=_binding(),
        runtime_id=contract.runtime_id,
        working_directory=saved,
        requested_model="anthropic/claude-x",
        requested_reasoning="high",
    )
    claim = __import__("rook.agent.chat.acp_storage", fromlist=["OpenClaim"]).OpenClaim.acquire(
        paths.claims_root, provisional.session_path
    )
    observed = {}

    async def fake_start(launch, received_claim, *, launch_generation):
        observed["argv"] = launch.argv
        observed["environment"] = dict(launch.environment)
        received_claim.release_no_child_created()
        return object()

    monkeypatch.setattr("rook.agent.chat.acp_conversation.OwnedAcpProcess.start", fake_start)
    forbidden = ["PI_PACKAGE_DIR", "PRIME_AGENT_KERNEL_PYTHON", "PRIME_AGENT_KERNEL_VENV", "PRIME_AGENT_INSTALL_UV",
                 "VIRTUAL_ENV", "PYTHONHOME", "PYTHONPATH", "PYTHONDONTWRITEBYTECODE", "PYTHONPYCACHEPREFIX",
                 "UV_INDEX", "UV_OFFLINE", "UV_FUTURE_SETTING"]
    base = {variant: "must-not-reach-child" for name in forbidden for variant in (name, name.lower(), name.title())}
    base.update({"PATH": "C:/approved", "ROOK_DATA_DIR": str(tmp_path / "data"), "ANTHROPIC_API_KEY": "user-owned"})
    factory = DirectAcpProcessFactory(base)
    prepared = factory.prepare(contract, provisional, True)
    await prepared.start(claim, launch_generation=2)
    assert "--model" not in observed["argv"]
    assert "--thinking" not in observed["argv"]
    assert observed["argv"][observed["argv"].index("--cwd") + 1] == provisional.working_directory
    environment = observed["environment"]
    assert not any(value == "must-not-reach-child" for value in environment.values())
    assert environment == {
        "PATH": str(contract.uv_executable_path.parent) + ";C:/approved",
        "ROOK_DATA_DIR": str(tmp_path / "data"), "ANTHROPIC_API_KEY": "user-owned",
        "UV_CACHE_DIR": str(tmp_path / "data/rookchat/acp/v1/prime-uv/cache"),
        "UV_PYTHON_INSTALL_DIR": str(tmp_path / "data/rookchat/acp/v1/prime-uv/python"),
        "UV_PYTHON_PREFERENCE": "only-managed", "UV_PYTHON_NO_REGISTRY": "1",
        "UV_PYTHON_INSTALL_REGISTRY": "0", "UV_NO_CONFIG": "1",
        "PYTHONDONTWRITEBYTECODE": "1",
    }


@pytest.mark.asyncio
async def test_stalled_panel_sink_is_bounded_independently_of_cache(tmp_path: Path, monkeypatch):
    monkeypatch.setattr("rook.agent.chat.acp_conversation.PRESENTATION_DRAIN_SECONDS", 0.05)
    manager, store, _, _, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))

    class SlowSink(NullSink):
        async def write(self, event):
            await asyncio.sleep(0.2)

    started = asyncio.get_running_loop().time()
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), SlowSink())
    result = await supervisor.result_task
    elapsed = asyncio.get_running_loop().time() - started
    assert elapsed < 0.15
    assert result.presentation_outcome == "stream_failed"
    assert result.cache_published
    assert store.get(view.conversation_id)
    assert PresentationCache(paths.presentation_path(view.conversation_id)).load().turns
    await manager.close(view.conversation_id)


@pytest.mark.asyncio
async def test_raw_cache_failure_never_reclassifies_settled_prime_result(tmp_path: Path, monkeypatch):
    manager, store, _, _, _ = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()

    def fail_publish(*_args, **_kwargs):
        raise PermissionError("injected cache failure")

    monkeypatch.setattr(PresentationCache, "publish", fail_publish)
    monkeypatch.setattr(PresentationCache, "publish_fallback", fail_publish)
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    result = await supervisor.result_task

    assert result.outcome == "settled"
    assert result.stop_reason == "end_turn"
    assert not result.cache_published
    assert store.get(view.conversation_id).prime_session_id == "durable-prime-session"
    await manager.close(view.conversation_id)


@pytest.mark.asyncio
async def test_live_delete_keeps_claim_until_record_and_artifacts_are_removed(tmp_path: Path):
    manager, store, _, _, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    prompt = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await prompt.result_task
    association = store.get(view.conversation_id)
    result = await manager.delete(view.conversation_id)
    assert result.association_removed
    assert result.artifacts_removed
    assert not paths.conversation_path(view.conversation_id).exists()
    assert not Path(association.session_path).exists()
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_live_delete_of_provisional_conversation_removes_owned_artifacts(tmp_path: Path):
    manager, store, _, _, paths = _manager(tmp_path)
    view = await manager.create(CreateConversationRequest(_binding(), None, None, None))
    resident = manager._resident[view.conversation_id]
    session = Path(resident.association.session_path)
    workspace = Path(resident.association.working_directory)
    session.write_text("provisional", encoding="utf-8")
    (workspace / "owned.txt").write_text("owned", encoding="utf-8")

    result = await manager.delete(view.conversation_id)

    assert not result.association_removed
    assert result.artifacts_removed
    assert not session.exists()
    assert not workspace.exists()
    assert not paths.conversation_path(view.conversation_id).exists()
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_live_delete_of_provisional_conversation_reports_artifact_failure_truthfully(tmp_path: Path):
    manager, _, _, _, paths = _manager(tmp_path)
    view = await manager.create(CreateConversationRequest(_binding(), None, None, None))
    resident = manager._resident[view.conversation_id]
    session = Path(resident.association.session_path)
    session.mkdir()

    result = await manager.delete(view.conversation_id)

    assert not result.association_removed
    assert not result.artifacts_removed
    assert session.is_dir()
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_live_delete_continues_after_delete_waiter_is_cancelled(tmp_path: Path):
    manager, store, _, factory, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    prompt = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await prompt.result_task
    process = factory.processes[0]
    process.release_retire.clear()

    delete_task = asyncio.create_task(manager.delete(view.conversation_id))
    await process.retire_started.wait()
    delete_task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await delete_task

    process.release_retire.set()
    await asyncio.wait_for(process.retire_finished.wait(), timeout=0.2)

    async def wait_for_delete_publication() -> None:
        while paths.conversation_path(view.conversation_id).exists():
            await asyncio.sleep(0)

    await asyncio.wait_for(wait_for_delete_publication(), timeout=0.2)
    with pytest.raises(Exception, match="association is missing"):
        store.get(view.conversation_id)
    assert not list(paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_transport_failure_retires_resident_without_replay(tmp_path: Path):
    factory = FakeProcessFactory()
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    first = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await first.result_task
    factory.raise_prompt = True
    failed = await manager.start_prompt(view.conversation_id, PromptInput("second", ()), NullSink())
    result = await failed.result_task

    assert result.outcome == "error"
    assert factory.processes[0].prompt_count == 2
    assert factory.processes[0].retire_started.is_set()


@pytest.mark.asyncio
async def test_idle_transport_failure_detaches_and_retires_without_acp_close(tmp_path: Path):
    manager, _, _, factory, _ = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    process = factory.processes[0]

    process.transport_failure.set()
    await asyncio.wait_for(process.retire_started.wait(), timeout=0.5)

    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    assert process.retire_send_close == [False]


@pytest.mark.asyncio
async def test_active_transport_failure_retires_without_sending_cancel_or_close(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True, raise_after_wait=True)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    process = factory.processes[0]
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    await process.prompt_started.wait()

    process.transport_failure.set()
    await asyncio.wait_for(process.retire_started.wait(), timeout=0.5)
    process.release_prompt.set()
    result = await supervisor.result_task

    assert result.outcome == "error"
    assert process.cancel_count == 0
    assert process.retire_send_close == [False]
    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(view.conversation_id, PromptInput("no replay", ()), NullSink())


@pytest.mark.asyncio
async def test_close_sends_no_further_acp_after_uncertain_prompt_failure(tmp_path: Path):
    factory = FakeProcessFactory(block_prompt=True, raise_after_wait=True)
    manager, _, _, _, _ = _manager(tmp_path, factory=factory)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    supervisor = await manager.start_prompt(view.conversation_id, PromptInput("work", ()), NullSink())
    await factory.processes[0].prompt_started.wait()

    closed = await manager.close(view.conversation_id)
    result = await supervisor.result_task

    assert result.outcome == "error"
    assert closed.outcome == "unclean"
    assert factory.processes[0].retire_send_close == [False]


@pytest.mark.asyncio
async def test_settled_error_outcome_does_not_masquerade_as_transport_uncertainty(tmp_path: Path):
    manager, _, _, factory, _ = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    resident = await manager.detach_resident_for_retirement(view.conversation_id)
    supervisor = ActivePromptSupervisor(PromptGeneration(1, factory.processes[0].session_id, "prompt-test"))

    async def settled_error():
        return PromptResult("error", "unknown_stop_reason", "delivered", False)

    supervisor.start(settled_error())
    resident.active_prompt = supervisor

    result = await manager._retire_detached(resident)

    assert result.outcome == "clean"
    assert factory.processes[0].retire_send_close == [True]


@pytest.mark.asyncio
async def test_target_unavailability_does_not_block_reopen_and_binds_the_requested_document(tmp_path: Path):
    manager, _, _, _, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    first = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await first.result_task
    await manager.close(view.conversation_id)
    factory = FakeProcessFactory()
    asked = []

    def unavailable(binding):
        asked.append(binding)
        return False

    reopened_manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=unavailable,
    )
    requested = replace(_binding(), rhino_document_serial=18)
    reopened = await reopened_manager.reopen(view.conversation_id, _reopen(requested))
    assert reopened.target_available is False
    assert asked == [requested]
    assert factory.processes[0].association.binding == requested
    assert factory.processes[0].mcp_env["ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER"] == "18"
    await reopened_manager.close(view.conversation_id)


@pytest.mark.asyncio
async def test_shutdown_detaches_all_residents_before_retirement(tmp_path: Path):
    manager, _, _, factory, _ = _manager(tmp_path)
    one = tmp_path / "one"
    two = tmp_path / "two"
    one.mkdir()
    two.mkdir()
    first = await manager.create(CreateConversationRequest(_binding(), str(one), None, None))
    second = await manager.create(CreateConversationRequest(_binding(), str(two), None, None))

    results = await manager.shutdown()

    assert len(results) == 2
    assert all(result.child_exit_observed for result in results)
    assert all(process.retire_started.is_set() for process in factory.processes)
    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(first.conversation_id, PromptInput("late", ()), NullSink())
    with pytest.raises(ConversationNotOpen):
        await manager.start_prompt(second.conversation_id, PromptInput("late", ()), NullSink())


@pytest.mark.asyncio
async def test_shutdown_attempts_every_retirement_when_one_fails(tmp_path: Path):
    manager, _, _, factory, _ = _manager(tmp_path)
    one = tmp_path / "one"
    two = tmp_path / "two"
    one.mkdir()
    two.mkdir()
    await manager.create(CreateConversationRequest(_binding(), str(one), None, None))
    await manager.create(CreateConversationRequest(_binding(), str(two), None, None))
    factory.processes[0].retire_error = RuntimeError("fixture retirement failure")

    results = await manager.shutdown()

    assert results[0] == CloseResult("unclean", False)
    assert results[1] == CloseResult("clean", True)
    assert factory.processes[1].retire_finished.is_set()


@pytest.mark.asyncio
async def test_v2_live_delete_refuses_without_worker_exit_confirmation(tmp_path: Path):
    manager, store, _catalog, factory, paths = _manager(tmp_path)
    saved = tmp_path / "saved"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    first = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await first.result_task

    fake_proc = factory.processes[0]

    async def unconfirmed_retire(*, send_close=True, release_claim=True):
        del send_close, release_claim
        return RetirementResult(
            clean=False,
            child_exit_observed=True,
            stderr_total_bytes=0,
            stderr_truncated=False,
            stderr_failure_code=None,
            worker_exit_confirmed=False,
        )

    fake_proc.retire = unconfirmed_retire
    with pytest.raises(SessionRecoveryRequired):
        await manager.delete(view.conversation_id)

    # Record, session file, presentation, and claim all survive for recovery.
    assert store.get(view.conversation_id) is not None
    assert Path(store.get(view.conversation_id).session_path).exists()
    assert paths.presentation_path(view.conversation_id).exists()
    assert list(paths.claims_root.glob("*"))


@pytest.mark.asyncio
async def test_daemon_exit_callback_retires_matching_generation_and_shutdown_orders_daemon(tmp_path: Path):
    from types import SimpleNamespace
    from rook.agent.chat.acp_process import PrimeLaunch

    daemon_events: list[str] = []

    class FakeDaemonManager:
        def __init__(self):
            self._cb = None

        def register_exit_callback(self, cb):
            self._cb = cb

        async def shutdown(self):
            daemon_events.append("daemon_shutdown")

    daemon_mgr = FakeDaemonManager()
    factory = FakeProcessFactory()
    paths = _paths(tmp_path)
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=daemon_mgr,
    )
    saved1 = tmp_path / "saved1"
    saved2 = tmp_path / "saved2"
    saved1.mkdir()
    saved2.mkdir()
    await manager.create(CreateConversationRequest(_binding(), str(saved1), None, None))
    await manager.create(CreateConversationRequest(_binding(), str(saved2), None, None))
    factory.processes[0].launch = PrimeLaunch(argv=(), environment={}, cwd=saved1, schema_version=2, daemon_generation_id=10)
    factory.processes[1].launch = PrimeLaunch(argv=(), environment={}, cwd=saved2, schema_version=2, daemon_generation_id=99)

    await daemon_mgr._cb(SimpleNamespace(generation_id=10))
    assert factory.processes[0].retire_send_close == [False]
    assert factory.processes[1].retire_send_close == []

    # Claim on crashed daemon generation stays intact for recovery, while shutdown closes daemon last.
    await manager.shutdown()
    assert factory.processes[1].retire_finished.is_set()
    assert daemon_events == ["daemon_shutdown"]


@pytest.mark.asyncio
async def test_v2_close_unconfirmed_worker_exit_raises_recovery_required_and_http_409(tmp_path: Path):
    from aiohttp.test_utils import TestClient, TestServer
    from rook.agent.chat import server
    from rook.agent.chat.acp_process import PrimeLaunch

    factory = FakeProcessFactory()
    paths = _paths(tmp_path)
    store = AssociationStore(paths)
    manager = AcpConversationManager(
        store,
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
    )
    saved = tmp_path / "saved-v2-close"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    prompt = await manager.start_prompt(view.conversation_id, PromptInput("first", ()), NullSink())
    await prompt.result_task

    fake_proc = factory.processes[0]
    fake_proc.launch = PrimeLaunch(argv=(), environment={}, cwd=saved, schema_version=2, daemon_generation_id=1)

    async def unconfirmed_retire(*, send_close=True, release_claim=True):
        del send_close, release_claim
        return RetirementResult(
            clean=False,
            child_exit_observed=True,
            stderr_total_bytes=0,
            stderr_truncated=False,
            stderr_failure_code=None,
            worker_exit_confirmed=False,
        )

    fake_proc.retire = unconfirmed_retire
    client = TestClient(TestServer(server.create_chat_app(manager, expected_nonce="v2-close-nonce")))
    await client.start_server()
    try:
        response = await client.post(
            f"/agent/chat/conversations/{view.conversation_id}/close",
            json={},
            headers={"X-Rook-Session": "v2-close-nonce"},
        )
        assert response.status == 409
        payload = await response.json()
        assert payload["error"]["code"] == "session_recovery_required"
        assert list(paths.claims_root.glob("*"))
    finally:
        await client.close()


@pytest.mark.asyncio
async def test_shutdown_drains_detached_close_before_daemon_shutdown(tmp_path: Path):
    from rook.agent.chat.acp_process import PrimeLaunch

    events: list[str] = []

    class FakeDaemonManager:
        def register_exit_callback(self, _cb):
            return None

        async def shutdown(self):
            events.append("daemon_shutdown")

    factory = FakeProcessFactory()
    paths = _paths(tmp_path)
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    saved = tmp_path / "saved-drain"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    fake_proc = factory.processes[0]
    fake_proc.launch = PrimeLaunch(argv=(), environment={}, cwd=saved, schema_version=2, daemon_generation_id=1)

    entered_retire = asyncio.Event()
    release_retire = asyncio.Event()

    async def slow_retire(*, send_close=True, release_claim=True):
        del send_close, release_claim
        entered_retire.set()
        await release_retire.wait()
        events.append("retire_done")
        return RetirementResult(True, True, 0, False, None, worker_exit_confirmed=True)

    fake_proc.retire = slow_retire
    close_task = asyncio.create_task(manager.close(view.conversation_id))
    await asyncio.wait_for(entered_retire.wait(), timeout=2.0)

    shutdown_task = asyncio.create_task(manager.shutdown())
    await asyncio.sleep(0.05)
    assert events == []
    assert not shutdown_task.done()

    release_retire.set()
    await asyncio.gather(close_task, shutdown_task)
    assert events == ["retire_done", "daemon_shutdown"]


@pytest.mark.asyncio
async def test_shutdown_waits_for_close_during_transport_watch_teardown(tmp_path: Path):
    from rook.agent.chat.acp_process import PrimeLaunch

    events: list[str] = []

    class FakeDaemonManager:
        def register_exit_callback(self, _cb):
            return None

        async def shutdown(self):
            events.append("daemon_shutdown")

    factory = FakeProcessFactory()
    paths = _paths(tmp_path)
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    saved = tmp_path / "saved-watch-race"
    saved.mkdir()
    view = await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    fake_proc = factory.processes[0]
    fake_proc.launch = PrimeLaunch(argv=(), environment={}, cwd=saved, schema_version=2, daemon_generation_id=1)

    entered_watch_stop = asyncio.Event()
    release_watch_stop = asyncio.Event()
    orig_stop = manager._stop_transport_watch

    async def slow_stop_watch(resident):
        entered_watch_stop.set()
        await release_watch_stop.wait()
        await orig_stop(resident)

    async def fast_retire(*, send_close=True, release_claim=True):
        del send_close, release_claim
        events.append("retire_done")
        return RetirementResult(True, True, 0, False, None, worker_exit_confirmed=True)

    manager._stop_transport_watch = slow_stop_watch  # type: ignore[method-assign]
    fake_proc.retire = fast_retire

    close_task = asyncio.create_task(manager.close(view.conversation_id))
    await asyncio.wait_for(entered_watch_stop.wait(), timeout=2.0)

    shutdown_task = asyncio.create_task(manager.shutdown())
    await asyncio.sleep(0.05)
    assert events == []
    assert not shutdown_task.done()

    release_watch_stop.set()
    await asyncio.gather(close_task, shutdown_task)
    assert events == ["retire_done", "daemon_shutdown"]


@pytest.mark.asyncio
async def test_daemon_exit_during_create_prevents_publishing_dead_generation(tmp_path: Path):
    from types import SimpleNamespace
    from rook.agent.chat.acp_process import PrimeLaunch
    from rook.agent.chat.prime_runtime import RuntimeUnavailable

    class FakeDaemonManager:
        def __init__(self):
            self._cb = None
            self.dead = False

        def register_exit_callback(self, cb):
            self._cb = cb

        def is_generation_id_live(self, _runtime_id, generation_id):
            return not self.dead and generation_id == 10

        async def shutdown(self):
            return None

    daemon_mgr = FakeDaemonManager()
    factory = FakeProcessFactory()
    paths = _paths(tmp_path)
    manager = AcpConversationManager(
        AssociationStore(paths),
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=daemon_mgr,
    )
    saved = tmp_path / "saved-dead-gen"
    saved.mkdir()

    orig_insert = manager._insert_resident

    async def insert_after_daemon_crash(resident):
        resident.process.launch = PrimeLaunch(
            argv=(),
            environment={},
            cwd=saved,
            schema_version=2,
            daemon_generation_id=10,
        )
        daemon_mgr.dead = True
        await daemon_mgr._cb(SimpleNamespace(generation_id=10))
        return await orig_insert(resident)

    manager._insert_resident = insert_after_daemon_crash  # type: ignore[method-assign]
    with pytest.raises(RuntimeUnavailable, match="exited before publication"):
        await manager.create(CreateConversationRequest(_binding(), str(saved), None, None))

    assert manager._resident == {}
    assert factory.processes[0].retire_send_close == [False]


@pytest.mark.asyncio
async def test_shutdown_waits_for_inflight_create_and_reopen_before_daemon_shutdown(tmp_path: Path):
    import typing
    from rook.agent.chat.prime_runtime import RuntimeUnavailable

    hints = typing.get_type_hints(AcpConversationManager._track_inflight)
    assert "return" in hints

    events: list[str] = []

    class FakeDaemonManager:
        def register_exit_callback(self, _cb):
            return None

        async def shutdown(self):
            events.append("daemon_shutdown")

    factory = FakeProcessFactory(block_new_session=True)
    paths = _paths(tmp_path)
    store = AssociationStore(paths)
    saved = tmp_path / "saved-launch-race"
    saved.mkdir()

    # First exercise in-flight create() vs shutdown().
    manager = AcpConversationManager(
        store,
        FakeRuntimeCatalog(_contract(tmp_path)),
        factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    create_task = asyncio.create_task(manager.create(CreateConversationRequest(_binding(), str(saved), None, None)))
    await asyncio.wait_for(factory.process_created.wait(), timeout=2.0)
    proc1 = factory.processes[0]
    orig_retire1 = proc1.retire

    async def tracked_retire1(*, send_close=True, release_claim=True):
        result = await orig_retire1(send_close=send_close, release_claim=release_claim)
        events.append(f"retire_{send_close}")
        return result

    proc1.retire = tracked_retire1  # type: ignore[method-assign]
    await asyncio.wait_for(proc1.new_session_started.wait(), timeout=2.0)

    shutdown_task = asyncio.create_task(manager.shutdown())
    await asyncio.sleep(0.05)
    assert events == []
    assert not shutdown_task.done()

    proc1.release_new_session.set()
    with pytest.raises(RuntimeUnavailable):
        await create_task
    await asyncio.wait_for(shutdown_task, timeout=2.0)
    assert events == ["retire_True", "daemon_shutdown"]

    # Now create & close a durable conversation cleanly, then exercise in-flight reopen() vs shutdown().
    reopen_manager = AcpConversationManager(
        store,
        FakeRuntimeCatalog(_contract(tmp_path)),
        FakeProcessFactory(),
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    view = await reopen_manager.create(CreateConversationRequest(_binding(), str(saved), None, None))
    prompt = await reopen_manager.start_prompt(view.conversation_id, PromptInput("hi", ()), NullSink())
    await prompt.result_task
    await reopen_manager.close(view.conversation_id)

    events.clear()
    reopen_factory = FakeProcessFactory(block_new_session=True)
    reopen_mgr2 = AcpConversationManager(
        store,
        FakeRuntimeCatalog(_contract(tmp_path)),
        reopen_factory,
        PresentationCache(paths.presentation_root),
        target_available=lambda _binding: True,
        daemon_manager=FakeDaemonManager(),
    )
    reopen_task = asyncio.create_task(reopen_mgr2.reopen(view.conversation_id, _reopen()))
    await asyncio.wait_for(reopen_factory.process_created.wait(), timeout=2.0)
    proc2 = reopen_factory.processes[0]
    orig_retire2 = proc2.retire

    async def tracked_retire2(*, send_close=True, release_claim=True):
        result = await orig_retire2(send_close=send_close, release_claim=release_claim)
        events.append(f"retire_{send_close}")
        return result

    proc2.retire = tracked_retire2  # type: ignore[method-assign]
    await asyncio.wait_for(proc2.new_session_started.wait(), timeout=2.0)

    shutdown_task2 = asyncio.create_task(reopen_mgr2.shutdown())
    await asyncio.sleep(0.05)
    assert events == []
    assert not shutdown_task2.done()

    proc2.release_new_session.set()
    with pytest.raises(RuntimeUnavailable):
        await reopen_task
    await asyncio.wait_for(shutdown_task2, timeout=2.0)
    assert events == ["retire_True", "daemon_shutdown"]


NOTICE_TEXT = (
    "[Notice from Rook, not written by the user] This conversation is now connected to another Rhino document "
    "than before, or to the same file after it was closed and opened again. Objects, layers, Grasshopper "
    "components and undo steps from earlier in this conversation may not be in it. Before you answer or change "
    "anything, read the current document with rhino_document and rhino_objects, and the Grasshopper canvas with "
    "gh_snapshot if you worked on one."
)
OTHER_UUID = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
BINDING_B = replace(_binding(), rhino_document_serial=18)


def _open_process(manager, conversation_id: str) -> FakeOwnedProcess:
    return manager._resident[conversation_id].process


async def _prompt(manager, conversation_id: str, text: str, images=()) -> PromptResult:
    supervisor = await manager.start_prompt(conversation_id, PromptInput(text, images), NullSink())
    return await supervisor.result_task


async def _sent_texts(manager, conversation_id: str, text: str) -> list[str]:
    process = _open_process(manager, conversation_id)
    await _prompt(manager, conversation_id, text)
    return [block.text for block in process.prompts[-1]]


async def _used_in_a(tmp_path: Path) -> SimpleNamespace:
    """A closed conversation that completed one prompt in document A, saved in folder_a."""
    folder_a = tmp_path / "folder-a"
    folder_b = tmp_path / "folder-b"
    folder_a.mkdir()
    folder_b.mkdir()
    manager, store, _, factory, paths = _manager(tmp_path)
    view = await manager.create(CreateConversationRequest(_binding(), str(folder_a), None, None))
    assert await _sent_texts(manager, view.conversation_id, "first") == ["first"]
    await manager.close(view.conversation_id)
    return SimpleNamespace(
        manager=manager,
        store=store,
        factory=factory,
        paths=paths,
        cid=view.conversation_id,
        folder_a=folder_a,
        folder_b=folder_b,
        notice=paths.notice_path(view.conversation_id),
    )


async def _unconfirmed_retire(*, send_close=True, release_claim=True) -> RetirementResult:
    """The shipped runtime when it cannot confirm that its worker ended: the claim stays."""
    del send_close, release_claim
    return RetirementResult(
        clean=False,
        child_exit_observed=True,
        stderr_total_bytes=0,
        stderr_truncated=False,
        stderr_failure_code=None,
        worker_exit_confirmed=False,
    )


@pytest.mark.asyncio
async def test_the_same_document_is_no_change(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    view = await used.manager.reopen(used.cid, _reopen())
    assert view.document_changed is False
    assert await _sent_texts(used.manager, used.cid, "hi") == ["hi"]
    assert used.store.get(used.cid).binding == _binding()
    assert not used.notice.exists()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "change",
    [
        {"rhino_document_serial": 18},  # closed and opened again
        {"host_generation_id": OTHER_UUID, "route_process_id": 77},  # Rhino restarted, same serial
    ],
)
async def test_another_document_is_bound_and_the_model_is_told_once(tmp_path: Path, change):
    used = await _used_in_a(tmp_path)
    manager, store, paths, cid = used.manager, used.store, used.paths, used.cid
    new = replace(_binding(), **change)

    view = await manager.reopen(cid, _reopen(new, folder=str(used.folder_b)))

    assert view.document_changed is True
    process = used.factory.processes[-1]
    assert process.mcp_env["ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER"] == str(new.rhino_document_serial)
    assert process.mcp_env["ROOK_MCP_TARGET_HOST_GENERATION_ID"] == new.host_generation_id
    assert process.mcp_env["ROOK_MCP_TARGET_PROCESS_ID"] == str(new.route_process_id)
    assert process.mcp_env["ROOK_MCP_TOOL_PROFILE"] == _binding().profile
    assert Path(process.mcp_cwd) == used.folder_b.resolve() == Path(process.association.working_directory)
    assert store.get(cid).binding == _binding() and not used.notice.exists()  # nothing written yet
    assert await _sent_texts(manager, cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert store.get(cid).binding == new and not used.notice.exists()
    assert store.get(cid).working_directory == str(used.folder_a.resolve())  # Prime's own record of the session
    assert await _sent_texts(manager, cid, "again") == ["again"]
    assert NOTICE_TEXT == REBOUND_DOCUMENT_NOTICE
    assert "Notice from Rook" not in json.dumps(PresentationCache(paths.presentation_path(cid)).load().turns)


@pytest.mark.asyncio
async def test_another_document_keeps_the_stored_profile(tmp_path: Path):
    folder = tmp_path / "saved"
    folder.mkdir()
    manager, store, _, factory, _ = _manager(tmp_path)
    readonly = replace(_binding(), profile="readonly")
    view = await manager.create(CreateConversationRequest(readonly, str(folder), None, None))
    await _prompt(manager, view.conversation_id, "first")
    await manager.close(view.conversation_id)

    await manager.reopen(view.conversation_id, _reopen(BINDING_B))
    await _prompt(manager, view.conversation_id, "hi")

    assert factory.processes[-1].mcp_env["ROOK_MCP_TOOL_PROFILE"] == "readonly"
    assert store.get(view.conversation_id).binding == replace(BINDING_B, profile="readonly")


@pytest.mark.asyncio
async def test_another_serial_in_the_same_folder_is_another_document(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    view = await used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_a)))
    process = used.factory.processes[-1]
    assert view.document_changed is True
    assert Path(process.mcp_cwd) == used.folder_a.resolve()
    assert process.mcp_env["ROOK_MCP_TARGET_DOCUMENT_SERIAL_NUMBER"] == "18"
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]


@pytest.mark.asyncio
@pytest.mark.parametrize("requested", ["folder-b", "missing", "none", "relative", "file"])
async def test_reopening_does_not_need_the_stored_folder(tmp_path: Path, monkeypatch, requested):
    used = await _used_in_a(tmp_path)
    used.folder_a.rmdir()
    (tmp_path / "file.3dm").write_bytes(b"")
    monkeypatch.chdir(tmp_path)
    folder = {
        "folder-b": str(used.folder_b),
        "missing": str(tmp_path / "missing"),
        "none": None,
        "relative": "folder-b",
        "file": str(tmp_path / "file.3dm"),
    }[requested]
    launches = used.factory.launch_count

    await used.manager.reopen(used.cid, _reopen(BINDING_B, folder=folder))

    assert used.factory.launch_count == launches + 1
    expected = used.folder_b if requested == "folder-b" else used.paths.workspace_path(used.cid)
    assert expected.is_dir()
    process = used.factory.processes[-1]
    assert Path(process.mcp_cwd) == expected.resolve() == Path(process.association.working_directory)
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]


@pytest.mark.asyncio
@pytest.mark.parametrize("winerror", [64, 1231, 1326])
async def test_an_unreachable_folder_opens_in_the_workspace(tmp_path: Path, monkeypatch, winerror):
    used = await _used_in_a(tmp_path)
    launches = used.factory.launch_count
    finalpath = ntpath._getfinalpathname

    def unreachable(path):
        if str(path).lower() == str(used.folder_a).lower():
            raise OSError(22, "injected", str(path), winerror)
        return finalpath(path)

    monkeypatch.setattr(ntpath, "_getfinalpathname", unreachable)
    with pytest.raises(OSError):
        used.folder_a.resolve()

    view = await used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_a)))

    assert view.document_changed is True
    assert used.factory.launch_count == launches + 1
    workspace = used.paths.workspace_path(used.cid)
    assert Path(used.factory.processes[-1].mcp_cwd) == workspace.resolve()
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert used.store.get(used.cid).binding == BINDING_B


@pytest.mark.asyncio
@pytest.mark.parametrize("stop_reason", ["cancelled", "max_tokens"])
async def test_a_first_prompt_that_does_not_end_normally_keeps_the_notice_due(tmp_path: Path, stop_reason):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    used.factory.stop_reason = stop_reason
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()

    used.factory.stop_reason = "end_turn"
    assert await _sent_texts(used.manager, used.cid, "again") == [REBOUND_DOCUMENT_NOTICE, "again"]
    assert not used.notice.exists()
    assert used.store.get(used.cid).binding == BINDING_B


@pytest.mark.asyncio
async def test_a_binding_that_cannot_be_saved_leaves_the_notice_for_the_next_opening(tmp_path: Path, monkeypatch):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))

    def fail(*_args):
        raise PermissionError("injected")

    with monkeypatch.context() as patch:
        patch.setattr(used.store, "replace_binding", fail)
        result = await _prompt(used.manager, used.cid, "hi")
        assert await _sent_texts(used.manager, used.cid, "same opening") == [REBOUND_DOCUMENT_NOTICE, "same opening"]
    assert result.outcome == "settled"
    turns = PresentationCache(used.paths.presentation_path(used.cid)).load().turns
    assert [(turn["userText"], turn["assistantText"]) for turn in turns] == [
        ("first", "answer"), ("hi", "answer"), ("same opening", "answer")
    ]
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()

    await used.manager.close(used.cid)
    view = await used.manager.reopen(used.cid, _reopen())
    assert view.document_changed is True
    assert await _sent_texts(used.manager, used.cid, "back") == [REBOUND_DOCUMENT_NOTICE, "back"]
    assert not used.notice.exists()


@pytest.mark.asyncio
async def test_a_marker_that_cannot_be_deleted_gives_both_notices_once_more(tmp_path: Path, monkeypatch):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    unlink = Path.unlink

    def fail(path, *args, **kwargs):
        if path == used.notice:
            raise PermissionError("injected")
        return unlink(path, *args, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(Path, "unlink", fail)
        result = await _prompt(used.manager, used.cid, "hi")
        assert await _sent_texts(used.manager, used.cid, "same opening") == [REBOUND_DOCUMENT_NOTICE, "same opening"]
    assert result.outcome == "settled"
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == BINDING_B

    await used.manager.close(used.cid)
    assert (await used.manager.reopen(used.cid, _reopen(BINDING_B))).document_changed is True
    assert await _sent_texts(used.manager, used.cid, "once more") == [REBOUND_DOCUMENT_NOTICE, "once more"]
    assert not used.notice.exists()
    await used.manager.close(used.cid)
    assert (await used.manager.reopen(used.cid, _reopen(BINDING_B))).document_changed is False


@pytest.mark.asyncio
async def test_a_cancelled_prompt_in_b_is_still_a_change_back_in_a(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    used.factory.stop_reason = "cancelled"
    await _prompt(used.manager, used.cid, "hi")
    await used.manager.close(used.cid)

    used.factory.stop_reason = "end_turn"
    view = await used.manager.reopen(used.cid, _reopen())
    assert view.document_changed is True
    assert await _sent_texts(used.manager, used.cid, "back") == [REBOUND_DOCUMENT_NOTICE, "back"]
    assert used.store.get(used.cid).binding == _binding()
    assert not used.notice.exists()


@pytest.mark.asyncio
async def test_nothing_is_sent_when_the_marker_cannot_be_written(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    process = _open_process(used.manager, used.cid)
    used.store.paths = replace(used.paths, conversations_root=tmp_path / "gone")

    with pytest.raises(DocumentChangeNotSaved, match="document_change_not_saved"):
        await used.manager.start_prompt(used.cid, PromptInput("hi", ()), NullSink())
    assert process.prompts == []
    assert used.manager._resident[used.cid].active_prompt is None

    used.store.paths = used.paths
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert used.store.get(used.cid).binding == BINDING_B


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "command",
    [
        "/goal resume",
        "/compact",
        "/goal",
        "/goal Build a tower",
        "/goal clear now",
        "/goal CLEAR",
        "/goal  clear",
        "/goal clear\n",  # ordinary text for Prime 0.8.1
        "/goal clear\x1f",  # a new goal for Prime 0.10.8, although str.rstrip() would remove it
    ],
)
async def test_a_command_is_refused_until_the_model_was_told(tmp_path: Path, command: str):
    """With the notice in front Prime would take it as ordinary text; without it, '/goal resume' would start work."""
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    process = _open_process(used.manager, used.cid)

    with pytest.raises(InvalidPrompt) as refused:
        await used.manager.start_prompt(used.cid, PromptInput(command, ()), NullSink())
    assert str(refused.value) == (
        "This conversation now works in another document. Send a normal message first, "
        "so that Prime is told; then repeat the command. To drop an unfinished goal, send /goal clear now: "
        "a normal message would continue it."
    )
    assert process.prompts == [] and not used.notice.exists()
    assert used.manager._resident[used.cid].active_prompt is None
    assert used.store.get(used.cid).binding == _binding()

    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert await _sent_texts(used.manager, used.cid, command) == [command]


@pytest.mark.asyncio
@pytest.mark.parametrize("command", ["/goal clear", "/goal stop", "/goal pause", "/goal clear \t"])
async def test_an_old_goal_can_be_stopped_before_the_model_is_told(tmp_path: Path, command: str):
    """The first ordinary message would continue it."""
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))

    assert await _sent_texts(used.manager, used.cid, command) == [command]
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()

    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert not used.notice.exists()
    assert used.store.get(used.cid).binding == BINDING_B


@pytest.mark.asyncio
@pytest.mark.parametrize("next_binding", [_binding(), BINDING_B])
async def test_the_notice_stays_due_when_only_a_goal_was_dropped(tmp_path: Path, next_binding: RookBinding):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    await _prompt(used.manager, used.cid, "/goal clear")
    await used.manager.close(used.cid)

    assert (await used.manager.reopen(used.cid, _reopen(next_binding))).document_changed is True
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]


@pytest.mark.asyncio
async def test_a_goal_command_with_an_image_is_refused_until_the_model_was_told(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    used.factory.image_supported = True
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    image = ValidatedImage(
        file_name="one.png",
        mime_type="image/png",
        binary_bytes=8,
        width=1,
        height=1,
        sha256="A" * 64,
        acp_block=ImageContentBlock(type="image", data="iVBORw0KGgo=", mime_type="image/png"),
    )
    with pytest.raises(InvalidPrompt):
        await _prompt(used.manager, used.cid, "/goal clear", (image,))
    assert _open_process(used.manager, used.cid).prompts == []


@pytest.mark.asyncio
async def test_only_a_slash_at_the_very_start_makes_a_command(tmp_path: Path):
    """Measured with Prime 0.10.8: after any leading white space the text goes to the model."""
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    assert await _sent_texts(used.manager, used.cid, " /goal resume") == [REBOUND_DOCUMENT_NOTICE, " /goal resume"]


def _blocked_check(monkeypatch, which: str) -> SimpleNamespace:
    """One of the two folder checks of a reopening waits, like one on a share that does not answer."""
    state = SimpleNamespace(entered=threading.Event(), answer=threading.Event(), answered=[])

    def wait() -> None:
        state.entered.set()
        state.answered.append(state.answer.wait(5))

    if which == "saved folder":
        check = AcpConversationManager._saved_working_directory

        def blocked(value):
            wait()
            return check(value)

        monkeypatch.setattr(AcpConversationManager, "_saved_working_directory", staticmethod(blocked))
    else:
        validate = acp_conversation.validate_prime_session_header

        def blocked_validate(path, *, expected_id, **kwargs):
            if expected_id is not None:  # not for the first prompt of another conversation
                wait()
            return validate(path, expected_id=expected_id, **kwargs)

        monkeypatch.setattr(acp_conversation, "validate_prime_session_header", blocked_validate)
    return state


CHECKS = pytest.mark.parametrize("which", ["saved folder", "session header"])


@pytest.mark.asyncio
@CHECKS
async def test_other_conversations_go_on_while_a_reopened_one_is_checked(tmp_path: Path, monkeypatch, which):
    used = await _used_in_a(tmp_path)
    other = (await used.manager.create(CreateConversationRequest(_binding(), None, None, None))).conversation_id
    check = _blocked_check(monkeypatch, which)
    reopening = asyncio.create_task(used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_b))))
    try:
        assert await asyncio.to_thread(check.entered.wait, 5)
        assert await _sent_texts(used.manager, other, "hi") == ["hi"]
        assert check.answered == [] and not reopening.done()
    finally:
        check.answer.set()
    assert (await reopening).document_changed is True
    assert Path(_open_process(used.manager, used.cid).mcp_cwd) == used.folder_b.resolve()


@pytest.mark.asyncio
@CHECKS
async def test_a_reopening_cancelled_while_it_is_checked_frees_the_conversation(tmp_path: Path, monkeypatch, which):
    used = await _used_in_a(tmp_path)
    launches = used.factory.launch_count
    check = _blocked_check(monkeypatch, which)
    reopening = asyncio.create_task(used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_b))))
    try:
        assert await asyncio.to_thread(check.entered.wait, 5)
        assert list(used.paths.claims_root.iterdir()) != []
        reopening.cancel()
        with pytest.raises(asyncio.CancelledError):
            await reopening
        assert check.answered == []  # still waiting
        assert list(used.paths.claims_root.iterdir()) == []
    finally:
        check.answer.set()
    assert used.factory.launch_count == launches
    assert (await used.manager.reopen(used.cid, _reopen(BINDING_B))).document_changed is True


@pytest.mark.asyncio
@CHECKS
async def test_shutdown_does_not_wait_for_the_check_of_a_reopening(tmp_path: Path, monkeypatch, which):
    used = await _used_in_a(tmp_path)
    launches = used.factory.launch_count
    check = _blocked_check(monkeypatch, which)
    reopening = asyncio.create_task(used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_b))))
    try:
        assert await asyncio.to_thread(check.entered.wait, 5)
        assert list(used.paths.claims_root.iterdir()) != []
        await asyncio.wait_for(used.manager.shutdown(), timeout=2)
        assert check.answered == []  # still waiting
        assert list(used.paths.claims_root.iterdir()) == []
        with pytest.raises(RuntimeUnavailable, match="shutting down"):
            await reopening
    finally:
        check.answer.set()
    await asyncio.get_running_loop().shutdown_default_executor()  # the check has ended
    assert used.factory.launch_count == launches
    assert not used.paths.workspace_path(used.cid).exists()


@pytest.mark.asyncio
async def test_shutdown_waits_until_a_reopening_past_its_checks_has_freed_the_claim(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    launches = used.factory.launch_count
    asked, answer = asyncio.Event(), asyncio.Event()

    async def available(_binding) -> bool:
        asked.set()
        await answer.wait()
        return True

    used.manager._target_available = available
    reopening = asyncio.create_task(used.manager.reopen(used.cid, _reopen(BINDING_B)))
    await asyncio.wait_for(asked.wait(), timeout=2)
    shutdown = asyncio.create_task(used.manager.shutdown())
    await asyncio.sleep(0.05)
    assert not shutdown.done()
    answer.set()
    await asyncio.wait_for(shutdown, timeout=2)
    assert list(used.paths.claims_root.iterdir()) == []
    assert used.factory.launch_count == launches
    with pytest.raises(RuntimeUnavailable, match="shutting down"):
        await reopening


@pytest.mark.asyncio
async def test_a_check_that_outlives_its_reopening_does_not_bring_a_deleted_folder_back(tmp_path: Path, monkeypatch):
    used = await _used_in_a(tmp_path)
    with monkeypatch.context() as patch:
        check = _blocked_check(patch, "saved folder")
        reopening = asyncio.create_task(
            used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(tmp_path / "missing")))
        )
        assert await asyncio.to_thread(check.entered.wait, 5)
    try:
        reopening.cancel()
        with pytest.raises(asyncio.CancelledError):
            await reopening
        assert (await used.manager.delete(used.cid)).artifacts_removed
        assert check.answered == []  # still waiting
    finally:
        check.answer.set()
    await asyncio.get_running_loop().shutdown_default_executor()  # the check has ended
    assert check.answered == [True]
    assert not used.paths.workspace_path(used.cid).exists()


@pytest.mark.asyncio
async def test_a_transport_failure_in_the_first_prompt_keeps_marker_and_claim(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    _open_process(used.manager, used.cid).retire = _unconfirmed_retire
    used.factory.raise_prompt = True
    assert (await _prompt(used.manager, used.cid, "hi")).outcome == "error"
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()

    with pytest.raises(SessionRecoveryRequired):
        await used.manager.reopen(used.cid, _reopen(BINDING_B))
    (claim,) = used.paths.claims_root.glob("*.open.claim")
    claim.unlink()
    used.factory.raise_prompt = False
    assert (await used.manager.reopen(used.cid, _reopen(BINDING_B))).document_changed is True
    assert await _sent_texts(used.manager, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]


async def _blocked_first_prompt_in_b(used: SimpleNamespace, *, ends: str) -> ActivePromptSupervisor:
    """`ends`: how Prime answers once it is asked to cancel."""
    used.factory.block_prompt = True
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    process = _open_process(used.manager, used.cid)
    if ends == "end_turn":

        async def finish_normally():
            process.release_prompt.set()

        process.cancel = finish_normally
    supervisor = await used.manager.start_prompt(used.cid, PromptInput("hi", ()), NullSink())
    await process.prompt_started.wait()
    return supervisor


@pytest.mark.asyncio
@pytest.mark.parametrize("ends", ["cancelled", "end_turn"])
@pytest.mark.parametrize("operation", ["close", "shutdown", "daemon_exit"])
async def test_closing_during_the_first_prompt_keeps_the_notice_for_the_next_opening(tmp_path: Path, operation, ends):
    used = await _used_in_a(tmp_path)
    supervisor = await _blocked_first_prompt_in_b(used, ends=ends)

    if operation == "close":
        await used.manager.close(used.cid)
    elif operation == "shutdown":
        await used.manager.shutdown()
    else:
        from rook.agent.chat.acp_process import PrimeLaunch

        _open_process(used.manager, used.cid).launch = PrimeLaunch(
            argv=(), environment={}, cwd=tmp_path, schema_version=2, daemon_generation_id=10
        )
        await used.manager._handle_daemon_exit(SimpleNamespace(generation_id=10))

    result = await supervisor.result_task
    assert result.outcome == ("settled" if ends == "end_turn" else "cancelled")
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()

    later, store, _, _, _ = _manager(tmp_path)
    if operation == "daemon_exit":
        with pytest.raises(SessionRecoveryRequired):
            await later.reopen(used.cid, _reopen(BINDING_B))
        (claim,) = used.paths.claims_root.glob("*.open.claim")
        claim.unlink()
    assert (await later.reopen(used.cid, _reopen(BINDING_B))).document_changed is True
    assert await _sent_texts(later, used.cid, "hi") == [REBOUND_DOCUMENT_NOTICE, "hi"]
    assert store.get(used.cid).binding == BINDING_B


@pytest.mark.asyncio
async def test_a_close_that_overtakes_the_settlement_leaves_the_binding_alone(tmp_path: Path, monkeypatch):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    answered = asyncio.Event()
    publish = PresentationCache.publish

    def published(*args, **kwargs):
        answered.set()
        return publish(*args, **kwargs)

    monkeypatch.setattr(PresentationCache, "publish", published)
    supervisor = await used.manager.start_prompt(used.cid, PromptInput("hi", ()), NullSink())
    lock = used.manager._admission_lock
    await lock.acquire()
    close = asyncio.create_task(used.manager.close(used.cid))  # first in line for the lock
    await answered.wait()
    lock.release()

    await asyncio.wait_for(close, timeout=5)
    assert (await supervisor.result_task).outcome == "settled"
    assert used.notice.exists()
    assert used.store.get(used.cid).binding == _binding()


@pytest.mark.asyncio
@pytest.mark.parametrize("ends", ["cancelled", "end_turn"])
async def test_delete_during_the_first_prompt_removes_record_and_marker(tmp_path: Path, ends):
    used = await _used_in_a(tmp_path)
    supervisor = await _blocked_first_prompt_in_b(used, ends=ends)
    assert used.notice.exists()

    result = await used.manager.delete(used.cid)

    assert result.association_removed and result.artifacts_removed
    await supervisor.result_task
    assert not used.paths.conversation_path(used.cid).exists()
    assert not used.notice.exists()
    assert not used.paths.workspace_path(used.cid).exists()
    assert not list(used.paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_delete_without_worker_exit_confirmation_keeps_record_marker_and_claim(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    supervisor = await _blocked_first_prompt_in_b(used, ends="cancelled")
    _open_process(used.manager, used.cid).retire = _unconfirmed_retire

    with pytest.raises(SessionRecoveryRequired):
        await used.manager.delete(used.cid)

    await supervisor.result_task
    assert used.store.get(used.cid).binding == _binding()
    assert used.notice.exists()
    assert list(used.paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
async def test_b_without_a_prompt_leaves_no_trace_back_in_a(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    assert (await used.manager.reopen(used.cid, _reopen(BINDING_B))).document_changed is True
    await used.manager.close(used.cid)
    assert (await used.manager.reopen(used.cid, _reopen())).document_changed is False
    assert await _sent_texts(used.manager, used.cid, "hi") == ["hi"]


@pytest.mark.asyncio
async def test_reopening_an_open_conversation_changes_nothing(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen())
    resident = used.manager._resident[used.cid]
    record = used.paths.conversation_path(used.cid).read_bytes()

    with pytest.raises(SessionRecoveryRequired):
        await used.manager.reopen(used.cid, _reopen(BINDING_B))

    assert used.manager._resident[used.cid] is resident
    assert resident.binding == _binding()
    assert resident.notice_due is False
    assert used.paths.conversation_path(used.cid).read_bytes() == record
    assert not used.notice.exists()


@pytest.mark.asyncio
async def test_images_follow_the_notice_and_the_text(tmp_path: Path):
    used = await _used_in_a(tmp_path)
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    image = ValidatedImage(
        file_name="one.png",
        mime_type="image/png",
        binary_bytes=8,
        width=1,
        height=1,
        sha256="A" * 64,
        acp_block=ImageContentBlock(type="image", data="iVBORw0KGgo=", mime_type="image/png"),
    )
    await _prompt(used.manager, used.cid, "inspect", (image,))
    assert _open_process(used.manager, used.cid).prompts == [[
        TextContentBlock(type="text", text=REBOUND_DOCUMENT_NOTICE),
        TextContentBlock(type="text", text="inspect"),
        image.acp_block,
    ]]


@pytest.mark.asyncio
@pytest.mark.parametrize("field", ["id", "cwd"])
async def test_a_session_file_of_another_conversation_is_refused_before_launch(tmp_path: Path, field):
    used = await _used_in_a(tmp_path)
    session = used.paths.session_path(used.cid)
    header = json.loads(session.read_text(encoding="utf-8"))
    header[field] = "another-session" if field == "id" else str(used.folder_b)
    session.write_text(json.dumps(header) + "\n", encoding="utf-8")
    launches = used.factory.launch_count

    with pytest.raises(SessionUnavailable):
        await used.manager.reopen(used.cid, _reopen(BINDING_B, folder=str(used.folder_b)))

    assert used.factory.launch_count == launches
    assert not list(used.paths.claims_root.glob("*.open.claim"))


@pytest.mark.asyncio
@pytest.mark.parametrize("closed_first", [False, True])
@pytest.mark.parametrize("stop_reason", ["end_turn", "cancelled"])
async def test_delete_removes_marker_and_workspace_but_not_the_document_folder(
    tmp_path: Path, stop_reason, closed_first
):
    used = await _used_in_a(tmp_path)
    (used.folder_a / "model.3dm").write_bytes(b"user file")
    await used.manager.reopen(used.cid, _reopen(BINDING_B))
    workspace = used.paths.workspace_path(used.cid)
    (workspace / "made-by-prime.txt").write_text("x", encoding="utf-8")
    used.factory.stop_reason = stop_reason
    await _prompt(used.manager, used.cid, "hi")
    assert used.notice.exists() is (stop_reason == "cancelled")
    if closed_first:
        await used.manager.close(used.cid)

    result = await used.manager.delete(used.cid)

    assert result.association_removed and result.artifacts_removed
    assert not used.paths.conversation_path(used.cid).exists()
    assert not used.notice.exists()
    assert not workspace.exists()
    assert (used.folder_a / "model.3dm").read_bytes() == b"user file"
