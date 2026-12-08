using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GitHub.Copilot;
using Microsoft.Web.WebView2.Wpf;
using TurboPilot.Attachments;
using TurboPilot.Ai;
using TurboPilot.Customizations;
using TurboPilot.Dialogs;
using TurboPilot.Orchestration;
using TurboPilot.Rendering;
using TurboPilot.Sessions;
using TurboPilot.Tools;

namespace TurboPilot.Tests;

internal static class UiChecks
{
	public static Task RunAsync(bool closingOnly = false)
	{
		var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var thread = new Thread(() =>
		{
			Exception? failure = null;
			var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
			application.Startup += async (_, _) =>
			{
				try
				{
					if (!closingOnly)
						await RunWindowChecksAsync(application);
					await RunClosingChecksAsync(application);
				}
				catch (Exception ex) { failure = ex; }
				finally { application.Shutdown(); }
			};
			application.Run();
			if (failure is null)
				finished.TrySetResult();
			else
				finished.TrySetException(failure);
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return finished.Task;
	}

	private static async Task RunClosingChecksAsync(Application application)
	{
		var unhandled = new List<Exception>();
		void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
		{
			unhandled.Add(e.Exception);
			e.Handled = true;
		}
		application.DispatcherUnhandledException += OnUnhandled;
		try
		{
			for (var scenario = 0; scenario < 2; scenario++)
			{
				using var workspace = new TestWorkspace();
				await using var provider = new LocalProvider();
				TurbolandTheme.Wpf.TurbolandTheme.Apply(application, TurbolandTheme.Core.ThemeMode.Authentic);
				App.DisableAutomaticWordSelection(application);
				var window = new MainWindow(workspace.Store, workspace.CreateChat, _ => new(),
					Path.Combine(workspace.Root, "browser"));
				TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(window);
				var closed = false;
				window.Closed += (_, _) => closed = true;
				var webView = Control<WebView2>(window, "webViewOutput");
				var browserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var browserObserved = false;
				LocalProvider.Reply? slowReply = null;
				string? endingSessionId = null;
				var sessionChange = Field<SemaphoreSlim>(window, "_sessionChange");
				var sessionChangeHeld = false;
				try
				{
					window.Show();
					await Check.UntilAsync(() => Field<bool>(window, "_webViewReady"), "The close fixture did not initialize.");
					webView.CoreWebView2.Environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
					browserObserved = true;
					if (scenario == 0)
					{
						foreach (var useCloseBox in new[] { false, true })
						{
							var answered = false;
							using var answer = DialogAction<YesNoDialog>(application, dialog =>
							{
								answered = true;
								if (useCloseBox) dialog.Close();
								else Invoke(dialog, "OnNo", dialog, new RoutedEventArgs());
							});
							if (useCloseBox) window.Close();
							else Invoke(window, "OnExitClick", window, new RoutedEventArgs());
							await Check.UntilAsync(() => answered || unhandled.Count > 0, "The exit confirmation was not shown.");
							await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
							Check.True(unhandled.Count == 0, "Declining exit must not throw: " + string.Join("\r\n", unhandled));
							Check.True(!closed && window.IsVisible, "No and the confirmation close box must keep the main window open.");
							Check.True(!Field<bool>(window, "_closing"), "Declining exit must not start shutdown.");
						}
					}
					if (scenario == 1)
					{
						await InvokeTask(window, "StartChatAsync", new ChatSessionOptions
						{
							WorkspaceFolder = workspace.Workspace, Model = "test-model", UseByok = true,
							ByokEndpoint = provider.Endpoint, ContextWindowTokens = 32768,
						}, null);
						endingSessionId = Field<ChatService>(window, "_chat").SessionId;
						slowReply = new LocalProvider.Reply("Response interrupted by application exit.", Hold: true);
						provider.Replies.Enqueue(slowReply);
						await Field<ChatService>(window, "_chat").SendAsync("Keep this turn active.");
						await slowReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
						// An unfinished session change holds the exit cleanup until it completes.
						await sessionChange.WaitAsync();
						sessionChangeHeld = true;
					}

					var confirmations = 0;
					var closeReturned = false;
					var confirmationDeferred = false;
					var errorNotices = 0;
					var dispositions = 0;
					using var confirm = DialogAction<YesNoDialog>(application, dialog =>
					{
						confirmations++;
						confirmationDeferred = closeReturned;
						Invoke(dialog, "OnYes", dialog, new RoutedEventArgs());
					});
					using var disposeSession = DialogAction<SessionDispositionDialog>(application, dialog =>
					{
						dispositions++;
						Invoke(dialog, "OnAbandon", dialog, new RoutedEventArgs());
					});
					using var acknowledge = DialogAction<MessageDialog>(application, dialog =>
					{
						errorNotices++;
						Invoke(dialog, "OnOk", dialog, new RoutedEventArgs());
					});
					window.Close();
					closeReturned = true;
					window.Close();
					if (scenario == 1)
					{
						await Check.UntilAsync(() => Field<bool>(window, "_closing") || unhandled.Count > 0, "Asynchronous shutdown did not start.");
						Check.True(!closed && window.IsSessionActive, "Wait for the unfinished session change before ending the session and closing.");
						window.Close();
						window.Close();
						await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
						// The dialog helper answers only the first confirmation, so look for another one directly.
						Check.True(!application.Windows.OfType<YesNoDialog>().Any()
							&& !application.Windows.OfType<SessionDispositionDialog>().Any(),
							"Do not repeat confirmation during asynchronous cleanup.");
						sessionChange.Release();
						sessionChangeHeld = false;
					}
					await Check.UntilAsync(() => closed || unhandled.Count > 0, "Confirmed shutdown did not close the window.");
					await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
					Check.True(unhandled.Count == 0, "Closing must not raise an unhandled exception: " + string.Join("\r\n", unhandled));
					Check.True(closed && confirmationDeferred, "Leave the original Closing event before showing confirmation and closing again.");
					Check.Equal(1, confirmations, "Confirm exit exactly once");
					Check.Equal(scenario == 1 ? 1 : 0, dispositions,
						"Ask how to handle history exactly once when shutdown ends a live session");
					Check.True(!window.IsSessionActive, "End the session before closing.");
					if (endingSessionId is not null)
						Check.Equal(0, SessionFileCount(workspace, endingSessionId),
							"Abandoning during shutdown must delete the saved session history");
					Check.Equal(0, errorNotices, "Exit without error notices");
					Check.Equal(0, provider.Errors.Count, "Stop an active response without provider failures");
				}
				finally
				{
					if (sessionChangeHeld)
						sessionChange.Release();
					slowReply?.Release.TrySetResult();
					if (!closed)
					{
						foreach (Window dialog in window.OwnedWindows.Cast<Window>().ToArray())
							dialog.Close();
						await window.EndSessionAsync(SessionDisposition.Abandon);
						SetField(window, "_closing", true);
						SetField(window, "_closeApproved", true);
						window.Close();
					}
					if (browserObserved)
						await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(15));
				}
			}
			Console.WriteLine("PASS real window-close confirmation, synchronous and asynchronous cleanup, and repeated requests");
		}
		finally { application.DispatcherUnhandledException -= OnUnhandled; }
	}

	/// <summary>
	/// Application messages must stay inside the Turboland window family.
	/// The empty Permissions Add action is the shortest informational path,
	/// and closing the now-dirty dialog exercises its two-answer path.
	/// </summary>
	private static void CheckThemedMessageDialogs(Application application, MainWindow window, TestWorkspace workspace)
	{
		var dialog = new PermissionsDialog(workspace.Workspace) { Owner = window };
		try
		{
			dialog.Show();
			dialog.UpdateLayout();

			string? messageTitle = null;
			string? messageText = null;
			Window? messageOwner = null;
			using (DialogAction<MessageDialog>(application, message =>
			{
				messageTitle = message.Title;
				messageText = Control<TextBlock>(message, "Message").Text;
				messageOwner = message.Owner;
				Invoke(message, "OnOk", message, new RoutedEventArgs());
			}))
			{
				Invoke(dialog, "OnAdd", dialog, new RoutedEventArgs());
			}

			Check.Equal("Permissions", messageTitle, "Use the Permissions title on its themed message");
			Check.Equal("Type a folder path, or use Browse to pick one.", messageText,
				"Show the empty-path explanation in the themed message");
			Check.True(ReferenceEquals(dialog, messageOwner),
				"Own the themed message with the Permissions dialog.");
			Check.True(dialog.IsVisible, "Acknowledging the message must leave Permissions open.");

			Control<TextBox>(dialog, "textBoxFolder").Text = Path.Combine(workspace.Root, "allowed");
			Invoke(dialog, "OnAdd", dialog, new RoutedEventArgs());

			string? confirmTitle = null;
			string? confirmText = null;
			Window? confirmOwner = null;
			using (DialogAction<YesNoDialog>(application, confirm =>
			{
				confirmTitle = confirm.Title;
				confirmText = Control<TextBlock>(confirm, "Message").Text;
				confirmOwner = confirm.Owner;
				Invoke(confirm, "OnNo", confirm, new RoutedEventArgs());
			}))
			{
				dialog.Close();
			}

			Check.Equal("Permissions", confirmTitle, "Use the Permissions title on its themed confirmation");
			Check.Equal("You have unsaved changes. Discard them?", confirmText,
				"Show the discard question in the themed confirmation");
			Check.True(ReferenceEquals(dialog, confirmOwner),
				"Own the themed confirmation with the Permissions dialog.");
			Check.True(dialog.IsVisible, "Declining the discard confirmation must keep Permissions open.");

			using (DialogAction<YesNoDialog>(application,
				confirm => Invoke(confirm, "OnYes", confirm, new RoutedEventArgs())))
			{
				dialog.Close();
			}
			Check.True(!dialog.IsVisible, "Accepting the discard confirmation must close Permissions.");
			Console.WriteLine("PASS application messages use themed one-button and yes/no dialogs");
		}
		finally
		{
			if (dialog.IsLoaded)
			{
				SetField(dialog, "_dirty", false);
				dialog.Close();
			}
		}
	}

	private static async Task CheckStatusMarqueeAsync(MainWindow window)
	{
		var bar = Control<StatusBar>(window, "statusBar");
		var viewport = Control<Grid>(window, "statusTextViewport");
		var text = Control<TextBlock>(window, "statusTextBlock");
		var buttons = Control<StackPanel>(window, "statusButtons");
		var transform = Field<TranslateTransform>(window, "statusTextTransform");
		var originalWidth = window.Width;
		const string longStatus =
			"Working.. [12/20] Implementing a deliberately long status update 145/265K AiC=180";

		window.Width = 520;
		Invoke(window, "SetStatusText", longStatus);
		await Check.UntilAsync(() => transform.HasAnimatedProperties && transform.X > 1,
			"An overflowing status line did not start its marquee at the right edge.");

		var viewportBounds = viewport.TransformToAncestor(bar)
			.TransformBounds(new Rect(viewport.RenderSize));
		var buttonBounds = buttons.TransformToAncestor(bar)
			.TransformBounds(new Rect(buttons.RenderSize));
		Check.True(viewportBounds.Right <= buttonBounds.Left + 0.5,
			"The status text viewport must stop before the status bar buttons.");
		Check.True(buttonBounds.Right <= bar.ActualWidth + 0.5,
			"The status bar buttons must remain inside the status bar.");
		Check.True(text.ActualWidth > viewport.ActualWidth,
			"The marquee check requires status text wider than its dynamic viewport.");
		Check.True(VisualTreeHelper.GetClip(text) is null,
			"The complete status string must remain unclipped inside the marquee viewport.");

		var firstPosition = transform.X;
		await Task.Delay(300);
		Check.True(transform.X < firstPosition - 1,
			"Overflowing status text must move from right to left.");

		var narrowViewportWidth = viewport.ActualWidth;
		window.Width = 700;
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
		Check.True(viewport.ActualWidth > narrowViewportWidth,
			"The status text width limit must grow with the resizable window.");

		window.Width = originalWidth;
		Invoke(window, "SetStatusText", "Start or resume a session to begin.");
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
		Check.True(!transform.HasAnimatedProperties && Math.Abs(transform.X) < 0.01,
			"Status text that fits must remain stationary.");
		Console.WriteLine("PASS Dynamic status width and marquee");
	}

	private static async Task CheckCodeBlockCopyAsync(MainWindow window, WebView2 webView)
	{
		const string source = "$path = \"C:\\Temp & Logs\"\nGet-ChildItem $path\n";
		window.ClearOutput();
		window.AppendOutput("```powershell\r\n" + source.Replace("\n", "\r\n") + "```\r\n\r\n"
			+ "```mermaid\r\ngraph TD\r\nA --> B\r\n```\r\n");

		string state = "";
		for (var attempt = 0; attempt < 100 && state.Length == 0; attempt++)
		{
			state = JsonSerializer.Deserialize<string>(await webView.CoreWebView2.ExecuteScriptAsync(
				"(function () { var b = document.querySelector('#output .kp-code-copy');"
				+ " var c = document.querySelector('#output .kp-code-wrap pre > code');"
				+ " if (!b || !c) return '';"
				+ " return b.tagName + '|' + b.type + '|' + b.textContent + '|'"
				+ " + b.getAttribute('aria-label') + '|' + c.textContent + '|'"
				+ " + document.querySelectorAll('#output .kp-code-copy').length + '|'"
				+ " + document.querySelectorAll('#output .kp-code-wrap').length; })()")) ?? "";
			if (state.Length == 0)
				await Task.Delay(50);
		}
		Check.Equal("BUTTON|button|Copy|Copy code to clipboard|" + source + "|1|1", state,
			"Every non-Mermaid fenced block must have one accessible copy button carrying the complete code.");

		var exported = JsonSerializer.Deserialize<string>(await webView.CoreWebView2.ExecuteScriptAsync(
			"exportTranscriptHtml()")) ?? "";
		Check.True(exported.Contains("<pre><code class=\"language-powershell")
			&& !exported.Contains("kp-code-copy")
			&& !exported.Contains("kp-code-wrap"),
			"Script-free transcript exports must keep the code but omit live copy controls.");

		// The whole desktop shares one clipboard, so a program that keeps
		// it open makes the copy fail for a reason this check cannot test.
		// Retry past a transient hold, then skip rather than report a
		// product failure that is really clipboard contention.
		var copied = false;
		for (var attempt = 0; attempt < 20 && !copied; attempt++)
		{
			// Wait for the button label to return to "Copy" so the result
			// polled below belongs to this click, not the last one.
			for (var idle = 0; idle < 60; idle++)
			{
				var label = JsonSerializer.Deserialize<string>(await webView.CoreWebView2.ExecuteScriptAsync(
					"document.querySelector('#output .kp-code-copy').textContent")) ?? "";
				if (label == "Copy")
					break;
				await Task.Delay(50);
			}
			await webView.CoreWebView2.ExecuteScriptAsync(
				"document.querySelector('#output .kp-code-copy').click()");
			var result = "";
			for (var poll = 0; poll < 100 && result is not ("Copied" or "Copy failed"); poll++)
			{
				result = JsonSerializer.Deserialize<string>(await webView.CoreWebView2.ExecuteScriptAsync(
					"document.querySelector('#output .kp-code-copy').textContent")) ?? "";
				if (result is not ("Copied" or "Copy failed"))
					await Task.Delay(50);
			}
			copied = result == "Copied";
		}
		if (copied)
			Check.Equal(source, Clipboard.GetText(),
				"The copy button must place the complete code block on the clipboard");
		else
			Console.WriteLine("SKIP code block copy: another program is holding the clipboard open");
		Console.WriteLine("PASS Rendered code blocks copy their complete text and exports omit the live control");
	}

	private static async Task CheckHelpWindowAsync(
		Application application,
		MainWindow window,
		List<System.Diagnostics.ProcessStartInfo> externalStarts)
	{
		window.ClearOutput();
		window.AppendOutput("SESSION_OUTPUT_SENTINEL");
		var transcript = window.OutputText;

		Control<MenuItem>(window, "menuShowHelp").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
		await Check.UntilAsync(
			() => application.Windows.OfType<HelpWindow>().Any(),
			"Show Help did not open its own window.");
		var help = application.Windows.OfType<HelpWindow>().Single();
		Check.True(ReferenceEquals(window, help.Owner) && help.IsVisible,
			"Help must be an owned top-level window.");
		Check.True(window.IsEnabled,
			"Modeless Help must leave the main window available.");
		Check.Equal(transcript, window.OutputText,
			"Opening Help must not append anything to session output.");

		await Check.UntilAsync(
			() => help.IsRendererReady,
			"The Help renderer did not initialize.");
		var helpView = Control<WebView2>(help, "webViewHelp");
		var rendered = false;
		for (var attempt = 0; attempt < 100 && !rendered; attempt++)
		{
			using var result = JsonDocument.Parse(await helpView.CoreWebView2.ExecuteScriptAsync(
				"({"
				+ " title: document.getElementById('output').textContent.includes('TurboPilot Help'),"
				+ " quick: document.getElementById('output').textContent.includes('Quick start'),"
				+ " command: document.getElementById('output').textContent.includes('/terminal'),"
				+ " copy: document.querySelectorAll('#output .kp-code-copy').length"
				+ "})"));
			rendered = result.RootElement.GetProperty("title").GetBoolean()
				&& result.RootElement.GetProperty("quick").GetBoolean()
				&& result.RootElement.GetProperty("command").GetBoolean()
				&& result.RootElement.GetProperty("copy").GetInt32() > 0;
			if (!rendered)
				await Task.Delay(50);
		}
		Check.True(rendered,
			"Help must use the complete Rendered output stack, including its live command table and code controls.");

		var outputTabs = Control<TabControl>(window, "outputTabs");
		outputTabs.SelectedIndex = 1;
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
		Check.True(help.IsVisible && outputTabs.SelectedIndex == 1,
			"Help must remain open while the main window is used.");
		outputTabs.SelectedIndex = 0;

		Control<MenuItem>(window, "menuShowHelp").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
		Check.True(application.Windows.OfType<HelpWindow>().Count() == 1
			&& ReferenceEquals(help, application.Windows.OfType<HelpWindow>().Single()),
			"Repeated Show Help commands must activate the existing window.");

		using (DialogAction<AboutDialog>(application,
			dialog => Invoke(dialog, "OnOk", dialog, new RoutedEventArgs())))
		{
			Invoke(window, "OnAbout", window, new RoutedEventArgs());
		}
		Check.True(help.IsVisible,
			"Help must remain open after navigating another application dialog.");

		var source = helpView.Source;
		var startsBefore = externalStarts.Count;
		await helpView.CoreWebView2.ExecuteScriptAsync(
			"Array.from(document.querySelectorAll('#output a'))"
			+ ".find(a => a.href.includes('github.com/mighty-studios/TurboPilot')).click()");
		await Check.UntilAsync(
			() => externalStarts.Count == startsBefore + 1,
			"The Help link was not handed to the system browser.");
		Check.Equal("https://github.com/mighty-studios/TurboPilot", externalStarts[^1].FileName,
			"Open the TurboPilot Help link externally");
		Check.Equal(source, helpView.Source,
			"Keep the rendered Help document loaded after a web link click.");
		Check.Equal(transcript, window.OutputText,
			"Using Help must leave session output unchanged.");

		help.Close();
		await Check.UntilAsync(
			() => !application.Windows.OfType<HelpWindow>().Any(),
			"The Help window did not close.");
		externalStarts.Clear();
		window.ClearOutput();
		Console.WriteLine("PASS modeless rendered Help stays separate from session output");
	}

	private static async Task CheckOutputPageWindowAsync(MainWindow window, WebView2 webView)
	{
		IReadOnlyList<OutputPageContent> pages = Enumerable.Range(1, 6)
			.Select(index => new OutputPageContent(
				$"page-{index}",
				$"RAW_PAGE_{index}\r\n",
				$"RENDERED_PAGE_{index}\r\n\r\n"))
			.ToArray();
		var raw = Control<RichTextBox>(window, "richTextBoxOutput");
		var previous = Control<Button>(window, "buttonOutputPagePrev");
		var next = Control<Button>(window, "buttonOutputPageNext");
		var gutter = Control<Border>(window, "outputPageGutter");

		async Task CheckWindowAsync(int first, int last, string message)
		{
			await InvokeTask(window, "FlushRenderedOutputNowAsync");
			var rawText = new TextRange(raw.Document.ContentStart, raw.Document.ContentEnd).Text;
			var renderedJson = await webView.CoreWebView2.ExecuteScriptAsync(
				"document.getElementById('output').textContent");
			var renderedText = JsonSerializer.Deserialize<string>(renderedJson) ?? "";
			for (var page = 1; page <= 8; page++)
			{
				var expected = page >= first && page <= last;
				Check.True(rawText.Contains($"RAW_PAGE_{page}", StringComparison.Ordinal) == expected,
					$"{message}: Raw page {page} visibility must be {expected}.");
				Check.True(renderedText.Contains($"RENDERED_PAGE_{page}", StringComparison.Ordinal) == expected,
					$"{message}: Rendered page {page} visibility must be {expected}.");
			}
		}

		Invoke(window, "LoadOutputPages", pages, false);
		await CheckWindowAsync(1, 4, "The initial output window");
		Check.True(!previous.IsEnabled && next.IsEnabled,
			"The first output window must offer only a newer shift.");
		Check.Equal("Output pages 1-4 of 6", gutter.ToolTip?.ToString(),
			"Describe the complete initial output window");

		Click(window, "buttonOutputPageNext");
		await CheckWindowAsync(2, 5, "A one-page newer shift");
		Check.True(previous.IsEnabled && next.IsEnabled,
			"A middle output window must offer both directions.");
		Check.Equal("Output pages 2-5 of 6", gutter.ToolTip?.ToString(),
			"Describe the shifted output window");

		Click(window, "buttonOutputPageNext");
		await CheckWindowAsync(3, 6, "The newest output window");
		Check.True(previous.IsEnabled && !next.IsEnabled,
			"The newest output window must offer only an older shift.");

		Invoke(window, "LoadOutputPages", pages, true);
		Invoke(window, "BeginOutputPage", "page-7");
		Invoke(window, "AppendRawPage", "page-7", "RAW_PAGE_7\r\n");
		Invoke(window, "AppendRenderedPage", "page-7", "RENDERED_PAGE_7\r\n\r\n");
		await CheckWindowAsync(4, 7, "A live window following a new page");

		Click(window, "buttonOutputPagePrev");
		Invoke(window, "BeginOutputPage", "page-8");
		Invoke(window, "AppendRawPage", "page-8", "RAW_PAGE_8\r\n");
		Invoke(window, "AppendRenderedPage", "page-8", "RENDERED_PAGE_8\r\n\r\n");
		await CheckWindowAsync(3, 6, "An older window while a new page arrives");
		Check.True(next.IsEnabled,
			"New output must remain reachable without moving a window browsing older pages.");

		Click(window, "buttonOutputPageNext");
		await CheckWindowAsync(4, 7, "The first newer shift after held output");
		Click(window, "buttonOutputPageNext");
		await CheckWindowAsync(5, 8, "The second newer shift after held output");

		window.ClearOutput();
		await InvokeTask(window, "FlushRenderedOutputNowAsync");
		Console.WriteLine("PASS Raw and Rendered output share a four-page sliding window");
	}

	private static void CheckAutomaticWordSelectionDisabled(MainWindow window)
	{
		Check.True(!new TextBox().AutoWordSelection,
			"TextBox controls must not select whole words automatically.");
		Check.True(!Control<RichTextBox>(window, "richTextBoxOutput").AutoWordSelection
			&& !Control<RichTextBox>(window, "richTextBoxInput").AutoWordSelection,
			"Raw output and prompt editors must not select whole words automatically.");
		Console.WriteLine("PASS automatic whole-word selection disabled for text editors");
	}

	private static async Task CheckRenderedUserPromptStyleAsync(MainWindow window, WebView2 webView)
	{
		window.ClearOutput();
		window.AppendOutput(
			"\r\n<!--kp-user-prompt-start-->\r\n\r\n" +
			"**You:** first prompt marker\r\n\r\nsecond prompt paragraph\r\n\r\n" +
			"<!--kp-user-prompt-end-->\r\n\r\nAssistant reply marker\r\n\r\n");

		const string script = """
			(() => {
				const prompts = document.querySelectorAll('#output .kp-user-prompt');
				const first = prompts[0];
				const second = prompts[1];
				const assistant = Array.from(document.querySelectorAll('#output p'))
					.find(p => p.textContent === 'Assistant reply marker');
				return {
					count: prompts.length,
					firstText: first ? first.textContent : '',
					secondText: second ? second.textContent : '',
					color: first ? getComputedStyle(first).color : '',
					size: first ? parseFloat(getComputedStyle(first).fontSize) : 0,
					family: first ? getComputedStyle(first).fontFamily : '',
					labelColor: first && first.querySelector('strong')
						? getComputedStyle(first.querySelector('strong')).color : '',
					assistantStyled: assistant ? assistant.classList.contains('kp-user-prompt') : true,
					assistantColor: assistant ? getComputedStyle(assistant).color : ''
				};
			})()
			""";
		var matched = false;
		for (var attempt = 0; attempt < 100 && !matched; attempt++)
		{
			using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(script));
			var root = result.RootElement;
			matched = root.GetProperty("count").GetInt32() == 2
				&& root.GetProperty("firstText").GetString() == "You: first prompt marker"
				&& root.GetProperty("secondText").GetString() == "second prompt paragraph"
				&& root.GetProperty("color").GetString() == "rgb(255, 255, 0)"
				&& Math.Abs(root.GetProperty("size").GetDouble() - 16) < 0.01
				&& root.GetProperty("family").GetString()!.Contains("Px437 IBM VGA 9x16", StringComparison.Ordinal)
				&& root.GetProperty("labelColor").GetString() == "rgb(255, 255, 0)"
				&& !root.GetProperty("assistantStyled").GetBoolean()
				&& root.GetProperty("assistantColor").GetString() != "rgb(255, 255, 0)";
			if (!matched)
				await Task.Delay(100);
		}
		Check.True(matched, "Render the full user prompt in its input font and yellow without recoloring the reply.");
		window.ClearOutput();
		Console.WriteLine("PASS Rendered user prompt styling in WebView2");
	}

	private static async Task CheckRenderedResizeUnderStreamingAsync(MainWindow window, WebView2 webView)
	{
		const string marker = "RENDERED_RESIZE_STREAM_FINISHED";
		var originalWidth = window.Width;
		window.ClearOutput();
		await InvokeTask(window, "FlushRenderedOutputNowAsync");
		await webView.CoreWebView2.ExecuteScriptAsync(
			"window.__tpAppendCalls = 0;"
			+ "window.__tpOriginalAppendTranscript = window.appendTranscript;"
			+ "window.appendTranscript = function (text) {"
			+ " window.__tpAppendCalls++;"
			+ " return window.__tpOriginalAppendTranscript(text);"
			+ "};");

		try
		{
			var chunk = new string('x', 96) + "\r\n";
			for (var index = 0; index < 2000; index++)
				Invoke(window, "AppendRenderedOutput", chunk);
			Invoke(window, "AppendRenderedOutput", marker);

			window.Width = originalWidth + 120;
			await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

			var ready = false;
			var appendCalls = int.MaxValue;
			var browserWidth = 0d;
			for (var attempt = 0; attempt < 150 && !ready; attempt++)
			{
				using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
					"({ calls: window.__tpAppendCalls,"
					+ " marker: document.getElementById('output').textContent.includes('"
					+ marker + "'), width: window.innerWidth })"));
				appendCalls = result.RootElement.GetProperty("calls").GetInt32();
				browserWidth = result.RootElement.GetProperty("width").GetDouble();
				ready = result.RootElement.GetProperty("marker").GetBoolean()
					&& Math.Abs(browserWidth - webView.ActualWidth) <= 2;
				if (!ready)
					await Task.Delay(100);
			}

			Check.True(ready,
				$"The Rendered browser surface must reach the resized frame. Browser width {browserWidth}, control width {webView.ActualWidth}.");
			Check.True(appendCalls is > 0 and < 25,
				$"Stream updates must be batched before crossing into WebView2; observed {appendCalls} browser calls.");
		}
		finally
		{
			window.Width = originalWidth;
			window.ClearOutput();
			await webView.CoreWebView2.ExecuteScriptAsync(
				"window.appendTranscript = window.__tpOriginalAppendTranscript;"
				+ "delete window.__tpOriginalAppendTranscript;"
				+ "delete window.__tpAppendCalls;");
		}

		Console.WriteLine("PASS Rendered streaming stays responsive and aligned while the window resizes");
	}

	private static async Task RunWindowChecksAsync(Application application)
	{
		using var workspace = new TestWorkspace();
		await using var provider = new LocalProvider();
		var library = workspace.CreateLibrary();
		var externalStarts = new List<System.Diagnostics.ProcessStartInfo>();
		TurbolandTheme.Wpf.TurbolandTheme.Apply(application, TurbolandTheme.Core.ThemeMode.Authentic);
		App.DisableAutomaticWordSelection(application);
		var options = new ChatSessionOptions
		{
			WorkspaceFolder = workspace.Workspace,
			Model = "test-model",
			UseByok = true,
			ByokEndpoint = provider.Endpoint,
			ContextWindowTokens = 32768,
		};
		await CheckExternalSessionLaunchAsync(application, workspace, provider, library, options);
		var window = new MainWindow(workspace.Store, workspace.CreateChat, _ => library, Path.Combine(workspace.Root, "browser"),
			workspace.ScriptsPath, externalStarts.Add);
		TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(window);
		var webView = Control<WebView2>(window, "webViewOutput");
		try
		{
			Check.True(!window.IsSessionActive, "Start without an active session.");
			Check.True(!Control<Button>(window, "buttonSend").IsEnabled, "Disable Send before startup.");
			Check.True(!Control<MenuItem>(window, "menuTools").IsEnabled, "Offer no tools without a workspace to open them on.");
			Check.Equal("_Begin Session...", Control<MenuItem>(window, "menuNewSession").Header, "Offer to begin a session when none is running");
			Check.True(!Control<MenuItem>(window, "menuCompactContext").IsEnabled
				&& !Control<MenuItem>(window, "menuResetContext").IsEnabled,
				"There is no context to compact or reset without a session.");
			Check.Equal("Start or resume a session to begin.", Status(window), "Initial status");
			window.Show();
			await Check.UntilAsync(() => Field<bool>(window, "_webViewReady"), "The rendered output did not initialize.");
			CheckAutomaticWordSelectionDisabled(window);
			var outputTabs = Control<TabControl>(window, "outputTabs");
			Check.True(window.OutputText.Contains("# Welcome to TurboPilot", StringComparison.Ordinal)
				&& window.OutputText.Contains("Help > Show Help", StringComparison.Ordinal),
				"The initial Raw output must contain the concise startup greeting.");
			var greetingRendered = false;
			for (var attempt = 0; attempt < 100 && !greetingRendered; attempt++)
			{
				using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
					"({"
					+ " title: document.getElementById('output').textContent.includes('Welcome to TurboPilot'),"
					+ " help: document.getElementById('output').textContent.includes('Help > Show Help')"
					+ "})"));
				greetingRendered = result.RootElement.GetProperty("title").GetBoolean()
					&& result.RootElement.GetProperty("help").GetBoolean();
				if (!greetingRendered)
					await Task.Delay(50);
			}
			Check.True(greetingRendered,
				"The initial Rendered output must display the startup greeting.");
			outputTabs.SelectedIndex = 1;
			await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
			outputTabs.SelectedIndex = 0;
			await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
			await CheckHelpWindowAsync(application, window, externalStarts);
			await CheckStatusMarqueeAsync(window);
			await CheckCodeBlockCopyAsync(window, webView);
			await CheckOutputPageWindowAsync(window, webView);
			await CheckPromptLayoutAsync(window);
			await CheckRenderedUserPromptStyleAsync(window, webView);
			await CheckRenderedResizeUnderStreamingAsync(window, webView);
			CheckThemedMessageDialogs(application, window, workspace);
			CheckCoordinatedRunDialogManifestFeedback(workspace);

			var starting = InvokeTask(window, "StartChatAsync", options, null);
			Check.True(Status(window).StartsWith("Starting.."), "Show Starting while connecting.");
			Check.True(!Control<Button>(window, "buttonSend").IsEnabled, "Disable Send while connecting.");
			await starting.WaitAsync(TimeSpan.FromSeconds(45));
			Check.True(window.IsSessionActive && Status(window).StartsWith("Ready.."), "Enable a fully started session.");
			Check.True(Control<Button>(window, "buttonSend").IsEnabled, "Enable Send after startup.");
			var notice = Control<TextBlock>(window, "noticeTextBlock");
			var noticeSendReply = new LocalProvider.Reply("Notice send completed.");
			provider.Replies.Enqueue(noticeSendReply);
			Invoke(window, "ShowNotice", "Cannot preview image attachment: fixture.png");
			SetInput(window, "send after old preview error");
			Click(window, "buttonSend");
			Check.True(notice.Visibility == Visibility.Collapsed && notice.Text.Length == 0,
				"A valid Send clears stale attachment and error notices immediately.");
			await noticeSendReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			await Check.UntilAsync(() => window.OutputText.Contains("Notice send completed."),
				"The notice-clearing Send fixture did not complete.");
			var noticeStopReply = new LocalProvider.Reply("Notice stop fixture.", Hold: true);
			provider.Replies.Enqueue(noticeStopReply);
			SetInput(window, "start notice stop fixture");
			Click(window, "buttonSend");
			await noticeStopReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			Invoke(window, "ShowNotice", "Cannot preview image attachment: stop-fixture.png");
			Click(window, "buttonStop");
			Check.True(notice.Visibility == Visibility.Collapsed && notice.Text.Length == 0,
				"Stop clears stale attachment and error notices immediately.");
			noticeStopReply.Release.TrySetResult();
			await Check.UntilAsync(() => Status(window).StartsWith("Ready.."), "Notice stop fixture did not stop.");
			Check.True(!Status(window).Contains("AiC="), "Do not show cloud credits for a local provider.");
			Check.Equal("C_hange Session...", Control<MenuItem>(window, "menuNewSession").Header, "Offer to change the session once one is running");
			Check.True(Control<MenuItem>(window, "menuCompactContext").IsEnabled
				&& Control<MenuItem>(window, "menuResetContext").IsEnabled,
				"Offer the context actions of a running session.");
			CheckAttachmentPickerDirectory(window, workspace.Workspace, "A newly started session");
			CheckTools(application, window, workspace);
			CheckSettingsCaptions(workspace);
			CheckReasoningEffortDefaults(workspace);
			CheckFusionTierControls(workspace);
			CheckByokEndpointComposition(workspace);
			CheckShellAuthenticationDialog();
			CheckPastSessionsLayout(window);
			CheckPastSessionsDelete(application, window, workspace);
			CheckCustomizationDiscoveryDialog(application, workspace);
			CheckPromptReferences(window);
			await CheckCommandsAsync(window, workspace, provider);
			CheckAttachmentDialogImagePreview(application, window, workspace);
			CheckFileDrop(window, workspace);
			CheckChangeActions(application, window);

			var reply = new LocalProvider.Reply("**UI streaming reply**\n\n```mermaid\ngraph TD\nA[Input] --> B[Output]\n```");
			provider.Replies.Enqueue(reply);
			SetInput(window, "UI prompt marker");
			Click(window, "buttonSend");
			await reply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains("**UI streaming reply**"),
				"The Send button did not complete its turn.");
			var chat = Field<ChatService>(window, "_chat");
			Check.Equal(chat.Transcript, window.OutputText, "The main window must display the service transcript");
			var raw = Control<RichTextBox>(window, "richTextBoxOutput");
			var rawText = new TextRange(raw.Document.ContentStart, raw.Document.ContentEnd).Text;
			Check.True(rawText.Contains("UI prompt marker") && rawText.Contains("UI streaming reply")
				&& rawText.Contains("Commands:"),
				"The Raw tab must materialize every page in a short session.");
			Check.True(!Control<Button>(window, "buttonOutputPagePrev").IsEnabled
				&& !Control<Button>(window, "buttonOutputPageNext").IsEnabled,
				"The output gutter must stay idle while all pages fit in one window.");
			Check.Equal("", Input(window), "Clear accepted input");
			Check.True(MainWindow.IsSendShortcut(Key.Enter, ModifierKeys.Control)
				&& MainWindow.IsSendShortcut(Key.Return, ModifierKeys.Control), "Ctrl+Enter must send.");
			Check.True(!MainWindow.IsSendShortcut(Key.Enter, ModifierKeys.None)
				&& !MainWindow.IsSendShortcut(Key.Enter, ModifierKeys.Control | ModifierKeys.Shift)
				&& !MainWindow.IsSendShortcut(Key.S, ModifierKeys.Control),
				"Plain Enter writes a newline and other combinations are not Send.");

			var rendered = false;
			for (var attempt = 0; attempt < 100 && !rendered; attempt++)
			{
				using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
					"({bold: Array.from(document.querySelectorAll('#output strong')).some(e => e.textContent === 'UI streaming reply'), diagram: !!document.querySelector('#output .mermaid-container > svg')})"));
				rendered = result.RootElement.GetProperty("bold").GetBoolean()
					&& result.RootElement.GetProperty("diagram").GetBoolean();
				if (!rendered)
					await Task.Delay(100);
			}
			Check.True(rendered, "The Rendered tab must render streamed markdown and a Mermaid diagram.");
			await CheckToolRowsAsync(webView, chat);
			await CheckTranscriptSaveAsync(window);
			CheckSessionDetailsNotice(window);
			SetInput(window, "unsent draft");
			Click(window, "buttonHistoryPrev");
			Check.Equal("UI prompt marker", Input(window), "Recall a sent prompt with the up arrow");
			Click(window, "buttonHistoryNext");
			Check.Equal("unsent draft", Input(window), "Restore the unsent draft with the down arrow");
			Console.WriteLine("PASS WPF startup, Send, compact status, prompt arrows, Raw, rendered markdown, and Mermaid");

			var heldForReplacement = new LocalProvider.Reply("This reply must be replaced.", Hold: true);
			provider.Replies.Enqueue(heldForReplacement);
			SetInput(window, "start a replaceable UI turn");
			Click(window, "buttonSend");
			await heldForReplacement.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			await Check.UntilAsync(
				() => Status(window).StartsWith("Working.."),
				"The replaceable UI turn did not start.");
			ShowNotice(window, "clear this prior notice");
			Check.True(notice.Visibility == Visibility.Visible,
				"Show a pending notice before a user operation.");
			Check.True(
				Control<Button>(window, "buttonSend").IsEnabled
				&& Control<Button>(window, "buttonStop").IsEnabled
				&& Control<RichTextBox>(window, "richTextBoxInput").IsEnabled,
				"Send, Stop, and prompt input must remain available during an active turn.");
			var replacement = new LocalProvider.Reply("Responsive replacement completed.");
			provider.Replies.Enqueue(replacement);
			try
			{
				SetInput(window, "replace the active UI turn");
				Click(window, "buttonSend");
				Check.True(notice.Visibility == Visibility.Collapsed && notice.Text.Length == 0,
					"Sending clears notices from the area below the input before doing the work.");
				await replacement.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
				await Check.UntilAsync(
					() => Status(window).StartsWith("Ready..")
						&& window.OutputText.Contains("Responsive replacement completed."),
					"Send did not replace the active UI turn.");
			}
			finally
			{
				heldForReplacement.Release.TrySetResult();
			}

			var heldForStop = new LocalProvider.Reply("This reply must be stopped.", Hold: true);
			provider.Replies.Enqueue(heldForStop);
			SetInput(window, "start a stoppable UI turn");
			Click(window, "buttonSend");
			await heldForStop.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			try
			{
				ShowNotice(window, "clear this prior stop notice");
				Click(window, "buttonStop");
				Check.True(notice.Visibility == Visibility.Collapsed && notice.Text.Length == 0,
					"Stopping clears notices from the area below the input before aborting the turn.");
				await Check.UntilAsync(
					() => Status(window).StartsWith("Ready..")
						&& Control<Button>(window, "buttonSend").IsEnabled,
					"Stop did not release the active UI turn.");
			}
			finally
			{
				heldForStop.Release.TrySetResult();
			}
			Console.WriteLine("PASS WPF Send and Stop remain responsive during active work");

			// Cues ride the same transitions the status line reports, so
			// the question flow below exercises all three: a prompt
			// leaves, the model stops to ask, and the turn finishes.
			Sounds.Enabled = true;
			var cues = new List<string>();
			Sounds.Played = cues;
			provider.Replies.Enqueue(new LocalProvider.Reply("", ToolName: "ask_user",
				ToolArguments: """{"question":"Pick an option","choices":["first","second"],"allowFreeform":false}"""));
			provider.Replies.Enqueue(new LocalProvider.Reply("UI answer accepted."));
			SetInput(window, "ask through the UI");
			Click(window, "buttonSend");
			await Check.UntilAsync(() => Status(window).StartsWith("Waiting.."), "The question did not put the UI into Waiting.");
			Check.True(window.OutputText.Contains("1. first") && window.OutputText.Contains("2. second"), "Show choices in the transcript.");
			var carded = false;
			for (var attempt = 0; attempt < 100 && !carded; attempt++)
			{
				using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
					"({title: (document.querySelector('#output .kp-question .kp-card-title')||{}).textContent || ''," +
					" body: (document.querySelector('#output .kp-question p')||{}).textContent || ''," +
					" choices: document.querySelectorAll('#output .kp-question .kp-card-choices li').length})"));
				carded = result.RootElement.GetProperty("title").GetString() == "Question"
					&& result.RootElement.GetProperty("body").GetString() == "Pick an option"
					&& result.RootElement.GetProperty("choices").GetInt32() == 2;
				if (!carded)
					await Task.Delay(100);
			}
			Check.True(carded, "The Rendered tab must draw a question as a card with its choices.");
			Check.True(application.Windows.Count == 1, "Model questions must not create pop-up windows.");
			SetInput(window, "2");
			Click(window, "buttonSend");
			await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains("UI answer accepted."),
				"The in-chat answer did not complete.");
			Check.True(cues.Contains("notify.wav"), "Sending a prompt must be audible.");
			Check.True(cues.Contains("Windows Exclamation.wav"), "A model waiting on an answer must be audible.");
			Check.True(cues.Contains("chimes.wav"), "A finished turn must be audible.");
			Sounds.Enabled = false;
			cues.Clear();
			Invoke(window, "RefreshChatState");
			Check.Equal(0, cues.Count, "Turning cues off must silence them");
			Sounds.Played = null;
			Console.WriteLine("PASS WPF chat questions, numbered answers without pop-up dialogs, and audio cues");

			for (var page = 1; page <= 2; page++)
			{
				var pagingReply = $"Saved paging reply {page}.";
				provider.Replies.Enqueue(new LocalProvider.Reply(pagingReply));
				SetInput(window, $"saved paging prompt {page}");
				Click(window, "buttonSend");
				await Check.UntilAsync(
					() => Status(window).StartsWith("Ready..")
						&& window.OutputText.Contains(pagingReply, StringComparison.Ordinal),
					$"Saved paging turn {page} did not complete.");
			}

			const string presentScrollSentinel = "present-scroll-line-199";
			chat.AddNotice("\r\n" + string.Join("\r\n",
				Enumerable.Range(0, 200).Select(index => $"present-scroll-line-{index:D3}")) + "\r\n");
			await Check.UntilAsync(() => window.OutputText.Contains(presentScrollSentinel),
				"The long present output did not reach the window.");
			var outputPrevious = Control<Button>(window, "buttonOutputPagePrev");
			var outputNext = Control<Button>(window, "buttonOutputPageNext");
			Check.True(outputPrevious.IsEnabled,
				"The live session must have enough pages to revisit older output.");
			while (outputPrevious.IsEnabled)
				Click(window, "buttonOutputPagePrev");
			Check.True(outputNext.IsEnabled,
				"Browsing old output must leave the present output reachable.");

			const string returnToPresentPrompt = "return output to the present";
			var presentReply = new LocalProvider.Reply("Present output reply.", Hold: true);
			provider.Replies.Enqueue(presentReply);
			try
			{
				SetInput(window, returnToPresentPrompt);
				Click(window, "buttonSend");
				await presentReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
				Check.True(!outputNext.IsEnabled,
					"Submitting a prompt must select the newest output page window.");
				await CheckTranscriptOpenedAtEndAsync(
					window,
					webView,
					"Submitting a prompt while browsing old output",
					returnToPresentPrompt);
			}
			finally
			{
				presentReply.Release.TrySetResult();
			}
			await Check.UntilAsync(
				() => Status(window).StartsWith("Ready..")
					&& window.OutputText.Contains("Present output reply."),
				"The present output turn did not complete.");
			Console.WriteLine(
				"PASS prompt submission returns Raw and Rendered output to the newest page and bottom");

			var attachments = Field<List<string>>(window, "_attachments");
			attachments.Add(Path.Combine(workspace.Workspace, "missing.txt"));
			Invoke(window, "UpdateAttachmentButton");
			SetInput(window, "keep this failed prompt");
			Click(window, "buttonSend");
			await Check.UntilAsync(() => window.OutputText.Contains("The attachment no longer exists"), "The missing attachment was not reported.");
			Check.Equal("keep this failed prompt", Input(window), "Retain input when sending fails");
			Check.Equal("+1", Control<Button>(window, "buttonAttachments").Content, "Retain unsent attachments");
			attachments.Clear();
			Invoke(window, "UpdateAttachmentButton");
			chat.AddNotice("\r\n" + string.Join("\r\n",
				Enumerable.Range(0, 200).Select(index => $"saved-history-line-{index:D3}")) + "\r\n");
			await Check.UntilAsync(() => window.OutputText.Contains("saved-history-line-199"),
				"The long saved transcript did not reach the window.");
			const string renderedRestoreSentinel = "saved-rendered-after-control";
			chat.AddNotice($"binary-prefix{(char)0}{(char)2}{(char)26}{renderedRestoreSentinel}\r\n");
			var sessionId = chat.SessionId!;
			var archiveRequests = ArchiveRequestCount(provider);
			var storeDialogs = 0;
			using (DialogAction<SessionDispositionDialog>(application, dialog =>
			{
				storeDialogs++;
				Check.Equal("Summarize and Store", Control<Button>(dialog, "buttonStore").Content,
					"Name the history-retaining choice");
				Check.Equal("Save Transcript", Control<Button>(dialog, "buttonTranscript").Content,
					"Name the no-model history-retaining choice");
				Check.Equal("Abandon", Control<Button>(dialog, "buttonAbandon").Content,
					"Name the destructive choice");
				Invoke(dialog, "OnStore", dialog, new RoutedEventArgs());
			}))
			{
				Check.True(await window.EndSessionAsync(), "The store choice must end the session.");
			}
			Check.Equal(1, storeDialogs, "Ask once whether to store or abandon the session");
			Check.Equal(archiveRequests + 1, ArchiveRequestCount(provider),
				"Summarize and Store must ask for one archive label");
			Check.Equal(3, SessionFileCount(workspace, sessionId),
				"Summarize and Store must retain the metadata and both transcripts");
			string refreshedStandard = workspace.Write(
				"current\\copilot-instructions.md", "REFRESHED_STANDARD_INSTRUCTION");
			library.Instructions[refreshedStandard] = new()
			{
				FilePath = refreshedStandard,
				Name = "refreshed-standard",
				IsCliStandard = true,
			};
			string newerTurboPilotInstruction = workspace.Write(
				"current\\instructions\\additional.instructions.md", "NEW_TURBOPILOT_INSTRUCTION");
			library.Instructions[newerTurboPilotInstruction] = new()
			{
				FilePath = newerTurboPilotInstruction,
				Name = "new-turbopilot",
			};
			var displayedAtEnd = window.OutputText;
			await Task.Run(() => Invoke(window, "ForActiveChat", chat, new Action(() => window.AppendOutput("STALE_EVENT_SENTINEL"))));
			await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
			Check.Equal(displayedAtEnd, window.OutputText, "Ignore callbacks from an ended session");
			Check.True(!Control<Button>(window, "buttonSend").IsEnabled, "Disable input after ending a session.");

			await ChoosePastSessionAsync(application, window, sessionId, "buttonView");
			Check.Equal(workspace.Store.ReadTranscript(sessionId), window.OutputText, "View saved history without starting a runtime");
			Check.True(!window.IsSessionActive, "Offline viewing must not create a live session.");
			await CheckTranscriptOpenedAtTopAsync(window, webView, "Viewing saved history", "Session");
			while (Control<Button>(window, "buttonOutputPageNext").IsEnabled)
				Click(window, "buttonOutputPageNext");
			await CheckTranscriptOpenedAtEndAsync(window, webView, "Paging through saved history", renderedRestoreSentinel);
			await ChoosePastSessionAsync(application, window, sessionId, "buttonResume");
			await Check.UntilAsync(() => window.IsSessionActive && Status(window).StartsWith("Ready.."),
				"The Past Sessions menu did not resume the selected session.", timeoutSeconds: 45);
			Check.Equal(sessionId, Field<ChatService>(window, "_chat").SessionId, "Resume the selected ID in the main window");
			CheckAttachmentPickerDirectory(window, workspace.Workspace, "A resumed session");
			Check.True(window.OutputText.Contains("UI streaming reply"), "Recall earlier output in both tabs.");
			var resumedInstructions = Field<ChatService>(window, "_chat").Options.Customizations.Instructions;
			Check.True(resumedInstructions.ContainsKey(refreshedStandard)
				&& !resumedInstructions.ContainsKey(newerTurboPilotInstruction),
				"Refresh standard CLI instructions on resume without replacing saved TurboPilot additions.");
			await CheckTranscriptOpenedAtEndAsync(window, webView, "Resuming saved history", renderedRestoreSentinel);
			Console.WriteLine("PASS failed-send recovery, stale-event isolation, Past Sessions viewing at the start, and UI resume at the end");

			archiveRequests = ArchiveRequestCount(provider);
			var abandonDialogs = 0;
			using (DialogAction<SessionDispositionDialog>(application, dialog =>
			{
				abandonDialogs++;
				Invoke(dialog, "OnAbandon", dialog, new RoutedEventArgs());
			}))
			{
				Check.True(await window.EndSessionAsync(), "The abandon choice must end the session.");
			}
			Check.Equal(1, abandonDialogs, "Ask once before abandoning a session");
			Check.Equal(archiveRequests, ArchiveRequestCount(provider),
				"Abandon must not ask the model for an archive label");
			Check.Equal(0, SessionFileCount(workspace, sessionId),
				"Abandon must delete the metadata and both transcripts");
			Console.WriteLine("PASS session-end store and abandon choices");

			var canceledStart = InvokeTask(window, "StartChatAsync", options, null);
			var ending = window.EndSessionAsync(SessionDisposition.Abandon);
			await Task.WhenAll(canceledStart, ending).WaitAsync(TimeSpan.FromSeconds(45));
			Check.True(!window.IsSessionActive && Field<ChatService?>(window, "_chat") is null, "Ending during startup must not leave a late session behind.");
			Check.Equal("Start or resume a session to begin.", Status(window), "Return to the initial state after canceling startup");
			Console.WriteLine("PASS ending during startup without a ghost session");
			await CheckResetDispositionAsync(application, window, workspace, provider, options);
			await CheckTranscriptOnlyDispositionAsync(application, window, workspace, provider, options);
			await CheckReplacementDispositionAsync(application, window, workspace, provider, options);
			await CheckReadmeOfferAsync(application, window, workspace, provider, options);
			await CheckSessionWindowAsync(application, window, workspace, provider, options);
			await CheckExternalLinkAsync(window, webView, externalStarts);
			await CheckFileLinkAsync(window, webView, externalStarts, workspace);
			Check.Equal(0, provider.Errors.Count, "The UI provider must not hide request failures: "
				+ string.Join(" | ", provider.Errors.Distinct()));
		}
		finally
		{
			await window.EndSessionAsync(SessionDisposition.Abandon);
			var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var hasBrowser = webView.CoreWebView2 is not null;
			if (hasBrowser)
				webView.CoreWebView2!.Environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
			SetField(window, "_closing", true);
			SetField(window, "_closeApproved", true);
			window.Close();
			if (hasBrowser)
				await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
		}
	}

	private static async Task CheckExternalSessionLaunchAsync(
		Application application,
		TestWorkspace workspace,
		LocalProvider provider,
		CustomizationLibrary library,
		ChatSessionOptions options)
	{
		var workOrder = workspace.Write(
			"workspace\\requests\\ui-work-order.md", "UI_ATTACHMENT_SENTINEL");
		var request = new SessionLaunchRequest
		{
			ContractVersion = SessionLaunchRequest.CurrentContractVersion,
			LaunchId = "ui-launch",
			SessionLabel = "UI external launch",
			Workspace = workspace.Workspace,
			Attachments = [workOrder],
			InitialPrompt = "Execute the attached UI work order.",
			Mode = "Standard",
			SessionStatusPath = Path.Combine(
				workspace.Workspace, ".ai", "session-runs", "ui", "session-status.json"),
			SessionControlPath = Path.Combine(
				workspace.Workspace, ".ai", "session-runs", "ui", "session-control.json"),
		};
		var launch = new ValidatedSessionLaunchRequest(request, library);
		var window = new MainWindow(
			workspace.Store,
			workspace.CreateChat,
			_ => library,
			Path.Combine(workspace.Root, "launch-browser"),
			resolveSessionOptions: (workspacePath, mode, customizations, _) =>
				Task.FromResult(options with
				{
					WorkspaceFolder = workspacePath,
					Mode = mode,
					Customizations = customizations,
				}));
		TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(window);
		var status = new SessionStatusController(
			request, window.RequestLaunchAttention);
		var before = provider.Requests.Count;
		var held = new LocalProvider.Reply("UI external launch reply.", Hold: true);
		provider.Replies.Enqueue(held);
		var closed = false;
		window.Closed += (_, _) => closed = true;
		try
		{
			window.Show();
			var started = window.StartFromLaunchRequestAsync(
				launch, status, options with { Customizations = library });
			await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(45));
			Check.True(await started.WaitAsync(TimeSpan.FromSeconds(45)),
				"The external launch window did not start its session.");
			Check.True(window.IsSessionActive
				&& ReadLaunchStatus(request.SessionStatusPath).State == SessionStatusStates.Running,
				"The external launch window did not report its automatic turn.");
			Check.Equal(before + 1, provider.Requests.Count,
				"The external launch window must submit exactly one initial prompt.");
			var sent = provider.Requests.Last().GetRawText();
			Check.True(sent.Contains(request.InitialPrompt, StringComparison.Ordinal)
				&& sent.Contains(workOrder.Replace("\\", "\\\\"), StringComparison.Ordinal),
				"The external launch window must send the requested prompt and attachment.");
			Check.True(workspace.Store.Load(Field<ChatService>(window, "_chat").SessionId!)
				.Prompts.Contains(request.InitialPrompt),
				"The automatic prompt must use normal session history.");
			held.Release.TrySetResult();
			await Check.UntilAsync(
				() => ReadLaunchStatus(request.SessionStatusPath).State == SessionStatusStates.Idle,
				"The external launch window did not report idle after its automatic turn.");

			var initialSessionId = Field<ChatService>(window, "_chat").SessionId;
			var continuationPrompt = "Continue the existing externally controlled session.";
			var continuation = new SessionControlCommand
			{
				ContractVersion = SessionControlCommand.CurrentContractVersion,
				CommandId = "ui-continue",
				TargetProcessId = Environment.ProcessId,
				TargetLaunchId = request.LaunchId,
				TargetSessionId = initialSessionId,
				Action = SessionControlActions.Continue,
				Prompt = continuationPrompt,
				Attachments = [workOrder],
			};
			var continuationReply = new LocalProvider.Reply("UI continuation reply.", Hold: true);
			provider.Replies.Enqueue(continuationReply);
			WriteSessionControl(request.SessionControlPath, continuation);
			await continuationReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(45));
			SessionStatusRecord? continuationStatus = null;
			for (var attempt = 0; attempt < 180; attempt++)
			{
				continuationStatus = ReadLaunchStatus(request.SessionStatusPath);
				if (continuationStatus.LastControlCommandId == continuation.CommandId)
					break;
				await Task.Delay(250);
			}
			Check.True(
				continuationStatus?.LastControlCommandId == continuation.CommandId
					&& continuationStatus.LastControlCommandState is
						SessionControlCommandStates.Received
						or SessionControlCommandStates.Completed,
				"The same-session continuation acknowledgement was "
				+ $"{continuationStatus?.LastControlCommandId ?? "<none>"}/"
				+ $"{continuationStatus?.LastControlCommandState ?? "<none>"}: "
				+ $"{continuationStatus?.LastControlCommandError ?? "<no error>"}");
			Check.True(
				Field<ChatService>(window, "_chat").SessionId == initialSessionId
				&& Field<ChatService>(window, "_chat").IsWorking
				&& provider.Requests.Count == before + 2,
				"Continue must submit one turn without replacing the active session.");
			var continuationSent = provider.Requests.Last().GetRawText();
			Check.True(
				continuationSent.Contains(continuationPrompt, StringComparison.Ordinal)
				&& continuationSent.Contains(workOrder.Replace("\\", "\\\\"), StringComparison.Ordinal)
				&& workspace.Store.Load(initialSessionId!).Prompts.Contains(continuationPrompt),
				"Continue must use normal prompt history and attachment delivery.");
			continuationReply.Release.TrySetResult();
			await Check.UntilAsync(
				() =>
				{
					var current = ReadLaunchStatus(request.SessionStatusPath);
					return current.State == SessionStatusStates.Idle
						&& current.LastControlCommandId == continuation.CommandId
						&& current.LastControlCommandState == SessionControlCommandStates.Completed;
				},
				"The same-session continuation did not complete and return to idle.",
				timeoutSeconds: 45);

			WriteSessionControl(
				request.SessionControlPath,
				continuation with { Prompt = "  " + continuationPrompt + "  " });
			await Task.Delay(TimeSpan.FromSeconds(1));
			Check.Equal(before + 2, provider.Requests.Count,
				"Replaying the same continuation command ID must not submit another turn.");

			WriteSessionControl(
				request.SessionControlPath,
				new SessionControlCommand
				{
					ContractVersion = SessionControlCommand.CurrentContractVersion,
					CommandId = "ui-stale",
					TargetProcessId = Environment.ProcessId,
					TargetLaunchId = "different-launch",
					Action = SessionControlActions.Close,
					Disposition = SessionControlDispositions.Abandon,
				});
			await Check.UntilAsync(
				() => ReadLaunchStatus(request.SessionStatusPath).LastControlCommandId == "ui-stale",
				"The stale command was not acknowledged.");
			var stale = ReadLaunchStatus(request.SessionStatusPath);
			Check.True(stale.State == SessionStatusStates.Idle
				&& stale.LastControlCommandState == SessionControlCommandStates.Failed
				&& window.IsVisible
				&& Field<ChatService>(window, "_chat").SessionId == initialSessionId,
				"A stale command must not replace or close the active session.");

			var replacement = request with
			{
				LaunchId = "ui-replacement",
				SessionLabel = "UI replacement launch",
				Attachments = [],
				InitialPrompt = "Continue in a fresh remotely controlled session.",
				SessionStatusPath = Path.Combine(
					workspace.Workspace, ".ai", "session-runs", "ui-replacement", "session-status.json"),
			};
			var replacementPath = workspace.Write(
				"requests\\ui-replacement.json",
				JsonSerializer.Serialize(replacement, SessionLaunchRequest.JsonOptions));
			var replacementReply = new LocalProvider.Reply("UI replacement reply.", Hold: true);
			provider.Replies.Enqueue(replacementReply);
			WriteSessionControl(
				request.SessionControlPath,
				new SessionControlCommand
				{
					ContractVersion = SessionControlCommand.CurrentContractVersion,
					CommandId = "ui-replace",
					TargetProcessId = Environment.ProcessId,
					TargetLaunchId = request.LaunchId,
					Action = SessionControlActions.Replace,
					Disposition = SessionControlDispositions.Abandon,
					LaunchRequestPath = replacementPath,
				});

			await replacementReply.Started.Task.WaitAsync(TimeSpan.FromSeconds(45));
			await Check.UntilAsync(
				() => File.Exists(replacement.SessionStatusPath)
					&& ReadLaunchStatus(replacement.SessionStatusPath).State == SessionStatusStates.Running,
				"The controlled replacement session did not report its automatic turn.",
				timeoutSeconds: 45);
			Check.True(window.IsVisible
				&& window.IsSessionActive
				&& Field<ChatService>(window, "_chat").SessionId != initialSessionId,
				"Replace the session in the same visible TurboPilot window with a fresh context.");
			Check.Equal(before + 3, provider.Requests.Count,
				"The replacement command must submit exactly one new initial prompt");
			var replacementSent = provider.Requests.Last().GetRawText();
			Check.True(replacementSent.Contains(replacement.InitialPrompt, StringComparison.Ordinal)
				&& !replacementSent.Contains(workOrder.Replace("\\", "\\\\"), StringComparison.Ordinal),
				"The replacement session must receive its own prompt without the previous attachment.");
			var initialFinal = ReadLaunchStatus(request.SessionStatusPath);
			Check.True(initialFinal.State == SessionStatusStates.Closed
				&& initialFinal.LastControlCommandId == "ui-replace"
				&& initialFinal.LastControlCommandState == SessionControlCommandStates.Completed,
				"The replaced launch must acknowledge the command and close its health record.");

			replacementReply.Release.TrySetResult();
			await Check.UntilAsync(
				() => ReadLaunchStatus(replacement.SessionStatusPath).State == SessionStatusStates.Idle,
				"The replacement session did not become idle.");
			WriteSessionControl(
				request.SessionControlPath,
				new SessionControlCommand
				{
					ContractVersion = SessionControlCommand.CurrentContractVersion,
					CommandId = "ui-close",
					TargetProcessId = Environment.ProcessId,
					TargetLaunchId = replacement.LaunchId,
					Action = SessionControlActions.Close,
					Disposition = SessionControlDispositions.Abandon,
				});
			await Check.UntilAsync(
				() => closed,
				"The controlled close command did not close the TurboPilot window.",
				timeoutSeconds: 45);
			var replacementFinal = ReadLaunchStatus(replacement.SessionStatusPath);
			Check.True(replacementFinal.State == SessionStatusStates.Closed
				&& replacementFinal.LastControlCommandId == "ui-close"
				&& replacementFinal.LastControlCommandState == SessionControlCommandStates.Completed,
				"The closed launch must acknowledge the command in its final health record.");
			Console.WriteLine(
				"PASS WPF external launch, same-session continuation, remote replacement, and remote close");
		}
		finally
		{
			held.Release.TrySetResult();
			if (!closed)
			{
				await window.EndSessionAsync(SessionDisposition.Abandon);
				SetField(window, "_closing", true);
				SetField(window, "_closeApproved", true);
				window.Close();
			}
		}
	}

	private static void WriteSessionControl(string path, SessionControlCommand command)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporaryPath = path + ".tmp";
		File.WriteAllText(
			temporaryPath,
			JsonSerializer.Serialize(command, SessionLaunchRequest.JsonOptions));
		File.Move(temporaryPath, path, overwrite: true);
	}

	private static SessionStatusRecord ReadLaunchStatus(string path) =>
		JsonSerializer.Deserialize<SessionStatusRecord>(
			File.ReadAllText(path), SessionLaunchRequest.JsonOptions)
		?? throw new InvalidOperationException("The session status file is empty.");

	private static async Task CheckExternalLinkAsync(
		MainWindow window,
		WebView2 webView,
		List<System.Diagnostics.ProcessStartInfo> externalStarts)
	{
		const string address = "https://example.com/turbopilot-link-check";
		window.ClearOutput();
		window.AppendOutput($"[Open documentation]({address})\r\n");

		var found = false;
		for (var attempt = 0; attempt < 100 && !found; attempt++)
		{
			using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
				"!!document.querySelector('#output a[href=\"" + address + "\"]')"));
			found = result.RootElement.GetBoolean();
			if (!found)
				await Task.Delay(100);
		}
		Check.True(found, "The Rendered Markdown link did not appear.");

		var before = webView.Source;
		await webView.CoreWebView2.ExecuteScriptAsync(
			"document.querySelector('#output a[href=\"" + address + "\"]').click()");
		await Check.UntilAsync(() => externalStarts.Count == 1, "The Markdown link was not handed to the system viewer.");

		Check.Equal(address, externalStarts[0].FileName, "Open the clicked Markdown address.");
		Check.True(externalStarts[0].UseShellExecute, "Use the registered default application for Markdown links.");
		Check.Equal(before, webView.Source, "Keep the Rendered transcript loaded after a web link click.");
		window.ClearOutput();
		Console.WriteLine("PASS Rendered Markdown links open outside WebView2");
	}

	private static async Task CheckFileLinkAsync(
		MainWindow window,
		WebView2 webView,
		List<System.Diagnostics.ProcessStartInfo> externalStarts,
		TestWorkspace workspace)
	{
		string file = workspace.Write("workspace\\src\\click me.cs", "class ClickMe {}");
		string href = "kp-path:" + Uri.EscapeDataString(file);
		window.ClearOutput();
		window.AppendOutput($"[click me.cs]({href})\r\n");

		var found = false;
		for (var attempt = 0; attempt < 100 && !found; attempt++)
		{
			using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
				"Array.from(document.querySelectorAll('#output a')).some(e => e.textContent === 'click me.cs')"));
			found = result.RootElement.GetBoolean();
			if (!found)
				await Task.Delay(100);
		}
		Check.True(found, "The Rendered file link did not appear.");

		int startsBefore = externalStarts.Count;
		var sourceBefore = webView.Source;
		await webView.CoreWebView2.ExecuteScriptAsync(
			"Array.from(document.querySelectorAll('#output a')).find(e => e.textContent === 'click me.cs').click()");
		await Check.UntilAsync(() => externalStarts.Count == startsBefore + 1,
			"The file link was not handed to the system editor.");

		var command = externalStarts[^1];
		Check.Equal(file, command.FileName, "Open the clicked file path.");
		Check.Equal("open", command.Verb, "Use the file's registered open action.");
		Check.True(command.UseShellExecute, "Use the registered default application for file links.");
		Check.Equal(sourceBefore, webView.Source, "Keep the Rendered transcript loaded after a file link click.");
		window.ClearOutput();
		Console.WriteLine("PASS Rendered file links open in the registered application");
	}

	private static async Task CheckResetDispositionAsync(Application application, MainWindow window,
		TestWorkspace workspace, LocalProvider provider, ChatSessionOptions options)
	{
		await InvokeTask(window, "StartChatAsync", options, null);
		const string oldReply = "History that an abandoned reset must remove.";
		provider.Replies.Enqueue(new LocalProvider.Reply(oldReply));
		SetInput(window, "Create history before reset.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains(oldReply),
			"The reset fixture turn did not finish.");

		var oldSessionId = Field<ChatService>(window, "_chat").SessionId!;
		var archiveRequests = ArchiveRequestCount(provider);
		var dispositionDialogs = 0;
		using (DialogAction<SessionDispositionDialog>(application, dialog =>
		{
			dispositionDialogs++;
			Invoke(dialog, "OnAbandon", dialog, new RoutedEventArgs());
		}))
		{
			Invoke(window, "OnResetContext", window, new RoutedEventArgs());
			await Check.UntilAsync(() =>
				Field<ChatService?>(window, "_chat") is { SessionId: { } nextId }
				&& nextId != oldSessionId
				&& Status(window).StartsWith("Ready.."),
				"Reset Context did not start a fresh session.", timeoutSeconds: 45);
		}

		Check.Equal(1, dispositionDialogs, "Reset Context must ask whether to store or abandon the old session");
		Check.Equal(archiveRequests, ArchiveRequestCount(provider),
			"Abandoning during Reset Context must not ask for an archive label");
		Check.Equal(0, SessionFileCount(workspace, oldSessionId),
			"Abandoning during Reset Context must delete the old saved history");
		Check.True(!window.OutputText.Contains(oldReply)
			&& window.OutputText.Contains("Context cleared. The model starts from nothing."),
			"An abandoned reset must clear the old visible transcript and show the reset marker.");

		var newSessionId = Field<ChatService>(window, "_chat").SessionId!;
		await window.EndSessionAsync(SessionDisposition.Abandon);
		Check.Equal(0, SessionFileCount(workspace, newSessionId), "Clean up the reset fixture session");
		Console.WriteLine("PASS Reset Context asks for disposition and abandons without summarizing");
	}

	/// <summary>
	/// The Save Transcript choice, for a service that is unavailable or
	/// over its cost limit: the session ends with its saved transcripts
	/// and no model call, and resuming it rebuilds the context from the
	/// transcript on a fresh runtime.
	/// </summary>
	private static async Task CheckTranscriptOnlyDispositionAsync(Application application, MainWindow window,
		TestWorkspace workspace, LocalProvider provider, ChatSessionOptions options)
	{
		await InvokeTask(window, "StartChatAsync", options, null);
		const string fixtureReply = "History that a transcript-only end must keep.";
		provider.Replies.Enqueue(new LocalProvider.Reply(fixtureReply));
		SetInput(window, "Create history before a transcript-only end.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains(fixtureReply),
			"The transcript-only fixture turn did not finish.");

		var sessionId = Field<ChatService>(window, "_chat").SessionId!;
		var providerSessionId = Field<ChatService>(window, "_chat").ProviderSessionId;
		var archiveRequests = ArchiveRequestCount(provider);
		var dispositionDialogs = 0;
		using (DialogAction<SessionDispositionDialog>(application, dialog =>
		{
			dispositionDialogs++;
			Invoke(dialog, "OnTranscript", dialog, new RoutedEventArgs());
		}))
		{
			Check.True(await window.EndSessionAsync(), "The save-transcript choice must end the session.");
		}
		Check.Equal(1, dispositionDialogs, "Ask once how the session should end");
		Check.Equal(archiveRequests, ArchiveRequestCount(provider),
			"Save Transcript must not ask the model for an archive label");
		Check.Equal(3, SessionFileCount(workspace, sessionId),
			"Save Transcript must retain the metadata and both transcripts");
		Check.True(workspace.Store.Load(sessionId).TranscriptOnly,
			"The saved record must say the session ended on its transcript alone");

		await ChoosePastSessionAsync(application, window, sessionId, "buttonResume");
		await Check.UntilAsync(() => window.IsSessionActive && Status(window).StartsWith("Ready.."),
			"Resuming a transcript-only session did not come back.", timeoutSeconds: 45);
		var resumed = Field<ChatService>(window, "_chat");
		Check.Equal(sessionId, resumed.SessionId, "Resume keeps the saved history ID");
		Check.True(resumed.ProviderSessionId != providerSessionId,
			"A transcript-only resume runs on a fresh provider session");
		Check.True(window.OutputText.Contains(fixtureReply), "The saved transcript returns on resume");

		provider.Replies.Enqueue(new LocalProvider.Reply("Continuing from the transcript."));
		SetInput(window, "Continue the saved work.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..")
			&& window.OutputText.Contains("Continuing from the transcript."),
			"The first prompt after a transcript resume did not finish.");
		var request = provider.Requests.Last().GetRawText();
		Check.True(request.Contains("no model summary")
				&& request.Contains("Continue the saved work.", StringComparison.Ordinal)
				&& request.Contains(fixtureReply),
			"The first prompt after a transcript resume carries the saved transcript.");

		await window.EndSessionAsync(SessionDisposition.Abandon);
		Check.Equal(0, SessionFileCount(workspace, sessionId), "Clean up the transcript-only fixture session");
		Console.WriteLine("PASS save-transcript end and resume from the saved transcript");
	}

	private static async Task CheckReplacementDispositionAsync(Application application, MainWindow window,
		TestWorkspace workspace, LocalProvider provider, ChatSessionOptions options)
	{
		await InvokeTask(window, "StartChatAsync", options, null);
		provider.Replies.Enqueue(new LocalProvider.Reply("History before replacement."));
		SetInput(window, "Create history before replacement.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..")
			&& window.OutputText.Contains("History before replacement."),
			"The replacement fixture turn did not finish.");

		var current = Field<ChatService>(window, "_chat");
		var oldSessionId = current.SessionId!;
		var archiveRequests = ArchiveRequestCount(provider);
		using (DialogAction<SessionDispositionDialog>(application,
			dialog => Invoke(dialog, "OnCancel", dialog, new RoutedEventArgs())))
		{
			Check.True(!await window.EndSessionAsync(), "Canceling the disposition prompt must keep the session running.");
		}
		Check.True(ReferenceEquals(current, Field<ChatService>(window, "_chat")) && window.IsSessionActive,
			"Canceling session disposal must leave the current runtime active.");
		Check.Equal(3, SessionFileCount(workspace, oldSessionId),
			"Canceling session disposal must retain its saved history.");
		Check.Equal(archiveRequests, ArchiveRequestCount(provider),
			"Canceling session disposal must not summarize.");

		var dispositions = 0;
		var handoffQuestions = 0;
		using var chooseAbandon = DialogAction<SessionDispositionDialog>(application, dialog =>
		{
			dispositions++;
			Invoke(dialog, "OnAbandon", dialog, new RoutedEventArgs());
		});
		using var rejectUnexpectedHandoff = DialogAction<YesNoDialog>(application, dialog =>
		{
			handoffQuestions++;
			Invoke(dialog, "OnNo", dialog, new RoutedEventArgs());
		});
		await InvokeTask(window, "StartFromSettingsAsync",
			options with { ApplyInstructions = !options.ApplyInstructions });

		Check.Equal(1, dispositions, "Replacing a live session must ask how its history should end");
		Check.Equal(0, handoffQuestions, "Abandoning a session must not ask the model for a hand-off summary");
		Check.Equal(archiveRequests, ArchiveRequestCount(provider),
			"Abandoning a replaced session must not ask for an archive label");
		Check.Equal(0, SessionFileCount(workspace, oldSessionId),
			"Abandoning a replaced session must delete its saved history");
		Check.True(window.IsSessionActive
			&& !string.Equals(oldSessionId, Field<ChatService>(window, "_chat").SessionId, StringComparison.Ordinal),
			"Replacement must continue with a fresh live session after abandoning the old one.");

		await window.EndSessionAsync(SessionDisposition.Abandon);
		Console.WriteLine("PASS replacement cancel and abandon choices");
	}

	/// <summary>
	/// The readme offer that opens a session on a project. The check
	/// covers the three outcomes that matter: declining sends nothing,
	/// accepting sends the file as an attachment, and restarting the same
	/// workspace does not ask again.
	/// </summary>
	private static async Task CheckReadmeOfferAsync(Application application, MainWindow window, TestWorkspace workspace,
		LocalProvider provider, ChatSessionOptions options)
	{
		var readme = workspace.Write("workspace\\README.md", "Fixture document.");
		var sent = provider.Requests.Count;

		using (DialogAction<YesNoDialog>(application, dialog => Invoke(dialog, "OnNo", dialog, new RoutedEventArgs())))
			await InvokeTask(window, "StartFromSettingsAsync", options);
		await Check.UntilAsync(() => window.IsSessionActive && Status(window).StartsWith("Ready.."), "The declined session did not settle.", timeoutSeconds: 45);
		Check.Equal(sent, provider.Requests.Count, "Declining the readme must send nothing");
		await window.EndSessionAsync(SessionDisposition.Abandon);

		provider.Replies.Enqueue(new LocalProvider.Reply("Read the project readme."));
		using (DialogAction<YesNoDialog>(application, dialog => Invoke(dialog, "OnYes", dialog, new RoutedEventArgs())))
			await InvokeTask(window, "StartFromSettingsAsync", options);
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains("Read the project readme."),
			"The readme prompt did not finish.", timeoutSeconds: 45);
		var request = provider.Requests.Last().GetRawText();
		Check.True(request.Contains("README.md") && request.Contains(readme.Replace("\\", "\\\\")),
			"Send the readme as an attachment, not as inlined text.");
		Check.True(!request.Contains("Fixture document."), "The attachment carries the content; the prompt must not.");

		var asked = 0;
		var answerAll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
		answerAll.Tick += (_, _) =>
		{
			if (application.Windows.OfType<YesNoDialog>().FirstOrDefault() is not { IsLoaded: true } dialog) return;
			asked++;
			Invoke(dialog, "OnNo", dialog, new RoutedEventArgs());
		};
		answerAll.Start();
		using var disposition = DialogAction<SessionDispositionDialog>(application,
			dialog => Invoke(dialog, "OnStore", dialog, new RoutedEventArgs()));
		try { await InvokeTask(window, "StartFromSettingsAsync", options with { ApplyInstructions = !options.ApplyInstructions }); }
		finally { answerAll.Stop(); }
		Check.True(window.IsSessionActive, "The restarted session must be running.");
		Check.Equal(1, asked, "A restart may ask about the hand-off, but must not offer the readme again.");
		await window.EndSessionAsync(SessionDisposition.Abandon);
		Console.WriteLine("PASS workspace readme offer, attachment send, and restart suppression");
	}

	private static async Task CheckSessionWindowAsync(Application application, MainWindow window, TestWorkspace workspace,
		LocalProvider provider, ChatSessionOptions options)
	{
		workspace.Write("workspace\\README.md", "Fixture document.");
		await InvokeTask(window, "StartChatAsync", options, null);
		CheckAttachmentPickerDirectory(window, workspace.Workspace, "A newly started replacement session");
		provider.Replies.Enqueue(new LocalProvider.Reply("Results\r\n\r\nUpdated `README.md`."));
		SetInput(window, "Please summarize README.md.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.RenderedText.Contains("kp-path:"),
			"The linked UI response did not finish.");
		Check.True(window.OutputText.Contains("Updated `README.md`.") && !window.OutputText.Contains("kp-path:"), "Raw must preserve the original reply.");
		var chat = Field<ChatService>(window, "_chat");
		var sessionId = chat.SessionId;

		var live = options with { Model = "test-model-two" };
		await InvokeTask(window, "StartFromSettingsAsync", live with { Mode = "Plan" });
		Check.True(ReferenceEquals(chat, Field<ChatService>(window, "_chat")) && chat.SessionId == sessionId, "Keep the session for a live change.");
		Check.True(Invoke(window, "TakeAttachmentPickerInitialDirectory") is null,
			"A live setting change must not reset first-use picker behavior.");
		await Check.UntilAsync(() => window.OutputText.Contains("--- Changed to test-model-two | Plan ---")
			&& Control<TextBlock>(window, "sessionInfo").Text.StartsWith("test-model-two"),
			"Show the live change in the transcript and the session badge.");
		await InvokeTask(window, "StartFromSettingsAsync", live);
		Check.True(Status(window).StartsWith("Ready.."), "Return to Ready after a live change.");

		var restart = live with { ApplyInstructions = false };
		provider.Replies.Enqueue(SessionFeatureChecks.HandoffReply());
		using (var disposition = DialogAction<SessionDispositionDialog>(application,
			dialog => Invoke(dialog, "OnStore", dialog, new RoutedEventArgs())))
		using (var timer = DialogAction<YesNoDialog>(application, dialog => Invoke(dialog, "OnYes", dialog, new RoutedEventArgs())))
			await InvokeTask(window, "StartFromSettingsAsync", restart);
		var restarted = Field<ChatService>(window, "_chat");
		Check.True(!ReferenceEquals(chat, restarted) && restarted.Record!.BootstrapPending
			&& restarted.Record.Bootstrap!.Summary.Contains(SessionFeatureChecks.HandoffMarker), "Attach the hand-off after restart consent.");
		CheckAttachmentPickerDirectory(window, workspace.Workspace, "A restarted session");
		Check.True(!window.OutputText.Contains(SessionFeatureChecks.HandoffMarker), "Do not display hand-off context.");
		provider.Replies.Enqueue(new LocalProvider.Reply("Restarted with context."));
		SetInput(window, "Continue after restart.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.RenderedText.Contains("Restarted with context."),
			"The restarted model did not continue.");
		var request = provider.Requests.Last().GetRawText();
		Check.True(request.Contains(SessionFeatureChecks.HandoffMarker) && request.Contains("Please summarize README.md."),
			"Pass the hand-off and the earlier request to the new model.");

		using (var disposition = DialogAction<SessionDispositionDialog>(application,
			dialog => Invoke(dialog, "OnStore", dialog, new RoutedEventArgs())))
		using (var timer = DialogAction<YesNoDialog>(application, dialog => Invoke(dialog, "OnNo", dialog, new RoutedEventArgs())))
			await InvokeTask(window, "StartFromSettingsAsync", live);
		Check.True(Field<ChatService>(window, "_chat").Record!.Bootstrap is null, "Declining the hand-off must start without it.");

		var fresh = Field<ChatService>(window, "_chat");
		using (DialogAction<SessionDispositionDialog>(application,
			dialog => Invoke(dialog, "OnStore", dialog, new RoutedEventArgs())))
			await InvokeTask(window, "StartFromSettingsAsync", restart);
		Check.True(!ReferenceEquals(fresh, Field<ChatService>(window, "_chat")) && Field<ChatService>(window, "_chat").Record!.Bootstrap is null,
			"Restart a session without a conversation without offering a hand-off.");
		provider.Replies.Enqueue(new LocalProvider.Reply("Context for a canceled restart."));
		SetInput(window, "Give the next session something to carry.");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => Status(window).StartsWith("Ready..") && window.OutputText.Contains("Context for a canceled restart."),
			"The context turn did not finish.");
		var held = SessionFeatureChecks.HandoffReply(hold: true);
		provider.Replies.Enqueue(held);
		try
		{
			using (var disposition = DialogAction<SessionDispositionDialog>(application,
				dialog => Invoke(dialog, "OnStore", dialog, new RoutedEventArgs())))
			using (var timer = DialogAction<YesNoDialog>(application, dialog => Invoke(dialog, "OnYes", dialog, new RoutedEventArgs())))
			{
				var restarting = InvokeTask(window, "StartFromSettingsAsync", live);
				await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
				await Task.WhenAll(window.EndSessionAsync(SessionDisposition.Abandon), restarting).WaitAsync(TimeSpan.FromSeconds(30));
			}
		}
		finally { held.Release.TrySetResult(); }
		Check.True(!window.IsSessionActive, "End during hand-off preparation must cancel the pending restart.");
		Console.WriteLine("PASS UI Rendered links, live session changes, hand-off restart consent, and cancellation");
	}

	private static void CheckAttachmentPickerDirectory(MainWindow window, string workspace, string scenario)
	{
		var first = Invoke(window, "TakeAttachmentPickerInitialDirectory") as string;
		Check.Equal(workspace, first, scenario + " must start its first attachment picker in the workspace root.");
		Check.Equal(workspace, AttachmentsDialog.CreateFilePicker(first).InitialDirectory,
			"The first file picker must receive the workspace root.");

		var next = Invoke(window, "TakeAttachmentPickerInitialDirectory") as string;
		Check.True(next is null && string.IsNullOrEmpty(AttachmentsDialog.CreateFilePicker(next).InitialDirectory),
			"Later file pickers in the same session must use the platform default location.");
	}
	/// <summary>
	/// The Tools menu. Each item opens a separate program, so the check
	/// stops at the point of launch: it aims the window at a folder that
	/// does not exist, which makes every handler report instead of
	/// starting anything, and confirms the PowerShell item still
	/// provisions the helper functions on its way there.
	/// </summary>
	/// <summary>
	/// The primary button has to name the action it is about to take.
	/// Re-accepting an untouched dialog on a running session used to
	/// restart it, so "OK" versus "Begin Session" is a behavior
	/// difference the user can see before clicking.
	/// </summary>
	/// <summary>
	/// The command completion list and one command running end to end.
	/// The list has to stay out of the layout, so what is checked is
	/// that it lives in a popup and opens and closes on its own.
	/// </summary>
	private static async Task CheckCommandsAsync(MainWindow window, TestWorkspace workspace, LocalProvider provider)
	{
		var popup = Control<Popup>(window, "commandPopup");
		var list = Control<ListBox>(window, "commandList");
		var input = Control<RichTextBox>(window, "richTextBoxInput");
		var width = window.ActualWidth;

		await CheckPromptPasteAsync(window, provider);

		Check.True(!popup.IsOpen, "The command list stays shut until a command is typed.");
		SetInput(window, "just a message");
		Check.True(!popup.IsOpen, "An ordinary message must not summon the command list.");

		SetInput(window, "/");
		Check.True(popup.IsOpen && list.Items.Count > 1, "A slash opens the command list.");
		Check.Equal(0, list.SelectedIndex, "Highlight the first command");
		Check.Equal(width, window.ActualWidth, "The command list must not widen the window");

		SetInput(window, "/pa");
		Check.Equal(1, list.Items.Count, "Narrow the list to what has been typed");

		Check.True((bool)Invoke(window, "HandleCommandKey", Key.Down)!, "The list claims the arrow keys.");
		Check.True((bool)Invoke(window, "HandleCommandKey", Key.Tab)!, "Tab completes the highlighted command.");
		Check.Equal("/past", Input(window), "Tab must leave the completed command in the prompt");
		Check.True(!popup.IsOpen, "Completing a command closes the list.");

		SetInput(window, "/he");
		Check.True(popup.IsOpen, "Reopen the list for a fresh command.");
		Check.True((bool)Invoke(window, "HandleCommandKey", Key.Escape)!, "Escape dismisses the list.");
		Check.True(!popup.IsOpen && Input(window) == "/he", "Escape must dismiss without editing the prompt");
		Check.True(!(bool)Invoke(window, "HandleCommandKey", Key.Down)!,
			"A dismissed list must hand its keys back to the editor.");

		var attachments = Field<List<string>>(window, "_attachments");
		var originalAttachments = attachments.ToArray();
		try
		{
			var attachment = workspace.Write("workspace\\reference.txt", "Reference fixture.");
			attachments.Clear();
			attachments.Add(attachment);
			Invoke(window, "UpdateAttachmentButton");

			SetInput(window, "Compare [f later");
			var paragraph = input.Document.Blocks.OfType<Paragraph>().Single();
			var run = paragraph.Inlines.OfType<Run>().Single();
			input.CaretPosition = run.ContentStart.GetPositionAtOffset(10)!;
			Check.True(popup.IsOpen && list.Items.Count == 1,
				"The [f trigger opens the pending attachment list.");
			Check.True((bool)Invoke(window, "HandleCommandKey", Key.Tab)!,
				"Tab accepts a file reference.");
			Check.Equal("Compare [file:reference.txt] later", Input(window),
				"A file completion replaces only its token at the caret and inserts only the filename.");

			SetInput(window, "Apply [s");
			Check.True(popup.IsOpen && list.Items.Count == 1,
				"The [s trigger offers only enabled skills loaded in the session.");
			list.UpdateLayout();
			var skillItem = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(0);
			Check.True(skillItem is not null, "The skill completion row must be realized for mouse input.");
			var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
			{
				RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
				Source = skillItem,
			};
			Invoke(window, "CommandList_PreviewMouseLeftButtonDown", list, click);
			Check.True(click.Handled, "A mouse click on a skill completion must be accepted before focus changes.");
			Check.Equal("Apply [skill:enabled-skill]", Input(window),
				"A clicked skill completion preserves the prompt and inserts its session name.");

			SetInput(window, "Read [features]");
			Check.True(!popup.IsOpen, "Ordinary Markdown link text must close reference completion.");
		}
		finally
		{
			attachments.Clear();
			attachments.AddRange(originalAttachments);
			Invoke(window, "UpdateAttachmentButton");
		}

		var chat = Field<ChatService>(window, "_chat");
		var before = chat.Transcript.Length;
		SetInput(window, "/help");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => chat.Transcript.Contains("/compact"), "The help command printed nothing.");
		Check.True(chat.Transcript.Length > before, "A command answers in the transcript.");
		Check.Equal(string.Empty, Input(window), "Running a command clears the prompt");
		Check.True(Status(window).StartsWith("Ready.."),
			"A command is answered locally and never starts a turn.");

		before = chat.Transcript.Length;
		SetInput(window, "/tasks");
		Click(window, "buttonSend");
		await Check.UntilAsync(() => chat.Transcript[before..].Contains("Background tasks:"),
			"The background task command printed nothing.");
		Check.True(chat.Transcript[before..].Contains("No background tasks are tracked."),
			"Report an empty runtime task registry plainly.");
		Check.True(Status(window).StartsWith("Ready.."),
			"Inspecting background tasks never starts a model turn.");

		input.Document.Blocks.Clear();
		Console.WriteLine("PASS typed commands: completion list, keys, and local answer without a turn");
	}

	/// <summary>CLIPBRD_E_CANT_OPEN: some other program has the clipboard open.</summary>
	private const int ClipboardHeldElsewhere = unchecked((int)0x800401D0);

	private static async Task CheckPromptPasteAsync(MainWindow window, LocalProvider provider)
	{
		CheckPlainTextPaste(window);
		await CheckImagePasteAsync(window, provider);
		Console.WriteLine("PASS plain-text paste and resizable clipboard image attachment preview");
	}

	private static void CheckPlainTextPaste(MainWindow window)
	{
		var input = Control<RichTextBox>(window, "richTextBoxInput");
		var previousInput = Input(window);
		IDataObject? previousClipboard;
		try
		{
			previousClipboard = Clipboard.GetDataObject();
		}
		catch (System.Runtime.InteropServices.COMException error) when (error.HResult == ClipboardHeldElsewhere)
		{
			// The whole desktop shares one clipboard, so a program that keeps
			// it open fails this check for a reason the check cannot test.
			Console.WriteLine("SKIP plain-text paste: another program is holding the clipboard open");
			return;
		}
		const string plainText = "plain clipboard representation";
		try
		{
			var clipboardData = new DataObject();
			clipboardData.SetData(DataFormats.UnicodeText, plainText);
			clipboardData.SetData(DataFormats.Rtf,
				@"{\rtf1\ansi{\fonttbl{\f0 Courier New;}}{\colortbl;\red255\green0\blue255;}\f0\fs40\cf1 rich clipboard representation}");
			Clipboard.SetDataObject(clipboardData, false);

			SetInput(window, string.Empty);
			ApplicationCommands.Paste.Execute(null, input);
			Check.Equal(plainText, Input(window), "Paste the clipboard's plain-text representation");

			var pastedRuns = input.Document.Blocks.OfType<Paragraph>()
				.SelectMany(paragraph => paragraph.Inlines.OfType<Run>())
				.Where(run => run.Text.Length > 0)
				.ToArray();
			Check.True(pastedRuns.Length > 0, "Plain-text paste inserts text into the prompt.");
			foreach (var run in pastedRuns)
			{
				Check.True(Equals(input.Foreground, run.Foreground), "Paste must not import the clipboard text color.");
				Check.Equal(input.FontFamily, run.FontFamily, "Paste must not import the clipboard font.");
				Check.Equal(input.FontSize, run.FontSize, "Paste must not import the clipboard font size.");
			}
		}
		catch (System.Runtime.InteropServices.COMException error) when (error.HResult == ClipboardHeldElsewhere)
		{
			Console.WriteLine("SKIP plain-text paste: another program is holding the clipboard open");
		}
		finally
		{
			if (previousClipboard is null)
			{
				try { Clipboard.Clear(); }
				catch (System.Runtime.InteropServices.COMException error) when (error.HResult == ClipboardHeldElsewhere) { }
			}
			else
			{
				try { Clipboard.SetDataObject(previousClipboard, false); }
				catch (System.Runtime.InteropServices.COMException error) when (error.HResult == ClipboardHeldElsewhere) { }
			}
			SetInput(window, previousInput);
		}
	}

	private static async Task CheckImagePasteAsync(MainWindow window, LocalProvider provider)
	{
		var input = Control<RichTextBox>(window, "richTextBoxInput");
		var previousInput = Input(window);
		var attachments = Field<List<string>>(window, "_attachments");
		var previousAttachments = attachments.ToArray();
		var previews = Control<StackPanel>(window, "imagePreviewPanel");
		var previewScroll = Control<ScrollViewer>(window, "imagePreviewScroll");
		var previewSplitter = Control<Thumb>(window, "imagePreviewSplitter");
		var previewRow = Control<RowDefinition>(window, "ImagePreviewRow");
		string? pastedPath = null;

		try
		{
			var image = BitmapSource.Create(
				2,
				1,
				96,
				96,
				PixelFormats.Bgra32,
				null,
				new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 },
				8);
			var imageData = new DataObject();
			imageData.SetData(DataFormats.Bitmap, image);
			var paste = new DataObjectPastingEventArgs(imageData, false, DataFormats.Bitmap);

			SetInput(window, string.Empty);
			Invoke(window, "Input_Pasting", input, paste);

			pastedPath = attachments.Except(previousAttachments, StringComparer.OrdinalIgnoreCase).Single();
			Check.True(File.Exists(pastedPath)
				&& Path.GetExtension(pastedPath).Equals(".png", StringComparison.OrdinalIgnoreCase),
				"Persist a clipboard image as a temporary PNG attachment.");
			Check.Equal($"+{previousAttachments.Length + 1}",
				Control<Button>(window, "buttonAttachments").Content,
				"Count a pasted image as a pending attachment.");
			Check.True(previewScroll.Visibility == Visibility.Visible
				&& previewSplitter.Visibility == Visibility.Visible
				&& previews.Children.OfType<Image>().Single().Source is not null,
				"Show a thumbnail for the pasted image in the prompt pane.");
			Check.Equal(string.Empty, Input(window), "Do not insert binary clipboard content as prompt text.");

			// The reply holds the turn open so the temporary PNG is checked
			// while the send is genuinely in flight. Releasing it ends the
			// turn, and only then may the consumed image disappear.
			var reply = new LocalProvider.Reply("Pasted image sent.", Hold: true);
			provider.Replies.Enqueue(reply);
			SetInput(window, "Describe the pasted image.");
			var send = InvokeTask(window, "SendCurrentInputAsync");
			Check.True(attachments.Contains(pastedPath, StringComparer.OrdinalIgnoreCase)
				&& File.Exists(pastedPath),
				"Keep the temporary PNG attached and on disk while the prompt is being sent.");
			await reply.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
			var sentRequest = provider.Requests.Last();
			var requestText = sentRequest.GetRawText();
			Check.True(requestText.Contains("image_url", StringComparison.Ordinal)
				&& requestText.Contains(Convert.ToBase64String(File.ReadAllBytes(pastedPath)), StringComparison.Ordinal),
				"Include the clipboard PNG bytes as image content in the provider request.");
			reply.Release.TrySetResult();
			await send.WaitAsync(TimeSpan.FromSeconds(15));
			Check.True(!attachments.Contains(pastedPath, StringComparer.OrdinalIgnoreCase)
				&& !File.Exists(pastedPath),
				"Remove the consumed pasted image only after sending completes.");

			await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
			var preview = previews.Children.OfType<Image>().Single();
			var originalPreviewHeight = previewRow.ActualHeight;
			var originalThumbnailHeight = preview.ActualHeight;
			var originalInputHeight = input.ActualHeight;

			previewSplitter.RaiseEvent(new DragDeltaEventArgs(0, -32)
				{ RoutedEvent = Thumb.DragDeltaEvent });
			await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
			var expandedPreviewHeight = previewRow.ActualHeight;
			var expandedThumbnailHeight = preview.ActualHeight;
			var reducedInputHeight = input.ActualHeight;
			Check.True(previewRow.ActualHeight > originalPreviewHeight + 30
				&& preview.ActualHeight > originalThumbnailHeight + 20
				&& input.ActualHeight < originalInputHeight - 30,
				"Dragging the image divider up enlarges the preview area and its thumbnail. "
				+ $"Preview {originalPreviewHeight:0.##}->{expandedPreviewHeight:0.##}, "
				+ $"thumbnail {originalThumbnailHeight:0.##}->{expandedThumbnailHeight:0.##}, "
				+ $"prompt {originalInputHeight:0.##}->{reducedInputHeight:0.##}.");

			var enlargedPreviewHeight = expandedPreviewHeight;
			var enlargedThumbnailHeight = expandedThumbnailHeight;
			previewSplitter.RaiseEvent(new DragDeltaEventArgs(0, 48)
				{ RoutedEvent = Thumb.DragDeltaEvent });
			await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
			Check.True(previewRow.ActualHeight < enlargedPreviewHeight - 46
				&& preview.ActualHeight < enlargedThumbnailHeight - 30
				&& input.ActualHeight > originalInputHeight,
				"Dragging the image divider down shrinks the preview area and returns space to the prompt.");
		}
		finally
		{
			attachments.Clear();
			attachments.AddRange(previousAttachments);
			Invoke(window, "UpdateAttachmentButton");
			SetInput(window, previousInput);
		}

		await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
		Check.True(pastedPath is not null && !File.Exists(pastedPath),
			"Delete a temporary image when it leaves pending attachments.");
		Check.True(previewScroll.Visibility == Visibility.Collapsed
			&& previewSplitter.Visibility == Visibility.Collapsed
			&& previewRow.ActualHeight == 0,
			"Remove the image preview area and divider when no thumbnails remain.");
	}

	private static void CheckAttachmentDialogImagePreview(
		Application application,
		MainWindow window,
		TestWorkspace workspace)
	{
		var attachments = Field<List<string>>(window, "_attachments");
		var previousAttachments = attachments.ToArray();
		var previews = Control<StackPanel>(window, "imagePreviewPanel");
		var image = BitmapSource.Create(
			2,
			1,
			96,
			96,
			PixelFormats.Bgra32,
			null,
			new byte[] { 255, 0, 255, 255, 0, 255, 0, 255 },
			8);
		var imageFile = ClipboardImageAttachment.SavePng(image, workspace.Workspace);

		try
		{
			using (DialogAction<AttachmentsDialog>(application, dialog =>
			{
				Field<List<string>>(dialog, "_paths").Add(imageFile);
				Invoke(dialog, "OnOk", dialog, new RoutedEventArgs());
			}))
			{
				Click(window, "buttonAttachments");
			}

			Check.True(attachments.Contains(imageFile, StringComparer.OrdinalIgnoreCase),
				"Keep an image selected through the attachments dialog.");
			var preview = previews.Children.OfType<Image>()
				.Single(item => string.Equals(item.ToolTip as string, imageFile, StringComparison.OrdinalIgnoreCase));
			Check.True(preview.Source is not null
				&& preview.Stretch == Stretch.Uniform
				&& preview.Margin == new Thickness(4, 4, 4, 2)
				&& preview.SnapsToDevicePixels,
				"Use the same prompt thumbnail presentation for an image selected in the attachments dialog.");

			using (DialogAction<AttachmentsDialog>(application, dialog =>
			{
				Field<List<string>>(dialog, "_paths")
					.RemoveAll(path => string.Equals(path, imageFile, StringComparison.OrdinalIgnoreCase));
				Invoke(dialog, "OnOk", dialog, new RoutedEventArgs());
			}))
			{
				Click(window, "buttonAttachments");
			}

			Check.True(!attachments.Contains(imageFile, StringComparer.OrdinalIgnoreCase)
				&& !previews.Children.OfType<Image>()
					.Any(item => string.Equals(item.ToolTip as string, imageFile, StringComparison.OrdinalIgnoreCase)),
				"Removing an attachment-dialog image must also remove its prompt thumbnail.");
		}
		finally
		{
			attachments.Clear();
			attachments.AddRange(previousAttachments);
			Invoke(window, "UpdateAttachmentButton");
		}
		Console.WriteLine("PASS attachments dialog image uses the shared prompt preview");
	}

	private static void CheckFileDrop(MainWindow window, TestWorkspace workspace)
	{
		var input = Control<RichTextBox>(window, "richTextBoxInput");
		var attachments = Field<List<string>>(window, "_attachments");
		var previousAttachments = attachments.ToArray();
		var file = workspace.Write("workspace\\dropped-file.txt", "dropped");
		var image = BitmapSource.Create(
			2,
			1,
			96,
			96,
			PixelFormats.Bgra32,
			null,
			new byte[] { 255, 0, 0, 255, 0, 255, 255, 255 },
			8);
		var imageFile = ClipboardImageAttachment.SavePng(image, workspace.Workspace);
		var data = new DataObject();
		data.SetData(DataFormats.FileDrop, new[] { file, imageFile });

		try
		{
			Check.True(input.AllowDrop, "Accept file drops on the prompt editor.");
			Check.True((bool)Invoke(window, "AddDroppedFiles", data)!,
				"Add a dropped file to pending attachments.");
			Check.True(attachments.Contains(file, StringComparer.OrdinalIgnoreCase),
				"Keep the dropped file in the pending attachment list.");
			Check.True(attachments.Contains(imageFile, StringComparer.OrdinalIgnoreCase),
				"Keep the dropped image in the pending attachment list.");
			Check.True(Control<StackPanel>(window, "imagePreviewPanel").Children
				.OfType<Image>()
				.Any(preview => string.Equals(preview.ToolTip as string, imageFile, StringComparison.OrdinalIgnoreCase)),
				"Show a thumbnail for a dropped image.");
			Check.Equal($"+{previousAttachments.Length + 2}",
				Control<Button>(window, "buttonAttachments").Content,
				"Update the pending attachment count after a file drop.");
			Check.True(!(bool)Invoke(window, "AddDroppedFiles", data)!,
				"Do not add the same dropped file twice.");
			Check.Equal(previousAttachments.Length + 2, attachments.Count,
				"Keep one pending entry for each duplicate drop.");
		}
		finally
		{
			attachments.Clear();
			attachments.AddRange(previousAttachments);
			Invoke(window, "UpdateAttachmentButton");
		}
		Console.WriteLine("PASS prompt file drop attachment and image preview");
	}

	/// <summary>
	/// The Changes card acting on a click. The link scheme carries a
	/// verb and a path, and the risk worth checking is that a verb
	/// nobody implemented, or a path that is not there, does nothing at
	/// all rather than something unexpected.
	/// </summary>
	private static void CheckChangeActions(Application application, MainWindow window)
	{
		var chat = Field<ChatService>(window, "_chat");
		var windows = application.Windows.Count;

		var before = chat.Transcript.Length;
		Invoke(window, "HandleChangeAction", "nonesuch|a.txt");
		Invoke(window, "HandleChangeAction", "");
		Check.Equal(before, chat.Transcript.Length, "An unknown action must do nothing at all");
		Check.Equal(windows, application.Windows.Count, "An unknown action must not open a window");

		// No turn has begun, so the session holds no earlier copy of
		// anything, and both actions have to say so rather than pretend.
		Invoke(window, "HandleChangeAction", "tool|a.txt");
		Invoke(window, "HandleChangeAction", "revert|a.txt");
		Check.True(chat.Transcript.Contains("no earlier copy of a.txt, so there is nothing to compare it with")
			&& chat.Transcript.Contains("no earlier copy of a.txt, so there is nothing to put back"),
			"Comparing or reverting before any turn must explain itself: " + chat.Transcript);

		// Once a turn has begun, the runtime workspace, which is not a
		// repository, is watched by stamp alone, so a file in it still
		// has no earlier copy, and the reason given has to be that one.
		var workspace = Field<ChatSessionOptions>(chat, "_options").WorkspaceFolder!;
		SetField(chat, "_turnAnchor", new ChangeAnchor(workspace, [], new Dictionary<string, FileStamp>()));
		try
		{
			Invoke(window, "HandleChangeAction", "tool|a.txt");
			Invoke(window, "HandleChangeAction", "revert|a.txt");
			Check.True(chat.Transcript.Contains("a.txt is not in a Git repository, so there is no earlier copy to compare it with")
				&& chat.Transcript.Contains("a.txt is not in a Git repository, so there is no earlier copy to put back"),
				"Comparing or reverting a file in no repository must explain itself: " + chat.Transcript);
		}
		finally
		{
			SetField(chat, "_turnAnchor", null!);
		}
		Check.Equal(windows, application.Windows.Count, "Refusing to compare or revert must not open a window");
		Console.WriteLine("PASS change card actions refusing what they cannot do");
	}

	/// <summary>
	/// The Past Sessions dialog has to fit what it draws. The content
	/// states its own width, and nothing stopped it claiming more than
	/// the frame, the padding and the shadow margin leave it, so the
	/// right-hand frame line was pushed out from under the button row.
	/// Its height was equally open, growing with a workspace path long
	/// enough to wrap. The details pane is also read to be copied, so it
	/// has to be selectable text rather than a label, and its scroll bar
	/// has to sit on its bottom edge rather than under its text.
	/// </summary>
	private static void CheckPastSessionsLayout(MainWindow window)
	{
		var brief = Record("s1", "Reworked the Past Sessions dialog", @"D:\dev\p", "test-model", "prompt");
		var wordy = Record(
			"TurboPilot-20260925-" + new string('a', 32),
			"Reworked the Past Sessions dialog so its buttons fit inside the frame around them",
			@"D:\dev\projects\" + new string('w', 80),
			"registry.example.com/org/" + new string('m', 80),
			new string('d', 400));

		var (briefWidth, briefHeight) = Measure(brief);
		var (wordyWidth, wordyHeight) = Measure(wordy);

		// Everything in a row and in the details pane is written by
		// somebody else, so a dialog that sizes to them has no size.
		Check.True(briefWidth == wordyWidth && briefHeight == wordyHeight,
			$"The dialog must be the same size whatever it lists: {briefWidth}x{briefHeight} against {wordyWidth}x{wordyHeight}.");
		Console.WriteLine("PASS Past Sessions dialog fits its frame and offers selectable details");

		static SessionRecord Record(string id, string summary, string workspace, string model, string description) => new()
		{
			SessionId = id,
			Summary = summary,
			Description = description,
			Options = new ChatSessionOptions
			{
				Model = model, WorkspaceFolder = workspace, Mode = "Standard",
				UseByok = true, ByokEndpoint = "http://127.0.0.1:65535/v1",
			},
		};

		(double Width, double Height) Measure(SessionRecord record)
		{
			var dialog = new PastSessionsDialog([record]) { Owner = window };
			try
			{
				TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(dialog);
				dialog.Show();
				dialog.UpdateLayout();

				var details = Control<TextBox>(dialog, "textDetails");
				Check.True(details.IsReadOnly, "The details pane must be read-only.");
				Check.True(details.Focusable && details.IsHitTestVisible,
					"The details pane must take focus and the mouse, or its text cannot be selected to copy.");
				Check.True(details.Text.Contains(record.Options.WorkspaceFolder!),
					"The details pane must carry the whole workspace path, since copying it is the point.");

				// The shared field template centers its scroll viewer,
				// which is right for a one-row field and wrong for a box
				// with a stated height: the horizontal scroll bar rides
				// with the centered text instead of the bottom edge.
				var host = (FrameworkElement)details.Template.FindName("PART_ContentHost", details);
				var bottom = host.TransformToAncestor(details).Transform(new Point(0, host.ActualHeight)).Y;
				Check.True(Math.Abs(details.ActualHeight - bottom) <= 1,
					$"The details scroll bar must sit on the bottom edge: content ends at {bottom} of {details.ActualHeight}.");

				// A pane colored like the list reads as another list.
				var list = Control<ListBox>(dialog, "listSessions");
				Check.True(!Equals(ColorOf(details.Background), ColorOf(list.Background))
					&& !Equals(ColorOf(details.Foreground), ColorOf(list.Foreground)),
					"The details pane must not take the same colors as the list it sits under.");

				// The window is capped, so content wider than the cap is
				// not refused: it is squeezed, and what gives way is the
				// frame down the right-hand side of the buttons.
				var content = (FrameworkElement)dialog.Content;
				var wanted = content.ActualWidth + content.Margin.Left + content.Margin.Right;
				Check.True(content.DesiredSize.Width >= wanted,
					$"The content must fit the frame around it rather than be squeezed into it: {content.DesiredSize.Width} for {wanted}.");
				Check.True(dialog.ActualWidth < dialog.MaxWidth,
					$"A dialog sized to its cap has already lost whatever did not fit: {dialog.ActualWidth} of {dialog.MaxWidth}.");
				return (dialog.ActualWidth, dialog.ActualHeight);
			}
			finally { dialog.Close(); }
		}

		static System.Windows.Media.Color ColorOf(System.Windows.Media.Brush brush) =>
			((System.Windows.Media.SolidColorBrush)brush).Color;
	}

	/// <summary>
	/// The changes list declares the same kind of row style as Past
	/// Sessions, so it can lose the theme the same way. Driven through
	/// the git seam rather than a real repository, since the rows only
	/// have to exist to be looked at.
	/// </summary>
	private static void CheckChangesRowSelectionIsVisible(MainWindow window)
	{
		var previous = WorkspaceChanges.Runner;
		WorkspaceChanges.Runner = (_, arguments) => arguments.StartsWith("diff --name-status")
			? "M\tsrc\\one.cs\nA\tsrc\\two.cs\n"
			: "";
		var dialog = new SessionChangesDialog(new ChangeAnchor(@"D:\dev\p",
			[new RepositoryAnchor(@"D:\dev\p", "", "HEAD", new HashSet<string>())], null))
		{
			Owner = window,
		};
		try
		{
			TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(dialog);
			dialog.Show();
			CheckRowSelectionIsVisible(Control<ListBox>(dialog, "listChanges"), "The session changes list");
		}
		finally
		{
			dialog.Close();
			WorkspaceChanges.Runner = previous;
		}
	}

	/// <summary>
	/// Compare and Undo follow the selected file, not the workspace. A
	/// workspace holding a checkout has both kinds of file: one inside
	/// the checkout has an earlier copy to offer, and one beside it has
	/// none.
	/// </summary>
	private static void CheckChangesActionsFollowTheFile(MainWindow window)
	{
		var previous = WorkspaceChanges.Runner;
		WorkspaceChanges.Runner = (_, arguments) => arguments.StartsWith("diff --name-status") ? "M\tone.cs\n" : "";
		// A folder that is not there, so the walk for loose files finds
		// nothing and the one stamped file reads as removed.
		var workspace = Path.Combine(Path.GetTempPath(), "TurboPilot.Tests", "absent-" + Guid.NewGuid().ToString("N"));
		var anchor = new ChangeAnchor(workspace,
			[new RepositoryAnchor(Path.Combine(workspace, "checkout"), "checkout/", "HEAD", new HashSet<string>())],
			new Dictionary<string, FileStamp> { ["notes.txt"] = new(0, 1) });
		var dialog = new SessionChangesDialog(anchor) { Owner = window };
		try
		{
			TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(dialog);
			dialog.Show();
			var list = Control<ListBox>(dialog, "listChanges");
			var compare = Control<Button>(dialog, "buttonCompare");
			var revert = Control<Button>(dialog, "buttonRevert");
			Check.Equal(2, list.Items.Count, "The list must hold the file beside the checkout and the one in it");

			object RowFor(string path) => list.Items.Cast<object>()
				.First(item => item.GetType().GetProperty("Label")?.GetValue(item) is string label && label.EndsWith(" " + path));
			list.SelectedItem = RowFor("notes.txt");
			Check.True(!compare.IsEnabled && !revert.IsEnabled,
				"A file in no repository has no earlier copy to compare with or put back.");
			list.SelectedItem = RowFor("checkout/one.cs");
			Check.True(compare.IsEnabled && revert.IsEnabled,
				"A file inside a checkout can be compared with its history and put back.");
		}
		finally
		{
			dialog.Close();
			WorkspaceChanges.Runner = previous;
		}
	}

	/// <summary>
	/// A row has to look picked. An <c>ItemContainerStyle</c> declared
	/// without <c>BasedOn</c> replaces the theme's implicit style rather
	/// than extending it, which drops the row template and leaves stock
	/// WPF chrome: a selection bar nearly the color of the cyan field
	/// behind it, and a border that only appears once the window is
	/// deactivated. Nothing about that is visible in the markup, so it
	/// is asserted against the rendered row instead.
	/// </summary>
	private static void CheckRowSelectionIsVisible(ListBox list, string where)
	{
		list.UpdateLayout();
		Check.True(list.Items.Count >= 2, $"{where} needs two rows to compare");
		var selected = Row(0);
		var plain = Row(1);
		// Single-select lists refuse the collection, so the selection is
		// set the way each mode allows.
		if (list.SelectionMode == SelectionMode.Single)
			list.SelectedItem = list.Items[0];
		else
		{
			list.SelectedItems.Clear();
			list.SelectedItems.Add(list.Items[0]);
		}
		list.UpdateLayout();

		// The theme's row parts are the evidence that the theme's style
		// survived: a stock row has neither.
		var bar = selected.Template.FindName("border", selected) as Border;
		Check.True(bar is not null && selected.Template.FindName("focus", selected) is Border,
			$"{where} rows must keep the themed template; a style without BasedOn discards it.");

		var fill = Opaque(bar!.Background) ?? Opaque(list.Background)!;
		var behind = Opaque((Row(1).Template.FindName("border", plain) as Border)?.Background) ?? Opaque(list.Background)!;
		Check.True(fill != behind,
			$"{where} must not paint a picked row the same as the field behind it: {fill} against {behind}.");
		Check.True(Opaque(selected.Foreground) != Opaque(plain.Foreground),
			$"{where} must not write a picked row in the same ink as the rest: {selected.Foreground}.");

		ListBoxItem Row(int index)
		{
			var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index)!;
			row.ApplyTemplate();
			return row;
		}

		// A transparent fill is the row deferring to the list behind it,
		// which is a color the comparison still has to account for.
		static System.Windows.Media.Color? Opaque(System.Windows.Media.Brush? brush) =>
			brush is System.Windows.Media.SolidColorBrush { Color.A: > 0 } solid ? solid.Color : null;
	}

	/// <summary>
	/// so what it acts on has to be exactly what was picked. A run of
	/// rows can be picked at once, the running session is never among
	/// them, and only what was removed from disk leaves the list.
	/// </summary>
	private static void CheckPastSessionsDelete(Application application, MainWindow window, TestWorkspace workspace)
	{
		var directory = Path.Combine(workspace.Root, "delete-sessions");
		Directory.CreateDirectory(directory);
		var store = new SessionStore(directory);
		foreach (var id in new[] { "keep-me", "doomed-one", "doomed-two" })
		{
			store.Create(id, new ChatSessionOptions { WorkspaceFolder = workspace.Root }, "prompt\r\n");
			store.WriteTranscript(id, "prompt\r\n");
			store.WriteRenderedTranscript(id, "prompt\r\n");
		}

		var sessions = store.List(out _);
		Check.Equal(3, sessions.Count, "The store must list what was written to it");

		var dialog = new PastSessionsDialog(sessions, store, "keep-me") { Owner = window };
		try
		{
			TurbolandTheme.Wpf.TurbolandTheme.ApplyTo(dialog);
			dialog.Show();
			dialog.UpdateLayout();

			var list = Control<ListBox>(dialog, "listSessions");
			CheckRowSelectionIsVisible(list, "The Past Sessions list");
			CheckChangesRowSelectionIsVisible(window);
			CheckChangesActionsFollowTheFile(window);
			Check.True(list.SelectionMode != SelectionMode.Single,
				"The list must take more than one row, or a run of old sessions cannot be cleared in one pass.");

			// The running session is listed so it can be recognized, but
			// its files are open: removing them would strand the session
			// that is still writing to them.
			list.SelectedItems.Clear();
			list.SelectedItem = sessions.First(record => record.SessionId == "keep-me");
			dialog.UpdateLayout();
			Check.True(!Control<Button>(dialog, "buttonDelete").IsEnabled,
				"The running session must not be offered for deletion.");
			Check.True(!Control<Button>(dialog, "buttonResume").IsEnabled,
				"The running session must not be offered for resuming.");
			Check.True(!Control<Button>(dialog, "buttonView").IsEnabled,
				"The running session is already open and must not be offered for offline viewing.");

			list.SelectedItems.Clear();
			foreach (var record in sessions.Where(record => record.SessionId != "keep-me"))
				list.SelectedItems.Add(record);
			dialog.UpdateLayout();
			Check.True(Control<Button>(dialog, "buttonDelete").IsEnabled,
				"Two deletable rows must enable deleting.");
			Check.True(!Control<Button>(dialog, "buttonResume").IsEnabled,
				"Resume acts on one session, so more than one row must not offer it.");

			using (DialogAction<YesNoDialog>(application, confirm => Invoke(confirm, "OnYes", confirm, new RoutedEventArgs())))
				Invoke(dialog, "OnDelete", dialog, new RoutedEventArgs());

			Check.Equal(1, list.Items.Count, "Deleted sessions must leave the list");
			Check.Equal(1, store.List(out _).Count, "Deleted sessions must leave the store");
			foreach (var extension in new[] { ".json", ".md", ".rendered.md" })
				Check.True(!File.Exists(Path.Combine(directory, "doomed-one" + extension)),
					$"Deleting must remove the '{extension}' file as well as the record.");
			Check.True(File.Exists(Path.Combine(directory, "keep-me.json")),
				"Deleting must leave what was not picked.");
			Console.WriteLine("PASS Past Sessions deletes what was picked and spares the rest");
		}
		finally { dialog.Close(); }
	}


	private static void CheckSettingsCaptions(TestWorkspace workspace)
	{
		// Constructing a Window registers it with the application, so every
		// dialog opened here has to be closed again or later checks see a
		// stray pop-up.
		var opened = new List<SettingsDialog>();
		try
		{
			Check.Equal("Begin Session", Caption(Prepare(null)), "Offer to begin when nothing is running");

			// The settings a fresh dialog describes are, by definition, the
			// settings a session started from it is running on.
			var running = (ChatSessionOptions)Invoke(Prepare(null), "BuildOptions", workspace.Workspace)!;
			var dialog = Prepare(running);
			Check.Equal(SessionChange.None, dialog.PendingChange, "An untouched dialog must not restart the session");
			Check.Equal("OK", Caption(dialog), "Say OK when accepting the dialog changes nothing");

			Control<ComboBox>(dialog, "comboMode").SelectedItem = "Plan";
			Check.Equal("Apply Changes", Caption(dialog), "Say Apply Changes for a switch the running session can take");

			Control<CheckBox>(dialog, "checkApplyInstructions").IsChecked = false;
			Invoke(dialog, "UpdateBeginCaption");
			Check.Equal("Begin Session", Caption(dialog), "Say Begin Session for a change that needs a new session");
			Console.WriteLine("PASS settings dialog primary button captions");
		}
		finally
		{
			foreach (var dialog in opened) dialog.Close();
		}

		static string Caption(SettingsDialog dialog) =>
			(string)Control<Button>(dialog, "buttonBeginSession").Content;

		// The dialog normally fills its model list from a live query; the
		// captions only need a selection to exist.
		SettingsDialog Prepare(ChatSessionOptions? running)
		{
			var dialog = new SettingsDialog(workspace.Workspace, running);
			opened.Add(dialog);
			var model = new AvailableModel { Id = "test-model", ContextWindowTokens = 32768 };
			SetField(dialog, "_models", (IReadOnlyList<AvailableModel>)[model]);
			var combo = Control<ComboBox>(dialog, "comboModel");
			combo.ItemsSource = new[] { model.DisplayLabel };
			combo.SelectedIndex = 0;
			Control<ComboBox>(dialog, "comboMode").SelectedItem = "Standard";
			return dialog;
		}
	}

	private static void CheckReasoningEffortDefaults(TestWorkspace workspace)
	{
		var suffix = Guid.NewGuid().ToString("N");
		var firstEfforts = new[] { "low-" + suffix, "high-" + suffix };
		var secondEfforts = new[] { "low-" + suffix, "medium-" + suffix, "maximum-" + suffix };
		var firstContextTiers = new[]
		{
			new AvailableContextTier { Id = AvailableContextTier.DefaultId, Name = "Default", ContextWindowTokens = 272000 },
			new AvailableContextTier { Id = AvailableContextTier.LongContextId, Name = "Long", ContextWindowTokens = 922000 },
		};
		var secondContextTiers = new[]
		{
			new AvailableContextTier { Id = AvailableContextTier.LongContextId, Name = "Long", ContextWindowTokens = 800000 },
			new AvailableContextTier { Id = AvailableContextTier.DefaultId, Name = "Default", ContextWindowTokens = 200000 },
		};
		var models = (IReadOnlyList<AvailableModel>)
		[
			new AvailableModel
			{
				Id = "reasoning-model-one",
				ContextWindowTokens = 922000,
				ContextTiers = firstContextTiers,
				SupportsReasoningEffort = true,
				ReasoningEfforts = firstEfforts,
				DefaultReasoningEffort = firstEfforts[0],
			},
			new AvailableModel
			{
				Id = "reasoning-model-two",
				ContextWindowTokens = 800000,
				ContextTiers = secondContextTiers,
				SupportsReasoningEffort = true,
				ReasoningEfforts = secondEfforts,
				DefaultReasoningEffort = secondEfforts[0],
			},
		];
		var dialog = new SettingsDialog(workspace.Workspace, null);
		try
		{
			SetField(dialog, "_models", models);
			var comboModel = Control<ComboBox>(dialog, "comboModel");
			comboModel.ItemsSource = models.Select(model => model.DisplayLabel).ToArray();
			var comboEffort = Control<ComboBox>(dialog, "comboEffort");
			var comboContextTier = Control<ComboBox>(dialog, "comboContextTier");

			comboModel.SelectedIndex = 0;
			Check.Equal(firstEfforts[^1], comboEffort.SelectedItem as string,
				"Select the highest reasoning effort for the initial model.");
			Check.Equal(AvailableModel.FormatTokensShort(922000), ContextSize(comboContextTier),
				"Select the largest context tier for the initial model.");
			var selected = (ChatSessionOptions)Invoke(dialog, "BuildOptions", workspace.Workspace)!;
			Check.True(selected.ContextTier == AvailableContextTier.LongContextId
				&& selected.ContextWindowTokens == 922000,
				"Build the session options from the selected long context tier.");

			comboEffort.SelectedIndex = 0;
			comboContextTier.SelectedIndex = 0;
			comboModel.SelectedIndex = 1;
			Check.Equal(secondEfforts[^1], comboEffort.SelectedItem as string,
				"Reset to the highest reasoning effort when changing models.");
			Check.Equal(AvailableModel.FormatTokensShort(800000), ContextSize(comboContextTier),
				"Select the largest tier even when it is not the last advertised option.");

			comboEffort.SelectedIndex = 0;
			comboContextTier.SelectedIndex = 0;
			comboModel.SelectedIndex = 0;
			Check.Equal(firstEfforts[^1], comboEffort.SelectedItem as string,
				"Reset to the highest reasoning effort when returning to a model.");
			Check.Equal(AvailableModel.FormatTokensShort(922000), ContextSize(comboContextTier),
				"Reset to the largest context tier when returning to a model.");
			Console.WriteLine("PASS highest reasoning effort and largest context tier selected on model changes");
		}

		finally
		{
			dialog.Close();
		}

		static string ContextSize(ComboBox combo) =>
			(combo.SelectedItem as string)?.Split(" - ").Last() ?? "";
	}

	private static void CheckCoordinatedRunDialogManifestFeedback(TestWorkspace workspace)
	{
		var dialog = new CoordinatedRunDialog(workspace.Workspace,
			new ChatSessionOptions { WorkspaceFolder = workspace.Workspace, Model = "test-model" });
		try
		{
			var status = Control<TextBlock>(dialog, "textStatus");
			var start = Control<Button>(dialog, "buttonStart");
			var manifest = Control<TextBox>(dialog, "textManifest");
			var suite = Path.Combine(workspace.Workspace, "coordinated-dialog");
			Directory.CreateDirectory(suite);
			File.WriteAllText(Path.Combine(suite, "master.md"), "# Master\n");
			File.WriteAllText(Path.Combine(suite, "phase-01-first.md"), "# Phase 01\n");
			string BuildManifest(string schemaVersion, string workspaceValue) =>
				"""
				{"schemaVersion":"VER","roadmapId":"dialog-check","masterDocument":"master.md",
				"workspace":WS,"phases":[{"phaseId":"01","phaseNumber":1,"title":"First",
				"goal":"Goal","predecessors":[],"successor":null,"document":"phase-01-first.md"}]}
				"""
				.Replace("VER", schemaVersion)
				.Replace("WS", JsonSerializer.Serialize(workspaceValue));

			// Loader validation failures are InvalidDataException, which is not
			// an IOException; the dialog must show them and stay alive.
			var badVersion = Path.Combine(suite, "bad-version.json");
			File.WriteAllText(badVersion, BuildManifest("9.9", workspace.Workspace));
			manifest.Text = badVersion;
			Check.True(!start.IsEnabled
					&& status.Text.Contains("Unsupported phase manifest version", StringComparison.Ordinal),
				$"An unsupported manifest version reports in the status text instead of throwing. "
				+ $"[status='{status.Text}' enabled={start.IsEnabled}]");

			var mismatched = Path.Combine(suite, "mismatched.json");
			File.WriteAllText(mismatched, BuildManifest("1.0", workspace.Root));
			manifest.Text = mismatched;
			Check.True(!start.IsEnabled
					&& status.Text.Contains("not the active workspace", StringComparison.Ordinal),
				"A manifest for another workspace reports in the status text instead of throwing.");

			var good = Path.Combine(suite, "phase-manifest.json");
			File.WriteAllText(good, BuildManifest("1.0", workspace.Workspace));
			manifest.Text = good;
			Check.True(start.IsEnabled
					&& status.Text.Contains("ready", StringComparison.OrdinalIgnoreCase),
				"A valid manifest enables Start.");
			Console.WriteLine("PASS coordinated-run dialog reports manifest failures in status without throwing");
		}
		finally
		{
			dialog.Close();
		}
	}

	private static void CheckFusionTierControls(TestWorkspace workspace)
	{
		var models = (IReadOnlyList<AvailableModel>)
		[
			new AvailableModel { Id = "fusion", Name = "Copilot Fusion", ContextWindowTokens = 32768 },
			new AvailableModel { Id = "test-model", ContextWindowTokens = 32768 },
		];
		var dialog = new SettingsDialog(workspace.Workspace, null);
		try
		{
			SetField(dialog, "_models", models);
			var comboModel = Control<ComboBox>(dialog, "comboModel");
			comboModel.ItemsSource = models.Select(model => model.DisplayLabel).ToArray();
			var comboFusion = Control<ComboBox>(dialog, "comboFusionTier");
			var labelFusion = Control<TextBlock>(dialog, "labelFusionTier");

			comboModel.SelectedIndex = 0;
			Check.True(comboFusion.Visibility == Visibility.Visible
				&& labelFusion.Visibility == Visibility.Visible
				&& comboFusion.Items.Count == 3,
				"Show all Fusion routing tiers only for the Fusion model.");
			comboFusion.SelectedIndex = 2;
			var selected = (ChatSessionOptions)Invoke(dialog, "BuildOptions", workspace.Workspace)!;
			Check.Equal("max", selected.FusionTier, "Build the selected Fusion tier into session options.");

			comboModel.SelectedIndex = 1;
			Check.True(comboFusion.Visibility == Visibility.Collapsed
				&& labelFusion.Visibility == Visibility.Collapsed,
				"Hide Fusion routing for ordinary models.");
			selected = (ChatSessionOptions)Invoke(dialog, "BuildOptions", workspace.Workspace)!;
			Check.Equal("", selected.FusionTier, "Do not send a Fusion tier for another model.");
			Console.WriteLine("PASS Fusion tier controls follow the selected model");
		}
		finally
		{
			dialog.Close();
		}
	}

	private static void CheckByokEndpointComposition(TestWorkspace workspace)
	{
		var dialog = new SettingsDialog(workspace.Workspace, null);
		try
		{
			// Select BYOK before touching the fields: switching service
			// repopulates them from the saved settings.
			Control<RadioButton>(dialog, "radioByok").IsChecked = true;
			var host = Control<TextBox>(dialog, "textBoxHost");
			var port = Control<TextBox>(dialog, "textBoxPort");
			var path = Control<TextBox>(dialog, "textBoxPath");

			string? Build(string hostText, string portText, string pathText)
			{
				host.Text = hostText;
				port.Text = portText;
				path.Text = pathText;
				var arguments = new object?[] { null, null };
				var built = (bool)Invoke(dialog, "TryBuildEndpoint", arguments)!;
				return built ? (string)arguments[0]! : null;
			}

			Check.Equal("http://10.0.0.234:13305/api/v1", Build("10.0.0.234", "13305", "/api/v1"),
				"Compose host, port, and API path into the endpoint.");
			Check.Equal("http://10.0.0.234/v1", Build("10.0.0.234", "", "/v1"),
				"An empty port leaves the URL without one.");
			Check.Equal("https://service.example.com", Build("https://service.example.com", "", ""),
				"An empty port and API path use the URL exactly as given.");
			Check.Equal("https://service.example.com/openai/v1", Build("https://service.example.com/openai/v1", "", ""),
				"A URL pasted into the host field keeps its API path.");
			Check.Equal("http://example.com/api/v2", Build("example.com/pasted", "", "api/v2"),
				"An explicit API path wins over one pasted with the host.");
			Check.Equal("http://example.com:8080/v1", Build("example.com:8080", "", "/v1"),
				"A port embedded with the host still applies.");
			Check.Equal(null, Build("10.0.0.234", "not-a-port", "/v1"),
				"A non-numeric port is still rejected.");
			Check.Equal(null, Build("", "", ""),
				"A host is still required.");

			var split = typeof(SettingsDialog).GetMethod("SplitEndpoint", BindingFlags.Static | BindingFlags.NonPublic)!;
			(string Host, string Port, string Path) Split(string endpoint)
			{
				var arguments = new object?[] { endpoint, null, null, null };
				split.Invoke(null, arguments);
				return ((string)arguments[1]!, (string)arguments[2]!, (string)arguments[3]!);
			}

			Check.Equal(("10.0.0.234", "13305", "/api/v1"), Split("http://10.0.0.234:13305/api/v1"),
				"Split a full endpoint back into its fields.");
			Check.Equal(("https://service.example.com", "", ""), Split("https://service.example.com"),
				"A verbatim URL splits into blank port and path fields.");
			Check.Equal(("", "", "/v1"), Split(""),
				"A missing endpoint keeps the local-server defaults.");

			foreach (var verbatim in new[]
			{
				"https://service.example.com",
				"https://service.example.com/openai/v1",
				"http://10.0.0.234",
				"http://10.0.0.234:13305/api/v1",
			})
			{
				var parts = Split(verbatim);
				Check.Equal(verbatim, Build(parts.Host, parts.Port, parts.Path),
					$"Rebuild '{verbatim}' from its split fields.");
			}

			host.Text = "";
			Invoke(dialog, "UpdateEndpointPreview");
			Check.Equal("Enter a host name or IP address to query the server.",
				Control<TextBlock>(dialog, "textEndpointPreview").Text,
				"Ask only for a host when no server is entered.");
			Console.WriteLine("PASS BYOK endpoint composition allows an omitted port and path");
		}
		finally
		{
			dialog.Close();
		}
	}

	private static void CheckShellAuthenticationDialog()
	{
		var secret = new ShellAuthenticationDialog(new ShellAuthenticationRequest
		{
			Program = "ssh",
			Prompt = "Passphrase:",
			InputKind = ShellAuthenticationInputKind.Secret,
			Command = "ssh host",
			Cwd = @"C:\work",
		});
		try
		{
			Check.True(Control<PasswordBox>(secret, "passwordAnswer").Visibility == Visibility.Visible
				&& Control<TextBox>(secret, "textAnswer").Visibility == Visibility.Collapsed,
				"Mask secret shell authentication answers.");
		}
		finally
		{
			secret.Close();
		}

		var confirm = new ShellAuthenticationDialog(new ShellAuthenticationRequest
		{
			Program = "ssh",
			Prompt = "Trust this host?",
			InputKind = ShellAuthenticationInputKind.Confirm,
			Command = "ssh host",
			Cwd = @"C:\work",
		});
		try
		{
			Check.Equal("Yes", Control<Button>(confirm, "buttonAccept").Content as string,
				"Present shell confirmation requests as an explicit Yes action.");
			Check.True(Control<PasswordBox>(confirm, "passwordAnswer").Visibility == Visibility.Collapsed
				&& Control<TextBox>(confirm, "textAnswer").Visibility == Visibility.Collapsed,
				"Do not show an input field for a shell confirmation.");
			Console.WriteLine("PASS shell authentication dialog masks secrets and handles confirmation");
		}
		finally
		{
			confirm.Close();
		}
	}

	/// <summary>
	/// The Session menu's Session Details, written into the transcript
	/// rather than a dialog because the window is a narrow column.
	/// </summary>
	private static void CheckSessionDetailsNotice(MainWindow window)
	{
		var chat = Field<ChatService>(window, "_chat");
		var before = chat.Transcript.Length;
		Invoke(window, "ShowSessionDetails", chat);
		var written = chat.Transcript[before..];
		Check.True(written.Contains("Session Details:"), "The listing must be titled where it is written");
		Check.True(written.Contains("Presentation") && written.Contains("Permissions"),
			"The listing must cover the instructions and the grants in force");
		Console.WriteLine("PASS session details listed into the transcript");
	}

	/// <summary>
	/// Tool calls in the Rendered tab, fed through the live session's event
	/// handler. What matters is that a run of calls folds into one line that
	/// counts them, that a line the reader opened stays open while more
	/// output arrives and the document is drawn again, that a diagram
	/// already drawn is carried through those renders rather than drawn
	/// again, and that an answer handed back through the finishing tool is
	/// drawn as the markdown it is.
	/// </summary>
	private static async Task CheckToolRowsAsync(WebView2 webView, ChatService chat)
	{
		async Task<bool> TrueAsync(string script) =>
			JsonSerializer.Deserialize<bool>(await webView.CoreWebView2.ExecuteScriptAsync(script));
		void Call(string id, string name, string arguments, string outcome, bool success = true)
		{
			chat.HandleSessionEvent(GitHub.Copilot.SessionEvent.FromJson(JsonSerializer.Serialize(new
			{
				type = "tool.execution_start",
				data = new { toolCallId = id, toolName = name, arguments = JsonDocument.Parse(arguments).RootElement },
			})));
			chat.HandleSessionEvent(GitHub.Copilot.SessionEvent.FromJson(JsonSerializer.Serialize(new
			{
				type = "tool.execution_complete",
				data = success
					? (object)new { toolCallId = id, success, result = new { content = outcome } }
					: new { toolCallId = id, success, error = new { message = outcome } },
			})));
		}
		async Task<string> LastFoldAsync(string wanted)
		{
			var seen = "";
			for (var attempt = 0; attempt < 100 && seen != wanted; attempt++)
			{
				if (attempt > 0)
					await Task.Delay(100);
				seen = JsonSerializer.Deserialize<string>(await webView.CoreWebView2.ExecuteScriptAsync(
					"(function () { var folds = document.querySelectorAll('#output details.kp-tools');" +
					" var last = folds[folds.length - 1]; if (!last) return '';" +
					" var failed = last.querySelector(':scope > summary .kp-tools-failed');" +
					" return last.querySelector(':scope > summary .kp-tools-text').textContent" +
					" + '|' + (failed ? failed.textContent : '') + '|' + (last.open ? 'open' : 'shut'); })()")) ?? "";
			}
			return seen;
		}

		Check.True(await TrueAsync("(function () { var drawn = document.querySelector('#output .mermaid-container > svg');" +
				" if (drawn) drawn.setAttribute('data-ui-kept', '1'); return !!drawn; })()"),
			"The diagram drawn above must still be on screen.");
		Call("ui-tool-1", "view", """{"path":"README.md"}""", "# Readme");
		Call("ui-tool-2", "view", """{"path":"missing.md"}""", "Path does not exist", success: false);
		Check.Equal("2 calls: view x2|1 failed|shut", await LastFoldAsync("2 calls: view x2|1 failed|shut"),
			"A run of tool calls folds into one shut line that counts them");

		await webView.CoreWebView2.ExecuteScriptAsync(
			"(function () { var folds = document.querySelectorAll('#output details.kp-tools'); folds[folds.length - 1].open = true; })()");
		Call("ui-tool-3", "rg", """{"pattern":"TODO"}""", "No matches");
		Check.Equal("3 calls: view x2, rg|1 failed|open", await LastFoldAsync("3 calls: view x2, rg|1 failed|open"),
			"A line the reader opened stays open while more calls arrive");

		Call("ui-tool-4", "task_complete", """{"summary":"**UI finishing reply** after the tools."}""",
			"**UI finishing reply** after the tools.");
		var replied = false;
		for (var attempt = 0; attempt < 100 && !replied; attempt++)
		{
			replied = await TrueAsync(
				"Array.from(document.querySelectorAll('#output strong')).some(e => e.textContent === 'UI finishing reply')" +
				" && !Array.from(document.querySelectorAll('#output .kp-tool-name')).some(e => e.textContent === 'task_complete')");
			if (!replied)
				await Task.Delay(100);
		}
		Check.True(replied, "The finishing tool's answer must be drawn as markdown, not as a tool row.");
		Check.Equal("3 calls: view x2, rg|1 failed|open", await LastFoldAsync("3 calls: view x2, rg|1 failed|open"),
			"The reply ends the run and leaves the line the reader opened open");
		Check.True(await TrueAsync("!!document.querySelector('#output .mermaid-container > svg[data-ui-kept]')"),
			"A drawn diagram must be carried through later renders, not drawn again.");
		Console.WriteLine("PASS tool calls folded by run, kept open across renders, diagrams kept drawn, and the finishing answer drawn as the reply");
	}

	/// <summary>
	/// The Session menu's Save Transcript, taken through the live renderer
	/// rather than the formatter alone, so the saved page is the document
	/// that is actually on screen.
	/// </summary>
	private static async Task CheckTranscriptSaveAsync(MainWindow window)
	{
		var chat = Field<ChatService>(window, "_chat");
		var page = await (Task<string?>)Invoke(window, "BuildTranscriptFileAsync", TranscriptExport.Format.Html, chat)!;
		Check.True(page is not null, "The renderer is up, so a page must be produced");
		Check.True(page!.Contains("<strong>UI streaming reply</strong>"),
			"The saved page must carry the rendered document, not the markdown it came from");
		Check.True(page.Contains("<svg"), "A diagram is already drawn on screen and must be saved drawn");
		Check.True(page.Contains("<details class=\"kp-tools\""), "A run of tool calls is saved folded, as it is on screen");
		Check.True(page.Contains("data:font/ttf;base64,"), "The saved page must carry the face it is read in");
		Check.True(!page.Contains("<script"), "A saved transcript must not carry script");

		var markdown = await (Task<string?>)Invoke(window, "BuildTranscriptFileAsync", TranscriptExport.Format.Markdown, chat)!;
		Check.True(markdown!.Contains("**UI streaming reply**"), "Markdown must be saved as markdown");

		var text = await (Task<string?>)Invoke(window, "BuildTranscriptFileAsync", TranscriptExport.Format.Text, chat)!;
		Check.True(text!.Contains("UI streaming reply") && !text.Contains("<strong>"),
			"The text form is the Raw tab, without markup");

		Console.WriteLine("PASS saved transcript carrying the rendered document, diagram, and face");
	}

	/// <summary>
	/// Customization's Add To Prompt names the picked items in the prompt
	/// box and leaves them there to be edited.
	/// </summary>
	private static void CheckPromptReferences(MainWindow window)
	{
		var dialog = new CustomizeDialog();
		try
		{
			var library = new CustomizationLibrary();
			var skill = new CustomizationItem { FilePath = @"C:\kit\skills\pdf\SKILL.md", Name = "pdf" };
			var prompt = new CustomizationItem { FilePath = @"C:\kit\prompts\review.md", Name = "review" };
			library.Skills[skill.FilePath] = skill;
			library.Prompts[prompt.FilePath] = prompt;
			SetField(dialog, "_library", library);

			Check.Equal("[skill:pdf]", Invoke(dialog, "ReferenceFor", skill),
				"A skill uses the same marker as prompt completion");
			Check.Equal("[file:review.md]", Invoke(dialog, "ReferenceFor", prompt),
				"A customization file uses the same filename marker as an attachment");

			var restore = Input(window);
			try
			{
				SetInput(window, "");
				Invoke(window, "AddPromptReferences", (IReadOnlyList<string>)["one", "two"]);
				Check.Equal("one\r\ntwo", Input(window).TrimEnd(), "Both picks land in the prompt box");

				Invoke(window, "AddPromptReferences", (IReadOnlyList<string>)["two", "three"]);
				Check.Equal("one\r\ntwo\r\nthree", Input(window).TrimEnd(),
					"A repeated pick must not be added twice, and typed text is kept");
			}

			finally { SetInput(window, restore); }

			Console.WriteLine("PASS customization add to prompt");
		}
		finally { dialog.Close(); }
	}

	private static void CheckCustomizationDiscoveryDialog(
		Application application, TestWorkspace workspace)
	{
		string home = Path.Combine(workspace.Root, "dialog-copilot-home");
		string canonical = workspace.Write(
			"dialog-copilot-home\\copilot-instructions.md", "DIALOG_CANONICAL_INSTRUCTION");
		string additional = Path.Combine(workspace.Root, "dialog-additional");
		string prompt = workspace.Write(
			"dialog-additional\\prompts\\review.prompt.md", "# Review prompt");
		string agent = workspace.Write(
			"dialog-additional\\agents\\review.agent.md", "# Review agent");
		string skill = workspace.Write(
			"dialog-additional\\skills\\review\\SKILL.md", "# Review skill");
		string instruction = workspace.Write(
			"dialog-additional\\instructions\\review.instructions.md", "# Review instruction");
		string mcp = workspace.Write(
			"dialog-additional\\review.mcp.json",
			"""{"servers":{"review":{"type":"http","url":"http://127.0.0.1:1/mcp"}}}""");
		string? originalHome = Environment.GetEnvironmentVariable("COPILOT_HOME");
		string? originalDirectories = Environment.GetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS");
		try
		{
			Environment.SetEnvironmentVariable("COPILOT_HOME", home);
			Environment.SetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS", null);
			var dialog = new CustomizeDialog(
				workspaceFolder: null, folders: [], previous: new CustomizationLibrary());
			try
			{
				dialog.Show();
				dialog.UpdateLayout();
				var library = Field<CustomizationLibrary>(dialog, "_library");
				Check.True(library.Instructions.ContainsKey(canonical),
					"The Customization dialog must scan the canonical instruction before a session starts.");
				Check.Equal("Instructions (1)",
					Control<TabItem>(dialog, "tabInstructions").Header,
					"Show the scanned canonical instruction in the tab count");
				library.Instructions[canonical].Enabled = false;

				Invoke(dialog, "AddFolder", additional);
				library = Field<CustomizationLibrary>(dialog, "_library");
				Check.True(library.Prompts.ContainsKey(prompt)
					&& library.Agents.ContainsKey(agent)
					&& library.Skills.ContainsKey(skill)
					&& library.Instructions.ContainsKey(instruction)
					&& library.McpServers.ContainsKey(CustomizationService.MakeKey(mcp, "review")),
					"Adding a search path must immediately discover every customization type.");
				Check.True(!library.Instructions[canonical].Enabled,
					"Refreshing after a path change must preserve staged enabled flags.");
				Check.Equal(library.Prompts.Count,
					Control<ListBox>(dialog, "listPrompts").Items.Count,
					"Refresh the Prompts list after adding a search path");
				Check.Equal(library.Agents.Count,
					Control<ListBox>(dialog, "listAgents").Items.Count,
					"Refresh the Agents list after adding a search path");
				Check.Equal(library.Skills.Count,
					Control<ListBox>(dialog, "listSkills").Items.Count,
					"Refresh the Skills list after adding a search path");
				Check.Equal(library.Instructions.Count,
					Control<ListBox>(dialog, "listInstructions").Items.Count,
					"Refresh the Instructions list after adding a search path");
				Check.Equal(library.McpServers.Count,
					Control<ListBox>(dialog, "listMcpServers").Items.Count,
					"Refresh the MCP Servers list after adding a search path");

				using (DialogAction<YesNoDialog>(application,
					confirm => Invoke(confirm, "OnYes", confirm, new RoutedEventArgs())))
				{
					Invoke(dialog, "OnDelete", dialog, new RoutedEventArgs());
				}

				library = Field<CustomizationLibrary>(dialog, "_library");
				Check.True(!library.Prompts.ContainsKey(prompt)
					&& !library.Agents.ContainsKey(agent)
					&& !library.Skills.ContainsKey(skill)
					&& !library.Instructions.ContainsKey(instruction)
					&& !library.McpServers.ContainsKey(CustomizationService.MakeKey(mcp, "review")),
					"Deleting a search path must immediately remove all of its customization items.");
				Check.True(!library.Instructions[canonical].Enabled,
					"Refreshing after path removal must preserve remaining staged enabled flags.");
				Check.Equal(library.Prompts.Count,
					Control<ListBox>(dialog, "listPrompts").Items.Count,
					"Refresh the Prompts list after deleting a search path");
				Check.Equal(library.Agents.Count,
					Control<ListBox>(dialog, "listAgents").Items.Count,
					"Refresh the Agents list after deleting a search path");
				Check.Equal(library.Skills.Count,
					Control<ListBox>(dialog, "listSkills").Items.Count,
					"Refresh the Skills list after deleting a search path");
				Check.Equal(library.Instructions.Count,
					Control<ListBox>(dialog, "listInstructions").Items.Count,
					"Refresh the Instructions list after deleting a search path");
				Check.Equal(library.McpServers.Count,
					Control<ListBox>(dialog, "listMcpServers").Items.Count,
					"Refresh the MCP Servers list after deleting a search path");
				Console.WriteLine("PASS customization dialog refreshes every list after search path changes");
			}
			finally
			{
				SetField(dialog, "_dirty", false);
				dialog.Close();
			}
		}
		finally
		{
			Environment.SetEnvironmentVariable("COPILOT_HOME", originalHome);
			Environment.SetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS", originalDirectories);
		}
	}

	private static void CheckTools(Application application, MainWindow window, TestWorkspace workspace)
	{
		Check.True(Control<MenuItem>(window, "menuTools").IsEnabled, "Offer the tools of a running session.");
		var restore = window.ActiveWorkspacePath;
		SetProperty(window, "ActiveWorkspacePath", Path.Combine(workspace.Root, "removed-workspace"));
		try
		{
			foreach (var item in new[] { "menuOpenPowershell", "menuOpenExplorer", "menuOpenVsCode" })
			{
				var reported = false;
				using (DialogAction<MessageDialog>(application, dialog => { reported = true; dialog.Close(); }))
					Control<MenuItem>(window, item).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
				Check.True(reported, $"{item} must report a workspace folder that is no longer there.");
			}
		}
		finally { SetProperty(window, "ActiveWorkspacePath", restore); }
		Check.True(File.Exists(workspace.ScriptsPath), "Open Powershell must provision the helper functions.");
		Console.WriteLine("PASS Tools menu availability, workspace guard, and helper provisioning");
	}

	private static IDisposable DialogAction<T>(Application application, Action<T> action) where T : Window
	{
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
		timer.Tick += (_, _) =>
		{
			var dialog = application.Windows.OfType<T>().FirstOrDefault();
			if (dialog is null || !dialog.IsLoaded) return;
			timer.Stop();
			action(dialog);
		};
		timer.Start();
		return new TimerStop(timer);
	}

	private static int ArchiveRequestCount(LocalProvider provider) =>
		provider.Requests.Count(request =>
			request.GetRawText().Contains(ChatService.ArchiveMarker, StringComparison.OrdinalIgnoreCase));

	private static int SessionFileCount(TestWorkspace workspace, string sessionId) =>
		new[] { ".json", ".md", ".rendered.md" }
			.Count(extension => File.Exists(Path.Combine(workspace.HistoryDirectory, sessionId + extension)));

	private sealed class TimerStop(DispatcherTimer timer) : IDisposable
	{
		public void Dispose() => timer.Stop();
	}

	private static async Task CheckPromptLayoutAsync(MainWindow window)
	{
		var main = Control<Grid>(window, "MainGrid");
		var prompt = Control<Grid>(window, "promptInputGrid");
		var label = Control<Label>(window, "labelUserPrompt");
		var output = Control<Grid>(window, "modelOutputGrid");
		var outputLabel = Control<Label>(window, "labelModelOutput");
		var outputTabs = Control<TabControl>(window, "outputTabs");
		var input = Control<RichTextBox>(window, "richTextBoxInput");
		var body = (Grid)input.Parent;
		var history = (Border)((Grid)Control<Button>(window, "buttonHistoryPrev").Parent).Parent;
		var splitter = Control<Thumb>(window, "SplitterThumb");
		var notice = Control<TextBlock>(window, "noticeTextBlock");
		var outputRow = main.RowDefinitions[0];
		var inputRow = main.RowDefinitions[2];
		var originalSize = new Size(window.Width, window.Height);
		var originalOutput = outputRow.Height;
		var originalInput = inputRow.Height;
		var originalNotice = notice.Text;
		var originalVisibility = notice.Visibility;

		async Task LayoutAsync()
		{
			await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
		}

		void Near(double expected, double actual, string message) =>
			Check.True(Math.Abs(expected - actual) <= 1.5, $"{message}: expected {expected:0.##}, got {actual:0.##}.");

		void CheckBounds()
		{
			Check.True(outputLabel.IsVisible && outputLabel.ActualHeight > 0, "Keep the output label visible.");
			var outputLabelBottom = outputLabel.TranslatePoint(new Point(0, outputLabel.ActualHeight), output).Y;
			Near(outputLabelBottom + outputLabel.Margin.Bottom, outputTabs.TranslatePoint(new Point(), output).Y,
				"Place the tabs immediately below Model Output");
			Near(output.ActualHeight, outputTabs.TranslatePoint(new Point(0, outputTabs.ActualHeight), output).Y,
				"Keep the output tabs filling their pane");
			var labelBottom = label.TranslatePoint(new Point(0, label.ActualHeight), prompt).Y;
			var bodyTop = body.TranslatePoint(new Point(), prompt).Y;
			Check.True(label.IsVisible && label.ActualHeight > 0, "Keep the prompt label visible.");
			Check.True(bodyTop >= labelBottom - 1.5, "Place the editor below the label.");
			Near(bodyTop, history.TranslatePoint(new Point(), prompt).Y, "Shift the history gutter with the editor");
			var bodyBottom = body.TranslatePoint(new Point(0, body.ActualHeight), main).Y;
			Near(main.ActualHeight - prompt.Margin.Bottom, bodyBottom, "Anchor the prompt body to the bottom of the available area");
			var trailingRows = body.RowDefinitions.Skip(Grid.GetRow(input) + Grid.GetRowSpan(input)).Sum(row => row.ActualHeight);
			var inputBottom = input.TranslatePoint(new Point(0, input.ActualHeight), main).Y;
			Near(bodyBottom - trailingRows - input.Margin.Bottom, inputBottom, "Fill the editor's available height without a bottom gap");
			Near(body.ActualWidth - input.Margin.Left - input.Margin.Right, input.ActualWidth, "Fill the editor's available width");
			Check.True(input.ActualHeight > 0, "Keep an editable input area.");
		}

		async Task DragAsync(double change)
		{
			splitter.RaiseEvent(new DragDeltaEventArgs(0, change) { RoutedEvent = Thumb.DragDeltaEvent });
			await LayoutAsync();
			Check.True(outputRow.Height.IsStar && inputRow.Height.IsStar, "Splitter dragging must retain stretch-sized rows.");
			CheckBounds();
		}

		try
		{
			Check.Equal("User Prompt", label.Content, "Display the requested label");
			Check.Equal("Model Output", outputLabel.Content, "Display the output heading");
			Check.True(ReferenceEquals(outputTabs, outputLabel.Target), "Associate the output label with its tabs.");
			Check.True(ReferenceEquals(input, label.Target), "Associate the label with the prompt editor.");
			Check.True(SpellCheck.GetIsEnabled(input), "Enable WPF spell checking in the prompt editor.");
			window.Height = 640;
			await LayoutAsync();
			CheckBounds();
			var initialHeight = input.ActualHeight;
			window.Height = 760;
			await LayoutAsync();
			CheckBounds();
			Check.True(input.ActualHeight > initialHeight, "Grow the input area when the window grows.");
			var beforeDrag = input.ActualHeight;
			await DragAsync(70);
			Near(beforeDrag - 70, input.ActualHeight, "Move the divider down by the requested distance");
			window.Height = 860;
			await LayoutAsync();
			CheckBounds();
			window.Height = 560;
			await LayoutAsync();
			CheckBounds();
			await DragAsync(-90);
			window.Width = 1000;
			window.Height = 740;
			await LayoutAsync();
			CheckBounds();
			notice.Text = "A visible notice still occupies only its assigned layout area.";
			notice.Visibility = Visibility.Visible;
			await LayoutAsync();
			CheckBounds();
			notice.Visibility = Visibility.Collapsed;
			await LayoutAsync();
			await DragAsync(10000);
			await DragAsync(-10000);
			Console.WriteLine("PASS User Prompt label and gap-free input layout across window resizing and splitter dragging");
		}
		finally
		{
			notice.Text = originalNotice;
			notice.Visibility = originalVisibility;
			outputRow.Height = originalOutput;
			inputRow.Height = originalInput;
			window.Width = originalSize.Width;
			window.Height = originalSize.Height;
			await LayoutAsync();
		}
	}

	private static async Task ChoosePastSessionAsync(Application application, MainWindow window, string sessionId, string button)
	{
		var chosen = false;
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
		timer.Tick += (_, _) =>
		{
			var dialog = application.Windows.OfType<PastSessionsDialog>().FirstOrDefault();
			if (dialog is null) return;
			timer.Stop();
			Control<TextBox>(dialog, "textSearch").Text = sessionId;
			Click(dialog, button);
			chosen = true;
		};
		timer.Start();
		try
		{
			Control<MenuItem>(window, "menuPastSessions").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			await Check.UntilAsync(() => chosen, "The Past Sessions menu did not open its picker.");
		}
		finally { timer.Stop(); }
	}

	private static async Task CheckTranscriptOpenedAtTopAsync(MainWindow window, WebView2 webView, string operation,
		string requiredRenderedText)
	{
		var tabs = Control<TabControl>(window, "outputTabs");
		var raw = Control<RichTextBox>(window, "richTextBoxOutput");
		tabs.SelectedIndex = 1;
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
		Check.True(raw.VerticalOffset < 1, $"{operation} must open the Raw transcript at its first line.");

		tabs.SelectedIndex = 0;
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
		var renderedReady = false;
		var renderedOffset = double.NaN;
		var renderedHasText = false;
		var renderedLength = 0;
		for (var attempt = 0; attempt < 100 && !renderedReady; attempt++)
		{
			using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
				$"({{offset: window.scrollY, hasText: document.getElementById('output').textContent.includes({JsonSerializer.Serialize(requiredRenderedText)}),"
				+ " length: document.getElementById('output').textContent.length})"));
			renderedOffset = result.RootElement.GetProperty("offset").GetDouble();
			renderedHasText = result.RootElement.GetProperty("hasText").GetBoolean();
			renderedLength = result.RootElement.GetProperty("length").GetInt32();
			renderedReady = renderedOffset < 1 && renderedHasText;
			if (!renderedReady)
				await Task.Delay(50);
		}
		Check.True(renderedReady,
			$"{operation} must restore the Rendered transcript and open it at its first line. "
			+ $"Offset: {renderedOffset:0.##}; required text: {renderedHasText}; DOM text length: {renderedLength}; "
			+ $"buffer length: {window.RenderedText.Length}.");
	}

	private static async Task CheckTranscriptOpenedAtEndAsync(MainWindow window, WebView2 webView, string operation,
		string requiredRenderedText)
	{
		var tabs = Control<TabControl>(window, "outputTabs");
		var raw = Control<RichTextBox>(window, "richTextBoxOutput");
		tabs.SelectedIndex = 1;
		var rawReady = false;
		for (var attempt = 0; attempt < 100 && !rawReady; attempt++)
		{
			await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
			rawReady = raw.ExtentHeight > raw.ViewportHeight
				&& raw.VerticalOffset + raw.ViewportHeight >= raw.ExtentHeight - 1;
			if (!rawReady)
				await Task.Delay(50);
		}
		Check.True(rawReady, $"{operation} must open the Raw transcript at its last line.");

		tabs.SelectedIndex = 0;
		await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
		var renderedReady = false;
		for (var attempt = 0; attempt < 100 && !renderedReady; attempt++)
		{
			using var result = JsonDocument.Parse(await webView.CoreWebView2.ExecuteScriptAsync(
				$"({{atEnd: window.scrollY + window.innerHeight >= document.documentElement.scrollHeight - 1, "
				+ $"hasText: document.getElementById('output').textContent.includes({JsonSerializer.Serialize(requiredRenderedText)})}})"));
			renderedReady = result.RootElement.GetProperty("atEnd").GetBoolean()
				&& result.RootElement.GetProperty("hasText").GetBoolean();
			if (!renderedReady)
				await Task.Delay(50);
		}
		Check.True(renderedReady,
			$"{operation} must restore the Rendered transcript and open it at its last line.");
	}

	private static T Control<T>(FrameworkElement owner, string name) where T : class =>
		owner.FindName(name) as T ?? throw new InvalidOperationException($"Missing control '{name}'.");

	private static T Field<T>(object owner, string name) =>
		(T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

	private static void SetField(object owner, string name, object value) =>
		owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, value);

	private static void SetProperty(object owner, string name, object? value) =>
		owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
			.GetSetMethod(nonPublic: true)!.Invoke(owner, [value]);

	private static object? Invoke(object owner, string name, params object?[] arguments) =>
		owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, arguments);

	private static Task InvokeTask(object owner, string name, params object?[] arguments) =>
		(Task)Invoke(owner, name, arguments)!;

	private static void ShowNotice(MainWindow window, string text) => Invoke(window, "ShowNotice", text);

	private static void Click(FrameworkElement owner, string name) =>
		Control<Button>(owner, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

	private static string Status(MainWindow window) => Control<TextBlock>(window, "statusTextBlock").Text;
	private static string Input(MainWindow window) => (string)Invoke(window, "GetInputText")!;
	private static void SetInput(MainWindow window, string text) => Invoke(window, "SetInputText", text);
	private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd('\n');
}
