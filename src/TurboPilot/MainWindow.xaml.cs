using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GitHub.Copilot;
using TurbolandTheme.Wpf.Controls;
using TurboPilot.Attachments;
using TurboPilot.Ai;
using TurboPilot.Commands;
using TurboPilot.Customizations;
using TurboPilot.Dialogs;
using TurboPilot.Orchestration;
using TurboPilot.Rendering;
using TurboPilot.Sessions;
using TurboPilot.Tools;

namespace TurboPilot;

public partial class MainWindow : TurbolandWindow
{
	private readonly RenderedWebViewHost _renderedWebView;
	private bool _webViewReady = false;
	private const int RenderedUpdateBatchMilliseconds = 60;
	private readonly System.Windows.Threading.DispatcherTimer _renderedUpdateTimer;
	private readonly StringBuilder _pendingRenderedAppend = new();
	private readonly Queue<string> _pendingRendererCommands = new();
	private bool _renderedFullSyncPending;
	private bool _renderedFlushRunning;
	private Task _renderedFlushTask = Task.CompletedTask;

	// Offline history opens at the top. A resumed live session opens at the
	// end. Keep each request until its view is ready.
	private TranscriptPosition _renderedTranscriptPosition = TranscriptPosition.Top;
	private TranscriptPosition _rawTranscriptPosition = TranscriptPosition.Top;

	private enum TranscriptPosition
	{
		None,
		Top,
		End,
	}

	// Raw preserves streamed text; Rendered can replace completed messages
	// with prepared formatting.
	private readonly StringBuilder _outputText = new();
	private readonly StringBuilder _renderedText = new();
	private readonly System.Windows.Documents.Run _rawOutputRun = new();
	private const int OutputPageWindowSize = 4;
	private readonly List<OutputPageView> _outputPages = [new("local-page-0")];
	private string _activeOutputPageId = "local-page-0";
	private int _outputPageWindowStart;
	private int _localOutputPageSequence;

	private sealed class OutputPageView(string id)
	{
		public string Id { get; set; } = id;
		public StringBuilder Raw { get; } = new();
		public StringBuilder Rendered { get; } = new();
	}

	// Attachments tracking
	private const double DefaultImagePreviewHeight = 92;
	private const double MinimumImagePreviewHeight = 48;
	private const double MinimumPromptTextHeight = 40;
	private static readonly HashSet<string> PreviewImageExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
	};
	private readonly List<string> _attachments = new();
	private readonly HashSet<string> _temporaryAttachments = new(StringComparer.OrdinalIgnoreCase);
	private readonly HashSet<string> _inFlightAttachments = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, FrameworkElement> _imagePreviews =
		new(StringComparer.OrdinalIgnoreCase);
	private double _imagePreviewHeight = DefaultImagePreviewHeight;
	private PromptReferenceCompletion? _referenceCompletion;
	private string? _firstAttachmentPickerDirectory;

	// Prompts sent this run, cycled through by the arrows beside the input
	// box. Kept across sessions: ending a session drops the live
	// connection, not what was typed into it.
	private readonly PromptHistory _promptHistory = new();

	// The live AI session, or null between sessions.
	private Ai.ChatService? _chat;
	private readonly SessionStore _sessionStore;
	private readonly Func<ChatService> _createChat;
	private readonly Func<string?, CustomizationLibrary> _collectCustomizations;
	private readonly Func<string, string, CustomizationLibrary, CancellationToken, Task<ChatSessionOptions>>
		_resolveSessionOptions;
	private readonly string _webViewDataFolder;
	private readonly Action<ProcessStartInfo> _launchExternal;
	private readonly PhaseRunnerClient _phaseRunner;

	// The helper functions dotted into a Tools shell. Null uses the
	// per-user file; tests point it somewhere disposable.
	private readonly string? _scriptsPath;
	private readonly SemaphoreSlim _sessionChange = new(1, 1);
	private readonly HashSet<string> _historySessions = [];
	private CancellationTokenSource? _startCancellation;
	private CancellationTokenSource? _restartCancellation;
	private bool _sessionChanging;
	private bool _summarizingSession;
	private int _sendingInputs;
	private bool _closing;
	private bool _closeRequested;
	private bool _closeApproved;
	private string? _lastSessionFailure;
	private SessionStatusController? _launchStatus;
	private ValidatedSessionLaunchRequest? _externalLaunch;
	private SessionControlMonitor? _sessionControl;
	private readonly SessionControlCommandHistory _sessionControlHistory = new();
	private ExternalAssistantMessageMonitor? _externalAssistantMessages;
	private CoordinatedRunController? _coordinatedRun;

	// Model and session id of the live session. The badge shows the model
	// over the workspace folder; the id identifies the session elsewhere.
	// Both null while no session is running.
	private string? _sessionModel;
	private string? _sessionId;

	// Status line state: a short base phrase plus elapsed time, task
	// progress, and usage suffixes.
	private const double StatusMarqueePixelsPerSecond = 64;
	private const double StatusMarqueeOverflowTolerance = 0.5;
	private string _statusBase = "Ready..";
	private int _ctxUsed;
	private int _ctxTotal;
	private double _aic;
	private bool _showAic;
	private bool _statusMarqueeUpdatePending;
	private readonly System.Windows.Threading.DispatcherTimer _coordinatedRunClock;
	private HelpWindow? _helpWindow;

	public MainWindow() : this(new SessionStore())
	{
	}

	internal MainWindow(SessionStore sessionStore, Func<ChatService>? createChat = null,
		Func<string?, CustomizationLibrary>? collectCustomizations = null, string? webViewDataFolder = null,
		string? scriptsPath = null, Action<ProcessStartInfo>? launchExternal = null,
		Func<string, string, CustomizationLibrary, CancellationToken, Task<ChatSessionOptions>>?
			resolveSessionOptions = null,
		PhaseRunnerClient? phaseRunner = null)
	{
		_sessionStore = sessionStore;
		_createChat = createChat ?? (() => new ChatService(_sessionStore));
		_collectCustomizations = collectCustomizations ?? CustomizationService.Rescan;
		_resolveSessionOptions = resolveSessionOptions
			?? ((workspace, mode, customizations, cancellationToken) =>
				SessionOptionsFactory.ResolveSavedAsync(
					workspace,
					mode,
					customizations,
					cancellationToken: cancellationToken));
		_scriptsPath = scriptsPath;
		_launchExternal = launchExternal ?? (startInfo => Process.Start(startInfo)?.Dispose());
		_phaseRunner = phaseRunner ?? new PhaseRunnerClient();
		_webViewDataFolder = webViewDataFolder ?? System.IO.Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TurboPilot", "webview2-default");
		InitializeComponent();
		_renderedWebView = new RenderedWebViewHost(
			webViewOutput,
			_webViewDataFolder,
			LaunchInDefaultBrowser);
		_renderedWebView.MessageReceived += HandleWebMessage;
		_renderedWebView.CodeCopyCompleted += (id, succeeded) =>
			PushToRenderer($"setCodeCopyResult({JsString(id)}, {(succeeded ? "true" : "false")})");
		_renderedWebView.Ready += RenderedWebView_Ready;
		_renderedWebView.Failed += RenderedWebView_Failed;
		_renderedUpdateTimer = new System.Windows.Threading.DispatcherTimer(
			System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
		{
			Interval = TimeSpan.FromMilliseconds(RenderedUpdateBatchMilliseconds),
		};
		_renderedUpdateTimer.Tick += RenderedUpdateTimer_Tick;
		_coordinatedRunClock = new System.Windows.Threading.DispatcherTimer(
			System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
		{
			Interval = TimeSpan.FromSeconds(1),
		};
		_coordinatedRunClock.Tick += (_, _) =>
		{
			if (_coordinatedRun is null && _chat?.Record?.CoordinatedRun is null)
			{
				_coordinatedRunClock.Stop();
				return;
			}
			UpdateStatus();
		};

		// Cues are a saved preference, not session state, so they are live
		// from startup rather than from the first session.
		Sounds.Enabled = Settings.Load().PlaySounds;

		// The Raw tab reads its face and ink from the same palette table the
		// Rendered tab is styled from, using the editor pair: yellow source
		// text on the blue field. The typeface is the theme's bundled DOS
		// face, set in XAML.
		richTextBoxOutput.Background = new SolidColorBrush(BorlandVisionTheme.RawBackgroundColor);
		richTextBoxOutput.Foreground = new SolidColorBrush(BorlandVisionTheme.RawForegroundColor);
		richTextBoxOutput.FontSize = BorlandVisionTheme.RawFontSize;
		richTextBoxOutput.Document.Blocks.Clear();
		richTextBoxOutput.Document.Blocks.Add(new System.Windows.Documents.Paragraph(_rawOutputRun));
		UpdateOutputPageButtons();

		// The initial page is a short welcome, not the full Help document.
		// Starting or resuming a session replaces it with session output,
		// while Help remains available in its separate modeless window.
		AppendOutput(LoadStartupGreeting());

		// Apply the requested transcript position once the Raw view is
		// realized. Offline history may be loaded before that point.
		richTextBoxOutput.Loaded += RichTextBoxOutput_FirstRealized;

		// Initialize WebView2 asynchronously
		_ = InitializeWebViewAsync();

		// Ctrl+Enter sends the current input from anywhere in the window.
		PreviewKeyDown += Input_PreviewKeyDown;

		// Command and reference completion follow the prompt and caret.
		richTextBoxInput.TextChanged += Input_TextChanged;
		richTextBoxInput.SelectionChanged += Input_SelectionChanged;
		richTextBoxInput.LostKeyboardFocus += (_, _) => ClosePromptCompletion();
		DataObject.AddPastingHandler(richTextBoxInput, Input_Pasting);

		// No session is active until the user starts or resumes one.
		SetSessionActive(false);
	}

	private static string LoadStartupGreeting()
	{
		var path = System.IO.Path.Combine(
			AppContext.BaseDirectory,
			"Assets",
			"StartupGreeting.md");
		try
		{
			var text = System.IO.File.ReadAllText(path);
			return text.Replace("\r\n", "\n").Replace("\n", "\r\n");
		}
		catch (Exception ex) when (ex is IOException
			or UnauthorizedAccessException
			or System.Security.SecurityException)
		{
			return "# Welcome to TurboPilot\r\n\r\n"
				+ "Choose **Session > Begin Session** to begin.\r\n\r\n"
				+ $"[error] Startup greeting could not be loaded: {ex.Message}\r\n";
		}
	}

	// -- Session state ---------------------------------------------------------

	/// <summary>
	/// True while a session is active. Updated only by SetSessionActive.
	/// </summary>
	public bool IsSessionActive { get; private set; }

	/// <summary>
	/// The workspace folder of the active session, or null when none is
	/// running. Scopes the settings that belong to a workspace, such as
	/// its file access permissions.
	/// </summary>
	public string? ActiveWorkspacePath { get; private set; }

	/// <summary>
	/// Bulk-enables or disables every control that requires an active
	/// session. The Session and Help menus, the output tabs and the
	/// splitter stay available in both states: the user must always be
	/// able to start a session, read the transcript or get help. The
	/// Tools menu, the prompt input, the history navigation buttons and
	/// the attachments, Stop and Send buttons are gated on session state.
	/// The history arrows carry a second condition: they also need
	/// somewhere to cycle to, which UpdateHistoryButtons applies.
	/// </summary>
	public void SetSessionActive(bool active)
	{
		IsSessionActive = active;
		if (!active)
			ActiveWorkspacePath = _chat?.Record?.CoordinatedRun?.Profile.WorkspaceFolder;

		var ready = active && !_sessionChanging && !_closing;
		menuTools.IsEnabled = ready;
		// One entry covers the whole lifecycle, so its caption has to say
		// which half of it is on offer.
		menuNewSession.Header = active ? "C_hange Session..." : "_Begin Session...";
		menuNewSession.IsEnabled = _coordinatedRun is null && !_sessionChanging && !_closing;
		menuCoordinatedRun.IsEnabled = active && _coordinatedRun is null
			&& _chat?.Record?.CoordinatedRun is null
			&& !_sessionChanging && !_closing && !IsSendingInput;
		menuPauseCoordinatedRun.IsEnabled = active && _coordinatedRun is not null
			&& !_sessionChanging && !_closing;
		menuCancelCoordinatedRun.IsEnabled = active && _coordinatedRun is not null
			&& !_sessionChanging && !_closing;
		menuPastSessions.IsEnabled = _coordinatedRun is null && !_sessionChanging && !_closing;
		// Both describe a transcript that exists rather than drive the
		// session, so they stay usable while a turn is running.
		menuSessionDetails.IsEnabled = active && !_closing;
		menuBackgroundTasks.IsEnabled = active && !_closing;
		menuSaveTranscript.IsEnabled = _chat is not null && !_closing;
		menuCompactContext.IsEnabled = _coordinatedRun is null && ready && !IsSendingInput;
		menuResetContext.IsEnabled = _coordinatedRun is null && ready && !IsSendingInput;

		richTextBoxInput.IsEnabled = ready;
		UpdateHistoryButtons();

		buttonAttachments.IsEnabled = ready;
		buttonStop.IsEnabled = ready && _chat is not null && (_chat.IsWorking || _chat.HasPendingQuestion);
		buttonSend.IsEnabled = ready;

		// The prompt box only accepts typing while a session is running.
		richTextBoxInput.IsReadOnly = !ready;

		UpdateStatus();
		UpdateSessionInfo();
	}

	/// <summary>
	/// Repaints the session badge: the model over the workspace folder
	/// while a live session exists, otherwise a notice that none is
	/// active. Both can run long, so the badge shows shortened forms and
	/// keeps the full values in its tooltip.
	/// </summary>
	private void UpdateSessionInfo()
	{
		if (_chat is not null && _sessionId is not null)
		{
			var modelLabel = _coordinatedRun is null
				? _sessionModel
				: $"{CoordinatedRoleLabel(_coordinatedRun.Run.ActiveRole).ToUpperInvariant()} | {_sessionModel}";
			var model = ShortText.Model(modelLabel, 48);
			var workspace = ShortText.WorkspacePath(_chat.Options.WorkspaceFolder);
			sessionInfo.Text = model.Length == 0
				? workspace
				: $"{model}\r\n{workspace}";
			var full = string.Join("\r\n", new[] { modelLabel, _chat.Options.WorkspaceFolder }
				.Where(value => !string.IsNullOrWhiteSpace(value)));
			sessionInfo.ToolTip = full.Length == 0 ? null : full;
		}
		else if (_chat?.Record?.CoordinatedRun is { } run)
		{
			var role = CoordinatedRoleLabel(run.ActiveRole).ToUpperInvariant();
			sessionInfo.Text = $"{role} | {_sessionModel}\r\n{ShortText.WorkspacePath(run.Profile.WorkspaceFolder)}";
			sessionInfo.ToolTip = string.Join("\r\n", role, _sessionModel, run.Profile.WorkspaceFolder);
		}
		else
		{
			sessionInfo.Text = "No session active";
			sessionInfo.ToolTip = null;
		}
	}

	// ── Splitter drag handler ────────────────────────────────────────────────

	/// <summary>
	/// Moves the divider while preserving proportional row sizing.
	/// </summary>
	private void SplitterThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
	{
		var totalHeight = OutputRow.ActualHeight + InputRow.ActualHeight;
		const double minOutput = 80;
		var fixedPromptHeight = Math.Max(0, promptInputGrid.ActualHeight - PromptTextRow.ActualHeight);
		var minInput = MinimumPromptTextHeight + fixedPromptHeight
			+ promptInputGrid.Margin.Top + promptInputGrid.Margin.Bottom;
		if (totalHeight < minOutput + minInput) return;

		var outputHeight = Math.Clamp(OutputRow.ActualHeight + e.VerticalChange, minOutput, totalHeight - minInput);
		// Pixel heights would leave unused space after the window grows.
		OutputRow.Height = new GridLength(outputHeight, GridUnitType.Star);
		InputRow.Height = new GridLength(totalHeight - outputHeight, GridUnitType.Star);
	}

	private void ImagePreviewSplitter_DragDelta(
		object sender,
		System.Windows.Controls.Primitives.DragDeltaEventArgs e)
	{
		if (imagePreviewScroll.Visibility != Visibility.Visible)
			return;

		var availableHeight = PromptTextRow.ActualHeight + ImagePreviewRow.ActualHeight;
		var maximumPreviewHeight = availableHeight - MinimumPromptTextHeight;
		if (maximumPreviewHeight <= 0)
			return;

		var minimumPreviewHeight = Math.Min(MinimumImagePreviewHeight, maximumPreviewHeight);
		_imagePreviewHeight = Math.Clamp(
			ImagePreviewRow.ActualHeight - e.VerticalChange,
			minimumPreviewHeight,
			maximumPreviewHeight);
		PromptTextRow.Height = new GridLength(1, GridUnitType.Star);
		ImagePreviewRow.Height = new GridLength(_imagePreviewHeight);
		e.Handled = true;
	}

	// ── Attachments ──────────────────────────────────────────────────────────

	/// <summary>
	/// Opens the attachments dialog when the +0 button is clicked. The
	/// dialog edits a copy of the pending list; OK replaces it and the
	/// button text follows the new count.
	/// </summary>
	private void ButtonAttachments_Click(object sender, RoutedEventArgs e)
	{
		var dialog = new AttachmentsDialog(_attachments, TakeAttachmentPickerInitialDirectory);
		if (dialog.ShowDialog(this) != true) return;

		_attachments.Clear();
		_attachments.AddRange(dialog.Attachments);
		UpdateAttachmentButton();
	}

	private string? TakeAttachmentPickerInitialDirectory()
	{
		var directory = _firstAttachmentPickerDirectory;
		_firstAttachmentPickerDirectory = null;
		return directory;
	}

	private void Input_PreviewDragOver(object sender, DragEventArgs e)
	{
		e.Effects = buttonAttachments.IsEnabled
			&& DroppedFileAttachments.ContainsSupportedFormat(e.Data)
				? DragDropEffects.Copy
				: DragDropEffects.None;
		e.Handled = true;
	}

	private void Input_PreviewDrop(object sender, DragEventArgs e)
	{
		e.Handled = true;
		if (!buttonAttachments.IsEnabled)
			return;
		AddDroppedFiles(e.Data);
	}

	private bool AddDroppedFiles(IDataObject data)
	{
		var files = DroppedFileAttachments.ExtractFiles(data);
		if (files.Count == 0)
		{
			var formats = DroppedFileAttachments.Formats(data);
			ShowNotice("Cannot add files from this drop. Formats: "
				+ (formats.Count == 0 ? "(none)" : string.Join(", ", formats)));
			return false;
		}

		var added = 0;
		foreach (var file in files)
		{
			if (_attachments.Contains(file, StringComparer.OrdinalIgnoreCase))
				continue;
			_attachments.Add(file);
			added++;
		}
		if (added > 0)
			UpdateAttachmentButton();
		return added > 0;
	}

	/// <summary>
	/// Updates the attachments button text to show the current count.
	/// Format: "+N" where N is the number of attachments.
	/// </summary>
	private void UpdateAttachmentButton()
	{
		SynchronizeImagePreviews();
		buttonAttachments.Content = $"+{_attachments.Count}";
		RefreshPromptCompletion();
	}

	private void AddClipboardImageAttachment(System.Windows.Media.Imaging.BitmapSource image)
	{
		var path = ClipboardImageAttachment.SavePng(image);
		try
		{
			_attachments.Add(path);
			_temporaryAttachments.Add(path);
			UpdateAttachmentButton();
		}
		catch
		{
			_attachments.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
			_temporaryAttachments.Remove(path);
			if (_imagePreviews.Remove(path, out var preview))
				imagePreviewPanel.Children.Remove(preview);
			ClipboardImageAttachment.TryDelete(path);
			UpdateImagePreviewVisibility();
			throw;
		}
	}

	/// <summary>
	/// Makes the preview pane reflect every image in the pending attachment
	/// list, regardless of whether it came from the picker, clipboard, or a
	/// file drop.
	/// </summary>
	private void SynchronizeImagePreviews()
	{
		PruneImagePreviews();

		var failures = new List<string>();
		foreach (var path in _attachments)
		{
			try
			{
				AddImagePreview(path);
			}
			catch (Exception ex) when (ex is IOException
				or UnauthorizedAccessException
				or FileFormatException
				or NotSupportedException
				or System.Runtime.InteropServices.COMException)
			{
				failures.Add($"{System.IO.Path.GetFileName(path)}: {ex.Message}");
			}
		}

		if (failures.Count > 0)
			ShowNotice("Cannot preview image attachment: " + string.Join("; ", failures));
	}

	private void AddImagePreview(string path)
	{
		if (!PreviewImageExtensions.Contains(System.IO.Path.GetExtension(path))
			|| _imagePreviews.ContainsKey(path))
		{
			return;
		}

		using var stream = new FileStream(
			path,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite | FileShare.Delete);
		var image = System.Windows.Media.Imaging.BitmapFrame.Create(
			stream,
			System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
			System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
		if (image.CanFreeze)
			image.Freeze();
		AddImagePreview(path, image);
	}

	private void AddImagePreview(string path, System.Windows.Media.Imaging.BitmapSource image)
	{
		if (_imagePreviews.ContainsKey(path))
			return;

		var preview = new System.Windows.Controls.Image
		{
			Source = image,
			Stretch = System.Windows.Media.Stretch.Uniform,
			Margin = new Thickness(4, 4, 4, 2),
			ToolTip = path,
			SnapsToDevicePixels = true,
		};

		_imagePreviews.Add(path, preview);
		imagePreviewPanel.Children.Add(preview);
		UpdateImagePreviewVisibility();
		UpdateImagePreviewSizes();
	}

	private void PruneImagePreviews()
	{
		foreach (var path in _imagePreviews.Keys
			.Where(path => !_attachments.Contains(path, StringComparer.OrdinalIgnoreCase))
			.ToArray())
		{
			var preview = _imagePreviews[path];
			_imagePreviews.Remove(path);
			imagePreviewPanel.Children.Remove(preview);
		}

		foreach (var path in _temporaryAttachments
			.Where(path => !_attachments.Contains(path, StringComparer.OrdinalIgnoreCase)
				&& !_inFlightAttachments.Contains(path))
			.ToArray())
		{
			Console.WriteLine($"DIAG prune delete {path}\n{Environment.StackTrace}");
			_temporaryAttachments.Remove(path);
			ClipboardImageAttachment.TryDelete(path);
		}

		UpdateImagePreviewVisibility();
	}

	private void UpdateImagePreviewVisibility()
	{
		if (imagePreviewPanel.Children.Count == 0)
		{
			imagePreviewSplitter.Visibility = Visibility.Collapsed;
			imagePreviewScroll.Visibility = Visibility.Collapsed;
			ImagePreviewRow.Height = new GridLength(0);
			return;
		}

		if (imagePreviewScroll.Visibility != Visibility.Visible)
		{
			var availableHeight = PromptTextRow.ActualHeight + ImagePreviewRow.ActualHeight;
			if (availableHeight > MinimumPromptTextHeight)
			{
				var maximumPreviewHeight = availableHeight - MinimumPromptTextHeight;
				_imagePreviewHeight = Math.Clamp(
					_imagePreviewHeight,
					Math.Min(MinimumImagePreviewHeight, maximumPreviewHeight),
					maximumPreviewHeight);
			}
			ImagePreviewRow.Height = new GridLength(_imagePreviewHeight);
		}
		imagePreviewSplitter.Visibility = Visibility.Visible;
		imagePreviewScroll.Visibility = Visibility.Visible;
	}

	private void ImagePreviewScroll_SizeChanged(object sender, SizeChangedEventArgs e) =>
		UpdateImagePreviewSizes(e.NewSize.Height);

	private void UpdateImagePreviewSizes() =>
		UpdateImagePreviewSizes(imagePreviewScroll.ActualHeight);

	private void UpdateImagePreviewSizes(double availableHeight)
	{
		if (availableHeight <= 0)
			return;

		foreach (var preview in imagePreviewPanel.Children.OfType<System.Windows.Controls.Image>())
		{
			var height = Math.Max(
				1,
				availableHeight - preview.Margin.Top - preview.Margin.Bottom);
			preview.Height = height;
			preview.MaxWidth = height * 2;
		}
	}

	// ── WebView2 initialization ──────────────────────────────────────────────

	private async Task InitializeWebViewAsync()
	{
		try
		{
			await _renderedWebView.InitializeAsync();
		}
		catch (Exception ex)
		{
			RenderedWebView_Failed($"Rendered output is unavailable: {ex.Message}");
		}
	}

	private void RenderedWebView_Ready()
	{
		if (_closing)
			return;
		_webViewReady = true;
		SyncRenderedTranscript();
	}

	private void RenderedWebView_Failed(string message)
	{
		if (_closing)
			return;
		_webViewReady = false;
		AppendOutput($"\r\n[error] {message}\r\n");
		outputTabs.SelectedIndex = 1;
	}

	/// <summary>
	/// Dispatches a web message by type. Extend this when adding new
	/// message types from the renderer.
	/// </summary>
	private void HandleWebMessage(string type, string path)
	{
		switch (type)
		{
			// Message names match the renderer's postPathMessage() calls.
			case "openPath":
				OpenFileInEditor(path);
				break;

			case "action":
				HandleChangeAction(path);
				break;

			case "revealPath":
				// Reveal file in Explorer
				try
				{
					var dir = System.IO.Path.GetDirectoryName(path);
					if (!string.IsNullOrEmpty(dir))
					{
						var startInfo = new ProcessStartInfo
						{
							FileName = dir,
							UseShellExecute = true,
							Verb = "open",
						};
						Process.Start(startInfo);
					}
				}
				catch
				{
					// Best-effort
				}
				break;
		}
	}

	private void OpenFileInEditor(string path)
	{
		try
		{
			ExternalTools.OpenFile(path, _launchExternal);
		}
		catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
			or ArgumentException or NotSupportedException or IOException
			or UnauthorizedAccessException or System.Security.SecurityException)
		{
			MessageDialog.Ok(this,
				$"Could not open this file:\r\n{path}\r\n\r\n{ex.Message}",
				"Open File");
		}
	}

	/// <summary>
	/// Shell-executes url with the OS default handler,
	/// restricted to a small allowlist of safe schemes (http, https,
	/// mailto). Any other scheme is silently ignored.
	/// </summary>
	private void LaunchInDefaultBrowser(string? url)
	{
		var startInfo = ExternalLinkCommand(url);
		if (startInfo is null) return;

		try
		{
			_launchExternal(startInfo);
		}
		catch
		{
			// Best-effort — browser may not be available
		}
	}

	/// <summary>
	/// Builds the shell command used for an external Markdown link.
	/// Only schemes intended for a browser or mail client are accepted;
	/// local file links use the separate path bridge.
	/// </summary>
	internal static ProcessStartInfo? ExternalLinkCommand(string? url)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
			|| uri.Scheme is not ("http" or "https" or "mailto"))
		{
			return null;
		}

		return new ProcessStartInfo
		{
			FileName = uri.AbsoluteUri,
			UseShellExecute = true,
		};
	}

	// ── Output API ───────────────────────────────────────────────────────────
	//
	// Common notices go to both views. Chat events keep Raw text separate
	// from prepared Rendered content.

	/// <summary>
	/// The complete verbatim transcript. The Raw tab materializes the
	/// four-page window selected in the shared page gutter.
	/// </summary>
	public string OutputText => _outputText.ToString();
	public string RenderedText => _renderedText.ToString();
	private int OutputPageWindowEnd =>
		Math.Min(_outputPageWindowStart + OutputPageWindowSize, _outputPages.Count);
	private int NewestOutputPageWindowStart =>
		Math.Max(0, _outputPages.Count - OutputPageWindowSize);
	private bool IsNewestOutputPageWindow =>
		_outputPageWindowStart == NewestOutputPageWindowStart;

	private bool IsOutputPageVisible(OutputPageView page)
	{
		var index = _outputPages.IndexOf(page);
		return index >= _outputPageWindowStart && index < OutputPageWindowEnd;
	}

	private bool IsLastVisibleOutputPage(OutputPageView page) =>
		ReferenceEquals(page, _outputPages[OutputPageWindowEnd - 1]);

	private string OutputPageWindowText(Func<OutputPageView, StringBuilder> content)
	{
		var text = new StringBuilder();
		for (var index = _outputPageWindowStart; index < OutputPageWindowEnd; index++)
			text.Append(content(_outputPages[index]));
		return text.ToString();
	}

	private OutputPageView EnsureOutputPage(string pageId)
	{
		var existing = _outputPages.FirstOrDefault(page => page.Id == pageId);
		if (existing is not null)
			return existing;

		if (_outputPages.Count == 1
			&& _outputPages[0].Raw.Length == 0
			&& _outputPages[0].Rendered.Length == 0
			&& _outputText.Length == 0
			&& _renderedText.Length == 0)
		{
			_outputPages[0].Id = pageId;
			_activeOutputPageId = pageId;
			UpdateOutputPageButtons();
			return _outputPages[0];
		}

		var followNewest = IsNewestOutputPageWindow;
		var page = new OutputPageView(pageId);
		_outputPages.Add(page);
		_activeOutputPageId = pageId;
		if (followNewest)
		{
			_outputPageWindowStart = NewestOutputPageWindowStart;
			MaterializeOutputPageWindow(TranscriptPosition.End);
		}
		UpdateOutputPageButtons();
		return page;
	}

	private void BeginOutputPage(string pageId)
	{
		if (_outputPages.Any(page => page.Id == pageId))
		{
			_activeOutputPageId = pageId;
			return;
		}
		EnsureOutputPage(pageId);
	}

	private void LoadOutputPages(IReadOnlyList<OutputPageContent> pages, bool selectNewest)
	{
		_outputText.Clear();
		_renderedText.Clear();
		_outputPages.Clear();
		foreach (var page in pages)
		{
			var view = new OutputPageView(page.Id);
			view.Raw.Append(page.Raw);
			view.Rendered.Append(page.Rendered);
			_outputPages.Add(view);
			_outputText.Append(page.Raw);
			_renderedText.Append(page.Rendered);
		}
		if (_outputPages.Count == 0)
		{
			_activeOutputPageId = $"local-page-{++_localOutputPageSequence}";
			_outputPages.Add(new OutputPageView(_activeOutputPageId));
		}
		else
		{
			_activeOutputPageId = _outputPages[^1].Id;
		}
		_outputPageWindowStart = selectNewest ? NewestOutputPageWindowStart : 0;
		_pendingRenderedAppend.Clear();
		_pendingRendererCommands.Clear();
		_renderedFullSyncPending = true;
		MaterializeOutputPageWindow(selectNewest ? TranscriptPosition.End : TranscriptPosition.Top);
	}

	private List<OutputPageContent> CaptureOutputPages() =>
		_outputPages.Select(page => new OutputPageContent(
			page.Id,
			page.Raw.ToString(),
			page.Rendered.ToString())).ToList();

	private void MaterializeOutputPageWindow(TranscriptPosition position)
	{
		_pendingRenderedAppend.Clear();
		_pendingRendererCommands.Clear();
		_renderedFullSyncPending = true;
		_rawOutputRun.Text = OutputPageWindowText(page => page.Raw);
		_renderedTranscriptPosition = position;
		_rawTranscriptPosition = position;
		QueueRenderedFullSync();
		ApplyRawTranscriptPosition();
		UpdateOutputPageButtons();
	}

	private void SelectOutputPageWindow(int index)
	{
		if (index < 0 || index > NewestOutputPageWindowStart || index == _outputPageWindowStart)
			return;
		_outputPageWindowStart = index;
		MaterializeOutputPageWindow(
			IsNewestOutputPageWindow ? TranscriptPosition.End : TranscriptPosition.Top);
	}

	private void ReturnOutputToPresent()
	{
		_outputPageWindowStart = NewestOutputPageWindowStart;
		MaterializeOutputPageWindow(TranscriptPosition.End);
	}

	private void ButtonOutputPagePrev_Click(object sender, RoutedEventArgs e) =>
		SelectOutputPageWindow(_outputPageWindowStart - 1);

	private void ButtonOutputPageNext_Click(object sender, RoutedEventArgs e) =>
		SelectOutputPageWindow(_outputPageWindowStart + 1);

	private void UpdateOutputPageButtons()
	{
		var enabled = !_closing && _outputPages.Count > OutputPageWindowSize;
		buttonOutputPagePrev.IsEnabled = enabled && _outputPageWindowStart > 0;
		buttonOutputPageNext.IsEnabled = enabled && _outputPageWindowStart < NewestOutputPageWindowStart;
		var first = _outputPageWindowStart + 1;
		var last = OutputPageWindowEnd;
		outputPageGutter.ToolTip = first == last
			? $"Output page {first} of {_outputPages.Count}"
			: $"Output pages {first}-{last} of {_outputPages.Count}";
	}

	/// <summary>
	/// Appends text verbatim to the Raw tab and queues the same content for
	/// the Rendered tab. Safe to call from any thread; appends are applied
	/// in order on the UI thread.
	/// </summary>
	public void AppendOutput(string text)
	{
		if (string.IsNullOrEmpty(text)) return;
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke(new Action<string>(AppendOutput), text);
			return;
		}

		AppendRawOutput(text);
		AppendRenderedOutput(text);
	}

	private void AppendRawOutput(string text)
	{
		AppendRawPage(_activeOutputPageId, text);
	}

	private void AppendRawPage(string pageId, string text)
	{
		_outputText.Append(text);
		var page = EnsureOutputPage(pageId);
		page.Raw.Append(text);
		if (!IsOutputPageVisible(page))
			return;
		if (!IsLastVisibleOutputPage(page))
		{
			_rawOutputRun.Text = OutputPageWindowText(outputPage => outputPage.Raw);
			return;
		}
		// Range-based appends normalize paragraph boundaries between chunks.
		_rawOutputRun.ContentEnd.InsertTextInRun(text);
		if (IsNewestOutputPageWindow)
		{
			richTextBoxOutput.CaretPosition = _rawOutputRun.ContentEnd;
			richTextBoxOutput.ScrollToEnd();
		}
	}

	private void AppendRenderedOutput(string text)
	{
		AppendRenderedPage(_activeOutputPageId, text);
	}

	private void AppendRenderedPage(string pageId, string text)
	{
		_renderedText.Append(text);
		var page = EnsureOutputPage(pageId);
		page.Rendered.Append(text);
		if (!IsOutputPageVisible(page))
			return;
		if (!IsLastVisibleOutputPage(page))
		{
			QueueRenderedFullSync();
			return;
		}
		if (_renderedFullSyncPending || !_webViewReady)
		{
			_pendingRenderedAppend.Clear();
			_renderedFullSyncPending = true;
		}
		else
		{
			_pendingRenderedAppend.Append(text);
		}
		ScheduleRenderedUpdate();
	}

	private void ReplaceRenderedPage(string pageId, string text)
	{
		var page = EnsureOutputPage(pageId);
		page.Rendered.Clear().Append(text);
		_renderedText.Clear();
		foreach (var outputPage in _outputPages)
			_renderedText.Append(outputPage.Rendered);
		if (IsOutputPageVisible(page))
			QueueRenderedFullSync();
	}

	/// <summary>
	/// Clears the transcript from both the Raw tab and the Rendered tab.
	/// Safe to call from any thread.
	/// </summary>
	public void ClearOutput()
	{
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke(new Action(ClearOutput));
			return;
		}

		_outputText.Clear();
		_renderedText.Clear();
		_outputPages.Clear();
		_activeOutputPageId = $"local-page-{++_localOutputPageSequence}";
		_outputPages.Add(new OutputPageView(_activeOutputPageId));
		_outputPageWindowStart = 0;
		_rawOutputRun.Text = "";
		QueueRenderedFullSync();
		UpdateOutputPageButtons();
	}

	/// <summary>
	/// Queues a low-volume renderer command once the page is loaded.
	/// Transcript changes use the same serialized flush so commands cannot
	/// overtake a replacement of the document they act on.
	/// </summary>
	private void PushToRenderer(string js)
	{
		if (!_webViewReady) return;
		_pendingRendererCommands.Enqueue(js);
		ScheduleRenderedUpdate();
	}

	/// <summary>
	/// Restores the prepared display after the page loads or reloads.
	/// </summary>
	private void SyncRenderedTranscript()
	{
		if (!_webViewReady) return;
		QueueRenderedFullSync();
	}

	/// <summary>
	/// Positions both transcript views after saved history replaces the
	/// current document. Offline history opens at the top; a resumed live
	/// session opens at the end and follows new output.
	/// </summary>
	private void OpenTranscriptAt(TranscriptPosition position)
	{
		_renderedTranscriptPosition = position;
		_rawTranscriptPosition = position;
		ApplyRenderedTranscriptPosition();
		ApplyRawTranscriptPosition();
	}

	private void OpenTranscriptAtTop() => OpenTranscriptAt(TranscriptPosition.Top);

	private void OpenTranscriptAtEnd() => OpenTranscriptAt(TranscriptPosition.End);

	private void ApplyRenderedTranscriptPosition()
	{
		if (_renderedTranscriptPosition == TranscriptPosition.None || !_webViewReady) return;
		ScheduleRenderedUpdate();
	}

	private void QueueRenderedFullSync()
	{
		_pendingRenderedAppend.Clear();
		_renderedFullSyncPending = true;
		ScheduleRenderedUpdate();
	}

	private bool HasPendingRenderedUpdate =>
		_renderedFullSyncPending
		|| _pendingRenderedAppend.Length > 0
		|| _pendingRendererCommands.Count > 0
		|| _renderedTranscriptPosition != TranscriptPosition.None;

	private void ScheduleRenderedUpdate()
	{
		if (!_webViewReady || _closing || _renderedFlushRunning || _renderedUpdateTimer.IsEnabled)
			return;
		_renderedUpdateTimer.Start();
	}

	private void RenderedUpdateTimer_Tick(object? sender, EventArgs e)
	{
		_renderedUpdateTimer.Stop();
		StartRenderedFlush();
	}

	private void StartRenderedFlush()
	{
		if (_renderedFlushRunning || !_webViewReady || _closing || !HasPendingRenderedUpdate)
			return;
		_renderedFlushTask = FlushRenderedOutputAsync();
	}

	private async Task FlushRenderedOutputAsync()
	{
		_renderedFlushRunning = true;
		var script = BuildRenderedUpdateScript();
		try
		{
			await webViewOutput.CoreWebView2.ExecuteScriptAsync(script);
		}
		catch (InvalidOperationException ex)
		{
			HandleRenderedUpdateFailure(ex);
		}
		catch (System.Runtime.InteropServices.COMException ex)
		{
			HandleRenderedUpdateFailure(ex);
		}
		finally
		{
			_renderedFlushRunning = false;
			if (HasPendingRenderedUpdate)
				ScheduleRenderedUpdate();
		}
	}

	private string BuildRenderedUpdateScript()
	{
		var script = new StringBuilder();
		if (_renderedFullSyncPending)
		{
			_renderedFullSyncPending = false;
			_pendingRenderedAppend.Clear();
			script.Append("setTranscript(")
				.Append(JsString(OutputPageWindowText(page => page.Rendered)))
				.Append(");");
		}
		else if (_pendingRenderedAppend.Length > 0)
		{
			var append = _pendingRenderedAppend.ToString();
			_pendingRenderedAppend.Clear();
			script.Append("appendTranscript(")
				.Append(JsString(append))
				.Append(");");
		}

		while (_pendingRendererCommands.TryDequeue(out var command))
			script.Append(command).Append(';');

		if (_renderedTranscriptPosition != TranscriptPosition.None)
		{
			script.Append(_renderedTranscriptPosition == TranscriptPosition.Top
				? "scrollToTop();"
				: "scrollToEnd();");
			_renderedTranscriptPosition = TranscriptPosition.None;
		}
		return script.ToString();
	}

	private void HandleRenderedUpdateFailure(Exception exception)
	{
		_pendingRenderedAppend.Clear();
		_pendingRendererCommands.Clear();
		_renderedFullSyncPending = true;
		_renderedUpdateTimer.Stop();
		_webViewReady = false;
		if (_closing)
			return;

		AppendOutput($"\r\n[error] Rendered output stopped responding: {exception.Message}\r\n\r\n");
		outputTabs.SelectedIndex = 1;
	}

	private async Task FlushRenderedOutputNowAsync()
	{
		_renderedUpdateTimer.Stop();
		while (_webViewReady && !_closing)
		{
			if (_renderedFlushRunning)
			{
				await _renderedFlushTask;
				continue;
			}
			if (!HasPendingRenderedUpdate)
				return;
			StartRenderedFlush();
		}
	}

	private void ApplyRawTranscriptPosition()
	{
		if (_rawTranscriptPosition == TranscriptPosition.None || !richTextBoxOutput.IsLoaded) return;

		TranscriptPosition position = _rawTranscriptPosition;
		_rawTranscriptPosition = TranscriptPosition.None;
		richTextBoxOutput.Dispatcher.BeginInvoke(
			System.Windows.Threading.DispatcherPriority.Loaded,
			new Action(() =>
			{
				if (position == TranscriptPosition.Top)
				{
					richTextBoxOutput.CaretPosition = _rawOutputRun.ContentStart;
					richTextBoxOutput.ScrollToHome();
				}
				else
				{
					richTextBoxOutput.CaretPosition = _rawOutputRun.ContentEnd;
					richTextBoxOutput.ScrollToEnd();
				}
			}));
	}

	/// <summary>
	/// Returns a JS-safe string literal for ExecuteScriptAsync.
	/// </summary>
	private static string JsString(string text) => JsonSerializer.Serialize(text);

	/// <summary>Shows or activates the modeless rendered Help window.</summary>
	private void OnShowHelp(object sender, RoutedEventArgs e)
	{
		if (_helpWindow is { IsLoaded: true } existing)
		{
			if (existing.WindowState == WindowState.Minimized)
				existing.WindowState = WindowState.Normal;
			existing.Activate();
			return;
		}

		string help;
		try
		{
			help = HelpContent.Load();
		}
		catch (Exception ex) when (ex is IOException
			or UnauthorizedAccessException
			or System.Security.SecurityException)
		{
			MessageDialog.Ok(this,
				$"Help could not be loaded.\r\n\r\n{ex.Message}",
				"Help");
			return;
		}

		var helpWindow = new HelpWindow(help, _webViewDataFolder, _launchExternal)
		{
			Owner = this,
		};
		_helpWindow = helpWindow;
		helpWindow.Closed += (_, _) =>
		{
			if (ReferenceEquals(_helpWindow, helpWindow))
				_helpWindow = null;
		};
		helpWindow.Show();
	}

	private void OnAbout(object sender, RoutedEventArgs e)
	{
		// Modal and owned: the OS keeps it above the main window (and its
		// WebView2 airspace), and the blocking call means it cannot stack
		// a duplicate.
		new AboutDialog
		{
			WebsiteUrl = "https://github.com/mighty-studios/TurboPilot"
		}.ShowDialog(this);
	}

	/// <summary>
	/// Opens the Raw tab at the first line of the transcript. Fires again on
	/// every later tab switch, so it guards itself.
	/// </summary>
	private void RichTextBoxOutput_FirstRealized(object sender, RoutedEventArgs e)
	{
		ApplyRawTranscriptPosition();
	}

	// ── Prompt history navigation ────────────────────────────────────────────

	/// <summary>
	/// Older prompt: steps the input box back through what has been sent.
	/// Anything typed but not yet sent is set aside and returns when the
	/// user steps past the newest entry again.
	/// </summary>
	private void ButtonHistoryPrev_Click(object sender, RoutedEventArgs e)
	{
		SetInputText(_promptHistory.NavigateBack(GetInputText()));
		UpdateHistoryButtons();
	}

	/// <summary>
	/// Newer prompt: steps forward, restoring the set-aside draft once the
	/// most recent prompt has been passed.
	/// </summary>
	private void ButtonHistoryNext_Click(object sender, RoutedEventArgs e)
	{
		SetInputText(_promptHistory.NavigateForward());
		UpdateHistoryButtons();
	}

	/// <summary>
	/// Availability of the gutter arrows: a session must be running and
	/// there must be somewhere to step. With nothing sent yet both are off;
	/// browsing to the ends turns off the arrow that has nowhere to go.
	/// </summary>
	private void UpdateHistoryButtons()
	{
		var enabled = IsSessionActive && !_sessionChanging && !_closing;
		buttonHistoryPrev.IsEnabled = enabled && _promptHistory.CanGoBack;
		buttonHistoryNext.IsEnabled = enabled && _promptHistory.CanGoForward;
	}

	/// <summary>
	/// Replaces the prompt box with plain text and leaves the caret at the
	/// end, so a recalled prompt is ready to edit or resend.
	///
	/// Each line becomes its own paragraph. A single run holding newline
	/// characters would show as one long line, which is not what the
	/// user typed and not what the box reads back.
	/// </summary>
	private void SetInputText(string text) => SetInputTextAt(text, null);

	private void SetInputTextAt(string text, int? caretOffset)
	{
		var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
		var targetOffset = Math.Clamp(caretOffset ?? normalized.Length, 0, normalized.Length);
		richTextBoxInput.Document.Blocks.Clear();
		System.Windows.Documents.Paragraph? last = null;
		System.Windows.Documents.TextPointer? target = null;
		var lineOffset = 0;
		foreach (var line in normalized.Split('\n'))
		{
			var run = new System.Windows.Documents.Run(line);
			last = new System.Windows.Documents.Paragraph(run);
			richTextBoxInput.Document.Blocks.Add(last);
			if (target is null && targetOffset <= lineOffset + line.Length)
			{
				var column = targetOffset - lineOffset;
				target = run.ContentStart.GetPositionAtOffset(column, System.Windows.Documents.LogicalDirection.Forward)
					?? run.ContentEnd;
			}
			lineOffset += line.Length + 1;
		}
		if (target is not null)
			richTextBoxInput.CaretPosition = target;
		else if (last is not null)
			richTextBoxInput.CaretPosition = last.ContentEnd;
		richTextBoxInput.Focus();
		RefreshPromptCompletion();
	}

	// ── Session settings ─────────────────────────────────────────────────────

	/// <summary>
	/// Session menu: opens the Session Settings dialog, which begins a
	/// session or changes the running one depending on what is chosen
	/// there.
	/// </summary>
	private async void OnNewSession(object sender, RoutedEventArgs e) => await OpenSettingsDialogAsync();

	private async void OnCoordinatedRun(object sender, RoutedEventArgs e) =>
		await OpenCoordinatedRunAsync();

	private async void OnPauseCoordinatedRun(object sender, RoutedEventArgs e)
	{
		var controller = _coordinatedRun;
		var chat = _chat;
		if (controller is null || chat is null)
			return;
		if (chat.IsWorking && !YesNoDialog.Ask(
			this,
			"Interrupt the active role and pause this coordinated run? "
			+ "TurboPilot will reconcile partial workspace changes when it resumes.",
			"Pause Coordinated Run"))
		{
			return;
		}
		_sessionControl?.Dispose();
		_sessionControl = null;
		await controller.SuspendAsync(
			$"Paused during Phase {controller.Run.ActivePhaseId} "
			+ $"{CoordinatedRoleLabel(controller.Run.ActiveRole)} work.");
		if (chat.IsWorking)
			await chat.AbortAsync();
		if (!await EndSessionAsync(SessionDisposition.Preserve))
			return;
		ReleaseCoordinatedInfrastructure();
		_statusBase = "Coordinated run paused..";
		SetSessionActive(false);
	}

	private async void OnCancelCoordinatedRun(object sender, RoutedEventArgs e)
	{
		if (YesNoDialog.Ask(
			this,
			"Exit the coordinated run and return to a regular session? "
			+ "Partial work stays in the workspace, and the active conversation is retained.",
			"Exit Coordinated Run"))
		{
			await ExitCoordinatedRunAsync();
		}
	}

	private async Task ExitCoordinatedRunAsync()
	{
		var controller = _coordinatedRun;
		var chat = _chat;
		if (controller is null || chat is null)
			return;

		try
		{
			_sessionControl?.Dispose();
			_sessionControl = null;
			if (chat.IsWorking)
				await chat.AbortAsync();
			await controller.CancelAsync();
			ReleaseCoordinatedInfrastructure();
			_statusBase = "Coordinated run canceled..";
			SetSessionActive(_chat is not null);
		}
		catch (Exception ex)
		{
			chat.AddNotice(NoticeFormatter.Status("error", "Could not exit the coordinated run: " + ex.Message));
		}
	}

	private async Task OpenCoordinatedRunAsync(string? initialManifestPath = null)
	{
		var chat = _chat;
		if (chat?.Record is not { } record
			|| chat.SessionId is not { Length: > 0 } sessionId
			|| chat.IsWorking
			|| chat.HasPendingQuestion
			|| string.IsNullOrWhiteSpace(chat.Options.WorkspaceFolder))
		{
			MessageDialog.Ok(
				this,
				"Finish the active turn before beginning a coordinated run.",
				"Coordinated Run");
			return;
		}
		if (record.CoordinatedRun is not null)
		{
			MessageDialog.Ok(
				this,
				"This history entry already owns a coordinated run. "
				+ "Begin a new session before starting another roadmap.",
				"Coordinated Run");
			return;
		}

		var dialog = new CoordinatedRunDialog(
			chat.Options.WorkspaceFolder,
			chat.RequestedOptions,
			initialManifestPath);
		if (dialog.ShowDialog(this) != true
			|| !dialog.StartRequested
			|| dialog.Result is not { } manifest)
		{
			return;
		}
		try
		{
			var resumableRuns = (await _phaseRunner.ListRunsAsync(manifest.Path))
				.Runs
				.Where(run => run.Resumable)
				.ToList();
			if (resumableRuns.Count > 0)
			{
				var choice = ResumeRunDialog.Ask(
					this,
					DescribeResumableRun(resumableRuns[0]));
				if (choice == ResumeRunChoice.Cancel)
					return;
				if (choice == ResumeRunChoice.Continue)
				{
					await ContinueCoordinatedRunAsync(
						record,
						sessionId,
						chat.RequestedOptions,
						manifest,
						resumableRuns[0]);
					return;
				}
			}
			await BeginCoordinatedRunAsync(record, sessionId, chat.RequestedOptions, manifest);
		}
		catch (Exception ex)
		{
			AppendOutput(
				$"\r\n[error] Cannot begin the coordinated run: {ex.Message}\r\n\r\n");
		}
	}

	private static string DescribeResumableRun(PhaseRunnerRunSummary run)
	{
		var passing = string.IsNullOrWhiteSpace(run.LastPassingPhaseId)
			? "No phase has passed review yet."
			: $"Last passing phase: {run.LastPassingPhaseId}.";
		return "An interrupted coordinated run was found for this roadmap.\r\n\r\n"
			+ $"Roadmap {run.RoadmapId}\r\n"
			+ $"Stopped at phase {run.ActivePhaseId} of {run.PhaseCount} "
			+ $"({run.PhaseState}, last updated {run.UpdatedAt.ToLocalTime():g}).\r\n"
			+ passing + "\r\n"
			+ (string.IsNullOrWhiteSpace(run.Progress.Message)
				? ""
				: $"Last progress: {run.Progress.Message}\r\n")
			+ "\r\nContinue resumes with a fresh orchestrator context at the "
			+ "next undelivered phase. Start fresh begins a new run from the "
			+ "first phase.";
	}

	private async Task BeginCoordinatedRunAsync(
		SessionRecord record,
		string sessionId,
		ChatSessionOptions profile,
		ValidatedPhaseManifest manifest)
	{
		ValidateCoordinatedCustomizations(profile.Customizations);
		using var cancellation = new CancellationTokenSource();
		await _phaseRunner.ValidateSuiteAsync(
			manifest.MasterDocument,
			cancellation.Token);
		var runnerState = await _phaseRunner.AttachAsync(
			manifest.Path,
			sessionId,
			cancellation.Token);
		await LaunchCoordinatedRunAsync(
			record, sessionId, profile, manifest, runnerState);
	}

	/// <summary>
	/// Adopts a run whose artifacts survived an interruption. The runner
	/// reopens the orchestrator at the decision point after the last
	/// passing phase; the entry that owned the state file becomes history
	/// so only this session drives it.
	/// </summary>
	private async Task ContinueCoordinatedRunAsync(
		SessionRecord record,
		string sessionId,
		ChatSessionOptions profile,
		ValidatedPhaseManifest manifest,
		PhaseRunnerRunSummary previous)
	{
		ValidateCoordinatedCustomizations(profile.Customizations);
		using var cancellation = new CancellationTokenSource();
		await _phaseRunner.ValidateSuiteAsync(
			manifest.MasterDocument,
			cancellation.Token);
		var runnerState = await _phaseRunner.ResumeAsync(
			previous.StatePath,
			cancellation.Token);
		SupersedePreviousRunRecords(previous.StatePath);
		if (await LaunchCoordinatedRunAsync(
			record, sessionId, profile, manifest, runnerState))
		{
			_chat?.AddNotice(NoticeFormatter.Status(
				"resumed",
				$"Coordinated run {runnerState.RoadmapId} resumed with a fresh "
				+ $"orchestrator context at Phase {runnerState.ActivePhaseId}."));
		}
	}

	private async Task<bool> LaunchCoordinatedRunAsync(
		SessionRecord record,
		string sessionId,
		ChatSessionOptions profile,
		ValidatedPhaseManifest manifest,
		PhaseRunnerResponse runnerState)
	{
		var launch = SessionLaunchRequestLoader.Load(
			runnerState.ActiveRequestPath,
			_ => profile.Customizations.Clone());
		var coordinated = new CoordinatedRunRecord
		{
			ManifestPath = manifest.Path,
			RoadmapId = manifest.Manifest.RoadmapId,
			StatePath = runnerState.StatePath,
			Profile = profile with
			{
				WorkspaceFolder = manifest.Workspace,
				Customizations = profile.Customizations.Clone(),
			},
			ProfileCustomizations = profile.Customizations.Clone(),
			Status = CoordinatedRunStatuses.Preparing,
			ActivePhaseId = runnerState.ActivePhaseId,
			ActiveRole = runnerState.ActiveRole,
			Checkpoint = runnerState.Progress.Message,
			StartedAt = DateTimeOffset.UtcNow,
		};
		record.CoordinatedRun = coordinated;
		_sessionStore.Save(record);
		ConfigureCoordinatedRun(record);

		_externalLaunch = launch;
		_launchStatus = new SessionStatusController(
			launch.Request,
			RequestLaunchAttention);
		var options = CoordinatedRoleOptions(coordinated, launch);
		var started = await StartExternalSessionAsync(
			launch,
			_launchStatus,
			SessionDisposition.Preserve,
			options,
			sessionId);
		if (!started)
		{
			coordinated.Status = CoordinatedRunStatuses.RecoveryRequired;
			coordinated.Checkpoint = _lastSessionFailure
				?? "The first orchestrator context could not start.";
			coordinated.UpdatedAt = DateTimeOffset.UtcNow;
			_sessionStore.Save(record);
			ReleaseCoordinatedInfrastructure();
			SetSessionActive(_chat is not null);
			return false;
		}
		StartSessionControlMonitor();
		_coordinatedRun!.MarkRunning(runnerState);
		SetSessionActive(true);
		return true;
	}

	/// <summary>
	/// Marks saved entries that still point at a state file this session
	/// has just adopted. One orchestration state may have only one driver,
	/// so the earlier owner becomes history and can no longer be resumed.
	/// </summary>
	private void SupersedePreviousRunRecords(string statePath)
	{
		foreach (var candidate in _sessionStore.List(out _))
		{
			if (candidate.CoordinatedRun is { } run
				&& string.Equals(
					run.StatePath,
					statePath,
					StringComparison.OrdinalIgnoreCase)
				&& run.Status is not (
					CoordinatedRunStatuses.Completed
					or CoordinatedRunStatuses.Canceled
					or CoordinatedRunStatuses.Superseded))
			{
				run.Status = CoordinatedRunStatuses.Superseded;
				run.Checkpoint = "Adopted by a newer coordinated run of this roadmap.";
				_sessionStore.Save(candidate);
			}
		}
	}

	private void ConfigureCoordinatedRun(SessionRecord record)
	{
		if (_coordinatedRun is null && record.CoordinatedRun is { } savedRun)
		{
			_coordinatedRunClock.Start();
			_statusBase = savedRun.Status switch
			{
				CoordinatedRunStatuses.Canceled => "Coordinated run canceled..",
				CoordinatedRunStatuses.Completed => "Roadmap complete..",
				CoordinatedRunStatuses.Superseded => "Run adopted elsewhere..",
				_ => savedRun.ActiveRole == "orchestrator"
					? $"Reviewing Phase {savedRun.ActivePhaseId}.."
					: $"Implementing Phase {savedRun.ActivePhaseId}..",
			};
		}
		_coordinatedRun?.Dispose();
		var controller = new CoordinatedRunController(
			_sessionStore,
			record,
			_phaseRunner);
		controller.StateChanged += state => Dispatcher.BeginInvoke(new Action(() =>
		{
			_statusBase = state.ActiveRole == "orchestrator"
				? $"Reviewing Phase {state.ActivePhaseId}.."
				: $"Implementing Phase {state.ActivePhaseId}..";
			UpdateStatus();
			UpdateSessionInfo();
		}));
		controller.Failed += error => Dispatcher.BeginInvoke(new Action(() =>
		{
			_chat?.AddNotice(NoticeFormatter.Status(
				"error",
				"Coordinated run needs recovery: " + error));
			_statusBase = "Recovery required..";
			UpdateStatus();
		}));
		controller.Completed += () => Dispatcher.BeginInvoke(
			new Action(CompleteCoordinatedRun));
		_coordinatedRun = controller;
		_coordinatedRunClock.Start();
		if (_chat is not null)
			controller.Attach(_chat);
	}

	private void CompleteCoordinatedRun()
	{
		if (_coordinatedRun is null)
			return;
		var canceled = _coordinatedRun.Run.Status == CoordinatedRunStatuses.Canceled;
		_chat?.AddNotice(NoticeFormatter.Status(
			canceled ? "stopped" : "complete",
			canceled
				? $"Coordinated run {_coordinatedRun.Run.RoadmapId} canceled. The regular session is available."
				: $"Roadmap {_coordinatedRun.Run.RoadmapId} completed."));
		ReleaseCoordinatedInfrastructure();
		_statusBase = canceled ? "Run canceled.." : "Roadmap complete..";
		SetSessionActive(_chat is not null);
	}

	private void ReleaseCoordinatedInfrastructure()
	{
		_coordinatedRun?.Dispose();
		_coordinatedRun = null;
		_sessionControl?.Dispose();
		_sessionControl = null;
		_launchStatus?.Closed();
		_launchStatus?.Dispose();
		_launchStatus = null;
		_externalLaunch = null;
	}

	private static ChatSessionOptions CoordinatedRoleOptions(
		CoordinatedRunRecord run,
		ValidatedSessionLaunchRequest launch) =>
		run.Profile with
		{
			WorkspaceFolder = launch.Request.Workspace,
			Mode = launch.Request.Mode,
			PreloadSkills = true,
			Customizations = run.ProfileCustomizations.Clone(),
		};

	private static void ValidateCoordinatedCustomizations(
		CustomizationLibrary library)
	{
		foreach (var required in new[]
		{
			"phase-orchestrator.agent",
			"phase-executor.agent",
		})
		{
			if (!library.Agents.Values.Any(agent =>
				agent.Enabled
				&& string.Equals(agent.Name, required, StringComparison.OrdinalIgnoreCase)))
			{
				throw new InvalidOperationException(
					$"Enable the built-in '{required}' agent before starting coordinated work.");
			}
		}
		if (!library.Skills.Values.Any(skill =>
			skill.Enabled
				&& string.Equals(
					skill.Name,
					"phase-plan-execution",
					StringComparison.OrdinalIgnoreCase)))
		{
			throw new InvalidOperationException(
				"Enable the built-in 'phase-plan-execution' skill before starting coordinated work.");
		}
	}

	/// <summary>
	/// Shows the Session Settings dialog. Accepting brings the
	/// session-dependent controls online, refreshes the customization
	/// lists for the new workspace and starts the streaming session
	/// with the gathered options, or applies the changes to the running
	/// session when that is all they amount to.
	/// </summary>
	private async Task OpenSettingsDialogAsync()
	{
		try
		{
			var dialog = new Dialogs.SettingsDialog(ActiveWorkspacePath, IsSessionActive ? _chat?.RequestedOptions : null);
			dialog.ShowDialog(this);

			AddPromptReferences(dialog.PromptReferences);
			if (dialog.BeginRequested && dialog.Result is { WorkspaceFolder.Length: > 0 } options)
				await StartFromSettingsAsync(options);
		}
		catch (Exception ex)
		{
			AppendOutput($"\r\n[error] Cannot open session settings: {ex.Message}\r\n\r\n");
		}
	}

	/// <summary>
	/// Puts the customization items the user picked into the prompt box,
	/// under whatever is already typed. They are left there to be
	/// edited: naming a skill is the start of a request, not the whole
	/// of one, and nothing is sent on the user's behalf.
	/// </summary>
	private void AddPromptReferences(IReadOnlyList<string> references)
	{
		if (references.Count == 0) return;
		var existing = GetInputText();
		var addition = string.Join("\r\n", references.Where(line => !existing.Contains(line, StringComparison.Ordinal)));
		if (addition.Length == 0) return;
		SetInputText(existing.Length == 0 ? addition : existing + "\r\n" + addition);
	}

	private async Task StartFromSettingsAsync(ChatSessionOptions options)
	{
		// The readme is offered after the session-change state is cleared,
		// so the send is an ordinary prompt against a settled session.
		var offerReadme = false;
		var previousWorkspace = IsSessionActive ? ActiveWorkspacePath : null;
		using var cancellation = new CancellationTokenSource();
		_restartCancellation = cancellation;
		_sessionChanging = true;
		SetSessionActive(IsSessionActive);
		try
		{
			var current = IsSessionActive ? _chat : null;
			var change = current is null ? SessionChange.Fresh : SessionChanges.Classify(current.RequestedOptions, options);
			if (change == SessionChange.None)
				return;
			if (change == SessionChange.Live)
			{
				try
				{
					if (await current!.ApplyLiveChangesAsync(options, cancellation.Token))
						ShowNotice("The changes apply when the current turn ends.");
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					AppendOutput($"\r\n[error] Cannot apply the changes to the running session: {ex.Message}\r\n\r\n");
				}
				return;
			}
			SessionDisposition? disposition = null;
			if (change == SessionChange.Restart)
			{
				disposition = SessionDispositionDialog.Choose(this,
					"The current session must end before the new session starts.");
				if (disposition is null)
					return;
			}
			SummaryBootstrap? bootstrap = null;
			if (change == SessionChange.Restart
				&& disposition == SessionDisposition.SummarizeAndStore
				&& current!.HasConversation
				&& YesNoDialog.Ask(this, "Carry a summary of this session into the new one?", "Restart Context"))
			{
				try
				{
					bootstrap = await current.PrepareHandoffAsync(cancellation.Token);
					cancellation.Token.ThrowIfCancellationRequested();
					if (bootstrap is null)
						MessageDialog.Ok(this, "The session has nothing to carry over. The new session will start without context.", "Restart Context");
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					MessageDialog.Ok(this, "Cannot prepare the hand-off: " + ex.Message + "\r\nThe new session will start without it.", "Restart Context");
				}
			}
			cancellation.Token.ThrowIfCancellationRequested();
			if (!await StartChatCoreAsync(options, null, bootstrap, disposition))
				return;
			// Only a session on a project the user has not opened yet is
			// worth orienting. A session carrying a hand-off summary
			// already knows the project, and restarting the same workspace
			// to change a model or a setting does not make it new again.
			offerReadme = bootstrap is null
				&& !string.Equals(previousWorkspace, options.WorkspaceFolder, StringComparison.OrdinalIgnoreCase);
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
		finally
		{
			_restartCancellation = null;
			_sessionChanging = false;
			RefreshChatState();
		}
		if (offerReadme)
			await OfferWorkspaceReadmeAsync();
	}

	internal async Task<bool> StartFromLaunchRequestAsync(
		ValidatedSessionLaunchRequest launch,
		SessionStatusController status,
		ChatSessionOptions? resolvedOptions = null)
	{
		if (!IsLoaded)
			throw new InvalidOperationException("The window must be loaded before an external session starts.");
		if (_launchStatus is not null)
			throw new InvalidOperationException("This window already owns an external session launch.");

		_launchStatus = status;
		_externalLaunch = launch;
		var started = await StartExternalSessionAsync(
			launch,
			status,
			SessionDisposition.Abandon,
			resolvedOptions);
		StartSessionControlMonitor();
		return started;
	}

	private async Task<bool> StartExternalSessionAsync(
		ValidatedSessionLaunchRequest launch,
		SessionStatusController status,
		SessionDisposition disposition,
		ChatSessionOptions? resolvedOptions = null,
		string? managedSessionId = null)
	{
		using var cancellation = new CancellationTokenSource();
		_restartCancellation = cancellation;
		_sessionChanging = true;
		SetSessionActive(IsSessionActive);
		try
		{
			var options = resolvedOptions ?? await _resolveSessionOptions(
				launch.Request.Workspace,
				launch.Request.Mode,
				launch.Customizations,
				cancellation.Token);
			cancellation.Token.ThrowIfCancellationRequested();

			status.Connecting();
			_sessionChanging = false;
			if (!await StartChatCoreAsync(
				options,
				null,
				null,
				managedSessionId is null ? disposition : SessionDisposition.Preserve,
				launch.Customizations,
				managedSessionId))
			{
				status.Failed(_lastSessionFailure ?? "The session could not be started.");
				return false;
			}

			var chat = _chat ?? throw new InvalidOperationException(
				"The session connected without an active chat service.");
			_promptHistory.Add(
				managedSessionId is null
					? launch.Request.InitialPrompt
					: $"[{launch.Request.SessionLabel}] Begin the managed role.");
			UpdateHistoryButtons();
			if (managedSessionId is not null)
			{
				var role = string.Equals(
					launch.Request.Mode,
					"phase-orchestrator.agent",
					StringComparison.OrdinalIgnoreCase)
						? "ORCHESTRATOR"
						: "IMPLEMENTOR";
				chat.AddNotice(
					NoticeFormatter.Banner($"{role} | {launch.Request.SessionLabel}"));
			}
			BeginSendingInput();
			Sounds.PlayPromptSent();
			if (managedSessionId is null)
			{
				await SessionLaunch.SubmitInitialPromptAsync(
					chat, launch.Request, cancellation.Token);
			}
			else
			{
				await SessionLaunch.SubmitManagedInitialPromptAsync(
					chat,
					launch.Request,
					$"[{launch.Request.SessionLabel}] Begin the managed role.",
					cancellation.Token);
			}
			status.Connected();
			return true;
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
			status.Failed("The external session launch was canceled before its initial prompt was submitted.");
			return false;
		}
		catch (Exception ex)
		{
			_lastSessionFailure = ex.Message;
			status.Failed(ex.Message);
			AppendOutput($"\r\n[error] External session launch failed: {ex.Message}\r\n\r\n");
			return false;
		}
		finally
		{
			if (ReferenceEquals(_restartCancellation, cancellation))
				_restartCancellation = null;
			_sessionChanging = false;
			EndSendingInput();
		}
	}

	private void StartSessionControlMonitor()
	{
		var controlPath = _externalLaunch?.Request.SessionControlPath;
		if (string.IsNullOrWhiteSpace(controlPath))
			return;
		if (_sessionControl is not null)
			throw new InvalidOperationException("This window already monitors a session control path.");

		_sessionControl = new SessionControlMonitor(
			controlPath,
			DispatchSessionControlCommandAsync,
			DispatchSessionControlFailureAsync);
		_sessionControl.Start();
	}

	private Task DispatchSessionControlCommandAsync(SessionControlCommand command)
	{
		if (Dispatcher.HasShutdownStarted)
			return Task.CompletedTask;
		return Dispatcher.InvokeAsync(() => ExecuteSessionControlCommandAsync(command)).Task.Unwrap();
	}

	private Task DispatchSessionControlFailureAsync(SessionControlCommandException exception)
	{
		if (Dispatcher.HasShutdownStarted)
			return Task.CompletedTask;
		return Dispatcher.InvokeAsync(() =>
		{
			_launchStatus?.ControlFailed(exception.CommandId, exception.Message);
		}).Task;
	}

	private async Task ExecuteSessionControlCommandAsync(SessionControlCommand command)
	{
		var launch = _externalLaunch;
		var status = _launchStatus;
		if (launch is null || status is null)
			return;
		if (command.TargetProcessId != Environment.ProcessId)
		{
			status.ControlFailed(
				command.CommandId,
				$"The command targets process {command.TargetProcessId}, not this process ({Environment.ProcessId}).");
			return;
		}
		if (!string.Equals(
			command.TargetLaunchId,
			launch.Request.LaunchId,
			StringComparison.Ordinal))
		{
			status.ControlFailed(
				command.CommandId,
				$"The command targets launch '{command.TargetLaunchId}', not '{launch.Request.LaunchId}'.");
			return;
		}
		if (_closing || _closeApproved)
		{
			status.ControlFailed(command.CommandId, "The TurboPilot window is already closing.");
			return;
		}
		if (command.Action == SessionControlActions.Continue)
		{
			try
			{
				if (_sessionControlHistory.TryGet(command, out var previous))
				{
					ReplaySessionControlOutcome(status, command.CommandId, previous!);
					return;
				}
			}
			catch (SessionControlCommandException ex)
			{
				status.ControlFailed(command.CommandId, ex.Message);
				return;
			}
		}

		status.ControlReceived(command.CommandId);
		if (command.Action == SessionControlActions.Continue)
		{
			_sessionControlHistory.Record(command, SessionControlCommandStates.Received);
		}
		try
		{
			if (command.Action == SessionControlActions.Close)
				await CloseFromSessionControlAsync(command, status);
			else if (command.Action == SessionControlActions.Replace)
				await ReplaceFromSessionControlAsync(command, launch, status);
			else
			{
				await ContinueFromSessionControlAsync(command, launch, status);
				_sessionControlHistory.Record(command, SessionControlCommandStates.Completed);
				status.ControlCompleted(command.CommandId);
			}
		}
		catch (Exception ex)
		{
			if (command.Action == SessionControlActions.Continue)
			{
				_sessionControlHistory.Record(
					command,
					SessionControlCommandStates.Failed,
					ex.Message);
			}
			status.ControlFailed(command.CommandId, ex.Message);
			AppendOutput($"\r\n[error] External session control failed: {ex.Message}\r\n\r\n");
		}
	}

	private static void ReplaySessionControlOutcome(
		SessionStatusController status,
		string commandId,
		SessionControlCommandOutcome outcome)
	{
		if (outcome.State == SessionControlCommandStates.Completed)
			status.ControlCompleted(commandId);
		else if (outcome.State == SessionControlCommandStates.Failed)
			status.ControlFailed(commandId, outcome.Error!);
		else
			status.ControlReceived(commandId);
	}

	private async Task ContinueFromSessionControlAsync(
		SessionControlCommand command,
		ValidatedSessionLaunchRequest launch,
		SessionStatusController status)
	{
		var chat = _chat;
		if (chat is null || !IsSessionActive)
			throw new InvalidOperationException("The targeted TurboPilot session is not active.");
		if (status.State != SessionStatusStates.Idle
			|| _sessionChanging
			|| IsSendingInput
			|| chat.IsWorking
			|| chat.HasPendingQuestion)
		{
			throw new InvalidOperationException(
				"The session control action 'continue' requires a connected idle session.");
		}
		if (!string.Equals(command.TargetSessionId, _sessionId, StringComparison.Ordinal)
			|| !string.Equals(command.TargetSessionId, chat.SessionId, StringComparison.Ordinal))
		{
			throw new InvalidOperationException(
				$"The command targets session '{command.TargetSessionId}', "
				+ $"not '{chat.SessionId}'.");
		}
		foreach (var attachment in command.Attachments)
		{
			if (!SessionControlCommandLoader.ContainsPath(launch.Request.Workspace, attachment))
			{
				throw new InvalidOperationException(
					$"Attachment '{attachment}' must be contained by workspace "
					+ $"'{launch.Request.Workspace}'.");
			}
		}

		if (!string.IsNullOrWhiteSpace(command.Prompt))
		{
			_promptHistory.Add(command.Prompt);
			UpdateHistoryButtons();
		}
		BeginSendingInput();
		Sounds.PlayPromptSent();
		try
		{
			await SessionLaunch.SubmitContinuationAsync(chat, command);
		}
		finally
		{
			EndSendingInput();
		}
	}

	private async Task CloseFromSessionControlAsync(
		SessionControlCommand command,
		SessionStatusController status)
	{
		status.Closing();
		_closing = true;
		try
		{
			if (!await EndSessionAsync(command.SessionDisposition))
				throw new InvalidOperationException("The active session did not close.");
			status.ControlCompleted(command.CommandId);
			_closeApproved = true;
			Close();
		}
		catch
		{
			_closing = false;
			status.CancelClosing();
			RefreshChatState();
			throw;
		}
	}

	private async Task ReplaceFromSessionControlAsync(
		SessionControlCommand command,
		ValidatedSessionLaunchRequest currentLaunch,
		SessionStatusController currentStatus)
	{
		var next = SessionLaunchRequestLoader.Load(
			command.LaunchRequestPath!,
			_coordinatedRun is null
				? _collectCustomizations
				: _ => _coordinatedRun.Run.ProfileCustomizations.Clone());
		if (!string.Equals(
			currentLaunch.Request.SessionControlPath,
			next.Request.SessionControlPath,
			StringComparison.OrdinalIgnoreCase))
		{
			throw new SessionControlCommandException(
				"The replacement launch request must keep the current sessionControlPath.",
				command.CommandId);
		}
		if (string.Equals(
			currentLaunch.Request.LaunchId,
			next.Request.LaunchId,
			StringComparison.Ordinal))
		{
			throw new SessionControlCommandException(
				"The replacement launch request must use a new launchId.",
				command.CommandId);
		}
		if (string.Equals(
			currentLaunch.Request.SessionStatusPath,
			next.Request.SessionStatusPath,
			StringComparison.OrdinalIgnoreCase))
		{
			throw new SessionControlCommandException(
				"The replacement launch request must use a new sessionStatusPath.",
				command.CommandId);
		}

		ChatSessionOptions options;
		if (_coordinatedRun is not null)
		{
			options = CoordinatedRoleOptions(_coordinatedRun.Run, next);
		}
		else
		{
			using var cancellation = new CancellationTokenSource();
			_restartCancellation = cancellation;
			try
			{
				options = await _resolveSessionOptions(
					next.Request.Workspace,
					next.Request.Mode,
					next.Customizations,
					cancellation.Token);
			}
			finally
			{
				if (ReferenceEquals(_restartCancellation, cancellation))
					_restartCancellation = null;
			}
		}
		if (_closing || _closeApproved)
			throw new OperationCanceledException("The TurboPilot window is closing.");
		var nextStatus = new SessionStatusController(
			next.Request,
			RequestLaunchAttention);

		currentStatus.Closing();
		_launchStatus = nextStatus;
		_externalLaunch = next;
		var started = await StartExternalSessionAsync(
			next,
			nextStatus,
			command.SessionDisposition,
			options,
			_coordinatedRun is null ? null : _sessionId);
		if (started)
			currentStatus.ControlCompleted(command.CommandId);
		else
			currentStatus.ControlFailed(
				command.CommandId,
				_lastSessionFailure ?? "The replacement session could not be started.");
		currentStatus.Closed();
		currentStatus.Dispose();
	}

	/// <summary>
	/// Offers to open a session on a new project by sending its readme, so
	/// the model starts with the project's own description of itself. The
	/// file goes as an attachment on a prompt that asks only for a summary.
	/// Declining, a workspace without a readme, and a session that failed
	/// to start all leave the transcript as it is.
	/// </summary>
	private async Task OfferWorkspaceReadmeAsync()
	{
		var chat = _chat;
		if (chat is null || !IsSessionActive || _closing)
			return;
		if (WorkspaceReadme.Find(ActiveWorkspacePath) is not { } readme)
			return;
		if (!YesNoDialog.Ask(this, WorkspaceReadme.Question(readme), "Project Readme"))
			return;
		BeginSendingInput();
		try { await chat.SendAsync(WorkspaceReadme.Prompt(readme), [readme]); }
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			var (text, rendered) = NoticeFormatter.Status("error", "Cannot send the readme: " + ex.Message);
			ForActiveChat(chat, () => chat.AddNotice(text, rendered));
		}
		finally
		{
			EndSendingInput();
		}
	}

	/// <summary>
	/// Ends the active session after asking whether to retain it in Past
	/// Sessions or abandon its saved history. There is no menu entry for
	/// this: a session ends when another replaces it or the window closes.
	/// </summary>
	/// <returns>True when the session ended; false when the user canceled.</returns>
	public Task<bool> EndSessionAsync() => EndSessionAsync(null);

	internal Task<bool> EndSessionAsync(SessionDisposition disposition) =>
		EndSessionAsync((SessionDisposition?)disposition);

	private async Task<bool> EndSessionAsync(SessionDisposition? disposition)
	{
		_restartCancellation?.Cancel();
		_startCancellation?.Cancel();
		await _sessionChange.WaitAsync();
		_sessionChanging = true;
		SetSessionActive(IsSessionActive);
		try
		{
			return await EndChatCoreAsync(disposition);
		}
		finally
		{
			_sessionChanging = false;
			SetSessionActive(_chat is not null);
			_sessionChange.Release();
		}
	}

	private async Task<bool> EndChatCoreAsync(SessionDisposition? disposition = null)
	{
		if (_chat is not { } chat)
			return true;

		disposition ??= SessionDispositionDialog.Choose(this, "The current session is ending.");
		if (disposition is null)
			return false;

		_externalAssistantMessages?.Dispose();
		_externalAssistantMessages = null;
		var sessionId = chat.SessionId ?? _sessionId;
		try
		{
			if (disposition == SessionDisposition.SummarizeAndStore)
			{
				// Asked before the runtime is torn down, since the model
				// that worked the session is the only thing that can say
				// what it was about.
				_summarizingSession = true;
				RefreshChatState();
				await chat.ArchiveAsync();
				_summarizingSession = false;
			}
			else if (disposition == SessionDisposition.TranscriptOnly)
			{
				// Nothing is asked of the model: the service may be down
				// or spent. The transcripts are already saved as they
				// arrived; the record notes how the session ended so a
				// resume rebuilds its context from the transcript.
				chat.MarkTranscriptOnly();
			}
			await chat.DisposeAsync();
		}
		finally
		{
			_summarizingSession = false;
			if (disposition == SessionDisposition.Abandon && sessionId is not null)
			{
				try
				{
					_sessionStore.Delete(sessionId);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
				{
					MessageDialog.Ok(this,
						"The session ended, but its saved history could not be deleted.\r\n\r\n" + ex.Message,
						"Abandon Session");
				}
			}
			_chat = null;
			_sessionModel = null;
			_sessionId = null;
			_firstAttachmentPickerDirectory = null;
			_ctxTotal = 0;
			_ctxUsed = 0;
			_aic = 0;
			_showAic = false;
			SetSessionActive(false);
		}
		return true;
	}

	// -- Chat round-trip ---------------------------------------------------------

	/// <summary>
	/// Starts the session described by the settings dialog and
	/// wires its events into the transcript and the status line. A failed
	/// start is reported in the transcript and drops back to no session.
	/// </summary>
	private Task<bool> StartChatAsync(ChatSessionOptions options, string? resumeId = null) =>
		StartChatCoreAsync(options, resumeId, null);

	private async Task<bool> StartChatCoreAsync(ChatSessionOptions options, string? resumeId,
		SummaryBootstrap? bootstrap, SessionDisposition? disposition = null,
		CustomizationLibrary? suppliedCustomizations = null,
		string? managedSessionId = null,
		bool resumeFromTranscript = false)
	{
		await _sessionChange.WaitAsync();
		using var cancellation = new CancellationTokenSource();
		_startCancellation = cancellation;
		_sessionChanging = true;
		SetSessionActive(IsSessionActive);
		try
		{
			_lastSessionFailure = null;
			// A resume keeps its saved TurboPilot-specific lists but refreshes
			// the standard instruction files. A new session uses the full
			// current scan.
			var currentCustomizations = suppliedCustomizations?.Clone()
				?? _collectCustomizations(options.WorkspaceFolder).Clone();
			options = options with
			{
				Customizations = (resumeId is not null || managedSessionId is not null)
					&& options.Customizations.HasItems
					? CustomizationService.RefreshStandardInstructions(
						options.Customizations, currentCustomizations, options.WorkspaceFolder)
					: currentCustomizations,
			};
			if (!await EndChatCoreAsync(disposition))
				return false;
			cancellation.Token.ThrowIfCancellationRequested();

			var chat = _createChat();
			_chat = chat;
			chat.SetShellAuthenticationHandler((request, token) =>
				ShowShellAuthenticationAsync(chat, request, token));
			chat.OutputPagesLoaded += pages => ForActiveChat(chat, () => LoadOutputPages(pages, selectNewest: true));
			chat.OutputPageStarted += pageId => ForActiveChat(chat, () => BeginOutputPage(pageId));
			chat.RawPageReceived += (pageId, text) =>
				ForActiveChat(chat, () => AppendRawPage(pageId, text));
			chat.RenderedPageReceived += (pageId, text) =>
				ForActiveChat(chat, () => AppendRenderedPage(pageId, text));
			chat.RenderedPageReplaced += (pageId, text) =>
				ForActiveChat(chat, () => ReplaceRenderedPage(pageId, text));
			chat.NoticeReceived += text => ForActiveChat(chat, () => ShowNotice(text));
			chat.ErrorReceived += text => ForActiveChat(chat, () => AppendOutput($"\r\n[error] {text}\r\n\r\n"));
			chat.StateChanged += () => ForActiveChat(chat, RefreshChatState);
			_launchStatus?.Attach(chat);
			chat.UsageChanged += () => ForActiveChat(chat, () =>
			{
				_ctxUsed = chat.ContextUsedTokens;
				_ctxTotal = chat.ContextWindowTokens;
				_aic = chat.AicUsed;
				_sessionModel = chat.Model;
				UpdateSessionInfo();
				UpdateStatus();
			});

			ClearOutput();
			noticeTextBlock.Text = "";
			noticeTextBlock.Visibility = Visibility.Collapsed;
			_statusBase = "Starting..";
			_sessionModel = options.Model;
			_ctxTotal = options.ContextWindowTokens;
			_showAic = !options.UseByok;
			ActiveWorkspacePath = options.WorkspaceFolder;
			SetSessionActive(true);

			if (managedSessionId is not null)
			{
				await chat.StartManagedEpochAsync(
					managedSessionId,
					options,
					cancellation.Token);
				OpenTranscriptAtEnd();
			}
			else if (resumeId is null)
				await chat.StartAsync(options, cancellation.Token);
			else if (resumeFromTranscript)
			{
				await chat.ResumeFromTranscriptAsync(resumeId, options, cancellation.Token);
				OpenTranscriptAtEnd();
			}
			else
			{
				await chat.ResumeAsync(resumeId, options, cancellation.Token);
				OpenTranscriptAtEnd();
			}
			if (bootstrap is not null)
			{
				chat.SetBootstrap(bootstrap);
				ShowNotice("Context from the previous session will accompany your next prompt.");
			}

			cancellation.Token.ThrowIfCancellationRequested();
			_sessionId = chat.SessionId ?? throw new InvalidOperationException("The runtime did not return a session ID.");
			StartExternalAssistantMessageMonitor(chat, _sessionId);
			_firstAttachmentPickerDirectory = options.WorkspaceFolder;
			if (_historySessions.Add(_sessionId)
				&& (resumeId is not null || managedSessionId is not null)
				&& chat.Record is { } saved)
			{
				foreach (var prompt in saved.Prompts)
					_promptHistory.Add(prompt);
			}
			_ctxTotal = chat.ContextWindowTokens;
			_ctxUsed = chat.ContextUsedTokens;
			_aic = chat.AicUsed;
			_sessionModel = chat.Model;
			_coordinatedRun?.Attach(chat);
			return true;
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
			await EndChatCoreAsync(managedSessionId is not null || resumeFromTranscript
				? SessionDisposition.Preserve
				: resumeId is null
				? SessionDisposition.Abandon
				: SessionDisposition.SummarizeAndStore);
			return false;
		}
		catch (Exception ex)
		{
			_lastSessionFailure = ex.Message;
			AppendOutput($"\r\n[error] Session start failed: {ex.Message}\r\n\r\n");
			await EndChatCoreAsync(managedSessionId is not null || resumeFromTranscript
				? SessionDisposition.Preserve
				: resumeId is null
				? SessionDisposition.Abandon
				: SessionDisposition.SummarizeAndStore);
			return false;
		}
		finally
		{
			_startCancellation = null;
			_sessionChanging = false;
			RefreshChatState();
			_sessionChange.Release();
		}
	}

	private void ForActiveChat(ChatService chat, Action action)
	{
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke(new Action(() => ForActiveChat(chat, action)));
			return;
		}
		if (ReferenceEquals(_chat, chat))
			action();
	}

	private bool IsSendingInput => _sendingInputs > 0;

	private void BeginSendingInput()
	{
		_sendingInputs++;
		SetSessionActive(IsSessionActive);
	}

	private void EndSendingInput()
	{
		if (_sendingInputs > 0)
			_sendingInputs--;
		RefreshChatState();
	}

	private void StartExternalAssistantMessageMonitor(ChatService chat, string sessionId)
	{
		_externalAssistantMessages?.Dispose();
		var monitor = new ExternalAssistantMessageMonitor(
			_sessionStore.ExternalAssistantMessageInbox(sessionId),
			sessionId,
			message => Dispatcher.InvokeAsync(() =>
			{
				if (!ReferenceEquals(_chat, chat)
					|| !string.Equals(_sessionId, message.SessionId, StringComparison.Ordinal))
					throw new InvalidOperationException("The targeted TurboPilot session is no longer active.");
				chat.AddExternalAssistantMessage(message);
			}).Task);
		monitor.Start();
		_externalAssistantMessages = monitor;
	}

	private async Task<ShellAuthenticationResponse> ShowShellAuthenticationAsync(
		ChatService chat,
		ShellAuthenticationRequest request,
		CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_chat, chat))
			return ShellAuthenticationResponse.Cancel();
		if (!Dispatcher.CheckAccess())
		{
			try
			{
				return await Dispatcher.InvokeAsync(
					() => ShowShellAuthentication(chat, request, cancellationToken),
					System.Windows.Threading.DispatcherPriority.Send,
					cancellationToken).Task.ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return ShellAuthenticationResponse.Cancel();
			}
		}
		return ShowShellAuthentication(chat, request, cancellationToken);
	}

	private ShellAuthenticationResponse ShowShellAuthentication(
		ChatService chat,
		ShellAuthenticationRequest request,
		CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_chat, chat))
			return ShellAuthenticationResponse.Cancel();
		var answer = ShellAuthenticationDialog.Ask(this, request, cancellationToken);
		return answer is null
			? ShellAuthenticationResponse.Cancel()
			: ShellAuthenticationResponse.Accept(answer);
	}

	/// <summary>
	/// Recomputes the status phrase and plays the cue for any transition
	/// worth hearing. The phrase is the state, so comparing the previous
	/// one to the next is the whole test: a turn that ends, and a model
	/// that stops to ask, are the two moments a user reading another
	/// window needs to be told about.
	/// </summary>
	private void RefreshChatState()
	{
		var previous = _statusBase;
		_statusBase = _summarizingSession ? "Summarizing.."
			: _sessionChanging ? "Starting.."
			: _chat?.HasPendingQuestion == true ? "Waiting.."
			: _chat?.IsTurnStalled == true ? "Stalled.."
			: _chat?.IsWorking == true ? "Working.."
			: _chat?.IsWarming == true ? "Warming.." : "Ready..";
		if (_statusBase != previous && IsSessionActive)
		{
			if (_statusBase is "Waiting.." or "Stalled..")
				Sounds.PlayAttention();
			else if (_statusBase == "Ready.." && previous is "Working.." or "Waiting.." or "Stalled..")
				Sounds.PlayTurnComplete();
		}
		SetSessionActive(_chat is not null);
	}

	internal void RequestLaunchAttention()
	{
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke(new Action(RequestLaunchAttention));
			return;
		}
		if (WindowState == WindowState.Minimized)
			WindowState = WindowState.Normal;
		if (!IsVisible)
			Show();
		Activate();
	}

	private async void OnPastSessions(object sender, RoutedEventArgs e)
	{
		try
		{
			var sessions = _sessionStore.List(out var errors);
			if (errors.Count > 0)
				MessageDialog.Ok(this, string.Join("\r\n", errors), "Saved session errors");
			if (sessions.Count == 0)
			{
				MessageDialog.Ok(this, "No saved sessions yet.", "Past Sessions");
				return;
			}

			var dialog = new PastSessionsDialog(sessions, _sessionStore, _sessionId);
			if (dialog.ShowDialog(this) != true || dialog.SelectedSession is not { } selected)
				return;
			SessionDisposition? disposition = null;
			if (IsSessionActive && !YesNoDialog.Ask(this,
				"Open this saved session? The current session will end.", "Past Sessions"))
				return;
			if (IsSessionActive)
			{
				disposition = SessionDispositionDialog.Choose(this,
					"The current session must end before saved history can be opened.");
				if (disposition is null)
					return;
			}

			if (!dialog.ResumeRequested)
			{
				if (disposition is { } selectedDisposition
					&& !await EndSessionAsync(selectedDisposition))
					return;
				LoadOutputPages(_sessionStore.ReadOutputPages(selected), selectNewest: false);
				return;
			}

			if (selected.CoordinatedRun is not null)
			{
				if (disposition is { } selectedDisposition
					&& !await EndSessionAsync(selectedDisposition))
				{
					return;
				}
				await ResumeCoordinatedRunAsync(selected);
				return;
			}

			var options = RestoreSessionOptions(selected, Settings.Load());
			// The session's own grants come back before it connects, so the
			// first permission check of the resumed session answers the way
			// the original session would have.
			var permissionsRestored = Permissions.PermissionService.Restore(options.WorkspaceFolder, selected.Permissions);
			// A session that ended with its transcript alone was never
			// summarized, and the service that failed it may still be
			// down; its transcript is what a continuation has to work from.
			SummaryBootstrap? transcriptBootstrap = null;
			if (selected.TranscriptOnly)
			{
				try
				{
					transcriptBootstrap = ChatService.TranscriptBootstrap(
						selected, _sessionStore.ReadTranscript(selected.SessionId));
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					transcriptBootstrap = null;
				}
			}
			if (!await StartChatCoreAsync(options, selected.SessionId, transcriptBootstrap,
				disposition, resumeFromTranscript: selected.TranscriptOnly))
				return;
			if (permissionsRestored && _chat is not null)
			{
				var chat = _chat;
				var (text, rendered) = NoticeFormatter.Status("permissions",
					"Restored the folder grants and approved operations saved with this session.");
				chat.AddNotice(text, rendered);
			}
		}
		catch (Exception ex)
		{
			AppendOutput($"\r\n[error] Cannot open saved session: {ex.Message}\r\n\r\n");
		}
	}

	/// <summary>
	/// The options a saved session resumes on. The customization lists
	/// come from the session's own snapshot when it has one, so the
	/// resumed session runs with the instructions, skills, agents and
	/// servers it had rather than whatever is enabled today; a session
	/// saved before snapshots existed falls back to a fresh scan. The
	/// BYOK key is never stored, so it has to come from settings, and it
	/// only applies when the endpoint still matches the one saved.
	/// </summary>
	internal static ChatSessionOptions RestoreSessionOptions(SessionRecord saved, Settings settings)
		=> RestoreStoredOptions(saved, saved.Options, settings);

	private static ChatSessionOptions RestoreStoredOptions(
		SessionRecord saved,
		ChatSessionOptions stored,
		Settings settings)
	{
		var options = stored;
		if (stored.Customizations.HasItems)
			options = options with { Customizations = stored.Customizations.Clone() };
		else if (saved.Customizations.HasItems)
			options = options with { Customizations = saved.Customizations.Clone() };
		if (!options.UseByok)
			return options;
		var matchingEndpoint = string.Equals(options.ByokEndpoint.TrimEnd('/'),
			settings.ByokEndpoint?.TrimEnd('/'), StringComparison.Ordinal);
		if (saved.UsesApiKey && (!matchingEndpoint || string.IsNullOrWhiteSpace(settings.ByokApiKey)))
			throw new InvalidOperationException("Set the saved provider endpoint and its API key in Settings before resuming this session.");
		return options with { ByokApiKey = matchingEndpoint ? settings.ByokApiKey ?? "" : "" };
	}

	private async Task ResumeCoordinatedRunAsync(SessionRecord record)
	{
		var run = record.CoordinatedRun
			?? throw new InvalidOperationException("The selected session is not a coordinated run.");
		if (run.Status is CoordinatedRunStatuses.Completed
			or CoordinatedRunStatuses.Canceled
			or CoordinatedRunStatuses.Superseded)
			throw new InvalidOperationException("The coordinated run is already finished.");

		var profile = RestoreStoredOptions(record, run.Profile, Settings.Load());
		run.Profile = profile with
		{
			Customizations = run.ProfileCustomizations.Clone(),
		};
		var permissionsRestored = Permissions.PermissionService.Restore(
			profile.WorkspaceFolder,
			record.Permissions);
		var state = await _phaseRunner.RebindAsync(run.StatePath);
		var launch = SessionLaunchRequestLoader.Load(
			state.ActiveRequestPath,
			_ => run.ProfileCustomizations.Clone());
		if (!string.IsNullOrWhiteSpace(run.PendingQuestion))
		{
			launch = launch with
			{
				Request = launch.Request with
				{
					InitialPrompt = launch.Request.InitialPrompt
						+ "\r\n\r\nThe suspended "
						+ (run.PendingQuestionRole ?? run.ActiveRole)
						+ " context was waiting for the user's answer to this exact question:\r\n"
						+ run.PendingQuestion
						+ "\r\nRe-establish that question if it remains material before continuing.",
				},
			};
		}
		ConfigureCoordinatedRun(record);
		_externalLaunch = launch;
		_launchStatus = new SessionStatusController(
			launch.Request,
			RequestLaunchAttention);
		var started = await StartExternalSessionAsync(
			launch,
			_launchStatus,
			SessionDisposition.Preserve,
			CoordinatedRoleOptions(run, launch),
			record.SessionId);
		if (!started)
		{
			run.Status = CoordinatedRunStatuses.RecoveryRequired;
			run.Checkpoint = _lastSessionFailure
				?? "The coordinated role context could not be restored.";
			run.UpdatedAt = DateTimeOffset.UtcNow;
			_sessionStore.Save(record);
			ReleaseCoordinatedInfrastructure();
			SetSessionActive(_chat is not null);
			return;
		}
		if (run.PendingQuestion is not null && _chat?.HasPendingQuestion != true)
			_coordinatedRun?.ClearPendingQuestion();
		StartSessionControlMonitor();
		_coordinatedRun!.MarkRunning(state);
		if (permissionsRestored && _chat is not null)
		{
			_chat.AddNotice(NoticeFormatter.Status(
				"permissions",
				"Restored the folder grants and approved operations saved with this run."));
		}
	}

	/// <summary>
	/// Repaints the status line: the base phrase followed by context use
	/// as whole-Ki "&lt;used&gt;/&lt;total&gt;K" and, for Copilot CLI
	/// sessions, credits as "AiC=&lt;value&gt;".
	/// </summary>
	private void UpdateStatus()
	{
		if (!IsSessionActive && _chat is null)
		{
			SetStatusText("Start or resume a session to begin.");
			return;
		}

		var coordinatedRun = _coordinatedRun?.Run ?? _chat?.Record?.CoordinatedRun;
		var elapsed = coordinatedRun?.Elapsed(DateTimeOffset.UtcNow) ?? _chat?.OperationElapsed;
		SetStatusText(FormatStatus(_statusBase, _ctxUsed, _ctxTotal, _aic, _showAic,
			_chat?.Progress, elapsed));
	}

	private void SetStatusText(string text)
	{
		statusTextBlock.Text = text;
		QueueStatusMarqueeUpdate();
	}

	private void StatusText_SizeChanged(object sender, SizeChangedEventArgs e) =>
		QueueStatusMarqueeUpdate();

	private void QueueStatusMarqueeUpdate()
	{
		if (_statusMarqueeUpdatePending)
			return;

		_statusMarqueeUpdatePending = true;
		Dispatcher.BeginInvoke(new Action(() =>
		{
			_statusMarqueeUpdatePending = false;
			UpdateStatusMarquee();
		}), System.Windows.Threading.DispatcherPriority.Loaded);
	}

	private void UpdateStatusMarquee()
	{
		statusTextTransform.BeginAnimation(TranslateTransform.XProperty, null);
		statusTextTransform.X = 0;

		var viewportWidth = statusTextViewport.ActualWidth;
		var textWidth = statusTextBlock.ActualWidth;
		if (viewportWidth <= 0 || textWidth <= viewportWidth + StatusMarqueeOverflowTolerance)
			return;

		var animation = new DoubleAnimation
		{
			From = viewportWidth,
			To = -textWidth,
			Duration = StatusMarqueeDuration(viewportWidth, textWidth),
			RepeatBehavior = RepeatBehavior.Forever,
		};
		statusTextTransform.BeginAnimation(TranslateTransform.XProperty, animation,
			HandoffBehavior.SnapshotAndReplace);
	}

	internal static TimeSpan StatusMarqueeDuration(double viewportWidth, double textWidth) =>
		TimeSpan.FromSeconds((viewportWidth + textWidth) / StatusMarqueePixelsPerSecond);

	/// <summary>
	/// The status line: the state phrase, elapsed time for a long
	/// operation, where the agent is in its plan, then context use and
	/// credits. Progress comes before the numbers because it is the part
	/// the user is reading for.
	/// </summary>
	internal static string FormatStatus(string status, int used, int total, double credits, bool showCredits,
		TaskProgress? progress = null, TimeSpan? elapsed = null)
	{
		if (elapsed is { } duration)
			status += " " + ShortText.Elapsed(duration);
		if (progress?.StatusFragment is { Length: > 0 } fragment)
			status += " " + fragment;
		if (total > 0)
			status += $" {used / 1024}/{total / 1024}K";
		if (showCredits)
			status += $" AiC={credits:0}";
		return status;
	}

	/// <summary>
	/// Send button: dispatches the prompt box to the session, or answers
	/// an outstanding question when one is waiting.
	/// </summary>
	private async void ButtonSend_Click(object sender, RoutedEventArgs e)
	{
		await SendCurrentInputAsync();
	}

	/// <summary>
	/// Stop button: aborts the turn in flight and releases any pending
	/// question.
	/// </summary>
	private async void ButtonStop_Click(object sender, RoutedEventArgs e)
	{
		var chat = _chat;
		if (chat is null) return;
		ClearNotice();

		try { await chat.AbortAsync(); }
		catch (Exception ex)
		{
			ForActiveChat(chat, () => chat.AddNotice("[error] Stop failed: " + ex.Message));
		}
		ForActiveChat(chat, RefreshChatState);
	}

	/// <summary>
	/// Takes the text out of the prompt box and sends it. While a turn is
	/// in flight the send interrupts it rather than queueing behind it,
	/// matching the behavior users expect from the retro front end. The
	/// user's message is echoed to the transcript so both output views
	/// carry the full exchange.
	/// </summary>
	private async Task SendCurrentInputAsync()
	{
		var chat = _chat;
		if (chat is null || _sessionChanging || _closing) return;
		ClearNotice();

		var text = GetInputText();
		if (string.IsNullOrWhiteSpace(text) && _attachments.Count == 0) return;

		// A typed command is answered here and never reaches the model.
		if (SlashCommands.Parse(text) is { } typed)
		{
			richTextBoxInput.Document.Blocks.Clear();
			ClosePromptCompletion();
			await RunCommandAsync(typed.Command, typed.Argument, chat);
			return;
		}

		// Only text enters the history. A send carrying nothing but an
		// attachment has no words worth recalling.
		if (!string.IsNullOrWhiteSpace(text))
		{
			_promptHistory.Add(text);
			UpdateHistoryButtons();
		}

		var options = chat.RequestedOptions;
		var knownFiles = options.Customizations.Prompts.Values
			.Concat(options.Customizations.Instructions.Values)
			.Select(item => item.FilePath);
		var skillNames = options.PreloadSkills
			? options.Customizations.Skills.Values
				.Where(item => item.Enabled)
				.Select(item => item.Name)
				.ToArray()
			: Array.Empty<string>();
		var resolution = PromptReferences.Resolve(text, _attachments, knownFiles, skillNames);
		if (!resolution.Success)
		{
			chat.AddNotice("[error] " + resolution.Error);
			return;
		}

		ReturnOutputToPresent();
		var attachments = resolution.Attachments.ToArray();
		var directAttachments = _attachments.ToArray();
		var temporaryAttachments = attachments
			.Where(path => _temporaryAttachments.Contains(path))
			.ToArray();
		_inFlightAttachments.UnionWith(temporaryAttachments);
		Console.WriteLine($"DIAG send start temp=[{string.Join(",", temporaryAttachments)}] pending=[{string.Join(",", _attachments)}]");
		richTextBoxInput.Document.Blocks.Clear();
		// A pasted image stays pending until the send has read it. Dropping
		// it here would let the preview prune reach the file while the
		// provider still needs it, so only the other pending attachments
		// leave the prompt box now.
		_attachments.RemoveAll(path => directAttachments.Contains(path, StringComparer.OrdinalIgnoreCase)
			&& !_temporaryAttachments.Contains(path));
		UpdateAttachmentButton();
		BeginSendingInput();
		Sounds.PlayPromptSent();
		var answeringCoordinatedQuestion = _coordinatedRun is not null
			&& chat.HasPendingQuestion;
		var sendCompleted = false;
		try
		{
			await chat.SendAsync(text, attachments);
			if (answeringCoordinatedQuestion)
				_coordinatedRun?.ClearPendingQuestion();
			sendCompleted = true;
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			ForActiveChat(chat, () =>
			{
				// The pasted images never left the list, so nothing new in
				// the box besides them means the failed send can be retried
				// with the attachments it started with.
				if (string.IsNullOrWhiteSpace(GetInputText())
					&& _attachments.All(path => temporaryAttachments.Contains(path)))
				{
					SetInputText(text);
					_attachments.AddRange(directAttachments
						.Where(path => !_temporaryAttachments.Contains(path)));
					UpdateAttachmentButton();
				}
				chat.AddNotice("[error] Send failed: " + ex.Message);
			});
		}
		finally
		{
			foreach (var path in temporaryAttachments)
			{
				_inFlightAttachments.Remove(path);
				// The consumed image leaves the prompt only once the send
				// has finished with it; a failed or interrupted send keeps
				// it pending so the retry carries the same picture.
				if (sendCompleted)
				{
					Console.WriteLine($"DIAG finally delete {path}");
					_attachments.RemoveAll(attached =>
						string.Equals(attached, path, StringComparison.OrdinalIgnoreCase));
					_temporaryAttachments.Remove(path);
					ClipboardImageAttachment.TryDelete(path);
				}
			}
			EndSendingInput();
		}
	}

	/// <summary>
	/// Plain text of everything typed in the prompt box.
	/// </summary>
	private string GetInputText()
	{
		return GetInputState().Text.Replace("\n", "\r\n").Trim();
	}

	private (string Text, int CaretOffset) GetInputState()
	{
		var documentStart = richTextBoxInput.Document.ContentStart;
		var text = NormalizeInputText(new System.Windows.Documents.TextRange(
			documentStart, richTextBoxInput.Document.ContentEnd).Text);
		var beforeCaret = NormalizeInputText(new System.Windows.Documents.TextRange(
			documentStart, richTextBoxInput.CaretPosition).Text);
		if (text.EndsWith('\n'))
			text = text[..^1];
		return (text, Math.Min(beforeCaret.Length, text.Length));
	}

	private static string NormalizeInputText(string text) =>
		text.Replace("\r\n", "\n").Replace('\r', '\n');

	/// <summary>
	/// Ctrl+Enter sends, like every other chat front end this machine has
	/// ever run. The handler is on the window rather than the prompt box
	/// so the shortcut works wherever focus happens to be: tunneling
	/// starts at the root, so this still runs first when the prompt box
	/// has focus, and handling the key there stops it reaching the
	/// editor as a newline.
	/// </summary>
	private void Input_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
	{
		if (e.Handled) return;
		var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;

		// The completion list gets first refusal on its own keys, but not
		// on the Send shortcut: Ctrl+Enter sends whatever is typed even
		// with the list up.
		if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None
			&& HandleCommandKey(key))
		{
			e.Handled = true;
			return;
		}

		if (!IsSendShortcut(key, System.Windows.Input.Keyboard.Modifiers))
			return;
		e.Handled = true;
		if (buttonSend.IsEnabled)
			_ = SendCurrentInputAsync();
	}

	private void Input_Pasting(object sender, DataObjectPastingEventArgs e)
	{
		try
		{
			if (ClipboardImageAttachment.Contains(e.DataObject))
			{
				e.CancelCommand();
				AddClipboardImageAttachment(ClipboardImageAttachment.Read(e.DataObject));
				return;
			}
		}
		catch (Exception ex)
		{
			e.CancelCommand();
			ShowNotice("Cannot attach the pasted image: " + ex.Message);
			return;
		}

		var format = e.DataObject.GetDataPresent(DataFormats.UnicodeText)
			? DataFormats.UnicodeText
			: e.DataObject.GetDataPresent(DataFormats.Text)
				? DataFormats.Text
				: null;
		if (format is null)
		{
			e.CancelCommand();
			return;
		}

		// Prefer the clipboard's text representation over RTF, XAML, or HTML.
		e.FormatToApply = format;
	}

	/// <summary>
	/// Whether a key press is the Send shortcut. Enter alone is a newline
	/// in the prompt editor, so only Ctrl+Enter sends, and no other
	/// modifier may be along for the ride: Ctrl+Shift+Enter belongs to
	/// whatever claims it later, not to Send.
	/// </summary>
	internal static bool IsSendShortcut(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys modifiers) =>
		key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Return
		&& modifiers == System.Windows.Input.ModifierKeys.Control;

	// -- Typed commands --------------------------------------------------------

	/// <summary>
	/// Runs one typed command. Each is a shortcut to something the menus
	/// already do, so the work stays in the menu handler and this only
	/// decides which one to call.
	/// </summary>
	private async Task RunCommandAsync(
		SlashCommand command,
		string argument,
		ChatService chat)
	{
		var coordinated = _coordinatedRun is not null || chat.Record?.CoordinatedRun is { } savedRun
			&& savedRun.Status is not (
				CoordinatedRunStatuses.Completed
				or CoordinatedRunStatuses.Canceled
				or CoordinatedRunStatuses.Superseded);
		if (coordinated
			&& command.Name is "/compact" or "/reset" or "/session" or "/phase-run" or "/past")
		{
			chat.AddNotice(NoticeFormatter.Status(
				"managed",
				"Pause the coordinated run before changing sessions or context."));
			return;
		}
		if (!coordinated && command.Name == "/stop")
		{
			chat.AddNotice(NoticeFormatter.Status("stopped", "No coordinated run is active."));
			return;
		}
		var args = new RoutedEventArgs();
		switch (command.Name)
		{
			case "/help":
			{
				var help = NoticeFormatter.Listing("Commands", SlashCommands.HelpText());
				chat.AddNotice(help.Text, help.Rendered);
				break;
			}
			case "/plan":
				chat.RepeatPlan();
				break;
			case "/attach":
				ButtonAttachments_Click(this, args);
				break;
			case "/compact":
				OnCompactContext(this, args);
				break;
			case "/reset":
				OnResetContext(this, args);
				break;
			case "/session":
				await OpenSettingsDialogAsync();
				break;
			case "/phase-run":
				await OpenCoordinatedRunAsync(ResolvePhaseManifestArgument(argument));
				break;
			case "/stop":
				if (!coordinated)
				{
					chat.AddNotice(NoticeFormatter.Status("stopped", "No coordinated run is active."));
					break;
				}
				if (YesNoDialog.Ask(
					this,
					"Exit the coordinated run and return to a regular session? Partial work will be retained.",
					"Exit Coordinated Run"))
				{
					await ExitCoordinatedRunAsync();
				}
				break;
			case "/details":
				ShowSessionDetails(chat);
				break;
			case "/tasks":
				await chat.ShowBackgroundTasksAsync();
				break;
			case "/save":
				await SaveTranscriptAsync();
				break;
			case "/past":
				OnPastSessions(this, args);
				break;
			case "/terminal":
				OnOpenPowerShell(this, args);
				break;
			case "/files":
				OnOpenExplorer(this, args);
				break;
			case "/editor":
				OnOpenVsCode(this, args);
				break;
		}
	}

	private string? ResolvePhaseManifestArgument(string argument)
	{
		if (string.IsNullOrWhiteSpace(argument))
			return null;
		var value = argument.Trim().Trim('"');
		const string markerPrefix = "[file:";
		if (value.StartsWith(markerPrefix, StringComparison.OrdinalIgnoreCase)
			&& value.EndsWith(']'))
		{
			var name = value[markerPrefix.Length..^1];
			var matches = _attachments.Where(path =>
				string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase))
				.ToArray();
			return matches.Length == 1 ? matches[0] : value;
		}
		if (Path.IsPathFullyQualified(value))
			return value;
		return string.IsNullOrWhiteSpace(ActiveWorkspacePath)
			? value
			: Path.GetFullPath(value, ActiveWorkspacePath);
	}

	/// <summary>
	/// Opens, refills, or closes the completion list for the prompt and
	/// current caret position.
	/// </summary>
	private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
		=> RefreshPromptCompletion();

	private void Input_SelectionChanged(object sender, RoutedEventArgs e)
		=> RefreshPromptCompletion();

	private void RefreshPromptCompletion()
	{
		if (!richTextBoxInput.Selection.IsEmpty)
		{
			ClosePromptCompletion();
			return;
		}

		var state = GetInputState();
		if (state.CaretOffset == state.Text.Length)
		{
			var commands = SlashCommands.Suggest(state.Text);
			if (commands.Count > 0)
			{
				_referenceCompletion = null;
				ShowPromptCompletion(commands);
				return;
			}
		}

		var options = _chat?.RequestedOptions;
		IEnumerable<CustomizationItem> skills = options is { PreloadSkills: true }
			? options.Customizations.Skills.Values
			: Array.Empty<CustomizationItem>();
		var reference = PromptReferences.Suggest(
			state.Text[..state.CaretOffset], _attachments, skills);
		if (reference is null)
		{
			ClosePromptCompletion();
			return;
		}

		_referenceCompletion = reference;
		ShowPromptCompletion(reference.Suggestions);
	}

	/// <summary>
	/// Accepts the highlighted command or reference. Commands replace the
	/// whole prompt; references replace only their unfinished token.
	/// </summary>
	private void AcceptPromptCompletion()
	{
		switch (commandList.SelectedItem)
		{
			case SlashCommand command:
				ClosePromptCompletion();
				SetInputText(command.Name + " ");
				break;
			case PromptReferenceSuggestion suggestion when _referenceCompletion is { } completion:
			{
				var state = GetInputState();
				if (completion.Start < 0
					|| completion.Start + completion.Length > state.Text.Length)
				return;
				var after = completion.Start + completion.Length;
				var insertion = suggestion.Marker;
				if (after == state.Text.Length || IsWordCharacter(state.Text[after]))
					insertion += " ";
				var updated = state.Text.Remove(completion.Start, completion.Length)
					.Insert(completion.Start, insertion);
				ClosePromptCompletion();
				SetInputTextAt(updated, completion.Start + insertion.Length);
				break;
			}
		}
	}

	private static bool IsWordCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

	private void ShowPromptCompletion(System.Collections.IEnumerable items)
	{
		commandList.ItemsSource = items;
		commandList.SelectedIndex = 0;
		commandPopup.IsOpen = true;
	}

	private void ClosePromptCompletion()
	{
		commandPopup.IsOpen = false;
		_referenceCompletion = null;
	}

	private void CommandList_PreviewMouseLeftButtonDown(
		object sender,
		System.Windows.Input.MouseButtonEventArgs e)
	{
		if (System.Windows.Controls.ItemsControl.ContainerFromElement(
			commandList, e.OriginalSource as DependencyObject) is not System.Windows.Controls.ListBoxItem item)
			return;

		commandList.SelectedItem = item.DataContext;
		AcceptPromptCompletion();
		e.Handled = true;
	}

	/// <summary>
	/// Keys the completion list claims while it is open. Enter and Tab
	/// accept, the arrows move, Escape dismisses without changing a
	/// character of what was typed.
	/// </summary>
	private bool HandleCommandKey(System.Windows.Input.Key key)
	{
		if (!commandPopup.IsOpen || commandList.Items.Count == 0) return false;
		switch (key)
		{
			case System.Windows.Input.Key.Escape:
				ClosePromptCompletion();
				return true;
			case System.Windows.Input.Key.Tab:
			case System.Windows.Input.Key.Enter:
				AcceptPromptCompletion();
				return true;
			case System.Windows.Input.Key.Down:
				commandList.SelectedIndex = (commandList.SelectedIndex + 1) % commandList.Items.Count;
				commandList.ScrollIntoView(commandList.SelectedItem);
				return true;
			case System.Windows.Input.Key.Up:
				commandList.SelectedIndex = (commandList.SelectedIndex - 1 + commandList.Items.Count) % commandList.Items.Count;
				commandList.ScrollIntoView(commandList.SelectedItem);
				return true;
			default:
				return false;
		}
	}


	// -- Workspace changes -----------------------------------------------------

	/// <summary>
	/// Acts on a click in the Changes card. The payload is a verb and a
	/// path joined by a bar, so one link scheme covers showing a diff,
	/// handing the file to the user's own diff tool, putting it back,
	/// and reviewing the whole session at once.
	/// </summary>
	private void HandleChangeAction(string payload)
	{
		var chat = _chat;
		if (chat is null) return;
		var split = payload.IndexOf('|');
		var verb = split < 0 ? payload : payload[..split];
		var path = split < 0 ? string.Empty : payload[(split + 1)..];
		var anchor = chat.TurnAnchor ?? chat.SessionAnchor;

		switch (verb)
		{
			case "all":
				ShowSessionChanges();
				break;
			case "diff":
				ShowFileDiff(chat, anchor, path);
				break;
			case "tool":
				CompareFile(chat, anchor, path);
				break;
			case "revert":
				RevertFile(chat, anchor, path);
				break;
		}
	}

	/// <summary>
	/// Shows one file's change in the transcript, or opens the file
	/// when there is nothing to diff it against.
	/// </summary>
	private void ShowFileDiff(ChatService chat, ChangeAnchor? anchor, string path)
	{
		if (anchor is null) return;
		if (!anchor.CanDiff(path))
		{
			HandleWebMessage("openPath", WorkspaceChanges.FullPath(anchor, path));
			return;
		}
		chat.ShowDiff(path, WorkspaceChanges.Diff(anchor, path));
	}

	/// <summary>
	/// Hands one file to the user's own diff tool, through the history
	/// of the repository holding it. With no earlier copy the tool would
	/// open on nothing, so the reason is given instead.
	/// </summary>
	private static void CompareFile(ChatService chat, ChangeAnchor? anchor, string path)
	{
		if (NoEarlierCopy(anchor, path, "compare it with") is { } reason)
			chat.AddNotice(NoticeFormatter.Status("diff", reason));
		else if (!WorkspaceChanges.OpenDiffTool(anchor, path))
			chat.AddNotice(NoticeFormatter.Status("diff", "Git could not be started to compare " + path + "."));
	}

	/// <summary>
	/// Why there is no earlier copy of a file to act on, or null when
	/// there is one. A file in no repository never has one, and nothing
	/// is held at all until a turn has begun in this session.
	/// </summary>
	private static string? NoEarlierCopy(ChangeAnchor? anchor, string path, string purpose) =>
		anchor is null ? "This session holds no earlier copy of " + path + ", so there is nothing to " + purpose + "."
		: anchor.CanDiff(path) ? null
		: path + " is not in a Git repository, so there is no earlier copy to " + purpose + ".";

	/// <summary>
	/// Puts one file back as it was. Discarding work is the one action
	/// in the card that cannot be undone, so it asks first and names
	/// the file it is about to overwrite.
	/// </summary>
	private void RevertFile(ChatService chat, ChangeAnchor? anchor, string path)
	{
		if (NoEarlierCopy(anchor, path, "put back") is { } reason)
		{
			chat.AddNotice(NoticeFormatter.Status("revert", reason));
			return;
		}
		if (!YesNoDialog.Ask(this,
			"Discard the changes to this file and put it back as it was?\r\n\r\n" + path,
			"Undo Change"))
			return;

		chat.AddNotice(WorkspaceChanges.Revert(anchor, path)
			? NoticeFormatter.Status("revert", "Put back " + path + ".")
			: NoticeFormatter.Status("revert", "Could not put back " + path + "."));
	}

	/// <summary>
	/// Everything the session has changed so far, in one list. The
	/// per-turn cards answer "what did that do"; this answers "what
	/// have we done", which is the question asked before committing.
	/// </summary>
	private void ShowSessionChanges()
	{
		var chat = _chat;
		if (chat?.SessionAnchor is not { } anchor) return;
		var dialog = new SessionChangesDialog(anchor) { Owner = this };
		dialog.ShowDialog();
		if (dialog.Diffed is { } diffed)
			ShowFileDiff(chat, anchor, diffed);
	}

	// ── Session context ──────────────────────────────────────────────────────

	/// <summary>
	/// Session menu: asks the runtime to compact the conversation, which
	/// replaces the older turns with a summary and frees the tokens they
	/// were holding. The transcript on screen is left alone: it is the
	/// record of what happened, and compaction changes only what the
	/// model still carries.
	/// </summary>
	private async void OnCompactContext(object sender, RoutedEventArgs e)
	{
		var chat = _chat;
		if (chat is null || !IsSessionActive || IsSendingInput || _closing) return;
		if (!YesNoDialog.Ask(this,
			"Compact this session's context? Older turns are replaced by a summary.\r\n\r\n"
			+ "The transcript on screen is unchanged.", "Compact Context"))
			return;

		BeginSendingInput();
		try { await chat.CompactContextAsync(); }
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			var (text, rendered) = NoticeFormatter.Status("error", "Cannot compact the context: " + ex.Message);
			ForActiveChat(chat, () => chat.AddNotice(text, rendered));
		}
		finally
		{
			EndSendingInput();
		}
	}

	/// <summary>
	/// Session menu: ends the current conversation and reconnects on the
	/// same settings, so the model starts from nothing. A stored session
	/// keeps the previous transcript on screen; an abandoned session
	/// clears it along with the saved history.
	/// </summary>
	private async void OnResetContext(object sender, RoutedEventArgs e)
	{
		var chat = _chat;
		if (chat is null || !IsSessionActive || IsSendingInput || _closing) return;
		var disposition = SessionDispositionDialog.Choose(this,
			"Reset Context ends the current session and starts a new conversation with the same settings.\r\n\r\n"
			+ "Storing or saving the transcript keeps the previous transcript on screen. Abandoning clears it.");
		if (disposition is null)
			return;

		var options = chat.RequestedOptions;
		var kept = disposition is SessionDisposition.SummarizeAndStore or SessionDisposition.TranscriptOnly;
		var pages = kept ? CaptureOutputPages() : [];
		if (!await StartChatCoreAsync(options, null, null, disposition))
			return;
		if (_chat is null)
			return;
		// StartChatCoreAsync clears both views for the new session. The
		// stored conversation remains visible, while abandoning leaves it
		// cleared along with its saved files.
		if (kept)
			LoadOutputPages(pages, selectNewest: true);
		var (text, banner) = NoticeFormatter.Status("reset", "Context cleared. The model starts from nothing.");
		_chat.AddNotice(text, banner);
	}

	// -- Tools -----------------------------------------------------------------

	/// <summary>
	/// The Tools menu opens an external program on the session's workspace
	/// folder. The menu is disabled without a session, so a missing
	/// workspace here means the folder was removed while the session ran.
	/// Each program is separate from the app: it is started and left alone,
	/// and a failure to start it is reported without disturbing the session.
	/// </summary>
	private void OpenTool(string name, Func<string, System.Diagnostics.ProcessStartInfo> build)
	{
		var workspace = ActiveWorkspacePath;
		if (string.IsNullOrEmpty(workspace) || !System.IO.Directory.Exists(workspace))
		{
			MessageDialog.Ok(this, "The session workspace folder is not available.", name);
			return;
		}
		try { ExternalTools.Start(build(workspace)); }
		catch (Exception ex)
		{
			MessageDialog.Ok(this, $"Could not open {name}: {ex.Message}", name);
		}
	}

	private void OnOpenPowerShell(object sender, RoutedEventArgs e)
	{
		string? scripts = null;
		// A helper file that cannot be written still leaves a usable shell.
		try { scripts = ExternalTools.EnsureScripts(_scriptsPath); }
		catch (InvalidOperationException ex) { ShowNotice(ex.Message); }
		OpenTool("PowerShell", workspace => ExternalTools.BuildPowerShell(workspace, scripts));
	}

	private void OnOpenExplorer(object sender, RoutedEventArgs e) =>
		OpenTool("Explorer", ExternalTools.BuildExplorer);

	private void OnOpenVsCode(object sender, RoutedEventArgs e) =>
		OpenTool("VS Code", ExternalTools.BuildVsCode);

	private void ClearNotice()
	{
		noticeTextBlock.Text = "";
		noticeTextBlock.ToolTip = null;
		noticeTextBlock.Visibility = Visibility.Collapsed;
	}

	private void ShowNotice(string text)
	{
		noticeTextBlock.Text = text;
		noticeTextBlock.ToolTip = text;
		noticeTextBlock.Visibility = Visibility.Visible;
	}

	// -- Session details -------------------------------------------------------

	/// <summary>
	/// Session menu: writes what the running session is configured with
	/// into the transcript. The settings dialog says what will be asked
	/// for; this says what was granted, which is what matters when an
	/// answer is surprising.
	/// </summary>
	private void OnSessionDetails(object sender, RoutedEventArgs e)
	{
		if (_chat is not { } chat)
		{
			MessageDialog.Ok(this, "There is no session running to describe.", "Session Details");
			return;
		}
		ShowSessionDetails(chat);
	}

	private async void OnBackgroundTasks(object sender, RoutedEventArgs e)
	{
		if (_chat is not { } chat)
		{
			MessageDialog.Ok(this, "There is no session running to inspect.", "Background Tasks");
			return;
		}
		await chat.ShowBackgroundTasksAsync();
	}

	private void ShowSessionDetails(ChatService chat)
	{
		var body = SessionDetails.Describe(chat.Options, _sessionId,
			chat.ApplicationInstructionsPath, _sessionModel);
		if (_coordinatedRun is { } coordinated)
		{
			body += Environment.NewLine
				+ $"Coordinated run: {coordinated.Run.RoadmapId}" + Environment.NewLine
				+ $"Active role: {CoordinatedRoleLabel(coordinated.Run.ActiveRole)}" + Environment.NewLine
				+ $"Active phase: {coordinated.Run.ActivePhaseId}" + Environment.NewLine
				+ $"Checkpoint: {coordinated.Run.Checkpoint}";
		}

		var listing = NoticeFormatter.Listing("Session Details", body);
		chat.AddNotice(listing.Text, listing.Rendered);
	}

	private static string CoordinatedRoleLabel(string role) =>
		role == "executor" ? "implementor" : role;

	// -- Saving a transcript ---------------------------------------------------
	/// <summary>
	/// Session menu: writes the transcript to a file the user picks. The
	/// chosen extension decides the form, so one entry covers a page to
	/// keep, markdown to paste and plain text to search.
	/// </summary>
	private async void OnSaveTranscript(object sender, RoutedEventArgs e) => await SaveTranscriptAsync();

	private async Task SaveTranscriptAsync()
	{
		var transcript = _chat;
		if (transcript is null || transcript.Transcript.Trim().Length == 0)
		{
			MessageDialog.Ok(this, "There is nothing in the transcript to save yet.", "Save Transcript");
			return;
		}

		var label = _sessionId is null ? "transcript" : ShortText.SessionId(_sessionId);
		var dialog = new Microsoft.Win32.SaveFileDialog
		{
			Title = "Save Transcript",
			Filter = "Web page (*.html)|*.html|Markdown (*.md)|*.md|Text (*.txt)|*.txt",
			FileName = TranscriptExport.SuggestedName(label, DateTime.Now, TranscriptExport.Format.Html),
			AddExtension = true,
			OverwritePrompt = true,
		};
		if (dialog.ShowDialog(this) != true) return;

		try
		{
			var text = await BuildTranscriptFileAsync(TranscriptExport.FormatOf(dialog.FileName), transcript);
			if (text is null) return;
			await System.IO.File.WriteAllTextAsync(dialog.FileName, text, new System.Text.UTF8Encoding(false));
			ShowNotice($"Transcript saved to {dialog.FileName}");
		}
		catch (Exception ex)
		{
			MessageDialog.Ok(this, $"Could not save the transcript: {ex.Message}", "Save Transcript");
		}
	}

	/// <summary>
	/// The file contents for a format. The page form is read back out of
	/// the live Rendered document, so it needs the renderer to be up; the
	/// text forms come straight from the service and always work.
	/// </summary>
	private async Task<string?> BuildTranscriptFileAsync(TranscriptExport.Format format, ChatService transcript)
	{
		var title = $"TurboPilot transcript {DateTime.Now:yyyy-MM-dd HH:mm}";
		if (format != TranscriptExport.Format.Html)
		{
			var source = format == TranscriptExport.Format.Markdown
				? transcript.RenderedTranscript
				: transcript.Transcript;
			return TranscriptExport.Plain(title, source, format);
		}

		if (!_webViewReady || webViewOutput.CoreWebView2 is null)
		{
			MessageDialog.Ok(this,
				"The Rendered tab is not available, so a web page cannot be saved. Save as .md or .txt instead.",
				"Save Transcript");
			return null;
		}

		await FlushRenderedOutputNowAsync();
		if (!_webViewReady)
			return null;
		var renderedPages = _outputPages.Select(page => page.Rendered.ToString()).ToArray();
		var body = new StringBuilder();
		try
		{
			foreach (var renderedPage in renderedPages)
			{
				var json = await webViewOutput.CoreWebView2.ExecuteScriptAsync(
					$"setTranscript({JsString(renderedPage)});"
					+ "(typeof exportTranscriptHtml === 'function' ? exportTranscriptHtml()"
					+ " : (document.getElementById('output') ? document.getElementById('output').innerHTML : ''))");
				body.Append(System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? string.Empty);
			}
		}
		finally
		{
			if (_webViewReady)
			{
				await webViewOutput.CoreWebView2.ExecuteScriptAsync(
					$"setTranscript({JsString(OutputPageWindowText(page => page.Rendered))});"
					+ (IsNewestOutputPageWindow ? "scrollToEnd();" : "scrollToTop();"));
			}
		}

		var web = System.IO.Path.Combine(AppContext.BaseDirectory, "web");
		var pageCss = string.Empty;
		try { pageCss = await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(web, "output.css")); }
		catch (Exception) { /* Structure only; the theme below carries the look. */ }

		return TranscriptExport.Html(title, pageCss, BorlandVisionTheme.BuildCss(), body.ToString(),
			TranscriptExport.FontDataUrl(web));
	}

	// -- Exit ------------------------------------------------------------------

	/// <summary>
	/// The frame's close box and the Session menu's Exit both arrive here,
	/// so one guard covers both. The program quits only on an explicit Yes;
	/// No, Escape and the question's own close box all leave it running.
	/// </summary>
	private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
	{
		if (_closeApproved)
			return;
		e.Cancel = true;
		if (_closeRequested)
			return;
		_closeRequested = true;
		try
		{
			// Cleanup may finish synchronously. Leave WPF's Closing callback
			// before showing dialogs or calling Close again.
			await System.Windows.Threading.Dispatcher.Yield(
				System.Windows.Threading.DispatcherPriority.Normal);
			if (!Dialogs.YesNoDialog.Ask(this, "Exit the Program?"))
				return;
			_launchStatus?.Closing();
			_closing = true;
			var coordinated = _coordinatedRun;
			if (coordinated is not null)
			{
				_sessionControl?.Dispose();
				_sessionControl = null;
				await coordinated.SuspendAsync(
					$"Suspended during Phase {coordinated.Run.ActivePhaseId} "
					+ $"{coordinated.Run.ActiveRole} work.");
			}
			if (!await EndSessionAsync(
				coordinated is null
					? null
					: SessionDisposition.Preserve))
			{
				_closing = false;
				_launchStatus?.CancelClosing();
				RefreshChatState();
				return;
			}
			_closeApproved = true;
			Close();
		}
		finally
		{
			_closeRequested = false;
		}
	}

	/// <summary>
	/// Session menu: quits through the same guard the close box uses, so the
	/// two paths cannot drift apart.
	/// </summary>
	private void OnExitClick(object sender, RoutedEventArgs e) => Close();

	protected override void OnClosed(EventArgs e)
	{
		_coordinatedRun?.Dispose();
		_coordinatedRun = null;
		_externalAssistantMessages?.Dispose();
		_externalAssistantMessages = null;
		_sessionControl?.Dispose();
		_sessionControl = null;
		_launchStatus?.Closed();
		_launchStatus?.Dispose();
		_attachments.Clear();
		PruneImagePreviews();
		_renderedUpdateTimer.Stop();
		_renderedWebView.Dispose();
		base.OnClosed(e);
	}
}
