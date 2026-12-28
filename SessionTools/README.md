# TurboPilot Session Tools

TurboPilot Session Tools is the built-in, dependency-free Python 3 toolkit for
dividing a large workload into sequential phases and executing each phase with
a fresh context.

The workspace has three roles:

1. **TurboPilot Phase Planner** writes one master summary, detailed phase plans,
   and a validated manifest.
2. **TurboPilot Phase Orchestrator** owns one roadmap run, reviews progress and
   evidence, and controls phase transitions.
3. **TurboPilot Phase Executor** implements exactly one attached phase and then
   stops.

The workflow supports two hosts:

- The original external orchestrator starts one TurboPilot executor process.
- A TurboPilot coordinated run attaches the current process and alternates
  orchestrator and executor contexts inside one logical saved session.

Each role transition uses TurboPilot's native `replace` control command, which
creates a fresh SDK session in the same process and window.

## Contents

- `agents`: the planner, orchestrator, and executor custom agents.
- `skills\phase-roadmap-authoring`: planning workflow and templates.
- `skills\phase-plan-execution`: one-phase execution workflow and result template.
- `src\mighty_ai_tools`: plan validation, manifest generation, and orchestration.
- `src\TurboPilotPhaseRunner\phase-runner.py`: bundle-local runner entry point.
- `contracts`: JSON contracts for generated and runtime state.
- `tests`: source-only standard-library `unittest` coverage, excluded from builds.

## Runtime Location

TurboPilot publishes this directory beside `TurboPilot.exe` and discovers its
agents and skills as built-in customizations. The built-in source cannot be
removed from customization settings, but individual items can be disabled.

TurboPilot exports these paths to every child session:

- `TURBOPILOT_SESSION_TOOLS`: this directory.
- `TURBOPILOT_EXECUTABLE`: the running TurboPilot executable.

## Requirements

- Python 3.10 or newer.
- A TurboPilot build that advertises session launch, control, and external
  assistant message contract `1.0`.
- No third-party Python packages.

TurboPilot must support:

- `--launch-request`
- JSON request, status, and control files
- `continue`, `replace`, and `close` control actions
- `abandon` and `summarize_and_store` dispositions
- a session-scoped external assistant message host that acknowledges only after
  presenting the message in the active conversation.

The built-in workflow uses these customizations:

- `phase-roadmap-authoring`
- `phase-plan-execution`
- `phase-planner.agent`
- `phase-orchestrator.agent`
- `phase-executor.agent`

## Plan a Roadmap

Use the TurboPilot Phase Planner. It creates the master and phase documents
inside the target workspace, then runs:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\skills\phase-roadmap-authoring\scripts\validate-phase-suite.py" --master "C:\work\plans\master.md"
python "$env:TURBOPILOT_SESSION_TOOLS\skills\phase-roadmap-authoring\scripts\build-phase-manifest.py" --master "C:\work\plans\master.md" --output "C:\work\plans\phase-manifest.json"
```

Phase plans contain no startup-question checklist. The planner resolves routine
decisions before execution and records exact tasks, acceptance criteria, and
validation commands.

## Run the Roadmap

### Coordinated TurboPilot run

The desktop application invokes these commands. They are documented here for
diagnostics and contract testing, not as the normal user setup path.

Create runner state attached to an existing TurboPilot process:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" attach --manifest "C:\work\plans\phase-manifest.json" --exe "$env:TURBOPILOT_EXECUTABLE" --process-id 1234 --run-id "saved-session-id"
```

The orchestrator records one durable decision without replacing its own active
turn:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" decision --state "C:\path\orchestration-state.json" --action advance
```

After that turn becomes idle, TurboPilot applies the decision:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" apply-decision --state "C:\path\orchestration-state.json"
```

When an executor submits its result, TurboPilot opens a fresh review context:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" review --state "C:\path\orchestration-state.json"
```

A suspended run binds its durable state to the new application process:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" rebind --state "C:\path\orchestration-state.json" --process-id 5678
```

Run artifacts recorded against a manifest are enumerated before a new
coordinated run begins:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" list --manifest "C:\work\plans\phase-manifest.json"
```

Each entry reports its phase position, progress, liveness, and a `resumable`
flag. A run whose process died without finishing is reopened at the
orchestrator decision point that follows its last passing phase:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" resume --state "C:\work\plans\.mighty-ai-runs\roadmap-id-coordinated-run-id\orchestration-state.json" --process-id 5678
```

`resume` refuses live or finished runs, promotes a replacement left pending by
the crash, journals any decision recorded by the dead context, and creates a
fresh orchestrator launch (review when a submitted result is already stored,
otherwise dispatch of the next undelivered phase).

### External orchestrator

Start the first phase once:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" start --manifest "C:\work\plans\phase-manifest.json" --exe "$env:TURBOPILOT_EXECUTABLE"
```

`start` prints the stable `orchestration-state.json` path. Use that path for all
remaining commands.

Inspect the active phase:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" status --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json"
```

When an incomplete executor is idle and needs focused correction without losing
its current context, submit another user turn to the same session:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" continue --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json" --instructions "<specific corrective work>"
```

`continue` requires a live idle session, targets its exact session ID, and uses
a deterministic command ID so retrying the same instruction does not submit it
twice.

After the executor submits a verified result, review its scope and evidence,
then replace it with the successor:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" advance --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json"
```

For the final phase, `advance` closes the managed executor. To stop earlier:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" close --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json"
```

When review identifies a correctable issue in a completed active phase, replace
that session without advancing the roadmap:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" rework --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json" --instructions "<specific corrective findings>"
```

When a later phase proves an earlier accepted phase invalid, archive every
superseded result and replace the active session with that earlier phase:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" rewind --state "C:\work\plans\.mighty-ai-runs\roadmap-id\orchestration-state.json" --phase 06 --instructions "<authorized corrective requirements>"
```

`rewind` preserves predecessor completion, archives all results from the target
through the active phase, and starts a fresh target-phase context in the same
managed process.

## Executor Commands

The executor records milestone progress in the single orchestration state:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" progress --state "C:\path\orchestration-state.json" --task P01-T02 --message "Implemented the change; running validation."
```

It submits a candidate result after every acceptance criterion and validation
command passes:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" complete --state "C:\path\orchestration-state.json" --result "C:\path\candidate-result.json"
```

The orchestrator alone advances the roadmap.

## Reliability Model

- One stable run directory exists per roadmap ID.
- A filesystem lock serializes runner commands.
- Repeating `start` for a live or completed phase reuses existing state and does
  not create another process.
- A closed incomplete phase may migrate to a capability-compatible replacement
  executable; live and completed runs reject executable changes.
- `advance` writes one targeted TurboPilot `replace` command and reuses the
  recorded process ID.
- `rework` archives the rejected result and writes one targeted TurboPilot
  `replace` command for a corrective session of the same phase.
- Replacement requests use a new launch ID and status path while retaining one
  control path.
- Plans are immutable during execution; runtime progress lives in
  `orchestration-state.json`.
- A phase cannot advance until the runner accepts passing acceptance and
  validation evidence.
- TurboPilot session status is read-only to this toolkit.

## Runtime Files

| File | Writer | Purpose |
|---|---|---|
| `orchestration-state.json` | Phase runner | Active phase, process, progress, and transition state |
| `launch-request.json` | Phase runner | Native TurboPilot request for one fresh phase session |
| `session-status.json` | TurboPilot | Session lifecycle, heartbeat, and control acknowledgement |
| `session-control.json` | Phase runner | Single targeted `continue`, `replace`, or `close` command |
| `phase-XX.json` | Phase runner | Durable acceptance and validation evidence |
| `orchestrator-decision.json` | Orchestrator | One transition proposal waiting for the coordinated host to apply |
| `orchestrator-decisions.json` | Phase runner | Applied transition journal loaded by later orchestrator contexts |

## Tests

Run the complete suite from the TurboPilot repository root:

```powershell
python -m unittest discover -s SessionTools\tests -v
```

Check command help:

```powershell
python "$env:TURBOPILOT_SESSION_TOOLS\skills\phase-roadmap-authoring\scripts\validate-phase-suite.py" --help
python "$env:TURBOPILOT_SESSION_TOOLS\skills\phase-roadmap-authoring\scripts\build-phase-manifest.py" --help
python "$env:TURBOPILOT_SESSION_TOOLS\src\TurboPilotPhaseRunner\phase-runner.py" --help
```

All published files remain ASCII.
