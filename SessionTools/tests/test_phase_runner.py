from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))

from mighty_ai_tools.phase_runner import (
    RunnerError,
    _is_service_access_error,
    advance_phase,
    apply_coordinated_decision,
    attach_orchestration,
    close_orchestration,
    cancel_orchestration,
    complete_phase,
    continue_phase,
    enter_review,
    inspect_orchestration,
    list_orchestration_runs,
    record_coordinated_decision,
    rebind_attached_orchestration,
    resume_attached_orchestration,
    rewind_phase,
    rework_phase,
    start_orchestration,
    update_progress,
)


def write_json(path: Path, value: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="ascii")


def write_manifest(root: Path) -> Path:
    (root / "master.md").write_text(
        "# Master roadmap\n",
        encoding="ascii",
    )
    for phase_id in ("01", "02"):
        (root / f"phase-{phase_id}.md").write_text(
            f"# Phase {phase_id}\n",
            encoding="ascii",
        )
    manifest = {
        "schemaVersion": "1.0",
        "generatedAt": "2026-10-20T00:00:00Z",
        "roadmapId": "runner-roadmap",
        "masterDocument": "master.md",
        "workspace": str(root),
        "phases": [
            {
                "phaseId": "01",
                "phaseNumber": 1,
                "title": "Implement",
                "goal": "Implement result",
                "predecessors": [],
                "successor": "02",
                "document": "phase-01.md",
            },
            {
                "phaseId": "02",
                "phaseNumber": 2,
                "title": "Verify",
                "goal": "Verify result",
                "predecessors": ["01"],
                "successor": None,
                "document": "phase-02.md",
            },
        ],
    }
    path = root / "phase-manifest.json"
    write_json(path, manifest)
    return path


def write_capabilities(root: Path, **overrides: object) -> Path:
    marker = {
        "contractVersion": "1.0",
        "launchArgument": "--launch-request",
        "requestTransport": "json-file",
        "statusTransport": "json-file",
        "supportsAttachments": True,
        "supportsSessionControl": True,
        "controlTransport": "json-file",
        "controlContractVersion": "1.0",
        "supportsSessionContinuation": True,
        "continuationPromptMaxCharacters": 32768,
        "continuationAttachmentLimit": 32,
        "supportsExternalAssistantMessages": True,
        "externalAssistantMessageTransport": "json-file",
        "externalAssistantMessageContractVersion": "1.0",
        "controlActions": ["continue", "replace", "close"],
        "controlDispositions": ["abandon", "summarize_and_store", "transcript_only"],
        "sessionStates": [
            "starting",
            "connecting",
            "running",
            "waiting_user",
            "idle",
            "failed",
            "closing",
            "closed",
        ],
    }
    marker.update(overrides)
    path = root / "session-launch-capabilities.json"
    write_json(path, marker)
    return path


def candidate_result(phase_id: str = "01") -> dict[str, object]:
    return {
        "schemaVersion": "1.0",
        "roadmapId": "runner-roadmap",
        "phaseId": phase_id,
        "summary": f"Phase {phase_id} passed.",
        "acceptanceCriteria": [
            {
                "id": f"P{phase_id}-A01",
                "passed": True,
                "evidence": "Focused behavior passed.",
            }
        ],
        "validation": [
            {
                "command": "python -m unittest",
                "passed": True,
                "evidence": "The focused suite passed.",
            }
        ],
        "filesChanged": ["src\\feature.py"],
    }


def state_from(response: dict[str, object]) -> dict[str, object]:
    return json.loads(Path(str(response["statePath"])).read_text(encoding="ascii"))


def write_session_status(
    request_path: Path,
    *,
    state: str,
    process_id: int = 4321,
    updated_at: str = "2026-10-20T01:00:00Z",
    command_id: str | None = None,
    command_state: str | None = None,
    error: str | None = None,
) -> None:
    request = json.loads(request_path.read_text(encoding="ascii"))
    status = {
        "contractVersion": "1.0",
        "launchId": request["launchId"],
        "sessionLabel": request["sessionLabel"],
        "processId": process_id,
        "sessionId": "test-session",
        "workspace": request["workspace"],
        "state": state,
        "startedAt": "2026-10-20T00:00:00Z",
        "updatedAt": updated_at,
        "lastActivityAt": updated_at,
        "isWorking": state == "running",
        "hasPendingQuestion": state == "waiting_user",
        "error": (
            error
            if error is not None
            else "test failure" if state == "failed" else None
        ),
        "lastControlCommandId": command_id,
        "lastControlCommandState": command_state,
        "lastControlCommandError": (
            "replacement failed" if command_state == "failed" else None
        ),
    }
    write_json(Path(request["sessionStatusPath"]), status)


class PhaseRunnerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.manifest = write_manifest(self.root)
        self.executable = self.root / "TurboPilot.exe"
        self.executable.write_bytes(b"test")
        write_capabilities(self.root)

    def tearDown(self) -> None:
        self.temporary.cleanup()

    def start(self, process_id: int = 4321) -> dict[str, object]:
        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=process_id,
        ):
            return start_orchestration(
                self.manifest,
                self.executable,
            )

    def complete(self, response: dict[str, object], phase_id: str = "01") -> Path:
        candidate = self.root / f"candidate-{phase_id}.json"
        write_json(candidate, candidate_result(phase_id))
        return complete_phase(response["statePath"], candidate)

    def attach(self) -> dict[str, object]:
        return attach_orchestration(
            self.manifest,
            self.executable,
            os.getpid(),
            "history-session",
        )

    def acknowledge_replacement(
        self,
        response: dict[str, object],
    ) -> dict[str, object]:
        state = state_from(response)
        pending = state["pendingReplacement"]
        self.assertIsInstance(pending, dict)
        write_session_status(
            Path(pending["requestPath"]),
            state="idle",
            process_id=os.getpid(),
        )
        return state

    def test_start_uses_native_control_contract(self) -> None:
        response = self.start()
        state = state_from(response)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )

        self.assertFalse(response["reused"])
        self.assertEqual(state["processId"], 4321)
        self.assertEqual(state["activePhaseId"], "01")
        self.assertEqual(
            set(request),
            {
                "contractVersion",
                "launchId",
                "sessionLabel",
                "workspace",
                "attachments",
                "initialPrompt",
                "mode",
                "sessionStatusPath",
                "sessionControlPath",
            },
        )
        self.assertEqual(request["sessionControlPath"], state["controlPath"])
        self.assertEqual(state["cancelRequested"], False)
        self.assertIn("do not ask setup", request["initialPrompt"].lower())
        self.assertIn('python "', request["initialPrompt"])
        self.assertIn('--state "', request["initialPrompt"])
        self.assertIn("After completion, stop", request["initialPrompt"])

    def test_attach_starts_orchestrator_without_launching_process(self) -> None:
        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process"
        ) as launch:
            response = self.attach()

        state = state_from(response)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(response["activeRole"], "orchestrator")
        self.assertEqual(state["processId"], os.getpid())
        self.assertEqual(request["mode"], "phase-orchestrator.agent")
        self.assertIn("--action dispatch", request["initialPrompt"])
        self.assertEqual(len(request["attachments"]), 2)
        launch.assert_not_called()

    def test_coordinated_dispatch_completion_review_and_advance(self) -> None:
        response = self.attach()
        decision = record_coordinated_decision(
            response["statePath"],
            "dispatch",
        )
        self.assertEqual(decision["action"], "dispatch")

        pending = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        state = self.acknowledge_replacement(pending)
        executor_request = Path(state["pendingReplacement"]["requestPath"])
        dispatched = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        dispatched_state = state_from(dispatched)
        self.assertEqual(dispatched["activeRole"], "executor")
        self.assertEqual(dispatched_state["phaseState"], "running")
        self.assertFalse(Path(decision["decisionPath"]).exists())
        journal_path = Path(dispatched_state["runDirectory"]) / "orchestrator-decisions.json"
        journal = json.loads(journal_path.read_text(encoding="ascii"))
        self.assertEqual([item["action"] for item in journal], ["dispatch"])

        self.complete(response)
        review_pending = enter_review(response["statePath"], timeout=0)
        review_state = self.acknowledge_replacement(review_pending)
        review_request = Path(review_state["pendingReplacement"]["requestPath"])
        reviewed = enter_review(response["statePath"], timeout=0)
        reviewed_state = state_from(reviewed)
        review_launch = json.loads(review_request.read_text(encoding="ascii"))
        self.assertEqual(reviewed["activeRole"], "orchestrator")
        self.assertEqual(reviewed_state["phaseState"], "completed")
        self.assertNotEqual(executor_request, review_request)
        self.assertIn(str(journal_path), review_launch["attachments"])

        record_coordinated_decision(response["statePath"], "advance")
        advance_pending = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        self.acknowledge_replacement(advance_pending)
        advanced = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        self.assertEqual(advanced["activePhaseId"], "02")
        self.assertEqual(advanced["activeRole"], "executor")

    def test_final_coordinated_advance_releases_without_close_command(self) -> None:
        response = self.attach()
        record_coordinated_decision(response["statePath"], "dispatch")
        pending = apply_coordinated_decision(response["statePath"], timeout=0)
        self.acknowledge_replacement(pending)
        apply_coordinated_decision(response["statePath"], timeout=0)
        self.complete(response)
        review_pending = enter_review(response["statePath"], timeout=0)
        self.acknowledge_replacement(review_pending)
        enter_review(response["statePath"], timeout=0)
        record_coordinated_decision(response["statePath"], "advance")
        successor_pending = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        self.acknowledge_replacement(successor_pending)
        apply_coordinated_decision(response["statePath"], timeout=0)

        self.complete(response, "02")
        review_pending = enter_review(response["statePath"], timeout=0)
        self.acknowledge_replacement(review_pending)
        enter_review(response["statePath"], timeout=0)
        decision = record_coordinated_decision(response["statePath"], "advance")
        completed = apply_coordinated_decision(
            response["statePath"],
            timeout=0,
        )
        state = state_from(response)

        self.assertEqual(completed["phaseState"], "closed")
        self.assertEqual(completed["activeRole"], "orchestrator")
        self.assertFalse(Path(state["controlPath"]).exists())
        self.assertFalse(Path(decision["decisionPath"]).exists())

    def test_rebind_reconstructs_active_role_in_new_launch(self) -> None:
        response = self.attach()
        decision = record_coordinated_decision(
            response["statePath"],
            "dispatch",
        )
        before = state_from(response)
        rebound = rebind_attached_orchestration(
            response["statePath"],
            os.getpid(),
        )
        after = state_from(response)

        self.assertEqual(rebound["activeRole"], "orchestrator")
        self.assertNotEqual(before["activeLaunchId"], after["activeLaunchId"])
        self.assertEqual(after["processId"], os.getpid())
        rebound_decision = json.loads(
            Path(decision["decisionPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(
            rebound_decision["targetLaunchId"],
            after["activeLaunchId"],
        )

    def test_rebind_executor_preserves_corrective_prompt(self) -> None:
        response = self.attach()
        record_coordinated_decision(response["statePath"], "dispatch")
        pending = apply_coordinated_decision(response["statePath"], timeout=0)
        self.acknowledge_replacement(pending)
        apply_coordinated_decision(response["statePath"], timeout=0)
        state = state_from(response)
        request_path = Path(state["activeRequestPath"])
        request = json.loads(request_path.read_text(encoding="ascii"))
        request["initialPrompt"] += "\nCORRECTIVE_RESUME_SENTINEL"
        write_json(request_path, request)

        rebound = rebind_attached_orchestration(
            response["statePath"],
            os.getpid(),
        )
        rebound_request = json.loads(
            Path(rebound["activeRequestPath"]).read_text(encoding="ascii")
        )

        self.assertEqual(rebound["activeRole"], "executor")
        self.assertIn(
            "CORRECTIVE_RESUME_SENTINEL",
            rebound_request["initialPrompt"],
        )

    def test_repeated_start_reuses_live_process(self) -> None:
        first = self.start()

        with mock.patch("mighty_ai_tools.phase_runner._launch_process") as launch:
            second = start_orchestration(
                self.manifest,
                self.executable,
                process_checker=lambda process_id: True,
            )

        self.assertEqual(second["statePath"], first["statePath"])
        self.assertTrue(second["reused"])
        self.assertEqual(second["processId"], 4321)
        launch.assert_not_called()

    def test_concurrent_start_launches_exactly_one_process(self) -> None:
        def delayed_launch(*args: object, **kwargs: object) -> int:
            time.sleep(0.1)
            return 4321

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            side_effect=delayed_launch,
        ) as launch:
            with ThreadPoolExecutor(max_workers=6) as executor:
                futures = [
                    executor.submit(
                        start_orchestration,
                        self.manifest,
                        self.executable,
                        "phase-executor.agent",
                        process_checker=lambda process_id: True,
                    )
                    for _ in range(6)
                ]
                results = [future.result() for future in futures]

        self.assertEqual(launch.call_count, 1)
        self.assertEqual(len({result["statePath"] for result in results}), 1)
        self.assertEqual(
            sum(not result["reused"] for result in results),
            1,
        )

    def test_dead_incomplete_process_restarts_same_phase_once(self) -> None:
        first = self.start()

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=9876,
        ) as launch:
            recovered = start_orchestration(
                self.manifest,
                self.executable,
                process_checker=lambda process_id: False,
            )

        self.assertEqual(recovered["activePhaseId"], "01")
        self.assertEqual(recovered["processId"], 9876)
        launch.assert_called_once()
        sessions = list(
            (
                self.root
                / ".mighty-ai-runs"
                / "runner-roadmap"
                / "sessions"
            ).iterdir()
        )
        self.assertEqual(len(sessions), 2)

    def test_start_rejects_missing_session_control_capability(self) -> None:
        write_capabilities(self.root, supportsSessionControl=False)

        with self.assertRaisesRegex(RunnerError, "supportsSessionControl"):
            self.start()

    def test_start_rejects_missing_external_assistant_message_capability(self) -> None:
        write_capabilities(self.root, supportsExternalAssistantMessages=False)

        with self.assertRaisesRegex(RunnerError, "supportsExternalAssistantMessages"):
            self.start()

    def test_start_rejects_missing_session_continuation_capability(self) -> None:
        write_capabilities(self.root, controlActions=["replace", "close"])

        with self.assertRaisesRegex(RunnerError, "continue"):
            self.start()

    def test_progress_and_completion_use_single_state(self) -> None:
        response = self.start()

        progress = update_progress(
            response["statePath"],
            "P01-T01",
            "Implemented the focused change.",
        )
        result_path = self.complete(response)
        state = state_from(response)

        self.assertEqual(progress["phaseState"], "running")
        self.assertEqual(state["phaseState"], "completed")
        self.assertTrue(result_path.is_file())
        result = json.loads(result_path.read_text(encoding="ascii"))
        self.assertIn("completedAt", result)
        self.assertEqual(result["phaseId"], "01")

    def test_continue_writes_idempotent_user_turn_and_waits_for_receipt(self) -> None:
        response = self.start()
        state = state_from(response)
        request_path = Path(state["activeRequestPath"])
        attachment = self.root / "continuation.md"
        attachment.write_text("continuation evidence", encoding="utf-8")
        write_session_status(request_path, state="idle")

        acknowledged = False

        def acknowledge(_: float) -> None:
            nonlocal acknowledged
            if acknowledged:
                return
            acknowledged = True
            control = json.loads(
                Path(state["controlPath"]).read_text(encoding="ascii")
            )
            write_session_status(
                request_path,
                state="running",
                command_id=control["commandId"],
                command_state="received",
            )

        continued = continue_phase(
            response["statePath"],
            "Repair the five narrowing conversions.",
            timeout=1,
            poll_seconds=0.01,
            attachments=[attachment],
            process_checker=lambda process_id: True,
            sleeper=acknowledge,
        )
        control = json.loads(
            Path(state["controlPath"]).read_text(encoding="ascii")
        )

        self.assertEqual(control["action"], "continue")
        self.assertEqual(control["targetProcessId"], 4321)
        self.assertEqual(control["targetLaunchId"], state["activeLaunchId"])
        self.assertEqual(control["targetSessionId"], "test-session")
        self.assertEqual(control["prompt"], "Repair the five narrowing conversions.")
        self.assertEqual(control["attachments"], [str(attachment.resolve())])
        self.assertEqual(continued["continuationState"], "received")

        write_session_status(
            request_path,
            state="idle",
            command_id=control["commandId"],
            command_state="completed",
        )
        repeated = continue_phase(
            response["statePath"],
            "Repair the five narrowing conversions.",
            timeout=0,
            attachments=[attachment],
            process_checker=lambda process_id: True,
        )
        repeated_control = json.loads(
            Path(state["controlPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(repeated["continuationCommandId"], control["commandId"])
        self.assertEqual(repeated["continuationState"], "completed")
        self.assertEqual(repeated_control, control)

    def test_continue_requires_live_idle_matching_session(self) -> None:
        response = self.start()
        state = state_from(response)
        request_path = Path(state["activeRequestPath"])
        write_session_status(request_path, state="running")

        with self.assertRaisesRegex(RunnerError, "idle"):
            continue_phase(
                response["statePath"],
                "Do not queue this turn.",
                process_checker=lambda process_id: True,
            )

        write_session_status(request_path, state="idle")
        with self.assertRaisesRegex(RunnerError, "not running"):
            continue_phase(
                response["statePath"],
                "Do not send to a dead process.",
                process_checker=lambda process_id: False,
            )

    def test_repeated_completion_is_idempotent(self) -> None:
        response = self.start()

        first = self.complete(response)
        second = self.complete(response)

        self.assertEqual(first, second)

    def test_advance_writes_one_replace_command_and_reuses_process(self) -> None:
        response = self.start()
        self.complete(response)

        with mock.patch("mighty_ai_tools.phase_runner._launch_process") as launch:
            replacing = advance_phase(
                response["statePath"],
                timeout=0,
                process_checker=lambda process_id: True,
            )
            repeated = advance_phase(
                response["statePath"],
                timeout=0,
                process_checker=lambda process_id: True,
            )

        state = state_from(response)
        control = json.loads(Path(state["controlPath"]).read_text(encoding="ascii"))
        self.assertEqual(replacing["phaseState"], "replacing")
        self.assertEqual(repeated["phaseState"], "replacing")
        self.assertEqual(control["action"], "replace")
        self.assertEqual(control["disposition"], "abandon")
        self.assertEqual(control["targetProcessId"], 4321)
        self.assertEqual(
            control["commandId"],
            state["pendingReplacement"]["commandId"],
        )
        launch.assert_not_called()
        sessions = list(
            (
                self.root
                / ".mighty-ai-runs"
                / "runner-roadmap"
                / "sessions"
            ).iterdir()
        )
        self.assertEqual(len(sessions), 2)

    def test_rework_replaces_completed_phase_without_advancing(self) -> None:
        response = self.start()
        self.complete(response)

        with mock.patch("mighty_ai_tools.phase_runner._launch_process") as launch:
            reworking = rework_phase(
                response["statePath"],
                "Replace inferred runtime values with explicit types.",
                timeout=0,
                process_checker=lambda process_id: True,
            )

        state = state_from(response)
        pending = state["pendingReplacement"]
        control = json.loads(Path(state["controlPath"]).read_text(encoding="ascii"))
        request = json.loads(Path(pending["requestPath"]).read_text(encoding="ascii"))
        archive_directory = self.root / ".mighty-ai-runs" / "runner-roadmap" / "results" / "superseded"
        archives = list(archive_directory.glob("phase-01-*.json"))

        self.assertEqual(reworking["phaseState"], "replacing")
        self.assertEqual(pending["fromPhaseId"], "01")
        self.assertEqual(pending["toPhaseId"], "01")
        self.assertEqual(state["completedPhases"], [])
        self.assertEqual(control["action"], "replace")
        self.assertEqual(control["targetProcessId"], 4321)
        self.assertEqual(len(archives), 1)
        self.assertIn(
            "Replace inferred runtime values with explicit types.",
            request["initialPrompt"],
        )
        launch.assert_not_called()

    def test_rewind_archives_results_and_replaces_with_earlier_phase(self) -> None:
        response = self.start()
        self.complete(response)
        advance_phase(
            response["statePath"],
            timeout=0,
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        write_session_status(
            Path(state["pendingReplacement"]["requestPath"]),
            state="running",
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        self.complete(response, phase_id="02")

        rewinding = rewind_phase(
            response["statePath"],
            "01",
            "Remove the unauthorized transition-face limit.",
            timeout=0,
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        pending = state["pendingReplacement"]
        request = json.loads(Path(pending["requestPath"]).read_text(encoding="ascii"))
        archives = list(
            (
                self.root
                / ".mighty-ai-runs"
                / "runner-roadmap"
                / "results"
                / "superseded"
            ).glob("rewind-01-*")
        )

        self.assertEqual(rewinding["phaseState"], "replacing")
        self.assertEqual(pending["fromPhaseId"], "01")
        self.assertEqual(pending["toPhaseId"], "01")
        self.assertEqual(state["completedPhases"], [])
        self.assertEqual(len(archives), 1)
        self.assertTrue((archives[0] / "phase-01.json").is_file())
        self.assertTrue((archives[0] / "phase-02.json").is_file())
        self.assertIn(
            "Remove the unauthorized transition-face limit.",
            request["initialPrompt"],
        )
        self.assertFalse(
            (
                self.root
                / ".mighty-ai-runs"
                / "runner-roadmap"
                / "results"
                / "phase-01.json"
            ).exists()
        )

    def test_rework_promotes_same_phase_and_accepts_a_superseding_result(self) -> None:
        response = self.start()
        self.complete(response)
        rework_phase(
            response["statePath"],
            "Correct the review findings.",
            timeout=0,
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        pending = state["pendingReplacement"]
        write_session_status(Path(pending["requestPath"]), state="running")

        status = inspect_orchestration(
            response["statePath"],
            now=datetime(2026, 10, 20, 1, 0, tzinfo=timezone.utc),
            process_checker=lambda process_id: True,
        )
        promoted = state_from(response)
        candidate = candidate_result()
        candidate["summary"] = "Phase 01 passed after correction."
        candidate_path = self.root / "corrected-candidate.json"
        write_json(candidate_path, candidate)
        complete_phase(response["statePath"], candidate_path)
        superseding = json.loads(
            Path(promoted["activeResultPath"]).read_text(encoding="ascii")
        )

        self.assertEqual(status["classification"], "working")
        self.assertEqual(promoted["activePhaseId"], "01")
        self.assertEqual(promoted["completedPhases"], [])
        self.assertEqual(promoted["phaseState"], "running")
        self.assertEqual(superseding["summary"], "Phase 01 passed after correction.")

    def test_rework_retries_a_failed_replacement_without_a_result(self) -> None:
        response = self.start()
        self.complete(response)
        rework_phase(
            response["statePath"],
            "Correct the first review finding.",
            timeout=0,
            process_checker=lambda process_id: True,
        )
        initial = state_from(response)
        pending = initial["pendingReplacement"]
        write_session_status(
            Path(initial["activeRequestPath"]),
            state="idle",
            command_id=pending["commandId"],
            command_state="failed",
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )

        retried = rework_phase(
            response["statePath"],
            "Correct the replacement failure after reauthentication.",
            timeout=0,
            process_checker=lambda process_id: True,
        )

        state = state_from(response)
        retry = state["pendingReplacement"]
        request = json.loads(Path(retry["requestPath"]).read_text(encoding="ascii"))
        archive_directory = (
            self.root
            / ".mighty-ai-runs"
            / "runner-roadmap"
            / "results"
            / "superseded"
        )

        self.assertEqual(retried["phaseState"], "replacing")
        self.assertEqual(state["completedPhases"], [])
        self.assertEqual(retry["fromPhaseId"], "01")
        self.assertEqual(retry["toPhaseId"], "01")
        self.assertEqual(len(list(archive_directory.glob("phase-01-*.json"))), 1)
        self.assertIn(
            "Correct the replacement failure after reauthentication.",
            request["initialPrompt"],
        )

    def test_rework_recovers_same_phase_after_the_process_exits(self) -> None:
        response = self.start()
        self.complete(response)
        rework_phase(
            response["statePath"],
            "Correct strict typing violations.",
            timeout=0,
            process_checker=lambda process_id: True,
        )

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=9876,
        ) as launch:
            recovered = rework_phase(
                response["statePath"],
                "Correct strict typing violations.",
                timeout=0,
                process_checker=lambda process_id: False,
            )

        state = state_from(response)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(recovered["activePhaseId"], "01")
        self.assertEqual(recovered["phaseState"], "starting")
        self.assertEqual(state["processId"], 9876)
        self.assertEqual(state["completedPhases"], [])
        self.assertIn("Correct strict typing violations.", request["initialPrompt"])
        launch.assert_called_once()

    def test_status_promotes_confirmed_replacement(self) -> None:
        response = self.start()
        self.complete(response)
        advance_phase(
            response["statePath"],
            timeout=0,
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        pending = state["pendingReplacement"]
        write_session_status(Path(pending["requestPath"]), state="running")

        status = inspect_orchestration(
            response["statePath"],
            now=datetime(2026, 10, 20, 1, 0, tzinfo=timezone.utc),
            process_checker=lambda process_id: True,
        )
        promoted = state_from(response)

        self.assertEqual(status["classification"], "working")
        self.assertEqual(promoted["activePhaseId"], "02")
        self.assertEqual(promoted["completedPhases"], ["01"])
        self.assertIsNone(promoted["pendingReplacement"])
        self.assertEqual(promoted["processId"], 4321)

    def test_advance_recovers_successor_after_process_dies_during_replace(self) -> None:
        response = self.start()
        self.complete(response)
        advance_phase(
            response["statePath"],
            timeout=0,
            process_checker=lambda process_id: True,
        )

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=9876,
        ) as launch:
            recovered = advance_phase(
                response["statePath"],
                timeout=0,
                process_checker=lambda process_id: False,
            )

        state = state_from(response)
        self.assertEqual(recovered["activePhaseId"], "02")
        self.assertEqual(recovered["phaseState"], "starting")
        self.assertEqual(state["processId"], 9876)
        self.assertEqual(state["completedPhases"], ["01"])
        self.assertIsNone(state["pendingReplacement"])
        launch.assert_called_once()

    def test_final_advance_closes_same_process(self) -> None:
        response = self.start()
        self.complete(response)
        advance_phase(
            response["statePath"],
            timeout=0,
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        write_session_status(
            Path(state["pendingReplacement"]["requestPath"]),
            state="running",
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        self.complete(response, phase_id="02")

        final = advance_phase(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        state = state_from(response)
        control = json.loads(Path(state["controlPath"]).read_text(encoding="ascii"))

        self.assertEqual(final["phaseState"], "closing")
        self.assertEqual(control["action"], "close")
        self.assertEqual(control["targetProcessId"], 4321)
        self.assertEqual(state["completedPhases"], ["01", "02"])

    def test_status_distinguishes_waiting_idle_and_stale_work(self) -> None:
        response = self.start()
        state = state_from(response)
        request_path = Path(state["activeRequestPath"])

        write_session_status(request_path, state="waiting_user")
        waiting = inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        self.assertEqual(waiting["classification"], "waiting_user")

        write_session_status(request_path, state="idle")
        idle = inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        self.assertEqual(idle["classification"], "idle_incomplete")

        write_session_status(
            request_path,
            state="running",
            updated_at="2026-10-20T00:00:00Z",
        )
        stale = inspect_orchestration(
            response["statePath"],
            idle_seconds=60,
            now=datetime(2026, 10, 20, 1, 0, tzinfo=timezone.utc),
            process_checker=lambda process_id: True,
        )
        self.assertEqual(stale["classification"], "stale_working")

    def test_cancel_marks_run_terminal_without_closing_session(self) -> None:
        response = self.attach()
        canceled = cancel_orchestration(response["statePath"])
        state = state_from(response)

        self.assertEqual(canceled["phaseState"], "canceled")
        self.assertTrue(canceled["cancelRequested"])
        self.assertEqual(state["phaseState"], "canceled")
        self.assertFalse(Path(state["controlPath"]).exists())
        self.assertTrue(cancel_orchestration(response["statePath"])["cancelRequested"])
        self.assertEqual(cancel_orchestration(response["statePath"])["phaseState"], "canceled")
        with self.assertRaisesRegex(RunnerError, "canceled"):
            rebind_attached_orchestration(response["statePath"], os.getpid())

    def test_cancel_is_rejected_during_pending_replacement(self) -> None:
        response = self.attach()
        record_coordinated_decision(response["statePath"], "dispatch")
        apply_coordinated_decision(response["statePath"], timeout=0)
        with self.assertRaisesRegex(RunnerError, "replacement is pending"):
            cancel_orchestration(response["statePath"])

    def test_close_is_idempotent(self) -> None:
        response = self.start()

        first = close_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        second = close_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )

        self.assertEqual(first["phaseState"], "closing")
        self.assertEqual(second["phaseState"], "closing")
        self.assertEqual(first["activeLaunchId"], second["activeLaunchId"])

    def test_service_access_error_detection(self) -> None:
        for text in (
            "Session start failed: HTTP 402 Payment Required",
            "provider returned 429",
            "insufficient_quota: no budget left",
            "rate limit exceeded for key",
            "connect failed: connection refused",
        ):
            self.assertTrue(_is_service_access_error(text), text)
        for text in (
            None,
            "",
            "test failure",
            "The phase result failed validation",
            "timeout after 5000ms",
        ):
            self.assertFalse(_is_service_access_error(text), repr(text))

    def test_close_after_service_failure_saves_transcript_only(self) -> None:
        response = self.start()
        state = state_from(response)
        write_session_status(
            Path(state["activeRequestPath"]),
            state="failed",
            error="Session start failed: HTTP 402 Payment Required",
        )

        close_orchestration(
            response["statePath"],
            disposition="summarize_and_store",
            process_checker=lambda process_id: True,
        )
        control = json.loads(Path(state["controlPath"]).read_text(encoding="ascii"))
        self.assertEqual(control["action"], "close")
        self.assertEqual(control["disposition"], "transcript_only")

    def test_close_keeps_disposition_without_service_failure(self) -> None:
        response = self.start()
        state = state_from(response)
        write_session_status(
            Path(state["activeRequestPath"]),
            state="failed",
            error="The phase result failed validation",
        )

        close_orchestration(
            response["statePath"],
            disposition="summarize_and_store",
            process_checker=lambda process_id: True,
        )
        control = json.loads(Path(state["controlPath"]).read_text(encoding="ascii"))
        self.assertEqual(control["disposition"], "summarize_and_store")

    def test_closed_incomplete_run_restarts_same_phase(self) -> None:
        response = self.start()
        close_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: False,
        )

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=8765,
        ) as launch:
            restarted = start_orchestration(
                self.manifest,
                self.executable,
                process_checker=lambda process_id: False,
            )

        self.assertEqual(restarted["activePhaseId"], "01")
        self.assertEqual(restarted["phaseState"], "starting")
        self.assertEqual(restarted["processId"], 8765)
        launch.assert_called_once()

    def test_closed_incomplete_run_migrates_to_replacement_executable(self) -> None:
        response = self.start()
        close_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: False,
        )
        replacement = self.root / "replacement" / "TurboPilot.exe"
        replacement.parent.mkdir()
        replacement.write_bytes(b"replacement")
        write_capabilities(replacement.parent)

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=8765,
        ) as launch:
            restarted = start_orchestration(
                self.manifest,
                replacement,
                process_checker=lambda process_id: False,
            )

        state = state_from(response)
        self.assertEqual(restarted["activePhaseId"], "01")
        self.assertEqual(restarted["phaseState"], "starting")
        self.assertEqual(state["executablePath"], str(replacement.resolve()))
        self.assertEqual(state["processId"], 8765)
        launch.assert_called_once()

    def test_live_run_rejects_replacement_executable(self) -> None:
        self.start()
        replacement = self.root / "replacement" / "TurboPilot.exe"
        replacement.parent.mkdir()
        replacement.write_bytes(b"replacement")
        write_capabilities(replacement.parent)

        with self.assertRaisesRegex(RunnerError, "different TurboPilot executable"):
            start_orchestration(
                self.manifest,
                replacement,
                process_checker=lambda process_id: True,
            )

    def test_closed_completed_run_advances_in_new_process(self) -> None:
        response = self.start()
        self.complete(response)
        close_orchestration(
            response["statePath"],
            process_checker=lambda process_id: True,
        )
        inspect_orchestration(
            response["statePath"],
            process_checker=lambda process_id: False,
        )

        with mock.patch(
            "mighty_ai_tools.phase_runner._launch_process",
            return_value=8765,
        ) as launch:
            advanced = advance_phase(
                response["statePath"],
                process_checker=lambda process_id: False,
            )

        self.assertEqual(advanced["activePhaseId"], "02")
        self.assertEqual(advanced["phaseState"], "starting")
        self.assertEqual(advanced["processId"], 8765)
        launch.assert_called_once()


class CoordinatedRunResumeTests(unittest.TestCase):
    DEAD_PID = 999_999
    NEW_PID = 5555

    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.manifest = write_manifest(self.root)
        self.executable = self.root / "TurboPilot.exe"
        self.executable.write_bytes(b"test")
        write_capabilities(self.root)

    def tearDown(self) -> None:
        self.temporary.cleanup()

    def attach_dead(self, run_id: str = "history-session") -> dict[str, object]:
        return attach_orchestration(
            self.manifest,
            self.executable,
            self.DEAD_PID,
            run_id,
        )

    def crash_state(
        self,
        state_path: str,
        **updates: object,
    ) -> dict[str, object]:
        state = json.loads(Path(state_path).read_text(encoding="ascii"))
        state.update(updates)
        write_json(Path(state_path), state)
        return state

    def complete(self, response: dict[str, object], phase_id: str = "01") -> Path:
        candidate = self.root / f"candidate-{phase_id}.json"
        write_json(candidate, candidate_result(phase_id))
        return complete_phase(response["statePath"], candidate)

    def resume_dead(self, state_path: str) -> dict[str, object]:
        return resume_attached_orchestration(
            state_path,
            self.NEW_PID,
            process_checker=lambda process_id: False,
        )

    def test_list_reports_dead_attached_run_as_resumable(self) -> None:
        response = self.attach_dead()
        listing = list_orchestration_runs(self.manifest)
        self.assertEqual(listing["roadmapId"], "runner-roadmap")
        self.assertEqual(len(listing["runs"]), 1)
        run = listing["runs"][0]
        self.assertEqual(run["runId"], "history-session")
        self.assertEqual(run["statePath"], response["statePath"])
        self.assertEqual(run["phaseCount"], 2)
        self.assertEqual(run["activeRole"], "orchestrator")
        self.assertIsNone(run["lastPassingPhaseId"])
        self.assertFalse(run["processAlive"])
        self.assertTrue(run["resumable"])

    def test_list_excludes_live_canceled_and_closed_runs(self) -> None:
        attach_orchestration(
            self.manifest,
            self.executable,
            os.getpid(),
            "live-run",
        )
        runs = list_orchestration_runs(self.manifest)["runs"]
        live = next(run for run in runs if run["runId"] == "live-run")
        self.assertTrue(live["processAlive"])
        self.assertFalse(live["resumable"])

        dead = self.attach_dead("dead-run")
        cancel_orchestration(dead["statePath"])
        runs = list_orchestration_runs(self.manifest)["runs"]
        canceled = next(run for run in runs if run["runId"] == "dead-run")
        self.assertEqual(canceled["phaseState"], "canceled")
        self.assertFalse(canceled["resumable"])

    def test_list_skips_corrupt_and_foreign_directories(self) -> None:
        self.attach_dead()
        write_json(
            self.root
            / ".mighty-ai-runs"
            / "runner-roadmap-corrupt"
            / "orchestration-state.json",
            {"not": "state"},
        )
        write_json(
            self.root / ".mighty-ai-runs" / "unrelated" / "orchestration-state.json",
            {"not": "state"},
        )
        listing = list_orchestration_runs(self.manifest)
        self.assertEqual(len(listing["runs"]), 1)
        self.assertEqual(listing["runs"][0]["runId"], "history-session")

    def test_list_reports_last_passing_phase(self) -> None:
        response = self.attach_dead()
        self.complete(response)
        run = list_orchestration_runs(self.manifest)["runs"][0]
        self.assertIsNone(run["lastPassingPhaseId"])
        self.crash_state(response["statePath"], completedPhases=["01"])
        run = list_orchestration_runs(self.manifest)["runs"][0]
        self.assertEqual(run["lastPassingPhaseId"], "01")

    def test_resume_reopens_orchestrator_at_interrupted_phase(self) -> None:
        response = self.attach_dead()
        self.crash_state(response["statePath"], phaseState="running")
        resumed = self.resume_dead(response["statePath"])
        state = state_from(resumed)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(resumed["activeRole"], "orchestrator")
        self.assertEqual(resumed["phaseState"], "starting")
        self.assertEqual(state["activePhaseId"], "01")
        self.assertEqual(state["processId"], self.NEW_PID)
        self.assertEqual(request["mode"], "phase-orchestrator.agent")
        self.assertIn(
            "resumed after an unexpected interruption",
            request["initialPrompt"].lower(),
        )
        self.assertIn(
            "Phase 01 may hold partial uncommitted work",
            request["initialPrompt"],
        )
        self.assertFalse(Path(state["controlPath"]).exists())

    def test_resume_starts_successor_after_last_passing_phase(self) -> None:
        response = self.attach_dead()
        self.complete(response)
        # Simulate the crash landing after the advance bookkeeping, with
        # Phase 02 active and no result of its own.
        self.crash_state(
            response["statePath"],
            completedPhases=["01"],
            activePhaseId="02",
            phaseState="running",
        )
        resumed = self.resume_dead(response["statePath"])
        state = state_from(resumed)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(state["activePhaseId"], "02")
        self.assertEqual(resumed["phaseState"], "starting")
        self.assertIn("completed and passing so far: 01", request["initialPrompt"])
        self.assertIn("Phase 02 may hold partial uncommitted work", request["initialPrompt"])

    def test_resume_reopens_review_for_completed_unadvanced_phase(self) -> None:
        response = self.attach_dead()
        self.complete(response)
        resumed = self.resume_dead(response["statePath"])
        state = state_from(resumed)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(resumed["phaseState"], "completed")
        self.assertEqual(state["activePhaseId"], "01")
        self.assertEqual(request["mode"], "phase-orchestrator.agent")
        self.assertIn(
            str(Path(state["runDirectory"]) / "results" / "phase-01.json"),
            request["attachments"],
        )
        self.assertIn("awaiting review", request["initialPrompt"])

    def test_resume_ignores_invalid_result_and_reuses_phase_point(self) -> None:
        response = self.attach_dead()
        result_path = Path(str(state_from(response)["activeResultPath"]))
        write_json(result_path, {"summary": "truncated by the crash"})
        self.crash_state(response["statePath"], phaseState="completed")
        resumed = self.resume_dead(response["statePath"])
        state = state_from(resumed)
        request = json.loads(
            Path(state["activeRequestPath"]).read_text(encoding="ascii")
        )
        self.assertEqual(resumed["phaseState"], "starting")
        self.assertIn(
            "Phase 01 may hold partial uncommitted work",
            request["initialPrompt"],
        )

    def test_resume_rejects_live_and_finished_runs(self) -> None:
        live = attach_orchestration(
            self.manifest,
            self.executable,
            os.getpid(),
            "live-run",
        )
        with self.assertRaisesRegex(RunnerError, "live TurboPilot process"):
            resume_attached_orchestration(live["statePath"], self.NEW_PID)

        dead = self.attach_dead("dead-run")
        cancel_orchestration(dead["statePath"])
        with self.assertRaisesRegex(RunnerError, "finished coordinated run"):
            self.resume_dead(dead["statePath"])

    def test_resume_promotes_pending_replacement(self) -> None:
        response = attach_orchestration(
            self.manifest,
            self.executable,
            os.getpid(),
            "live-run",
        )
        record_coordinated_decision(response["statePath"], "dispatch")
        apply_coordinated_decision(response["statePath"], timeout=0)
        crashed = self.crash_state(
            response["statePath"],
            processId=self.DEAD_PID,
        )
        self.assertEqual(crashed["phaseState"], "replacing")
        resumed = self.resume_dead(response["statePath"])
        state = state_from(resumed)
        self.assertIsNone(state["pendingReplacement"])
        self.assertEqual(state["activePhaseId"], "01")
        self.assertEqual(resumed["phaseState"], "starting")
        self.assertEqual(resumed["activeRole"], "orchestrator")

    def test_resume_archives_stale_decision(self) -> None:
        response = self.attach_dead()
        decision = record_coordinated_decision(response["statePath"], "dispatch")
        resumed = self.resume_dead(response["statePath"])
        self.assertFalse(Path(decision["decisionPath"]).exists())
        journal_path = (
            Path(str(resumed["statePath"])).parent / "orchestrator-decisions.json"
        )
        journal = json.loads(journal_path.read_text(encoding="ascii"))
        self.assertEqual([item["action"] for item in journal], ["dispatch"])

    def test_resume_backfills_run_id_for_legacy_state(self) -> None:
        response = self.attach_dead()
        state = json.loads(
            Path(response["statePath"]).read_text(encoding="ascii")
        )
        del state["runId"]
        write_json(Path(response["statePath"]), state)

        listing = list_orchestration_runs(self.manifest)
        self.assertEqual(listing["runs"][0]["runId"], "history-session")

        resumed = self.resume_dead(response["statePath"])
        self.assertEqual(resumed["runId"], "history-session")
        persisted = json.loads(
            Path(response["statePath"]).read_text(encoding="ascii")
        )
        self.assertEqual(persisted["runId"], "history-session")


if __name__ == "__main__":
    unittest.main()
