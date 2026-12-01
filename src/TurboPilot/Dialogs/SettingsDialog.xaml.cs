using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using TurbolandTheme.Wpf.Controls;
using TurboPilot.Ai;
using TurboPilot.Rendering;
using TurboPilot.Tools;

namespace TurboPilot.Dialogs;

/// <summary>
/// Session settings dialog: replaces the former New Session folder picker
/// with the full setup surface. The user picks the workspace folder and the
/// model hosting service (Copilot CLI or a BYOK OpenAI-compatible server),
/// queries the service for its models, and chooses the model, Fusion tier,
/// context tier, reasoning effort and session mode. Permissions and
/// Customization dialogs open from here, and Begin Session drives the
/// session lifecycle.
///
/// The dialog only queries services; actually starting an AI session is the
/// caller's job once Begin Session returns true. Cancel (or the close
/// box) persists nothing and changes no session state: like every other
/// dialog here, Cancel means no net change.
/// </summary>
public partial class SettingsDialog : TurbolandFloatingDialog
{
	/// <summary>True once the user clicked Begin Session with a valid setup.</summary>
	public bool BeginRequested { get; private set; }

	// Items picked in Customization for the next prompt. Collected here
	// because Customization is opened from this dialog, but the prompt
	// box belongs to the main window.
	private readonly List<string> _promptReferences = [];

	/// <summary>
	/// Lines naming the customization items the user picked, to be left
	/// in the prompt box for editing rather than sent for them.
	/// </summary>
	public IReadOnlyList<string> PromptReferences => _promptReferences;

	/// <summary>Selected workspace folder. Valid after Begin Session.</summary>
	public string? WorkspacePath { get; private set; }

	/// <summary>"CopilotCli" or "Byok". Valid after Begin Session.</summary>
	public string Provider { get; private set; } = "CopilotCli";

	/// <summary>Composed BYOK base URL (e.g. http://10.0.0.234:13305/api/v1).</summary>
	public string ByokEndpoint { get; private set; } = "";

	/// <summary>BYOK API key.</summary>
	public string ByokApiKey { get; private set; } = "";

	/// <summary>Selected model id.</summary>
	public string SelectedModel { get; private set; } = "";

	/// <summary>Selected Copilot Fusion tier (empty for other models).</summary>
	public string SelectedFusionTier { get; private set; } = "";

	/// <summary>Selected context tier (empty when the provider exposes no tier choice).</summary>
	public string SelectedContextTier { get; private set; } = "";

	/// <summary>Selected reasoning effort (empty when not applicable).</summary>
	public string SelectedEffort { get; private set; } = "";

	/// <summary>Selected mode name.</summary>
	public string SelectedMode { get; private set; } = "Standard";

	/// <summary>
	/// Context window of the selected model in tokens, as advertised by the
	/// service at query time. 0 when the selection carries none.
	/// </summary>
	public int SelectedContextWindowTokens { get; private set; }

	public bool ApplyInstructions { get; private set; } = true;

	public bool PreloadSkills { get; private set; } = true;

	public bool LinkFiles { get; private set; } = true;

	/// <summary>
	/// Whether audio cues play. A presentation preference rather than a
	/// session setting, so changing it never restarts a session.
	/// </summary>
	public bool PlaySounds { get; private set; } = true;

	/// <summary>The chosen session options. Valid after Begin Session.</summary>
	public ChatSessionOptions? Result { get; private set; }

	// The models returned by the last successful query, in display order.
	private IReadOnlyList<AvailableModel> _models = Array.Empty<AvailableModel>();

	// Cancels an in-flight query when the service changes or the dialog closes.
	private CancellationTokenSource? _queryCts;

	// Suppresses the SelectionChanged handlers while lists are rebuilt, so a
	// repopulation cannot fire a follow-up query or clobber the status line.
	private bool _suppressEvents;

	// The workspace whose permissions are in force, or null for app defaults.
	private readonly string? _activeWorkspacePath;
	private readonly ByokProfileStore _byokProfileStore = new();
	private readonly Func<System.Windows.Forms.SaveFileDialog, System.Windows.Forms.DialogResult> _showByokSaveDialog;

	// The running session's options, or null when none is running. Begin Session either applies
	// the changes to it or replaces it, and the confirmation says which.
	private readonly ChatSessionOptions? _currentSession;
	private bool _sessionActive => _currentSession is not null;

	// Ink used for query error messages.
	private static readonly Brush ErrorBrush =
		new SolidColorBrush(Color.FromRgb(220, 120, 120));

	private static readonly Brush DefaultStatusBrush =
		new SolidColorBrush(Color.FromRgb(148, 148, 148));

	internal SettingsDialog(
		string? activeWorkspacePath,
		ChatSessionOptions? currentSession,
		ByokProfileStore? byokProfileStore = null,
		Func<System.Windows.Forms.SaveFileDialog, System.Windows.Forms.DialogResult>? showByokSaveDialog = null)
	{
		_activeWorkspacePath = activeWorkspacePath;
		_byokProfileStore = byokProfileStore ?? new ByokProfileStore();
		_showByokSaveDialog = showByokSaveDialog ?? (dialog => dialog.ShowDialog(
			new Win32Window(new WindowInteropHelper(this).Handle)));
		_currentSession = currentSession;
		InitializeComponent();

		var settings = Settings.Load();

		textBoxWorkspacePath.Text = activeWorkspacePath
			?? settings.LastWorkspacePath
			?? "";

		radioByok.IsChecked = settings.ModelProvider == "Byok";
		radioCopilot.IsChecked = !radioByok.IsChecked;

		SplitEndpoint(settings.ByokEndpoint, out var host, out var port, out var path);
		textBoxHost.Text = host;
		textBoxPort.Text = port;
		textBoxPath.Text = path;
		textBoxApiKey.Text = settings.ByokApiKey;
		textBoxByokDashboardUrl.Text = settings.ByokDashboardUrl;
		RefreshByokProfiles();

		checkApplyInstructions.IsChecked = settings.ApplyInstructions;
		checkPreloadSkills.IsChecked = settings.PreloadSkills;
		checkLinkFiles.IsChecked = settings.LinkFiles;
		checkPlaySounds.IsChecked = settings.PlaySounds;

		PopulateModes(settings.SelectedMode);
		UpdateServiceFields();
		UpdateEndpointPreview();
		UpdateBeginCaption();

		textBoxWorkspacePath.TextChanged += (_, _) =>
		{
			UpdateBeginEnabled();
			PopulateModes(comboMode.SelectedItem as string ?? "Standard");
		};
		// Every control that feeds BuildOptions has to repaint the caption,
		// or the button can still read "OK" after a choice that restarts.
		comboMode.SelectionChanged += (_, _) => UpdateBeginCaption();
		comboContextTier.SelectionChanged += (_, _) =>
		{
			if (!_suppressEvents) UpdateBeginCaption();
		};
		comboEffort.SelectionChanged += (_, _) => UpdateBeginCaption();
		comboFusionTier.SelectionChanged += (_, _) => UpdateBeginCaption();
		checkApplyInstructions.Click += (_, _) => UpdateBeginCaption();
		checkPreloadSkills.Click += (_, _) => UpdateBeginCaption();
		checkLinkFiles.Click += (_, _) => UpdateBeginCaption();
		textBoxApiKey.TextChanged += (_, _) => UpdateBeginCaption();

		// Contact the configured service as soon as the dialog is up so the
		// model list is populated without an extra click.
		Loaded += (_, _) => _ = QueryServiceAsync();
	}

	// -- Service selection ----------------------------------------------------

	private bool IsByok => radioByok.IsChecked == true;

	private void OnServiceChanged(object sender, RoutedEventArgs e)
	{
		// The BYOK fields are remembered even while the CLI is selected, so
		// coming back to BYOK finds the last server already filled in. A
		// field the user emptied by hand stays empty; only a blank set is
		// repopulated, which is the case where nothing has been typed yet.
		if (IsByok && textBoxHost.Text.Trim().Length == 0 && textBoxPort.Text.Trim().Length == 0)
		{
			var settings = Settings.Load();
			SplitEndpoint(settings.ByokEndpoint, out var host, out var port, out var path);
			textBoxHost.Text = host;
			textBoxPort.Text = port;
			textBoxPath.Text = path;
			if (textBoxApiKey.Text.Length == 0)
				textBoxApiKey.Text = settings.ByokApiKey;
		}
		UpdateServiceFields();
		UpdateEndpointPreview();
		UpdateBeginCaption();
		if (IsLoaded) _ = QueryServiceAsync();
	}

	private void OnByokFieldChanged(object sender, TextChangedEventArgs e)
	{
		UpdateEndpointPreview();
		UpdateBeginCaption();
	}

	private void OnByokProfileChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_suppressEvents || comboByokProfile.SelectedItem is not ByokProfileStore.Profile profile)
			return;

		SplitEndpoint(profile.Endpoint, out var host, out var port, out var path);
		_suppressEvents = true;
		textBoxHost.Text = host;
		textBoxPort.Text = port;
		textBoxPath.Text = path;
		textBoxApiKey.Text = profile.ApiKey;
		textBoxByokDashboardUrl.Text = profile.DashboardUrl;
		_suppressEvents = false;
		UpdateEndpointPreview();
		UpdateBeginCaption();
		_ = QueryServiceAsync();
	}

	private void RefreshByokProfiles(string? selectId = null)
	{
		_suppressEvents = true;
		var profiles = _byokProfileStore.List();
		comboByokProfile.ItemsSource = profiles;
		comboByokProfile.SelectedItem = profiles.FirstOrDefault(profile => profile.Id == selectId);
		buttonDeleteByokProfile.IsEnabled = comboByokProfile.SelectedItem is ByokProfileStore.Profile;
		_suppressEvents = false;
	}

	private void OnSaveByokProfile(object sender, RoutedEventArgs e)
	{
		if (!TryBuildEndpoint(out var endpoint, out var error))
		{
			SetStatus(error, isError: true);
			return;
		}

		try
		{
			Directory.CreateDirectory(_byokProfileStore.DirectoryPath);
			var dialog = new System.Windows.Forms.SaveFileDialog
			{
				Title = "Save BYOK Configuration",
				InitialDirectory = _byokProfileStore.DirectoryPath,
				FileName = "New configuration.json",
				DefaultExt = ".json",
				AddExtension = true,
				Filter = "BYOK configurations (*.json)|*.json",
				OverwritePrompt = true,
			};
			if (_showByokSaveDialog(dialog) != System.Windows.Forms.DialogResult.OK)
				return;

			var name = Path.GetFileNameWithoutExtension(dialog.FileName);
			var profile = _byokProfileStore.SaveToFile(
				dialog.FileName,
				name,
				endpoint,
				textBoxApiKey.Text,
				textBoxByokDashboardUrl.Text);
			RefreshByokProfiles(profile.Id);
			SetStatus($"Saved '{profile.Name}' on this PC.", isError: false);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			SetStatus("Could not save configuration: " + ex.Message, isError: true);
		}
	}

	private void OnDeleteByokProfile(object sender, RoutedEventArgs e)
	{
		if (comboByokProfile.SelectedItem is not ByokProfileStore.Profile profile)
			return;
		try
		{
			_byokProfileStore.Delete(profile.Id);
			RefreshByokProfiles();
			SetStatus($"Deleted '{profile.Name}'.", isError: false);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			SetStatus("Could not delete configuration: " + ex.Message, isError: true);
		}
	}

	private void OnOpenByokDashboard(object sender, RoutedEventArgs e)
	{
		var value = textBoxByokDashboardUrl.Text.Trim();
		if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
			|| uri.Scheme is not ("http" or "https")
			|| !string.IsNullOrEmpty(uri.UserInfo))
		{
			SetStatus("Enter a valid HTTP or HTTPS dashboard URL.", isError: true);
			return;
		}
		Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
	}

	private void UpdateServiceFields()
	{
		var byok = IsByok;
		gridByokProfiles.IsEnabled = byok;
		textBoxByokDashboardUrl.IsEnabled = byok;
		buttonOpenByokDashboard.IsEnabled = byok;
		foreach (var child in FindByokInputControls())
			child.IsEnabled = byok;
		textEndpointPreview.Visibility = byok ? Visibility.Visible : Visibility.Collapsed;
	}

	private IEnumerable<UIElement> FindByokInputControls()
	{
		yield return textBoxHost;
		yield return textBoxPort;
		yield return textBoxPath;
		yield return textBoxApiKey;
	}

	private void UpdateEndpointPreview()
	{
		if (!IsByok)
		{
			textEndpointPreview.Text = "";
			return;
		}
		if (TryBuildEndpoint(out var endpoint, out _))
		{
			textEndpointPreview.Text = "Endpoint: " + endpoint;
			textEndpointPreview.Foreground = DefaultStatusBrush;
		}
		else
		{
			textEndpointPreview.Text = "Enter a host name or IP address to query the server.";
			textEndpointPreview.Foreground = ErrorBrush;
		}
	}

	// -- Querying -------------------------------------------------------------

	private async Task QueryServiceAsync()
	{
		// Only one query at a time: a service switch or a second click
		// abandons whatever is in flight.
		_queryCts?.Cancel();
		var cts = new CancellationTokenSource();
		_queryCts = cts;

		_models = Array.Empty<AvailableModel>();
		SetComboItems(comboModel, Array.Empty<string>());
		SetComboItems(comboContextTier, Array.Empty<string>());
		SetComboItems(comboEffort, Array.Empty<string>());
		SetComboItems(comboFusionTier, Array.Empty<string>());
		labelContextTier.IsEnabled = false;
		comboContextTier.IsEnabled = false;
		labelFusionTier.Visibility = Visibility.Collapsed;
		comboFusionTier.Visibility = Visibility.Collapsed;

		string? endpoint = null;
		if (IsByok)
		{
			if (!TryBuildEndpoint(out endpoint, out _))
			{
				SetStatus("Enter a host name or IP address to query the server.", isError: true);
				return;
			}
		}

		buttonQuery.IsEnabled = false;
		SetStatus("Contacting service...", isError: false);
		var queryStarted = Stopwatch.GetTimestamp();
		var progressTask = ReportQueryProgressAsync(queryStarted, cts.Token);

		try
		{
			var models = IsByok
				? await ModelService.QueryOpenAiCompatibleAsync(endpoint!, textBoxApiKey.Text, cts.Token)
				: await ModelService.QueryCopilotCliAsync(ValidatedWorkspacePath(), cts.Token);

			if (cts.IsCancellationRequested) return;

			_models = models;
			SetComboItems(comboModel, models.Select(m => m.DisplayLabel).ToList());

			if (models.Count == 0)
			{
				SetStatus("The service reported no models.", isError: true);
				UpdateBeginEnabled();
				return;
			}

			// Restore the persisted selection when it still exists.
			var saved = Settings.Load().SelectedModel;
			var index = Array.FindIndex(models.ToArray(),
				m => string.Equals(m.Id, saved, StringComparison.OrdinalIgnoreCase));
			comboModel.SelectedIndex = index >= 0 ? index : 0;

			SetStatus($"{models.Count} model(s) loaded.", isError: false);
		}
		catch (OperationCanceledException)
		{
			// Superseded by a newer query or the dialog closed.
		}
		catch (Exception ex)
		{
			SetStatus("Service unreachable: " + ex.Message, isError: true);
		}
		finally
		{
			cts.Cancel();
			await progressTask;
			buttonQuery.IsEnabled = true;
			UpdateBeginEnabled();
		}
	}

	private async Task ReportQueryProgressAsync(long started, CancellationToken cancellationToken)
	{
		try
		{
			using var timer = new PeriodicTimer(SessionLiveness.ProgressInterval);
			while (await timer.WaitForNextTickAsync(cancellationToken))
			{
				var elapsed = ShortText.Elapsed(Stopwatch.GetElapsedTime(started));
				SetStatus($"Contacting service... {elapsed}", isError: false);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Query completion and user cancellation both end progress updates.
		}
	}

	private void OnQueryService(object sender, RoutedEventArgs e) => _ = QueryServiceAsync();

	private void OnModelChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_suppressEvents) return;
		UpdateBeginCaption();
		var index = comboModel.SelectedIndex;
		if (index < 0 || index >= _models.Count)
		{
			SetComboItems(comboContextTier, Array.Empty<string>());
			labelContextTier.IsEnabled = false;
			comboContextTier.IsEnabled = false;
			SetComboItems(comboEffort, Array.Empty<string>());
			labelEffort.IsEnabled = false;
			comboEffort.IsEnabled = false;
			SetComboItems(comboFusionTier, Array.Empty<string>());
			labelFusionTier.Visibility = Visibility.Collapsed;
			comboFusionTier.Visibility = Visibility.Collapsed;
			return;
		}

		var model = _models[index];
		var contextTiers = ContextTiersFor(model);
		SetComboItems(comboContextTier, contextTiers.Select(tier => tier.DisplayLabel));
		if (contextTiers.Count > 0)
		{
			comboContextTier.SelectedIndex = Enumerable.Range(0, contextTiers.Count)
				.OrderByDescending(tierIndex => contextTiers[tierIndex].ContextWindowTokens)
				.ThenByDescending(tierIndex => contextTiers[tierIndex].Id == AvailableContextTier.LongContextId)
				.First();
		}
		labelContextTier.IsEnabled = contextTiers.Count > 0;
		comboContextTier.IsEnabled = contextTiers.Count > 1;

		if (model.SupportsReasoningEffort && model.ReasoningEfforts.Count > 0)
		{
			SetComboItems(comboEffort, model.ReasoningEfforts);
			comboEffort.SelectedIndex = model.ReasoningEfforts.Count - 1;
			labelEffort.IsEnabled = true;
			comboEffort.IsEnabled = true;
		}
		else
		{
			SetComboItems(comboEffort, Array.Empty<string>());
			labelEffort.IsEnabled = false;
			comboEffort.IsEnabled = false;
		}

		var fusionTiers = FusionTiersFor(model);
		SetComboItems(comboFusionTier, fusionTiers.Select(tier => tier.Name));
		if (fusionTiers.Count > 0)
		{
			var settings = Settings.Load();
			var preferred = _currentSession is { } current
				&& string.Equals(current.Model, model.Id, StringComparison.OrdinalIgnoreCase)
					? current.FusionTier
					: string.Equals(settings.SelectedModel, model.Id, StringComparison.OrdinalIgnoreCase)
						? settings.SelectedFusionTier
						: "";
			var selected = Enumerable.Range(0, fusionTiers.Count).FirstOrDefault(index =>
				string.Equals(fusionTiers[index].Id, preferred, StringComparison.OrdinalIgnoreCase));
			comboFusionTier.SelectedIndex = selected;
			labelFusionTier.Visibility = Visibility.Visible;
			comboFusionTier.Visibility = Visibility.Visible;
		}
		else
		{
			labelFusionTier.Visibility = Visibility.Collapsed;
			comboFusionTier.Visibility = Visibility.Collapsed;
		}
	}

	// -- Modes ----------------------------------------------------------------

	/// <summary>
	/// Fills the mode combo with the built-in modes followed by the enabled
	/// custom agents from the customization lists. Selects
	/// <paramref name="preferred"/> when present, otherwise Standard.
	/// </summary>
	private void PopulateModes(string preferred)
	{
		var modes = new List<string> { "Standard", "Plan", "Autopilot" };
		var library = Customizations.CustomizationService.Preview(
			ValidatedWorkspacePath(), Settings.Load().CustomizationFolders,
			Customizations.CustomizationService.Current);
		modes.AddRange(library.Agents.Values
			.Where(a => a.Enabled)
			.Select(a => a.Name)
			.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

		SetComboItems(comboMode, modes);
		comboMode.SelectedItem = modes.Contains(preferred, StringComparer.OrdinalIgnoreCase)
			? preferred
			: "Standard";
	}

	// -- Workspace ------------------------------------------------------------

	private void OnBrowse(object sender, RoutedEventArgs e)
	{
		var folderDialog = new System.Windows.Forms.FolderBrowserDialog
		{
			Description = "Select the workspace folder for this session",
			UseDescriptionForTitle = true,
		};

		var current = textBoxWorkspacePath.Text?.Trim();
		if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
			folderDialog.InitialDirectory = current;

		// Own the native folder picker with this dialog's HWND so it stays
		// above the floating dialog instead of floating loose on the desktop.
		if (folderDialog.ShowDialog(new Win32Window(new WindowInteropHelper(this).Handle))
			== System.Windows.Forms.DialogResult.OK)
		{
			textBoxWorkspacePath.Text = folderDialog.SelectedPath;
		}
	}

	/// <summary>The typed workspace path when it exists on disk, else null.</summary>
	private string? ValidatedWorkspacePath()
	{
		var path = textBoxWorkspacePath.Text?.Trim();
		return !string.IsNullOrEmpty(path) && Directory.Exists(path) ? path : null;
	}

	private void UpdateBeginEnabled()
	{
		buttonBeginSession.IsEnabled = ValidatedWorkspacePath() != null;
		UpdateBeginCaption();
	}

	/// <summary>
	/// The action the primary button is actually about to take. Starting
	/// a session, changing a running one, and dismissing an untouched
	/// dialog are three different things, and the button says which.
	/// </summary>
	internal SessionChange PendingChange => _currentSession is null
		? SessionChange.Fresh
		: SessionChanges.Classify(_currentSession, BuildOptions(ValidatedWorkspacePath() ?? ""));

	/// <summary>
	/// Relabels the primary button for what it will do. Recomputed
	/// whenever a control that feeds <see cref="BuildOptions"/> changes,
	/// so the caption tracks the choices rather than the moment the
	/// dialog opened.
	/// </summary>
	private void UpdateBeginCaption()
	{
		var (caption, hint) = PendingChange switch
		{
			SessionChange.Live => ("Apply Changes", "Apply these settings to the running session, which keeps its conversation"),
			SessionChange.None => ("OK", "Save these settings and close. The running session is unchanged."),
			_ => ("Begin Session", "Save these settings and start the session"),
		};
		buttonBeginSession.Content = caption;
		buttonBeginSession.ToolTip = hint;
	}

	/// <summary>
	/// The session options described by the controls as they stand.
	/// </summary>
	private ChatSessionOptions BuildOptions(string workspace)
	{
		var modelIndex = comboModel.SelectedIndex;
		var hasModel = modelIndex >= 0 && modelIndex < _models.Count;
		var model = hasModel ? _models[modelIndex] : null;
		var contextTiers = model is null ? [] : ContextTiersFor(model);
		var contextTierIndex = comboContextTier.SelectedIndex;
		var contextTier = contextTierIndex >= 0 && contextTierIndex < contextTiers.Count
			? contextTiers[contextTierIndex]
			: model?.LargestContextTier;
		var fusionTiers = model is null ? [] : FusionTiersFor(model);
		var fusionTierIndex = comboFusionTier.SelectedIndex;
		var fusionTier = fusionTierIndex >= 0 && fusionTierIndex < fusionTiers.Count
			? fusionTiers[fusionTierIndex].Id
			: null;
		return SessionOptionsFactory.Create(
			workspace,
			model,
			contextTier,
			comboEffort.SelectedItem as string,
			comboMode.SelectedItem as string ?? "Standard",
			IsByok,
			IsByok && TryBuildEndpoint(out var endpoint, out _) ? endpoint : "",
			textBoxApiKey.Text,
			checkApplyInstructions.IsChecked == true,
			checkPreloadSkills.IsChecked == true,
			checkLinkFiles.IsChecked == true,
			fusionTier);
	}

	// -- Sibling dialogs ------------------------------------------------------

	private void OnOpenPermissions(object sender, RoutedEventArgs e)
	{
		new PermissionsDialog(_activeWorkspacePath).ShowDialog(this);
	}

	private void OnOpenCustomization(object sender, RoutedEventArgs e)
	{
		// Keep the current combo pick: SelectedMode only carries a value
		// once Begin Session has run, so using it here would reset the
		// user's in-dialog choice back to Standard.
		var current = comboMode.SelectedItem as string ?? "Standard";
		var customize = new CustomizeDialog(ValidatedWorkspacePath());
		customize.ShowDialog(this);
		// Items picked for the prompt travel out with this dialog, since
		// the main window is what owns the prompt box.
		foreach (var reference in customize.PromptReferences)
			if (!_promptReferences.Contains(reference, StringComparer.Ordinal))
				_promptReferences.Add(reference);
		// The customization lists may have changed; refresh the agent modes.
		PopulateModes(current);
	}

	// -- Close paths ----------------------------------------------------------

	private void OnBeginSession(object sender, RoutedEventArgs e)
	{
		var workspace = ValidatedWorkspacePath();
		if (workspace == null)
		{
			SetStatus("Choose a workspace folder that exists.", isError: true);
			return;
		}

		var next = BuildOptions(workspace);

		// Starting a session is a deliberate act, so it is confirmed rather
		// than taken as a side effect of closing the settings. Declining
		// leaves the dialog open and untouched: the choices stay editable and
		// nothing has been persisted or connected. Closing a dialog that
		// changes no session asks nothing, because there is nothing to agree to.
		var change = _currentSession is null ? SessionChange.Fresh : SessionChanges.Classify(_currentSession, next);
		if (change != SessionChange.None)
		{
			var question = change == SessionChange.Live
				? "Apply these changes to the current session? Its conversation continues."
				: _sessionActive ? "Start a new session? The current session will end." : "Start a new session?";
			if (!YesNoDialog.Ask(this, question, "Session"))
				return;
		}

		WorkspacePath = workspace;
		Provider = IsByok ? "Byok" : "CopilotCli";
		ByokEndpoint = next.ByokEndpoint;
		ByokApiKey = next.ByokApiKey;
		SelectedModel = next.Model;
		SelectedFusionTier = next.FusionTier;
		SelectedContextTier = next.ContextTier;
		SelectedContextWindowTokens = next.ContextWindowTokens;
		SelectedEffort = next.ReasoningEffort ?? "";
		SelectedMode = next.Mode;
		ApplyInstructions = next.ApplyInstructions;
		PreloadSkills = next.PreloadSkills;
		LinkFiles = next.LinkFiles;
		PlaySounds = checkPlaySounds.IsChecked == true;

		Persist();

		Result = next;
		BeginRequested = true;
		Close(true);
	}

	private void OnCancel(object sender, RoutedEventArgs e)
	{
		Close(false);
	}

	protected override void OnClosed(EventArgs e)
	{
		_queryCts?.Cancel();
		_queryCts?.Dispose();
		base.OnClosed(e);
	}

	private void Persist()
	{
		var settings = Settings.Load();
		settings.LastWorkspacePath = WorkspacePath;
		settings.ModelProvider = Provider;
		// The server address and key belong to the dialog, not to the
		// session that happened to be started from it. Choosing the CLI
		// this time must not erase the BYOK server configured last time,
		// so what the fields hold is kept whichever provider won.
		if (TryBuildEndpoint(out var endpoint, out _))
			settings.ByokEndpoint = endpoint;
		if (IsByok || string.IsNullOrWhiteSpace(settings.ByokApiKey))
			settings.ByokApiKey = textBoxApiKey.Text.Trim();
		if (IsByok || string.IsNullOrWhiteSpace(settings.ByokDashboardUrl))
			settings.ByokDashboardUrl = textBoxByokDashboardUrl.Text.Trim();
		settings.SelectedModel = SelectedModel;
		settings.SelectedFusionTier = SelectedFusionTier;
		settings.SelectedContextTier = SelectedContextTier;
		settings.SelectedEffort = SelectedEffort;
		settings.SelectedMode = SelectedMode;
		settings.ApplyInstructions = ApplyInstructions;
		settings.PreloadSkills = PreloadSkills;
		settings.LinkFiles = LinkFiles;
		// A presentation preference, not a session setting: it takes
		// effect at once and never restarts anything.
		settings.PlaySounds = PlaySounds;
		Sounds.Enabled = PlaySounds;
		settings.Save();
	}

	// -- Helpers --------------------------------------------------------------

	private void SetStatus(string message, bool isError)
	{
		textQueryStatus.Text = message;
		textQueryStatus.Foreground = isError ? ErrorBrush : DefaultStatusBrush;
	}

	/// <summary>
	/// Replaces a combo's items without firing its SelectionChanged handler,
	/// so a repopulation cannot trigger a follow-up query.
	/// </summary>
	private void SetComboItems(ComboBox combo, IEnumerable<string> items)
	{
		_suppressEvents = true;
		combo.ItemsSource = items.ToList();
		combo.SelectedIndex = -1;
		_suppressEvents = false;
	}

	private static IReadOnlyList<AvailableContextTier> ContextTiersFor(AvailableModel model) =>
		model.ContextTiers.Count > 0
			? model.ContextTiers
			: ModelService.BuildContextTiers(model.ContextWindowTokens);

	private IReadOnlyList<SessionConfiguration.FusionTierOption> FusionTiersFor(AvailableModel model) =>
		!IsByok && SessionConfiguration.SupportsFusionTier(model.Id)
			? SessionConfiguration.FusionTiers
			: [];

	/// <summary>
	/// Composes host, port, and path into an absolute base URL. Forgiving of
	/// a pasted scheme in the host field, an embedded host:port, an IPv6
	/// literal in brackets, or a whole URL pasted into the host field. The
	/// port and the API path are both optional: without a port the scheme's
	/// default applies, and without a path the URL is used exactly as given.
	/// Defaults to http when no scheme is supplied.
	/// </summary>
	private bool TryBuildEndpoint(out string endpoint, out string error)
	{
		endpoint = "";
		error = "";

		var host = textBoxHost.Text.Trim();
		if (host.Length == 0)
		{
			error = "Enter a host name or IP address.";
			return false;
		}

		var scheme = "http";
		if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
		{
			scheme = "http";
			host = host.Substring(7);
		}
		else if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
		{
			scheme = "https";
			host = host.Substring(8);
		}

		// A pasted URL may carry its API path with it; keep it for when the
		// path field is empty rather than silently dropping it.
		var hostPath = "";
		var slash = host.IndexOf('/');
		if (slash >= 0)
		{
			hostPath = host.Substring(slash);
			host = host.Substring(0, slash);
		}

		var portText = textBoxPort.Text.Trim();

		if (host.StartsWith("[", StringComparison.Ordinal))
		{
			var end = host.IndexOf(']');
			if (end < 0)
			{
				error = "Invalid IPv6 address (missing ']').";
				return false;
			}
			var after = host.Substring(end + 1);
			if (after.StartsWith(":", StringComparison.Ordinal))
				portText = after.Substring(1);
			host = host.Substring(0, end + 1);
		}
		else
		{
			var colon = host.IndexOf(':');
			if (colon >= 0)
			{
				portText = host.Substring(colon + 1);
				host = host.Substring(0, colon);
			}
		}

		if (host.Length == 0)
		{
			error = "Enter a host name or IP address.";
			return false;
		}

		// The port is optional: an empty field leaves it out of the URL, so
		// the scheme's default port applies.
		var port = "";
		if (portText.Length > 0)
		{
			if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				|| number < 1 || number > 65535)
			{
				error = "Port must be a number between 1 and 65535.";
				return false;
			}
			port = ":" + number.ToString(CultureInfo.InvariantCulture);
		}

		// The API path is optional too: the explicit field wins, then any
		// path pasted with the host, and when neither exists the URL is
		// used exactly as given.
		var path = textBoxPath.Text.Trim();
		if (path.Length == 0) path = hostPath;
		if (path.Length > 0)
		{
			if (!path.StartsWith("/", StringComparison.Ordinal)) path = "/" + path;
			path = path.TrimEnd('/');
		}

		var candidate = scheme + "://" + host + port + path;
		if (!Uri.TryCreate(candidate, UriKind.Absolute, out _))
		{
			error = "Could not form a valid URL from the host, port, and path.";
			return false;
		}

		endpoint = candidate;
		return true;
	}

	/// <summary>
	/// Splits an existing base URL into host, port, and API path for
	/// pre-populating the fields. A URL without an explicit port or path
	/// round-trips with those fields blank, so it is rebuilt exactly as
	/// given, and a scheme other than the http default stays with the
	/// host. Without a saved URL the fields get blank defaults, with /v1
	/// as the customary API path of local servers.
	/// </summary>
	private static void SplitEndpoint(string endpoint, out string host, out string port, out string path)
	{
		host = "";
		port = "";
		path = "/v1";
		if (string.IsNullOrWhiteSpace(endpoint))
			return;

		if (Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
		{
			host = string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
				? uri.Host
				: uri.Scheme + "://" + uri.Host;
			port = uri.IsDefaultPort ? "" : uri.Port.ToString(CultureInfo.InvariantCulture);
			path = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"
				? ""
				: uri.AbsolutePath.TrimEnd('/');
		}
	}

	/// <summary>
	/// Adapts a raw HWND to <see cref="System.Windows.Forms.IWin32Window"/> so the
	/// WinForms folder picker can be owned by this WPF window.
	/// </summary>
	private sealed class Win32Window(nint handle) : System.Windows.Forms.IWin32Window
	{
		public nint Handle { get; } = handle;
	}
}
