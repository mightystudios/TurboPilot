using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace TurboPilot.Orchestration;

internal sealed record PhaseRunnerResponse
{
	public string StatePath { get; init; } = "";
	public bool Reused { get; init; }
	public string RoadmapId { get; init; } = "";
	public string? RunId { get; init; }
	public string ActivePhaseId { get; init; } = "";
	public string PhaseState { get; init; } = "";
	public int? ProcessId { get; init; }
	public string ActiveLaunchId { get; init; } = "";
	public string ActiveRequestPath { get; init; } = "";
	public string ActiveRole { get; init; } = "";
	public string SessionStatusPath { get; init; } = "";
	public string ResultPath { get; init; } = "";
	public string DecisionPath { get; init; } = "";
	public bool CancelRequested { get; init; }
	public IReadOnlyList<string> CompletedPhases { get; init; } = [];
	public PhaseRunnerProgress Progress { get; init; } = new();
}

internal sealed record PhaseRunnerProgress
{
	public string? Task { get; init; }
	public string Message { get; init; } = "";
	public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// One run directory recorded against a phase manifest, as reported by the
/// runner's list command. Resumable means no live TurboPilot owns it, the
/// run was not canceled, and its roadmap has not finished.
/// </summary>
internal sealed record PhaseRunnerRunSummary
{
	public string StatePath { get; init; } = "";
	public string RunDirectory { get; init; } = "";
	public string? RunId { get; init; }
	public string RoadmapId { get; init; } = "";
	public string ActivePhaseId { get; init; } = "";
	public string ActiveRole { get; init; } = "";
	public string PhaseState { get; init; } = "";
	public int? ProcessId { get; init; }
	public bool ProcessAlive { get; init; }
	public bool CancelRequested { get; init; }
	public IReadOnlyList<string> CompletedPhases { get; init; } = [];
	public string? LastPassingPhaseId { get; init; }
	public int PhaseCount { get; init; }
	public PhaseRunnerProgress Progress { get; init; } = new();
	public DateTimeOffset UpdatedAt { get; init; }
	public bool Resumable { get; init; }
}

internal sealed record PhaseRunnerRunListResponse
{
	public string ManifestPath { get; init; } = "";
	public string RoadmapId { get; init; } = "";
	public IReadOnlyList<PhaseRunnerRunSummary> Runs { get; init; } = [];
}

internal sealed record PhaseSuiteValidationResponse
{
	public bool Valid { get; init; }
	public string Master { get; init; } = "";
	public int PhaseCount { get; init; }
	public int ErrorCount { get; init; }
	public IReadOnlyList<PhaseSuiteDiagnostic> Diagnostics { get; init; } = [];
}

internal sealed record PhaseSuiteDiagnostic
{
	public string Severity { get; init; } = "";
	public string Code { get; init; } = "";
	public string Message { get; init; } = "";
	public string Path { get; init; } = "";
	public int? Line { get; init; }
}

internal sealed class PhaseRunnerClient
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	private readonly string _python;
	private readonly string _runnerPath;
	private readonly string _executablePath;

	internal PhaseRunnerClient(
		string? python = null,
		string? runnerPath = null,
		string? executablePath = null)
	{
		_python = string.IsNullOrWhiteSpace(python) ? "python" : python;
		_runnerPath = Path.GetFullPath(runnerPath ?? DefaultRunnerPath());
		_executablePath = Path.GetFullPath(
			executablePath
			?? Environment.ProcessPath
			?? throw new InvalidOperationException("The TurboPilot executable path is unavailable."));
	}

	internal Task<PhaseRunnerResponse> AttachAsync(
		string manifestPath,
		string runId,
		CancellationToken cancellationToken = default) =>
		RunAsync(
			[
				"attach",
				"--manifest", Path.GetFullPath(manifestPath),
				"--exe", _executablePath,
				"--process-id", Environment.ProcessId.ToString(),
				"--run-id", runId,
			],
			cancellationToken);

	internal Task<PhaseRunnerResponse> RebindAsync(
		string statePath,
		CancellationToken cancellationToken = default) =>
		RunAsync(
			[
				"rebind",
				"--state", Path.GetFullPath(statePath),
				"--process-id", Environment.ProcessId.ToString(),
			],
			cancellationToken);

	internal Task<PhaseRunnerRunListResponse> ListRunsAsync(
		string manifestPath,
		CancellationToken cancellationToken = default) =>
		RunJsonAsync<PhaseRunnerRunListResponse>(
			["list", "--manifest", Path.GetFullPath(manifestPath)],
			cancellationToken);

	/// <summary>
	/// Reopens an interrupted coordinated run in the current process. The
	/// runner rolls the active phase to the successor of the last passing
	/// phase (or its pending review) and creates a fresh orchestrator
	/// launch request for it.
	/// </summary>
	internal Task<PhaseRunnerResponse> ResumeAsync(
		string statePath,
		CancellationToken cancellationToken = default) =>
		RunJsonAsync<PhaseRunnerResponse>(
			[
				"resume",
				"--state", Path.GetFullPath(statePath),
				"--process-id", Environment.ProcessId.ToString(),
			],
			cancellationToken);

	internal Task<PhaseRunnerResponse> EnterReviewAsync(
		string statePath,
		CancellationToken cancellationToken = default) =>
		RunAsync(
			["review", "--state", Path.GetFullPath(statePath)],
			cancellationToken);

	internal Task<PhaseRunnerResponse> ApplyDecisionAsync(
		string statePath,
		CancellationToken cancellationToken = default) =>
		RunAsync(
			["apply-decision", "--state", Path.GetFullPath(statePath)],
			cancellationToken);

	internal Task<PhaseRunnerResponse> CancelAsync(
		string statePath,
		CancellationToken cancellationToken = default) =>
		RunAsync(
			["cancel", "--state", Path.GetFullPath(statePath)],
			cancellationToken);

	internal async Task<PhaseSuiteValidationResponse> ValidateSuiteAsync(
		string masterPath,
		CancellationToken cancellationToken = default)
	{
		var script = Path.GetFullPath(Path.Combine(
			Path.GetDirectoryName(_runnerPath)!,
			"..",
			"..",
			"skills",
			"phase-roadmap-authoring",
			"scripts",
			"validate-phase-suite.py"));
		var result = await RunProcessAsync(
			script,
			["--master", Path.GetFullPath(masterPath), "--json"],
			cancellationToken);
		PhaseSuiteValidationResponse validation;
		try
		{
			validation = JsonSerializer.Deserialize<PhaseSuiteValidationResponse>(
				result.Output,
				JsonOptions)
				?? throw new InvalidDataException("Phase suite validation returned no response.");
		}
		catch (JsonException ex)
		{
			throw new InvalidDataException(
				"Phase suite validation returned invalid JSON: " + ex.Message,
				ex);
		}
		if (result.ExitCode != 0 || !validation.Valid)
		{
			var diagnostics = validation.Diagnostics
				.Select(item =>
					$"{item.Path}{(item.Line is { } line ? $":{line}" : "")}: {item.Message}")
				.ToArray();
			throw new InvalidDataException(
				diagnostics.Length > 0
					? string.Join(Environment.NewLine, diagnostics)
					: "The phase suite is invalid.");
		}
		return validation;
	}

	internal PhaseRunnerResponse ReadState(string statePath)
	{
		var path = Path.GetFullPath(statePath);
		using var document = JsonDocument.Parse(File.ReadAllText(path));
		var root = document.RootElement;
		var requestPath = root.GetProperty("activeRequestPath").GetString() ?? "";
		var mode = ReadRequestMode(requestPath);
		var progress = root.GetProperty("progress");
		return new PhaseRunnerResponse
		{
			StatePath = path,
			RoadmapId = root.GetProperty("roadmapId").GetString() ?? "",
			ActivePhaseId = root.GetProperty("activePhaseId").GetString() ?? "",
			PhaseState = root.GetProperty("phaseState").GetString() ?? "",
			ProcessId = root.GetProperty("processId").ValueKind == JsonValueKind.Null
				? null
				: root.GetProperty("processId").GetInt32(),
			ActiveLaunchId = root.GetProperty("activeLaunchId").GetString() ?? "",
			ActiveRequestPath = requestPath,
			ActiveRole = string.Equals(
				mode,
				"phase-orchestrator.agent",
				StringComparison.OrdinalIgnoreCase)
					? "orchestrator"
					: "executor",
			SessionStatusPath = root.GetProperty("activeSessionStatusPath").GetString() ?? "",
			ResultPath = root.GetProperty("activeResultPath").GetString() ?? "",
			DecisionPath = Path.Combine(
				root.GetProperty("runDirectory").GetString() ?? "",
				"orchestrator-decision.json"),
			CancelRequested = root.TryGetProperty("cancelRequested", out var cancelRequested)
				&& cancelRequested.ValueKind == JsonValueKind.True,
			CompletedPhases = root.GetProperty("completedPhases")
				.EnumerateArray()
				.Select(item => item.GetString() ?? "")
				.Where(item => item.Length > 0)
				.ToArray(),
			Progress = new PhaseRunnerProgress
			{
				Task = progress.GetProperty("task").ValueKind == JsonValueKind.Null
					? null
					: progress.GetProperty("task").GetString(),
				Message = progress.GetProperty("message").GetString() ?? "",
				UpdatedAt = progress.GetProperty("updatedAt").GetDateTimeOffset(),
			},
		};
	}

	private static string? ReadRequestMode(string requestPath)
	{
		if (requestPath.Length == 0 || !File.Exists(requestPath))
			return null;
		using var request = JsonDocument.Parse(File.ReadAllText(requestPath));
		return request.RootElement.GetProperty("mode").GetString();
	}

	private Task<PhaseRunnerResponse> RunAsync(
		IReadOnlyList<string> arguments,
		CancellationToken cancellationToken) =>
		RunJsonAsync<PhaseRunnerResponse>(arguments, cancellationToken);

	private async Task<T> RunJsonAsync<T>(
		IReadOnlyList<string> arguments,
		CancellationToken cancellationToken)
		where T : class
	{
		var result = await RunProcessAsync(_runnerPath, arguments, cancellationToken);
		if (result.ExitCode != 0)
		{
			throw new InvalidOperationException(
				string.IsNullOrWhiteSpace(result.Error)
					? string.IsNullOrWhiteSpace(result.Output)
						? $"The phase runner exited with code {result.ExitCode}."
						: result.Output.Trim()
					: result.Error.Trim());
		}
		try
		{
			return JsonSerializer.Deserialize<T>(result.Output, JsonOptions)
				?? throw new InvalidDataException("The phase runner returned no response.");
		}
		catch (JsonException ex)
		{
			throw new InvalidDataException(
				"The phase runner returned invalid JSON: " + ex.Message,
				ex);
		}
	}

	private async Task<ProcessResult> RunProcessAsync(
		string script,
		IReadOnlyList<string> arguments,
		CancellationToken cancellationToken)
	{
		if (!File.Exists(script))
			throw new FileNotFoundException("A bundled phase tool is unavailable.", script);
		var start = new ProcessStartInfo
		{
			FileName = _python,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = Path.GetDirectoryName(script)!,
		};
		start.ArgumentList.Add(script);
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		using var process = Process.Start(start)
			?? throw new InvalidOperationException("The bundled phase runner could not start.");
		var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
		var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
		try
		{
			await process.WaitForExitAsync(cancellationToken);
		}
		catch (OperationCanceledException)
		{
			if (!process.HasExited)
				process.Kill(entireProcessTree: true);
			throw;
		}
		var output = await outputTask;
		var error = await errorTask;
		return new ProcessResult(process.ExitCode, output, error);
	}

	private sealed record ProcessResult(int ExitCode, string Output, string Error);

	private static string DefaultRunnerPath()
	{
		var tools = Environment.GetEnvironmentVariable("TURBOPILOT_SESSION_TOOLS");
		var root = string.IsNullOrWhiteSpace(tools)
			? Path.Combine(AppContext.BaseDirectory, "SessionTools")
			: tools;
		return Path.Combine(root, "src", "TurboPilotPhaseRunner", "phase-runner.py");
	}
}
