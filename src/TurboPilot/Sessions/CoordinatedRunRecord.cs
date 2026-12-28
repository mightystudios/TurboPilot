using TurboPilot.Ai;
using TurboPilot.Customizations;

namespace TurboPilot.Sessions;

/// <summary>
/// Stable status values stored with one coordinated run.
/// </summary>
public static class CoordinatedRunStatuses
{
	public const string Preparing = "preparing";
	public const string Running = "running";
	public const string Suspended = "suspended";
	public const string RecoveryRequired = "recovery_required";
	public const string Completed = "completed";
	public const string Canceled = "canceled";
	public const string Failed = "failed";

	/// <summary>
	/// The runner state this entry pointed at was adopted by a newer
	/// coordinated run, so this entry is history only and must never be
	/// resumed, or two sessions would drive one orchestration state file.
	/// </summary>
	public const string Superseded = "superseded";

	/// <summary>Returns whether a persisted status belongs to this contract.</summary>
	/// <param name="status">Status value to validate.</param>
	/// <returns>True for a recognized coordinated-run status.</returns>
	public static bool IsValid(string status) => status is Preparing
		or Running
		or Suspended
		or RecoveryRequired
		or Completed
		or Canceled
		or Failed
		or Superseded;
}

/// <summary>
/// Durable metadata that turns one saved TurboPilot session into a resumable
/// phased run while internal model contexts come and go.
/// </summary>
public sealed class CoordinatedRunRecord
{
	/// <summary>Validated phase manifest used by the run.</summary>
	public required string ManifestPath { get; init; }

	/// <summary>Roadmap identity copied from the validated manifest.</summary>
	public required string RoadmapId { get; init; }

	/// <summary>Runner-owned orchestration state file.</summary>
	public required string StatePath { get; init; }

	/// <summary>Original user-selected model profile shared by both roles.</summary>
	public required ChatSessionOptions Profile { get; set; }

	/// <summary>Customization snapshot shared by all role contexts.</summary>
	public required CustomizationLibrary ProfileCustomizations { get; init; }

	/// <summary>When the overall coordinated effort began, retained across role switches and resumes.</summary>
	public DateTimeOffset StartedAt { get; set; }

	/// <summary>Current coordinated-run lifecycle status.</summary>
	public string Status { get; set; } = CoordinatedRunStatuses.Preparing;

	/// <summary>Current phase identity.</summary>
	public string ActivePhaseId { get; set; } = "";

	/// <summary>Current role, either orchestrator or executor.</summary>
	public string ActiveRole { get; set; } = "orchestrator";

	/// <summary>Latest durable progress or recovery description.</summary>
	public string Checkpoint { get; set; } = "";

	/// <summary>Exact unanswered model question captured when the run pauses.</summary>
	public string? PendingQuestion { get; set; }

	/// <summary>Role that owned <see cref="PendingQuestion"/>.</summary>
	public string? PendingQuestionRole { get; set; }

	/// <summary>When the coordinated-run metadata last changed.</summary>
	public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

	internal TimeSpan Elapsed(DateTimeOffset now)
	{
		var startedAt = StartedAt == default ? UpdatedAt : StartedAt;
		return now <= startedAt ? TimeSpan.Zero : now - startedAt;
	}
}
