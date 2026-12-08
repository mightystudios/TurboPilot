using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using TurbolandTheme.Wpf.Controls;
using TurboPilot.Ai;
using TurboPilot.Orchestration;

namespace TurboPilot.Dialogs;

/// <summary>
/// Validates one phase manifest and confirms that the current model profile
/// and history entry should become a coordinated run.
/// </summary>
public partial class CoordinatedRunDialog : TurbolandFloatingDialog
{
	private static readonly Brush ErrorBrush =
		new SolidColorBrush(Color.FromRgb(220, 120, 120));

	private readonly string _workspace;
	private ValidatedPhaseManifest? _validated;

	/// <summary>The validated manifest selected when Start is accepted.</summary>
	internal ValidatedPhaseManifest? Result => _validated;

	/// <summary>Whether the user accepted the coordinated-run setup.</summary>
	public bool StartRequested { get; private set; }

	/// <summary>
	/// Initializes the setup dialog from the active session profile.
	/// </summary>
	/// <param name="workspace">Active session workspace.</param>
	/// <param name="options">Active session model profile.</param>
	public CoordinatedRunDialog(
		string workspace,
		ChatSessionOptions options,
		string? initialManifestPath = null)
	{
		_workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
		InitializeComponent();
		textWorkspace.Text = _workspace;
		textModel.Text = $"{options.Model} | "
			+ (options.UseByok ? options.ByokEndpoint : "Copilot CLI")
			+ (string.IsNullOrWhiteSpace(options.ReasoningEffort)
				? ""
				: $" | {options.ReasoningEffort}");
		if (!string.IsNullOrWhiteSpace(initialManifestPath))
			textManifest.Text = initialManifestPath;
	}

	private void OnBrowse(object sender, RoutedEventArgs e)
	{
		var picker = new OpenFileDialog
		{
			Title = "Select a validated phase manifest",
			Filter = "Phase manifest (phase-manifest.json)|phase-manifest.json|JSON files (*.json)|*.json",
			CheckFileExists = true,
			InitialDirectory = _workspace,
		};
		if (picker.ShowDialog(this) == true)
			textManifest.Text = picker.FileName;
	}

	private void OnManifestChanged(object sender, TextChangedEventArgs e)
	{
		_validated = null;
		buttonStart.IsEnabled = false;
		textRoadmap.Text = "";
		textPhases.Text = "";
		var path = textManifest.Text.Trim();
		if (path.Length == 0)
		{
			textStatus.Text = "Select the generated phase-manifest.json file.";
			textStatus.ClearValue(ForegroundProperty);
			return;
		}
		try
		{
			var validated = PhaseManifestLoader.Load(path);
			if (!string.Equals(validated.Workspace, _workspace, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException(
					$"The manifest workspace is '{validated.Workspace}', not the active workspace '{_workspace}'.");
			}
			_validated = validated;
			textRoadmap.Text = validated.Manifest.RoadmapId;
			textPhases.Text = $"{validated.Manifest.Phases.Count} phase(s), starting with "
				+ validated.Manifest.Phases.OrderBy(phase => phase.PhaseNumber).First().PhaseId;
			textStatus.Text = "The phase suite is ready. TurboPilot will snapshot the current model profile.";
			textStatus.ClearValue(ForegroundProperty);
			buttonStart.IsEnabled = true;
		}
		// InvalidDataException is the loader's validation failure type and is
		// not an IOException; NotSupportedException covers paths with
		// characters GetFullPath rejects. Both must land in the status text,
		// not escape the text-changed handler.
		catch (Exception ex) when (ex is IOException
			or UnauthorizedAccessException
			or ArgumentException
			or NotSupportedException
			or InvalidDataException)
		{
			textStatus.Text = ex.Message;
			textStatus.Foreground = ErrorBrush;
		}
	}

	private void OnStart(object sender, RoutedEventArgs e)
	{
		if (_validated is null)
			return;
		StartRequested = true;
		Close(true);
	}

	private void OnCancel(object sender, RoutedEventArgs e) => Close(false);
}
