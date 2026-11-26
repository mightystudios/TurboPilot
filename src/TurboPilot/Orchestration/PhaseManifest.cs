using System.IO;
using System.Text.Json;

namespace TurboPilot.Orchestration;

internal sealed record PhaseManifest
{
	public string SchemaVersion { get; init; } = "";
	public DateTimeOffset GeneratedAt { get; init; }
	public string RoadmapId { get; init; } = "";
	public string MasterDocument { get; init; } = "";
	public string Workspace { get; init; } = "";
	public IReadOnlyList<PhaseManifestEntry> Phases { get; init; } = [];
}

internal sealed record PhaseManifestEntry
{
	public string PhaseId { get; init; } = "";
	public int PhaseNumber { get; init; }
	public string Title { get; init; } = "";
	public string Goal { get; init; } = "";
	public IReadOnlyList<string> Predecessors { get; init; } = [];
	public string? Successor { get; init; }
	public string Document { get; init; } = "";
}

internal sealed record ValidatedPhaseManifest(
	string Path,
	PhaseManifest Manifest,
	string Workspace,
	string MasterDocument,
	IReadOnlyDictionary<string, string> PhaseDocuments);

internal static class PhaseManifestLoader
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
	};

	internal static ValidatedPhaseManifest Load(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			throw new ArgumentException("Select a phase manifest.", nameof(path));
		var manifestPath = Path.GetFullPath(path.Trim());
		if (!File.Exists(manifestPath))
			throw new FileNotFoundException("The phase manifest does not exist.", manifestPath);

		PhaseManifest manifest;
		try
		{
			manifest = JsonSerializer.Deserialize<PhaseManifest>(
				File.ReadAllText(manifestPath),
				JsonOptions)
				?? throw new InvalidDataException("The phase manifest is empty.");
		}
		catch (JsonException ex)
		{
			throw new InvalidDataException("The phase manifest is invalid JSON: " + ex.Message, ex);
		}
		if (manifest.SchemaVersion != SessionLaunchRequest.CurrentContractVersion)
			throw new InvalidDataException(
				$"Unsupported phase manifest version '{manifest.SchemaVersion}'.");
		if (string.IsNullOrWhiteSpace(manifest.RoadmapId))
			throw new InvalidDataException("The phase manifest requires roadmapId.");
		if (manifest.Phases.Count == 0)
			throw new InvalidDataException("The phase manifest contains no phases.");

		var workspace = CanonicalDirectory(manifest.Workspace, "workspace");
		EnsureContained(workspace, manifestPath, "phase manifest");
		var baseDirectory = Path.GetDirectoryName(manifestPath)!;
		var master = ResolveContainedFile(
			baseDirectory,
			manifest.MasterDocument,
			workspace,
			"master document");
		var documents = new Dictionary<string, string>(StringComparer.Ordinal);
		var ordered = manifest.Phases.OrderBy(phase => phase.PhaseNumber).ToArray();
		for (var index = 0; index < ordered.Length; index++)
		{
			var phase = ordered[index];
			if (string.IsNullOrWhiteSpace(phase.PhaseId)
				|| !phase.PhaseId.All(char.IsAsciiDigit)
				|| phase.PhaseId.Length < 2)
			{
				throw new InvalidDataException("Every phase requires a numeric phaseId.");
			}
			if (!documents.TryAdd(
				phase.PhaseId,
				ResolveContainedFile(
					baseDirectory,
					phase.Document,
					workspace,
					$"Phase {phase.PhaseId} document")))
			{
				throw new InvalidDataException($"Duplicate phaseId '{phase.PhaseId}'.");
			}
			var expectedPredecessors = index == 0 ? [] : new[] { ordered[index - 1].PhaseId };
			if (!phase.Predecessors.SequenceEqual(expectedPredecessors))
			{
				throw new InvalidDataException(
					$"Phase {phase.PhaseId} must directly follow "
					+ (index == 0 ? "no predecessor." : $"Phase {ordered[index - 1].PhaseId}."));
			}
			var expectedSuccessor = index + 1 < ordered.Length ? ordered[index + 1].PhaseId : null;
			if (!string.Equals(phase.Successor, expectedSuccessor, StringComparison.Ordinal))
			{
				throw new InvalidDataException(
					$"Phase {phase.PhaseId} has an invalid successor.");
			}
		}
		return new ValidatedPhaseManifest(
			manifestPath,
			manifest,
			workspace,
			master,
			documents);
	}

	private static string CanonicalDirectory(string path, string description)
	{
		if (string.IsNullOrWhiteSpace(path))
			throw new InvalidDataException($"The phase manifest requires {description}.");
		var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		if (!Directory.Exists(canonical))
			throw new DirectoryNotFoundException(
				$"The phase manifest {description} does not exist: {canonical}");
		return canonical;
	}

	private static string ResolveContainedFile(
		string baseDirectory,
		string value,
		string workspace,
		string description)
	{
		if (string.IsNullOrWhiteSpace(value))
			throw new InvalidDataException($"The phase manifest requires {description}.");
		var path = Path.GetFullPath(value, baseDirectory);
		if (!File.Exists(path))
			throw new FileNotFoundException($"The {description} does not exist.", path);
		EnsureContained(workspace, path, description);
		return path;
	}

	private static void EnsureContained(string workspace, string path, string description)
	{
		var relative = Path.GetRelativePath(workspace, path);
		if (Path.IsPathRooted(relative)
			|| relative == ".."
			|| relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
			|| relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
		{
			throw new InvalidDataException(
				$"The {description} must be inside workspace '{workspace}'.");
		}
	}
}
