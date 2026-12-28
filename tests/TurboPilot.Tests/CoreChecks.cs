using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GitHub.Copilot;
using TurboPilot.Attachments;
using TurboPilot.Ai;
using TurboPilot.Commands;
using TurboPilot.Customizations;
using TurboPilot.Dialogs;
using TurboPilot.Orchestration;
using TurboPilot.Permissions;
using TurboPilot.Rendering;
using TurboPilot.Sessions;
using TurboPilot.Tools;

namespace TurboPilot.Tests;

internal static class CoreChecks
{
	public static async Task RunAsync()
	{
		CheckContextTiers();
		CheckByokProfileStore();
		await CheckOpenAiModelQueryAsync();
		CheckConfiguration();
		CheckBundledCustomizationDiscovery();
		CheckCustomizationDiscovery();
		CheckApplicationInstructions();
		CheckExternalTools();
		await CheckLocalEndpointAdmissionAsync();
		CheckExternalLinks();
		CheckClipboardImageAttachment();
		CheckDroppedFileAttachments();
		CheckWorkspaceReadme();
		CheckShortText();
		CheckArchiveLine();
		CheckTranscriptBootstrap();
		CheckSlashCommands();
		CheckBackgroundTaskDiagnostics();
		CheckPromptReferences();
		CheckSessionDetails();
		CheckWorkspaceChanges();
		CheckSessionSnapshot();
		CheckStorage();
		CheckPhaseManifest();
		CheckPhaseRunnerState();
		CheckCoordinatedRunResume();
		await CheckExternalAssistantMessagesAsync();
		await CheckTurnInterruptionDeadlineAsync();
		await CheckQuestionsAsync();
		await CheckEventsAsync();
		await CheckTurnStallDetectionAsync();
		await CheckToolRowsAsync();
		CheckHistoryAndStatus();
		Console.WriteLine("PASS configuration, history storage, questions, streaming events, tool rows, usage, prompt navigation, and external tools");
	}

	private static void CheckByokProfileStore()
	{
		var directory = Path.Combine(Path.GetTempPath(), "TurboPilot-ByokProfiles-" + Guid.NewGuid().ToString("N"));
		try
		{
			var store = new ByokProfileStore(directory);
			var first = store.Save("Cloud One", "https://api.example.test/v1", "secret-token", "https://account.example.test");
			var second = store.Save("Local", "http://127.0.0.1:11434/v1", "", "");
			Check.Equal(2, store.List().Count, "Save multiple provider configurations.");
			Check.Equal("secret-token", store.List().Single(profile => profile.Id == first.Id).ApiKey,
				"Recover the current user's protected API key.");
			var savedText = File.ReadAllText(Path.Combine(directory, first.Id + ".json"));
			Check.True(!savedText.Contains("secret-token", StringComparison.Ordinal),
				"Do not store the API key as readable text.");
			var updated = store.SaveToFile(
				Path.Combine(directory, first.Id + ".json"),
				"Cloud One",
				"https://api-updated.example.test/v1",
				"new-token",
				"https://dashboard.example.test",
				first.Id);
			Check.Equal(first.Id, updated.Id, "Saving over a profile file preserves its identifier.");
			Check.Equal(2, store.List().Count, "Updating a profile keeps the count unchanged.");
			var created = store.SaveToFile(
				Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"),
				"Another cloud",
				"https://another.example.test/v1",
				"",
				"");
			Check.Equal(3, store.List().Count, "Save As creates a separately discoverable profile file.");
			Check.Throws<InvalidOperationException>(() => store.SaveToFile(
				Path.Combine(directory, "..", "outside.json"), "Bad", "https://api.example.test", "", ""));
			Check.Throws<InvalidOperationException>(() => store.Save("bad", "https://api.example.test", "", "file:///private"));
			store.Delete(second.Id);
			Check.Equal(2, store.List().Count, "Delete the selected provider configuration.");
			store.Delete(created.Id);
			Check.Equal(1, store.List().Count, "Delete the saved-as provider configuration.");
			Check.True(!Directory.Exists(Path.Combine(directory, "..", "workspace")),
				"Profile storage is an independent app-data location, not a workspace path.");
		}
		finally
		{
			if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
		}
	}

	private static async Task CheckTurnInterruptionDeadlineAsync()
	{
		var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var started = Stopwatch.GetTimestamp();
		var confirmed = await ChatService.WaitForTurnInterruptionAsync(
			_ => Task.Delay(Timeout.InfiniteTimeSpan),
			idle.Task,
			TimeSpan.FromMilliseconds(50));
		Check.True(!confirmed && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2),
			"A runtime that never confirms interruption must release the caller at the deadline.");

		using var canceled = new CancellationTokenSource();
		canceled.Cancel();
		await Check.ThrowsAsync<OperationCanceledException>(() =>
			ChatService.WaitForTurnInterruptionAsync(
				_ => Task.CompletedTask,
				Task.CompletedTask,
				TimeSpan.FromSeconds(1),
				canceled.Token));
	}

	private static async Task CheckExternalAssistantMessagesAsync()
	{
		using var workspace = new TestWorkspace();
		const string sessionId = "external-message-session";
		var inbox = workspace.Store.ExternalAssistantMessageInbox(sessionId);
		var delivered = new ConcurrentQueue<ExternalAssistantMessage>();
		string hostId;
		using (var monitor = new ExternalAssistantMessageMonitor(
			inbox,
			sessionId,
			message =>
			{
				delivered.Enqueue(message);
				return Task.CompletedTask;
			}))
		{
			monitor.Start();
			hostId = monitor.HostId;
			Check.True(File.Exists(monitor.HostPath),
				"Expose a host marker while the targeted session is active.");

			const string messageId = "progress-1";
			const string content = "Attempt progress: decision 20.";
			WriteExternalAssistantRequest(
				inbox,
				messageId,
				sessionId,
				hostId,
				content,
				ExternalAssistantMessageMonitor.Sha256(content));
			var acknowledgmentPath = Path.Combine(inbox, messageId + ".ack.json");
			await Check.UntilAsync(
				() => File.Exists(acknowledgmentPath),
				"The external assistant message was not acknowledged.");
			using (var document = JsonDocument.Parse(File.ReadAllText(acknowledgmentPath)))
			{
				var root = document.RootElement;
				Check.True(
					root.GetProperty("delivered").GetBoolean()
					&& root.GetProperty("presentedToUser").GetBoolean()
					&& root.GetProperty("hostId").GetString() == hostId,
					"Acknowledge only after the active host delivers the message.");
			}
			Check.True(delivered.TryPeek(out var message)
				&& message.MessageId == messageId
				&& message.SessionId == sessionId
				&& message.Content == content,
				"Deliver the exact targeted assistant message.");
			WriteExternalAssistantRequest(
				inbox,
				messageId,
				sessionId,
				hostId,
				content,
				ExternalAssistantMessageMonitor.Sha256(content));
			await Task.Delay(250);
			Check.Equal(1, delivered.Count,
				"Do not redeliver a message that already has an acknowledgment.");

			WriteExternalAssistantRequest(
				inbox,
				"wrong-session",
				"another-session",
				hostId,
				content,
				ExternalAssistantMessageMonitor.Sha256(content));
			var rejectedPath = Path.Combine(inbox, "wrong-session.ack.json");
			await Check.UntilAsync(
				() => File.Exists(rejectedPath),
				"The wrong-session message was not rejected.");
			using (var document = JsonDocument.Parse(File.ReadAllText(rejectedPath)))
			{
				Check.True(
					!document.RootElement.GetProperty("delivered").GetBoolean()
					&& document.RootElement.GetProperty("error").GetString()!
						.Contains("another session", StringComparison.OrdinalIgnoreCase),
					"Reject a message addressed to another session.");
			}
			Check.Equal(1, delivered.Count, "Do not deliver rejected messages.");
		}

		Check.True(!File.Exists(Path.Combine(inbox, ExternalAssistantMessageMonitor.HostFileName)),
			"Remove the host marker when the session stops accepting messages.");

		var chat = new ChatService(workspace.Store);
		string? raw = null;
		string? rendered = null;
		chat.TranscriptReceived += text => raw += text;
		chat.RenderedReceived += text => rendered += text;
		chat.AddExternalAssistantMessage(new ExternalAssistantMessage(
			"progress-2",
			sessionId,
			"Attempt progress: decision 40.",
			ExternalAssistantMessageMonitor.Sha256("Attempt progress: decision 40.")));
		Check.True(raw?.Contains("Attempt progress: decision 40.", StringComparison.Ordinal) == true
			&& rendered?.Contains("Attempt progress: decision 40.", StringComparison.Ordinal) == true,
			"Render an external delivery through the normal assistant transcript path.");
		await chat.DisposeAsync();
	}

	private static void WriteExternalAssistantRequest(
		string inbox,
		string messageId,
		string sessionId,
		string hostId,
		string content,
		string digest)
	{
		Directory.CreateDirectory(inbox);
		var path = Path.Combine(inbox, messageId + ".request.json");
		File.WriteAllText(path, JsonSerializer.Serialize(new
		{
			contractVersion = ExternalAssistantMessageMonitor.CurrentContractVersion,
			kind = ExternalAssistantMessageMonitor.MessageKind,
			messageId,
			sessionId,
			hostId,
			content,
			contentSha256 = digest,
		}));
	}

	private static void CheckContextTiers()
	{
		var tiers = ModelService.BuildContextTiers(922000, 272000, 922000);
		Check.Equal(2, tiers.Count, "Expose default and long context as separate options");
		Check.True(tiers[0].Id == AvailableContextTier.DefaultId
			&& tiers[0].ContextWindowTokens == 272000
			&& tiers[1].Id == AvailableContextTier.LongContextId
			&& tiers[1].ContextWindowTokens == 922000,
			"Use the tier-specific prompt budgets advertised by the service.");

		var model = new AvailableModel
		{
			Id = "gpt-5.6-terra",
			Name = "GPT-5.6 Terra",
			ContextWindowTokens = 922000,
			ContextTiers = tiers,
		};
		Check.Equal("GPT-5.6 Terra (gpt-5.6-terra)", model.DisplayLabel,
			"Keep context size out of the model name.");
		Check.Equal(AvailableContextTier.LongContextId, model.LargestContextTier!.Id,
			"Choose the largest advertised context tier by default.");

		var fixedTier = ModelService.BuildContextTiers(32768);
		Check.Equal(1, fixedTier.Count, "A fixed-context provider exposes one option");
		Check.True(fixedTier[0].Id.Length == 0 && fixedTier[0].ContextWindowTokens == 32768,
			"Do not send an SDK context tier for a provider with no tier choice.");
	}

	private static async Task CheckOpenAiModelQueryAsync()
	{
		// A server that does not know the detailed parameter ignores it and
		// answers with its plain payload.
		await using (var provider = new LocalProvider())
		{
			var models = await ModelService.QueryOpenAiCompatibleAsync(provider.Endpoint, null);
			Check.Equal(32768, models.Single(model => model.Id == "test-model").ContextWindowTokens,
				"Read the plain payload of a server that ignores detailed=true.");
		}

		// NanoGPT answers the default route minimally and reports context
		// windows only with detailed=true; paused entries it marks
		// available:false are not models to offer.
		await using (var provider = new LocalProvider { NanoGptModels = true })
		{
			var models = await ModelService.QueryOpenAiCompatibleAsync(provider.Endpoint, null);
			Check.Equal(2, models.Count, "Exclude entries the service marks unavailable.");
			Check.Equal(131072, models.Single(model => model.Id == "nano-model").ContextWindowTokens,
				"Read the context window NanoGPT reports only with detailed=true.");
			Check.Equal(262144, models.Single(model => model.Id == "nano-model-two").ContextWindowTokens,
				"Read every advertised context window.");
			var pricedModel = models.Single(model => model.Id == "nano-model");
			Check.Equal(13.20m, pricedModel.EstimatedCostUsd,
				"Estimate the fixed prompt/completion cost using NanoGPT pricing.");
			Check.Equal("nano-model  ($13.20)", pricedModel.DisplayLabel,
				"Append the formatted cost estimate to the model picker label.");
			var unpricedModel = models.Single(model => model.Id == "nano-model-two");
			Check.Equal(null, unpricedModel.EstimatedCostUsd,
				"Leave estimated cost unset when pricing is absent.");
			Check.Equal("nano-model-two", unpricedModel.DisplayLabel,
				"Do not append cost text when pricing is absent.");
		}

		// A server may also reject the unknown parameter outright, with an
		// HTTP error or with an error body; the plain route still decides.
		await using (var provider = new LocalProvider { RejectDetailedModels = true })
		{
			var models = await ModelService.QueryOpenAiCompatibleAsync(provider.Endpoint, null);
			Check.Equal(32768, models.Single(model => model.Id == "test-model").ContextWindowTokens,
				"Fall back to the plain route when detailed=true is rejected with an HTTP error.");
		}
		await using (var provider = new LocalProvider { ErrorBodyDetailedModels = true })
		{
			var models = await ModelService.QueryOpenAiCompatibleAsync(provider.Endpoint, null);
			Check.Equal(32768, models.Single(model => model.Id == "test-model").ContextWindowTokens,
				"Fall back to the plain route when detailed=true answers an error body.");
		}
		Console.WriteLine("PASS BYOK model query asks for detailed models and falls back to the plain route");
	}

	private static void CheckBundledCustomizationDiscovery()
	{
		using var workspace = new TestWorkspace();
		string firstBundle = Path.Combine(workspace.Root, "bundle-one");
		string secondBundle = Path.Combine(workspace.Root, "bundle-two");
		string personal = Path.Combine(workspace.Root, "personal");
		Directory.CreateDirectory(Path.Combine(firstBundle, "agents"));
		Directory.CreateDirectory(Path.Combine(secondBundle, "agents"));
		Directory.CreateDirectory(Path.Combine(personal, "agents"));
		File.WriteAllText(
			Path.Combine(firstBundle, "agents", "phase-executor.agent.md"),
			"# Built-in executor one");
		File.WriteAllText(
			Path.Combine(secondBundle, "agents", "phase-executor.agent.md"),
			"# Built-in executor two");
		File.WriteAllText(
			Path.Combine(personal, "agents", "phase-executor.agent.md"),
			"# Personal executor");

		string? originalHome = Environment.GetEnvironmentVariable("COPILOT_HOME");
		string? originalTools = Environment.GetEnvironmentVariable(
			CustomizationService.SessionToolsEnvironmentVariable);
		string? originalExecutable = Environment.GetEnvironmentVariable(
			CustomizationService.ExecutableEnvironmentVariable);
		try
		{
			Environment.SetEnvironmentVariable("COPILOT_HOME", personal);
			CustomizationService.BundledRootOverride = firstBundle;
			CustomizationService.ConfigureProcessEnvironment();

			var first = CustomizationService.Preview(null, [], new CustomizationLibrary());
			var builtIn = first.Agents.Values.Single(item => item.IsBuiltIn);
			var personalCollision = first.Agents.Values.Single(item => !item.IsBuiltIn);
			Check.Equal("phase-executor.agent", builtIn.Name,
				"The bundled agent keeps the reserved external-launch mode name");
			Check.Equal("phase-executor.agent_2", personalCollision.Name,
				"A colliding personal agent receives the suffix");
			Check.True(
				builtIn.Identity == "turbopilot-session-tools/agents/phase-executor.agent.md",
				"Use a stable source-relative identity for bundled customizations.");
			Check.Equal(Path.GetFullPath(firstBundle),
				Environment.GetEnvironmentVariable(
					CustomizationService.SessionToolsEnvironmentVariable),
				"Expose the application-owned tools root to child sessions");
			Check.Equal(Path.GetFullPath(Environment.ProcessPath!),
				Environment.GetEnvironmentVariable(
					CustomizationService.ExecutableEnvironmentVariable),
				"Expose the running executable to child sessions");
			Check.Equal(Path.GetFullPath(firstBundle),
				CustomizationService.GetSearchRoots(null, []).First(),
				"Search the bundled source before personal customizations");

			builtIn.Enabled = false;
			CustomizationService.BundledRootOverride = secondBundle;
			var second = CustomizationService.Preview(null, [], first);
			var moved = second.Agents.Values.Single(item => item.IsBuiltIn);
			Check.True(!moved.Enabled
				&& moved.Identity == builtIn.Identity
				&& !string.Equals(moved.FilePath, builtIn.FilePath, StringComparison.OrdinalIgnoreCase),
				"Carry bundled enabled state across installation-directory changes.");
		}
		finally
		{
			CustomizationService.BundledRootOverride = null;
			Environment.SetEnvironmentVariable("COPILOT_HOME", originalHome);
			Environment.SetEnvironmentVariable(
				CustomizationService.SessionToolsEnvironmentVariable, originalTools);
			Environment.SetEnvironmentVariable(
				CustomizationService.ExecutableEnvironmentVariable, originalExecutable);
		}
	}

	private static async Task CheckLocalEndpointAdmissionAsync()
	{
		var neverResolve = (string _) =>
			Task.FromException<IPAddress[]>(new InvalidOperationException("literal IPs must not hit DNS"));
		static Func<string, Task<IPAddress[]>> Resolves(params string[] addresses) =>
			_ => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());

		(string? Endpoint, Func<string, Task<IPAddress[]>> Resolver, bool Accepted,
			LocalEndpointAdmission.Rejection Rejection, int Port, bool Tls, string[] GrantAddresses)[] cases =
		[
			("http://127.0.0.1:8080/v1", neverResolve, true, default, 8080, false, ["127.0.0.1"]),
			("http://10.1.2.3", neverResolve, true, default, 80, false, ["10.1.2.3"]),
			("https://172.20.30.40:8443", neverResolve, true, default, 8443, true, ["172.20.30.40"]),
			("http://192.168.0.10:5000", neverResolve, true, default, 5000, false, ["192.168.0.10"]),
			("http://[fd00::12]:9000", neverResolve, true, default, 9000, false, ["fd00::12"]),
			("http://[::1]:11434", neverResolve, true, default, 11434, false, ["::1"]),
			("http://[::ffff:10.0.0.7]", neverResolve, true, default, 80, false, ["10.0.0.7"]),
			("http://localhost:11434", Resolves("::1", "127.0.0.1"), true, default, 11434, false, ["::1", "127.0.0.1"]),
			("https://cluster.internal.", Resolves("172.20.30.40"), true, default, 443, true, ["172.20.30.40"]),
			("HTTPS://GPU-01.CORP:8443/v1", Resolves("10.0.0.5"), true, default, 8443, true, ["10.0.0.5"]),
			("http://169.254.169.254", neverResolve, false, LocalEndpointAdmission.Rejection.LinkLocal, 0, false, []),
			("http://[fe80::1]", neverResolve, false, LocalEndpointAdmission.Rejection.LinkLocal, 0, false, []),
			("http://8.8.8.8", neverResolve, false, LocalEndpointAdmission.Rejection.PublicAddress, 0, false, []),
			("https://api.openai.com", Resolves("104.18.0.1"), false, LocalEndpointAdmission.Rejection.PublicAddress, 0, false, []),
			("http://gpu.example", Resolves("10.0.0.5", "93.184.216.34"), false, LocalEndpointAdmission.Rejection.PublicAddress, 0, false, []),
			("http://odd.example", Resolves("10.0.0.5", "169.254.1.1"), false, LocalEndpointAdmission.Rejection.LinkLocal, 0, false, []),
			("http://0.0.0.0:1234", neverResolve, false, LocalEndpointAdmission.Rejection.Unspecified, 0, false, []),
			("http://[::]", neverResolve, false, LocalEndpointAdmission.Rejection.Unspecified, 0, false, []),
			("http://224.0.0.5", neverResolve, false, LocalEndpointAdmission.Rejection.Multicast, 0, false, []),
			("http://[ff02::1]", neverResolve, false, LocalEndpointAdmission.Rejection.Multicast, 0, false, []),
			("http://255.255.255.255", neverResolve, false, LocalEndpointAdmission.Rejection.Multicast, 0, false, []),
			("", neverResolve, false, LocalEndpointAdmission.Rejection.Empty, 0, false, []),
			("   ", neverResolve, false, LocalEndpointAdmission.Rejection.Empty, 0, false, []),
			(null, neverResolve, false, LocalEndpointAdmission.Rejection.Empty, 0, false, []),
			("not a uri", neverResolve, false, LocalEndpointAdmission.Rejection.Malformed, 0, false, []),
			("gpu-box:11434", neverResolve, false, LocalEndpointAdmission.Rejection.UnsupportedScheme, 0, false, []),
			("ftp://10.0.0.1", neverResolve, false, LocalEndpointAdmission.Rejection.UnsupportedScheme, 0, false, []),
			("ollama://127.0.0.1", neverResolve, false, LocalEndpointAdmission.Rejection.UnsupportedScheme, 0, false, []),
			("http://gone.example", Resolves(), false, LocalEndpointAdmission.Rejection.NoAddresses, 0, false, []),
		];

		foreach (var (endpoint, resolver, accepted, rejection, port, tls, grantAddresses) in cases)
		{
			var decision = await LocalEndpointAdmission.EvaluateAsync(endpoint, resolver);
			Check.Equal(accepted, decision.Accepted,
				$"admission of '{endpoint}': expected {(accepted ? "accept" : "reject")}, got '{decision.Message}'");
			if (!accepted)
			{
				Check.Equal(rejection, decision.Rejection, $"rejection reason for '{endpoint}'");
				Check.True(decision.Message.Length > 0, $"rejection of '{endpoint}' must carry a message");
				continue;
			}
			Check.Equal(port, decision.Port, $"port for '{endpoint}'");
			Check.Equal(tls, decision.Tls, $"tls for '{endpoint}'");
			Check.Equal(grantAddresses.Length, decision.Grants.Count, $"grant count for '{endpoint}'");
			foreach (var expected in grantAddresses)
				Check.True(
					decision.Grants.Any(g => g.Address.Equals(IPAddress.Parse(expected)) && g.Port == port),
					$"'{endpoint}' should grant {expected}:{port}");
		}

		// A resolver that throws a socket error is a rejection, not a crash.
		var broken = await LocalEndpointAdmission.EvaluateAsync("http://down.example",
			_ => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException(11001)));
		Check.Equal(false, broken.Accepted, "failed DNS lookup must reject");
		Check.Equal(LocalEndpointAdmission.Rejection.NoAddresses, broken.Rejection, "failed DNS lookup reason");
	}

	private static void CheckExternalLinks()
	{
		var web = MainWindow.ExternalLinkCommand("https://example.com/docs?q=one");
		Check.True(web is { UseShellExecute: true }, "Open web links through the system shell.");
		Check.Equal("https://example.com/docs?q=one", web!.FileName, "Keep the external web address.");

		var mail = MainWindow.ExternalLinkCommand("mailto:test@example.com");
		Check.True(mail is { UseShellExecute: true }, "Open mail links through their registered application.");
		Check.True(MainWindow.ExternalLinkCommand("file:///C:/Windows/win.ini") is null
			&& MainWindow.ExternalLinkCommand("javascript:alert(1)") is null
			&& MainWindow.ExternalLinkCommand("kp-path:C%3A%5Cfile.txt") is null
			&& MainWindow.ExternalLinkCommand("relative.md") is null,
			"Reject local, internal, script, and relative links from the external launcher.");
	}

	private static void CheckClipboardImageAttachment()
	{
		using var workspace = new TestWorkspace();
		var image = BitmapSource.Create(
			2,
			1,
			96,
			96,
			PixelFormats.Bgra32,
			null,
			new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 },
			8);
		var path = ClipboardImageAttachment.SavePng(image, workspace.Root);
		try
		{
			var bytes = File.ReadAllBytes(path);
			Check.True(Path.GetFileName(path).StartsWith("clip-image-", StringComparison.Ordinal)
				&& Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase),
				"Save pasted images as uniquely named PNG attachments.");
			Check.True(bytes.Length > 8
				&& bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
				"Write a valid PNG attachment.");
		}
		finally
		{
			ClipboardImageAttachment.TryDelete(path);
		}
	}

	private static void CheckDroppedFileAttachments()
	{
		using var workspace = new TestWorkspace();
		var first = workspace.Write("workspace\\first.txt", "first");
		var second = workspace.Write("workspace\\src\\second.txt", "second");
		var folder = Path.Combine(workspace.Workspace, "folder");
		Directory.CreateDirectory(folder);

		var shellDrop = new DataObject();
		shellDrop.SetData(DataFormats.FileDrop, new[] { first, folder, first });
		Check.True(DroppedFileAttachments.ContainsSupportedFormat(shellDrop),
			"Accept the standard shell file-drop format.");
		Check.True(DroppedFileAttachments.ExtractFiles(shellDrop).SequenceEqual([first]),
			"Keep existing files, remove duplicate paths, and reject folders.");

		var fileNameDrop = new DataObject();
		fileNameDrop.SetData("FileNameW", new MemoryStream(Encoding.Unicode.GetBytes(second + "\0")));
		Check.True(DroppedFileAttachments.ExtractFiles(fileNameDrop).SequenceEqual([second]),
			"Read the single-file shell drag format.");

		var project = Path.Combine(workspace.Workspace, "fixture.csproj");
		File.WriteAllText(project, "<Project />");
		var visualStudioDrop = new DataObject();
		var payload = $"{{00000000-0000-0000-0000-000000000000}}|{project}|src\\second.txt\0";
		visualStudioDrop.SetData(
			"CF_VSREFPROJECTITEMS",
			new MemoryStream(Encoding.Unicode.GetBytes(payload)));
		Check.True(DroppedFileAttachments.ExtractFiles(visualStudioDrop).SequenceEqual([second]),
			"Resolve Visual Studio project items against their project file.");

		var text = new DataObject(DataFormats.UnicodeText, first);
		Check.True(!DroppedFileAttachments.ContainsSupportedFormat(text)
			&& DroppedFileAttachments.ExtractFiles(text).Count == 0,
			"Do not turn dragged text into an attachment.");
	}

	private static void CheckCustomizationDiscovery()
	{
		using var workspace = new TestWorkspace();
		string copilotHome = Path.Combine(workspace.Root, "copilot-home");
		string cliDirectory = Path.Combine(workspace.Root, "cli-instructions");
		string additional = Path.Combine(workspace.Root, "additional");
		Directory.CreateDirectory(Path.Combine(workspace.Workspace, ".git"));
		string currentDirectory = Path.Combine(workspace.Workspace, "src", "feature");
		Directory.CreateDirectory(currentDirectory);
		string personal = workspace.Write(
			"copilot-home\\copilot-instructions.md", "PERSONAL_COPILOT_INSTRUCTION");
		string personalModular = workspace.Write(
			"copilot-home\\instructions\\nested\\personal.instructions.md",
			"---\napplyTo: '**/*.cs'\n---\nPERSONAL_MODULAR_INSTRUCTION");
		string repository = workspace.Write(
			"workspace\\.github\\copilot-instructions.md", "REPOSITORY_COPILOT_INSTRUCTION");
		string repositoryModular = workspace.Write(
			"workspace\\.github\\instructions\\nested\\repository.instructions.md",
			"---\napplyTo: '**/*.xaml'\n---\nREPOSITORY_MODULAR_INSTRUCTION");
		string agents = workspace.Write("workspace\\AGENTS.md", "WORKSPACE_AGENTS_INSTRUCTION");
		string rootClaude = workspace.Write("workspace\\CLAUDE.md", "WORKSPACE_CLAUDE_INSTRUCTION");
		string claude = workspace.Write("workspace\\.claude\\CLAUDE.md", "WORKSPACE_CLAUDE_INSTRUCTION");
		string intermediateAgents = workspace.Write(
			"workspace\\src\\AGENTS.md", "INTERMEDIATE_AGENTS_INSTRUCTION");
		string currentCanonical = workspace.Write(
			"workspace\\src\\feature\\.github\\copilot-instructions.md",
			"CURRENT_COPILOT_INSTRUCTION");
		string currentModular = workspace.Write(
			"workspace\\src\\feature\\.github\\instructions\\current.instructions.md",
			"CURRENT_MODULAR_INSTRUCTION");
		string gemini = workspace.Write(
			"workspace\\src\\feature\\GEMINI.md", "CURRENT_GEMINI_INSTRUCTION");
		string cliAgents = workspace.Write("cli-instructions\\nested\\AGENTS.md", "CLI_DIRECTORY_AGENTS_INSTRUCTION");
		string cliModular = workspace.Write(
			"cli-instructions\\nested\\cli.instructions.md", "CLI_DIRECTORY_MODULAR_INSTRUCTION");
		string additionalCanonical = workspace.Write(
			"additional\\copilot-instructions.md", "ADDITIONAL_COPILOT_INSTRUCTION");
		string additionalModular = workspace.Write(
			"additional\\instructions\\nested\\additional.instructions.md",
			"ADDITIONAL_MODULAR_INSTRUCTION");
		workspace.Write("cli-instructions\\ignored.md", "IGNORED_MARKDOWN");

		string? originalHome = Environment.GetEnvironmentVariable("COPILOT_HOME");
		string? originalDirectories = Environment.GetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS");
		try
		{
			Environment.SetEnvironmentVariable("COPILOT_HOME", copilotHome);
			Environment.SetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS", cliDirectory);
			var previous = new CustomizationLibrary();
			previous.Instructions[personal] = new()
			{
				FilePath = personal,
				Name = "copilot-instructions",
				Enabled = false,
			};

			var library = CustomizationService.Preview(
				currentDirectory, [additional], previous);
			string[] standard =
			[
				personal,
				personalModular,
				repository,
				repositoryModular,
				agents,
				rootClaude,
				claude,
				intermediateAgents,
				currentCanonical,
				currentModular,
				gemini,
				cliAgents,
				cliModular,
			];
			string[] additionalOnly =
			[
				additionalCanonical,
				additionalModular,
			];
			string[] expected = [.. standard, .. additionalOnly];
			Check.True(expected.All(library.Instructions.ContainsKey),
				"Discover every Copilot CLI instruction location plus TurboPilot's additional roots: "
				+ string.Join(", ", expected.Where(path => !library.Instructions.ContainsKey(path))));
			Check.True(!library.Instructions[personal].Enabled,
				"Carry a user's enabled state onto a canonical Copilot instruction.");
			Check.True(standard.All(path => library.Instructions[path].IsCliStandard)
				&& additionalOnly.All(path => !library.Instructions[path].IsCliStandard),
				"Distinguish Copilot CLI's standard files from TurboPilot-only search roots.");
			Check.True(!library.Instructions.Keys.Any(path => path.EndsWith("ignored.md", StringComparison.OrdinalIgnoreCase)),
				"Do not treat arbitrary Markdown in a custom instruction directory as instructions.");
			var roots = CustomizationService.GetSearchRoots(
				currentDirectory, [additional]).ToList();
			Check.Equal(CustomizationService.BundledRoot, roots[0],
				"Search the application-owned bundle first");
			Check.Equal(copilotHome, roots[1],
				"COPILOT_HOME replaces the default personal customization root.");

			var config = new SessionConfig();
			SessionConfiguration.Apply(config,
				new ChatSessionOptions { WorkspaceFolder = currentDirectory, Customizations = library },
				workspace.ApplicationInstructionsPath);
			string system = config.SystemMessage!.Content!;
			Check.True(expected.Where(path => path != personal).All(path =>
				system.Contains(Path.GetFileName(path), StringComparison.Ordinal)
				|| system.Contains(File.ReadAllText(path).Trim(), StringComparison.Ordinal)),
				"Send every enabled CLI and TurboPilot instruction to the session.");
			Check.True(!system.Contains("PERSONAL_COPILOT_INSTRUCTION", StringComparison.Ordinal),
				"Keep an explicitly disabled canonical instruction disabled.");
			Check.Equal(additional,
				CustomizationService.RootFolderFor(additionalModular),
				"Recover the root of a nested modular instruction.");
			Check.Equal(workspace.Workspace,
				CustomizationService.RootFolderFor(claude),
				"Recover the workspace root of .claude/CLAUDE.md.");

			var saved = new CustomizationLibrary();
			string savedOnly = workspace.Write(
				"saved\\instructions\\saved.instructions.md", "SAVED_TURBOPILOT_INSTRUCTION");
			saved.Instructions[savedOnly] = new()
			{
				FilePath = savedOnly,
				Name = "saved",
			};
			saved.Instructions["removed-standard"] = new()
			{
				FilePath = "removed-standard",
				Name = "removed-standard",
				IsCliStandard = true,
			};
			string legacyStandard = Path.Combine(
				workspace.Workspace, ".github", "instructions", "removed.instructions.md");
			saved.Instructions[legacyStandard] = new()
			{
				FilePath = legacyStandard,
				Name = "legacy-standard",
			};
			var refreshed = CustomizationService.RefreshStandardInstructions(
				saved, library, currentDirectory);
			Check.True(refreshed.Instructions.ContainsKey(savedOnly)
				&& !refreshed.Instructions.ContainsKey("removed-standard")
				&& !refreshed.Instructions.ContainsKey(legacyStandard)
				&& standard.All(refreshed.Instructions.ContainsKey)
				&& additionalOnly.All(path => !refreshed.Instructions.ContainsKey(path)),
				"Refresh standard Copilot instructions without replacing a resumed session's TurboPilot additions.");
		}
		finally
		{
			Environment.SetEnvironmentVariable("COPILOT_HOME", originalHome);
			Environment.SetEnvironmentVariable("COPILOT_CUSTOM_INSTRUCTIONS_DIRS", originalDirectories);
		}
	}

	/// <summary>
	/// What a turn changed on disk, against a real repository. The list
	/// has to come from the workspace rather than from what the agent
	/// said it did, and it has to be right about a file that was
	/// already modified before the turn began.
	/// </summary>
	private static void CheckWorkspaceChanges()
	{
		using var workspace = new TestWorkspace();
		var root = workspace.Workspace;
		if (Git(root, "init -q -b main") is null)
		{
			Console.WriteLine("SKIP workspace changes: git is not available");
			return;
		}
		Git(root, "config user.email fixture@example.invalid");
		Git(root, "config user.name Fixture");
		workspace.Write("workspace\\kept.txt", "one\n");
		workspace.Write("workspace\\edited.txt", "before\n");
		workspace.Write("workspace\\removed.txt", "gone soon\n");
		Git(root, "add -A");
		Git(root, "commit -q -m fixture");

		// A file dirtied before the turn must not be reported by it,
		// and its later edit must be reported against that dirty state.
		File.WriteAllText(Path.Combine(root, "kept.txt"), "one\ntwo\n");
		var anchor = WorkspaceChanges.Begin(root);
		Check.True(anchor is { Repositories.Count: 1, Stamps: null } && anchor.CanDiff("edited.txt"),
			"A repository workspace must anchor against a commit.");

		File.WriteAllText(Path.Combine(root, "edited.txt"), "after\n");
		File.WriteAllText(Path.Combine(root, "created.txt"), "new\n");
		File.Delete(Path.Combine(root, "removed.txt"));

		var changes = WorkspaceChanges.Since(anchor);
		var byPath = changes.ToDictionary(change => change.Path, change => change.Kind);
		Check.True(!byPath.ContainsKey("kept.txt"),
			"A file already modified before the turn is not the turn's doing: " + string.Join(", ", byPath.Keys));
		Check.Equal("modified", byPath.GetValueOrDefault("edited.txt"), "Report an edited file");
		Check.Equal("added", byPath.GetValueOrDefault("created.txt"), "Report a created file");
		Check.Equal("deleted", byPath.GetValueOrDefault("removed.txt"), "Report a deleted file");

		var diff = WorkspaceChanges.Diff(anchor, "edited.txt");
		Check.True(diff.Contains("-before") && diff.Contains("+after"),
			"A diff must show what the change actually was: " + diff);

		Check.True(WorkspaceChanges.Revert(anchor, "edited.txt"), "Reverting a tracked file must succeed.");
		Check.Equal("before\n", File.ReadAllText(Path.Combine(root, "edited.txt")).Replace("\r\n", "\n"),
			"Reverting puts the file back as it was when the turn began");
		Check.Equal(0, WorkspaceChanges.Since(anchor).Count(change => change.Path == "edited.txt"),
			"A reverted file is no longer a change");

		// Outside a repository there is nothing to diff against, but
		// the list of files is still worth having.
		using var plain = new TestWorkspace();
		plain.Write("workspace\\a.txt", "a");
		var loose = WorkspaceChanges.Begin(plain.Workspace);
		Check.True(loose is { Repositories.Count: 0, Stamps: not null } && !loose.CanDiff("b.txt"),
			"A workspace without Git anchors on file stamps instead.");
		File.WriteAllText(Path.Combine(plain.Workspace, "b.txt"), "b");
		Check.True(WorkspaceChanges.Since(loose).Any(change => change.Path == "b.txt" && change.Kind == "added"),
			"A workspace without Git still reports which files changed.");
		Check.Equal(string.Empty, WorkspaceChanges.Diff(loose, "b.txt"),
			"A workspace without Git offers no diff rather than a wrong one");
		Check.True(!WorkspaceChanges.Revert(loose, "b.txt"), "Nothing can be put back without an earlier copy.");

		// Reads and metadata inspection never become changes. Built-in
		// writes are reconciled by content, so writing identical bytes or
		// restoring the baseline also disappears from the final list.
		using var verified = new TestWorkspace();
		var changed = verified.Write("workspace\\changed.txt", "before");
		var same = verified.Write("workspace\\same.txt", "same");
		var reverted = verified.Write("workspace\\reverted.txt", "original");
		var metadata = verified.Write("workspace\\metadata.txt", "metadata");
		var deleted = verified.Write("workspace\\deleted.txt", "delete me");
		var changedBeforeIntent = verified.Write("workspace\\late-intent.txt", "before");
		var observed = verified.Write("workspace\\observed.txt", "read only");
		var readOnly = verified.Write("workspace\\read-only.txt", "read only");
		File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
		var verifiedAnchor = WorkspaceChanges.Begin(verified.Workspace)!;
		foreach (var path in new[] { changed, same, reverted, metadata, deleted, Path.Combine(verified.Workspace, "created.txt") })
			WorkspaceChanges.RecordWriteIntent(verifiedAnchor, path);

		_ = File.ReadAllText(observed);
		_ = File.ReadLines(observed).Any(line => line.Contains("only", StringComparison.Ordinal));
		_ = Directory.EnumerateFiles(verified.Workspace).ToArray();
		_ = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(readOnly));
		_ = new FileInfo(observed).Attributes;
		File.WriteAllText(changed, "after");
		File.WriteAllText(same, "same");
		File.SetLastWriteTimeUtc(same, DateTime.UtcNow.AddMinutes(1));
		File.WriteAllText(reverted, "temporary");
		File.WriteAllText(reverted, "original");
		File.SetLastWriteTimeUtc(reverted, DateTime.UtcNow.AddMinutes(1));
		File.SetLastWriteTimeUtc(metadata, DateTime.UtcNow.AddMinutes(1));
		File.WriteAllText(Path.Combine(verified.Workspace, "created.txt"), "created");
		File.Delete(deleted);
		File.WriteAllText(changedBeforeIntent, "after");
		WorkspaceChanges.RecordWriteIntent(verifiedAnchor, changedBeforeIntent);

		Check.Equal("added created.txt, deleted deleted.txt, modified changed.txt, modified late-intent.txt",
			string.Join(", ", WorkspaceChanges.Since(verifiedAnchor)
				.Select(change => change.Kind + " " + change.Path).Order()),
			"Only final content differences belong in a loose-workspace summary");

		// A bounded scan can see a different set after one real deletion.
		// The unchanged file that crosses the cutoff is not a creation.
		using var bounded = new TestWorkspace();
		var first = bounded.Write("workspace\\a\\one.txt", "one");
		var removedAtBoundary = bounded.Write("workspace\\a\\two.txt", "two");
		var crossedBoundary = bounded.Write("workspace\\b\\observed.txt", "unchanged");
		File.SetAttributes(crossedBoundary, File.GetAttributes(crossedBoundary) | FileAttributes.ReadOnly);
		var changedPastBoundary = bounded.Write("workspace\\b\\z-changed.txt", "before");
		var boundedAnchor = WorkspaceChanges.Begin(bounded.Workspace, 2)!;
		WorkspaceChanges.RecordWriteIntent(boundedAnchor, changedPastBoundary);
		File.Delete(removedAtBoundary);
		_ = File.ReadAllText(crossedBoundary);
		File.WriteAllText(changedPastBoundary, "after");
		Check.Equal("deleted a/two.txt, modified b/z-changed.txt",
			string.Join(", ", WorkspaceChanges.Since(boundedAnchor)
				.Select(change => change.Kind + " " + change.Path).Order()),
			"Cutoff reconciliation must exclude an observed file and retain a verified write");
		Check.True(File.Exists(first), "The bounded fixture keeps its unchanged file.");

		// A workspace is often the folder above a checkout rather than
		// the checkout itself. A file inside the checkout still has its
		// history, and is diffed, compared and put back through it. A
		// file beside the checkout, or in a repository with no commit
		// yet, has none and is only reported.
		using var holder = new TestWorkspace();
		var checkout = Path.Combine(holder.Workspace, "checkout");
		var unborn = Path.Combine(holder.Workspace, "unborn");
		Directory.CreateDirectory(checkout);
		Directory.CreateDirectory(unborn);
		Git(checkout, "init -q -b main");
		Git(checkout, "config user.email fixture@example.invalid");
		Git(checkout, "config user.name Fixture");
		Git(unborn, "init -q -b main");
		holder.Write("workspace\\checkout\\tracked.txt", "old\n");
		holder.Write("workspace\\unborn\\draft.txt", "draft\n");
		holder.Write("workspace\\notes.txt", "loose\n");
		Git(checkout, "add -A");
		Git(checkout, "commit -q -m fixture");

		var outer = WorkspaceChanges.Begin(holder.Workspace);
		Check.True(outer is { Repositories.Count: 1, Stamps: not null } && outer.CanDiff("checkout/tracked.txt")
			&& !outer.CanDiff("notes.txt") && !outer.CanDiff("unborn/draft.txt"),
			"Only a repository with a commit is anchored, and only its files have an earlier copy.");

		File.WriteAllText(Path.Combine(checkout, "tracked.txt"), "new\n");
		File.WriteAllText(Path.Combine(checkout, "fresh.txt"), "fresh\n");
		File.WriteAllText(Path.Combine(unborn, "draft.txt"), "draft, edited\n");
		File.WriteAllText(Path.Combine(holder.Workspace, "notes.txt"), "loose, edited\n");
		var nestedChanges = WorkspaceChanges.Since(outer);
		Check.Equal(4, nestedChanges.Count,
			"Each change is reported once: " + string.Join(", ", nestedChanges.Select(change => change.Path)));
		var nested = nestedChanges.ToDictionary(change => change.Path, change => change.Kind);
		Check.Equal("modified", nested.GetValueOrDefault("checkout/tracked.txt"), "Report an edit inside a checkout");
		Check.Equal("added", nested.GetValueOrDefault("checkout/fresh.txt"), "Report a file created inside a checkout");
		Check.Equal("modified", nested.GetValueOrDefault("notes.txt"), "Report an edit beside a checkout");
		Check.Equal("modified", nested.GetValueOrDefault("unborn/draft.txt"), "Report an edit in a repository with no commit");

		var nestedDiff = WorkspaceChanges.Diff(outer, "checkout/tracked.txt");
		Check.True(nestedDiff.Contains("-old") && nestedDiff.Contains("+new"),
			"A file in a checkout is diffed against that checkout's history: " + nestedDiff);
		Check.True(WorkspaceChanges.Diff(outer, "checkout/fresh.txt").Contains("+fresh"),
			"A file created in a checkout is shown whole.");
		Check.Equal(string.Empty, WorkspaceChanges.Diff(outer, "notes.txt"),
			"A file beside a checkout offers no diff rather than a wrong one");

		// The file is handed over by the checkout's own git, so the
		// earlier copy comes from that checkout's history.
		var compare = WorkspaceChanges.DiffToolCommand(outer, "checkout/tracked.txt");
		Check.True(compare is not null && WorkspaceChanges.DiffToolCommand(outer, "notes.txt") is null,
			"Only a file with an earlier copy can be handed to a diff tool.");
		Check.Equal("old\nnew\n", ToolSees(compare!).Replace("\r\n", "\n"),
			"The diff tool must get the earlier copy first and the file as it is now second");

		Check.True(WorkspaceChanges.Revert(outer, "checkout/tracked.txt"), "Reverting a file in a checkout must succeed.");
		Check.Equal("old\n", File.ReadAllText(Path.Combine(checkout, "tracked.txt")).Replace("\r\n", "\n"),
			"Reverting puts a file in a checkout back from that checkout's history");
		Check.True(!WorkspaceChanges.Revert(outer, "notes.txt"), "A file beside a checkout has no earlier copy to put back.");

		// A workspace can also be a folder inside a checkout. Git names a
		// change from the top of the checkout unless told otherwise, but
		// reads a path it is handed from where it runs, so a change has
		// to be named from the workspace, and one above it left out.
		using var enclosing = new TestWorkspace();
		Git(enclosing.Root, "init -q -b main");
		Git(enclosing.Root, "config user.email fixture@example.invalid");
		Git(enclosing.Root, "config user.name Fixture");
		enclosing.Write("workspace\\mine.txt", "old\n");
		enclosing.Write("above.txt", "above\n");
		Git(enclosing.Root, "add -A");
		Git(enclosing.Root, "commit -q -m fixture");

		var enclosed = WorkspaceChanges.Begin(enclosing.Workspace);
		File.WriteAllText(Path.Combine(enclosing.Workspace, "mine.txt"), "new\n");
		File.WriteAllText(Path.Combine(enclosing.Workspace, "made.txt"), "made\n");
		File.WriteAllText(Path.Combine(enclosing.Root, "above.txt"), "above, edited\n");
		Check.Equal("added made.txt, modified mine.txt",
			string.Join(", ", WorkspaceChanges.Since(enclosed).Select(change => change.Kind + " " + change.Path).Order()),
			"A workspace inside a checkout lists its own changes, named from the workspace");
		var enclosedDiff = WorkspaceChanges.Diff(enclosed, "mine.txt");
		Check.True(enclosedDiff.Contains("-old") && enclosedDiff.Contains("+new"),
			"A file in a workspace inside a checkout is diffed by its listed name: " + enclosedDiff);
		Check.Equal("old\nnew\n", ToolSees(WorkspaceChanges.DiffToolCommand(enclosed, "mine.txt")!).Replace("\r\n", "\n"),
			"A file in a workspace inside a checkout is compared by its listed name");
		Check.True(WorkspaceChanges.Revert(enclosed, "mine.txt"), "Reverting a file in a workspace inside a checkout must succeed.");
		Check.Equal("old\n", File.ReadAllText(Path.Combine(enclosing.Workspace, "mine.txt")).Replace("\r\n", "\n"),
			"Reverting puts a file in a workspace inside a checkout back as it was");

		Check.Equal(0, WorkspaceChanges.Since(null).Count, "No anchor means nothing to report");
		Check.True(WorkspaceChanges.Begin(Path.Combine(workspace.Root, "absent")) is null,
			"A workspace that is not there cannot be watched.");
		Console.WriteLine("PASS workspace changes use Git or verified loose-file state without cutoff or read false positives");

		// Runs a diff tool command with a stand-in tool that prints the
		// two files it was given. Settings passed in the environment
		// outrank every config file, so the user's own tool never opens.
		static string ToolSees(System.Diagnostics.ProcessStartInfo command)
		{
			var start = new System.Diagnostics.ProcessStartInfo
			{
				FileName = command.FileName,
				Arguments = command.Arguments,
				WorkingDirectory = command.WorkingDirectory,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			start.Environment["GIT_CONFIG_COUNT"] = "2";
			start.Environment["GIT_CONFIG_KEY_0"] = "diff.tool";
			start.Environment["GIT_CONFIG_VALUE_0"] = "probe";
			start.Environment["GIT_CONFIG_KEY_1"] = "difftool.probe.cmd";
			start.Environment["GIT_CONFIG_VALUE_1"] = "cat \"$LOCAL\" \"$REMOTE\"";
			using var process = System.Diagnostics.Process.Start(start)!;
			var output = process.StandardOutput.ReadToEnd();
			process.StandardError.ReadToEnd();
			process.WaitForExit(20_000);
			return output;
		}

		static string? Git(string workspace, string arguments)
		{
			try
			{
				using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
				{
					FileName = "git",
					Arguments = arguments,
					WorkingDirectory = workspace,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true,
				});
				if (process is null) return null;
				var output = process.StandardOutput.ReadToEnd();
				process.StandardError.ReadToEnd();
				process.WaitForExit(20_000);
				return output;
			}
			catch (Exception)
			{
				return null;
			}
		}
	}

	/// <summary>
	/// Typed commands. The risk worth checking is not that a command	/// fails to run, but that an ordinary message is mistaken for one
	/// and never reaches the model.
	/// </summary>
	private static void CheckSlashCommands()
	{
		Check.True(SlashCommands.Parse("/help") is { } help && help.Command.Name == "/help",
			"A bare command must be recognized.");
		Check.True(SlashCommands.Parse("  /HELP  ") is not null, "Commands ignore case and surrounding space.");
		Check.True(SlashCommands.Parse("/attach notes.txt") is { } attach && attach.Argument == "notes.txt",
			"Everything after the command is its argument.");
		Check.True(
			SlashCommands.Parse("/phase-run [file:phase-manifest.json]") is { } phaseRun
			&& phaseRun.Argument == "[file:phase-manifest.json]",
			"The coordinated-run command keeps its manifest reference.");

		Check.True(SlashCommands.Parse("/nonesuch") is null, "An unknown command is an ordinary message.");
		Check.True(SlashCommands.Parse("Look at /help in the docs") is null,
			"A message that mentions a command is not a command.");
		Check.True(SlashCommands.Parse("/help\r\nand then explain it") is null,
			"A command is one line, never the opening of a longer message.");
		Check.True(SlashCommands.Parse("") is null && SlashCommands.Parse(null) is null,
			"An empty prompt is not a command.");

		Check.True(SlashCommands.Suggest("/").Count == SlashCommands.All.Count, "A lone slash offers everything.");
		Check.Equal(1, SlashCommands.Suggest("/pa").Count, "Offer only what matches what is typed");
		Check.Equal("/past", SlashCommands.Suggest("/pa")[0].Name, "Complete the typed prefix");
		Check.Equal(0, SlashCommands.Suggest("/help").Count, "A command typed in full has nothing left to complete");
		Check.Equal(0, SlashCommands.Suggest("/attach notes.txt").Count,
			"Stop offering commands once an argument is being typed");
		Check.Equal(0, SlashCommands.Suggest("explain /help").Count, "Never offer commands mid-sentence");

		var listed = SlashCommands.HelpText();
		foreach (var command in SlashCommands.All)
		{
			Check.True(listed.Contains(command.Name, StringComparison.Ordinal),
				"The command list must name every command: " + command.Name);
			Check.True(command.Name.StartsWith(SlashCommands.Prefix, StringComparison.Ordinal)
				&& command.Name.Length > 1, "Every command needs a name after its prefix.");
			Check.True(SlashCommands.Parse(command.Name) is not null,
				"Every listed command must parse: " + command.Name);
		}
		Check.True(listed.Contains("[file:name]") && listed.Contains("[skill:name]"),
			"The local help output must explain both prompt reference triggers.");

		var listing = NoticeFormatter.Listing("Commands", "/help  <b>");
		Check.True(listing.Rendered.Contains("&lt;b&gt;", StringComparison.Ordinal)
			&& listing.Rendered.Contains("kp-listing-body", StringComparison.Ordinal),
			"A listing keeps its columns in a pre block and escapes what it shows.");
	}

	private static void CheckBackgroundTaskDiagnostics()
	{
		var started = DateTimeOffset.UtcNow.AddMinutes(-2);
		var snapshots = new BackgroundTaskSnapshot[]
		{
			new(
				new GitHub.Copilot.Rpc.TaskInfoShell
				{
					Id = "build-shell",
					Command = "dotnet build",
					Description = "Build solution",
					AttachmentMode = GitHub.Copilot.Rpc.TaskShellInfoAttachmentMode.Attached,
					StartedAt = started,
					Status = GitHub.Copilot.Rpc.TaskStatus.Running,
				},
				new GitHub.Copilot.Rpc.TaskProgressShell
				{
					Pid = 42,
					RecentOutput = "Compiling TurboPilot",
				}),
			new(
				new GitHub.Copilot.Rpc.TaskInfoAgent
				{
					Id = "review-agent",
					AgentType = "code-review",
					Description = "Review the implementation",
					DisplayName = "Review changes",
					Prompt = "Review changes.",
					StartedAt = started.AddSeconds(1),
					Status = GitHub.Copilot.Rpc.TaskStatus.Idle,
					ToolCallId = "tool-review",
				},
				new GitHub.Copilot.Rpc.TaskProgressAgent
				{
					LatestIntent = "Checking event handling",
					RecentActivity = [],
				}),
		};

		var text = BackgroundTaskDiagnostics.Describe(snapshots);
		Check.True(text.Contains("build-shell  shell  running")
			&& text.Contains("Compiling TurboPilot")
			&& text.Contains("review-agent  agent  idle")
			&& text.Contains("Checking event handling"),
			"Describe tracked shell and agent progress for the diagnostics listing.");
		Check.Equal("No background tasks are tracked.", BackgroundTaskDiagnostics.Describe([]),
			"Say plainly when the runtime tracks no background work.");
	}

	private static void CheckPromptReferences()
	{
		var attachment = @"C:\work\reference.txt";
		var skill = new CustomizationItem
		{
			FilePath = @"C:\kit\skills\doublecheck\SKILL.md",
			Name = "doublecheck",
		};
		var disabled = new CustomizationItem
		{
			FilePath = @"C:\kit\skills\disabled\SKILL.md",
			Name = "disabled",
			Enabled = false,
		};

		var file = PromptReferences.Suggest("Compare [f", [attachment], [skill, disabled]);
		Check.True(file is { Start: 8, Length: 2 } && file.Suggestions.Count == 1,
			"The [f trigger must find the unfinished token at the caret.");
		Check.Equal("[file:reference.txt]", file!.Suggestions[0].Marker,
			"A file completion inserts its display name, not its path.");

		var filtered = PromptReferences.Suggest("Compare [file:ref", [attachment], [skill]);
		Check.True(filtered is { Suggestions.Count: 1 },
			"The canonical file prefix must filter the attachment list.");
		Check.True(PromptReferences.Suggest("Read [features]", [attachment], [skill]) is null,
			"Completed Markdown link text must not remain a reference trigger.");
		Check.True(PromptReferences.Suggest("word[f", [attachment], [skill]) is null,
			"A reference trigger must begin at a token boundary.");

		var skills = PromptReferences.Suggest("Apply [s", [attachment], [skill, disabled]);
		Check.True(skills is { Suggestions.Count: 1 }
			&& skills.Suggestions[0].Marker == "[skill:doublecheck]",
			"The [s trigger must offer enabled skills and exclude disabled ones.");

		var customizationFile = @"C:\kit\prompts\review.md";
		var resolved = PromptReferences.Resolve(
			"Use [file:review.md], then [skill:doublecheck].",
			[],
			[customizationFile],
			["doublecheck"]);
		Check.True(resolved.Success && resolved.Attachments.SequenceEqual([customizationFile]),
			"A customization file marker must attach that file before sending.");
		Check.True(!PromptReferences.Resolve(
			"Apply [skill:missing].", [], [], ["doublecheck"]).Success,
			"An unavailable skill marker must fail explicitly.");
		Check.True(!PromptReferences.Resolve(
			"Read [file:same.txt].",
			[@"C:\one\same.txt", @"C:\two\same.txt"],
			[],
			[]).Success,
			"Duplicate attachment names must not resolve arbitrarily.");
		Check.True(PromptReferences.SystemInstructions.Contains("[file:NAME]")
			&& PromptReferences.SystemInstructions.Contains("[skill:NAME]"),
			"The session instructions must define the marker protocol.");
	}

	/// <summary>
	/// What a session reports it is running with. The point of the
	/// listing is to find the one item that should not be there, so the
	/// check is that items are named and that an off switch is stated
	/// rather than shown as an empty list.
	/// </summary>
	private static void CheckSessionDetails()
	{
		var library = new CustomizationLibrary();
		library.Instructions[@"C:\kit\a.instructions.md"] =
			new CustomizationItem { FilePath = @"C:\kit\a.instructions.md", Name = "house-style", Enabled = true };
		library.Skills[@"C:\kit\skills\pdf\SKILL.md"] =
			new CustomizationItem { FilePath = @"C:\kit\skills\pdf\SKILL.md", Name = "pdf", Enabled = true };
		library.Skills[@"C:\kit\skills\off\SKILL.md"] =
			new CustomizationItem { FilePath = @"C:\kit\skills\off\SKILL.md", Name = "unused", Enabled = false };
		library.Agents[@"C:\kit\agents\duck.md"] =
			new CustomizationItem { FilePath = @"C:\kit\agents\duck.md", Name = "duck", Enabled = true };

		var options = new ChatSessionOptions
		{
			WorkspaceFolder = @"C:\work",
			Model = "fusion",
			FusionTier = "max",
			ContextTier = AvailableContextTier.LongContextId,
			ContextWindowTokens = 922000,
			Mode = "duck",
			Customizations = library,
		};

		var text = SessionDetails.Describe(options, "session-123", @"C:\app\turbopilot.instructions.md");
		Check.True(text.Contains("session-123") && text.Contains(@"C:\work"),
			"The listing must name the session and the workspace");
		Check.True(text.Contains("Context tier") && text.Contains("long")
			&& text.Contains("922,000 tokens"),
			"The listing must name the selected context tier and its budget.");
		Check.True(text.Contains("Fusion tier") && text.Contains("max"),
			"The listing must name the active Fusion routing tier.");
		Check.True(text.Contains("house-style") && text.Contains(@"C:\kit\a.instructions.md"),
			"An instruction must be named with the file it came from");
		Check.True(text.Contains("pdf") && !text.Contains("unused"),
			"Only what is enabled is in force, so only that is listed");
		Check.True(text.Contains("duck  (in use)"),
			"The agent the mode selected must say so; that is the one that changes the answers");
		Check.True(text.Contains(@"C:\app\turbopilot.instructions.md"),
			"The presentation instructions are part of what the session runs with");
		Check.True(text.Contains("None are enabled."), "An empty list says so rather than showing nothing");

		var off = SessionDetails.Describe(options with { ApplyInstructions = false, PreloadSkills = false },
			null, null);
		Check.True(off.Contains("Apply Instructions is off") && off.Contains("Preload Skills is off"),
			"A switch that is off must be stated, not shown as an empty list");
		Check.True(off.Contains("none") && off.Contains("not loaded"),
			"A session that has not started still describes itself");

		var autopilot = SessionDetails.Describe(options with { Mode = "Autopilot" }, null, null);
		Check.True(autopilot.Contains("Autopilot approves every request"),
			"The mode that grants everything must say so where permissions are read");
	}

	private static void CheckConfiguration()
	{		using var workspace = new TestWorkspace();
		var library = workspace.CreateLibrary();
		var serverFile = workspace.Write("servers.mcp.json", """
			{"servers":{"enabled":{"type":"http","url":"http://127.0.0.1:5000/mcp","headers":{"Authorization":"fixture-value"}},"no-tools":{"type":"http","url":"http://127.0.0.1:5000/mcp","tools":[]},"disabled":{"type":"unsupported"}}}
			""");
		library.McpServers["enabled"] = new() { Name = "enabled", Element = "enabled", FilePath = serverFile };
		library.McpServers["disabled"] = new() { Name = "disabled", Element = "disabled", FilePath = serverFile, Enabled = false };
		var options = new ChatSessionOptions
		{
			WorkspaceFolder = workspace.Workspace,
			Model = "fusion",
			FusionTier = "high",
			ContextTier = AvailableContextTier.LongContextId,
			ReasoningEffort = "high",
			Mode = "writer.agent",
			Customizations = library,
		};
		var config = new SessionConfig();
		SessionConfiguration.Apply(config, options, workspace.ApplicationInstructionsPath);
		var system = config.SystemMessage!.Content!;
		Check.True(system.Contains("ENABLED_INSTRUCTION_SENTINEL") && system.Contains("ENABLED_SKILL_SENTINEL"), "Enabled content must be preloaded.");
		Check.True(system.Contains("[file:NAME]") && system.Contains("[skill:NAME]"),
			"Every session must receive the compact prompt reference protocol.");
		Check.True(!system.Contains("DISABLED_"), "Disabled content must not be preloaded.");
		Check.True(system.Contains("**/*.cs"), "Instruction file scope must survive.");
		Check.Equal(false, config.EnableConfigDiscovery, "Automatic discovery must not undo the user's choices");
		Check.Equal(true, config.SkipCustomInstructions, "Unselected instructions must stay disabled");
		Check.Equal(false, config.EnableOnDemandInstructionDiscovery, "On-demand loading must honor instruction choices");
		Check.Equal(1, config.SkillDirectories!.Count, "Only enabled skill paths may be registered");
		Check.True(config.SkillDirectories[0].EndsWith("enabled-skill"), "Pass the selected skill folder, not its siblings.");
		Check.Equal("writer.agent", config.Agent, "Activate the selected agent");
		Check.Equal(1, config.CustomAgents!.Count, "Exclude disabled agents");
		Check.Equal("Writes fixture responses", config.CustomAgents[0].Description, "Parse multiline YAML");
		Check.Equal(0, config.CustomAgents[0].Tools!.Count, "Preserve an explicit empty tool allowlist");
		Check.Equal(1, config.CustomAgents[0].Skills!.Count, "Agents cannot preload disabled skills");
		Check.Equal("high", config.ReasoningEffort, "Apply reasoning effort");
		Check.Equal(ContextTier.LongContext, config.ContextTier, "Apply the selected context tier");
		Check.Equal(GitHub.Copilot.Rpc.FusionTier.High, config.Capi?.FusionTier,
			"Apply the selected Copilot Fusion tier.");
		Check.Equal(1, config.McpServers!.Count, "Only enabled servers may be started");
		Check.Equal("*", config.McpServers["enabled"].Tools!.Single(), "Register all tools explicitly when no server filter is supplied");
		Check.Equal(0, McpConfig.ReadServerConfiguration(serverFile, "no-tools").Tools!.Count, "Preserve an explicit empty server tool filter");
		Check.True(!system.Contains("fixture-value"), "Server credentials must not enter the system prompt.");

		var resume = new ResumeSessionConfig();
		SessionConfiguration.Apply(resume, options with { ApplyInstructions = false, PreloadSkills = false }, workspace.ApplicationInstructionsPath);
		Check.True(!resume.SystemMessage!.Content!.Contains("_SENTINEL"), "Both loading switches must apply to resumed sessions.");
		Check.Equal(false, resume.EnableSkills, "Preload off must disable automatic skill loading");
		Check.Equal(0, resume.SkillDirectories!.Count, "Preload off must not register skill folders");
		Check.Equal(0, resume.CustomAgents![0].Skills!.Count, "Preload off must also apply to custom agents");
		Check.Throws<InvalidOperationException>(() => SessionConfiguration.Apply(new SessionConfig(), options with { Mode = "disabled-agent" }, workspace.ApplicationInstructionsPath));
		Check.Throws<InvalidOperationException>(() => SessionConfiguration.Apply(new SessionConfig(), options with { UseByok = true }, workspace.ApplicationInstructionsPath));

		var provider = new SessionConfig();
		SessionConfiguration.Apply(provider, options with
		{
			UseByok = true, ByokEndpoint = "http://127.0.0.1:5001/v1", ByokApiKey = "fixture-key", ContextWindowTokens = 32768,
		}, workspace.ApplicationInstructionsPath);
		Check.Equal("http://127.0.0.1:5001/v1", provider.Provider!.BaseUrl, "Use the selected endpoint");
		Check.Equal("fixture-key", provider.Provider.ApiKey, "Use the selected credential only for the provider");
		Check.True(provider.Provider.MaxPromptTokens == 32768, "Apply the selected context limit.");
		Check.True(provider.ContextTier is null, "A BYOK provider uses its numeric limit, not a Copilot context tier");
		var malformed = workspace.Write("malformed.md", "---\nname: [broken\n---\nbody");
		Check.Throws<YamlDotNet.Core.YamlException>(() => FrontMatter.ReadDocument(malformed));
	}

	private static void CheckApplicationInstructions()
	{
		using var workspace = new TestWorkspace();
		var path = workspace.ApplicationInstructionsPath;
		var options = new ChatSessionOptions { Customizations = workspace.CreateLibrary() };
		var config = new SessionConfig();
		SessionConfiguration.Apply(config, options, path);
		var initial = File.ReadAllBytes(path);
		var content = config.SystemMessage!.Content!;
		Check.Equal(SystemMessageMode.Append, config.SystemMessage.Mode, "Append instead of replacing the runtime instructions");
		Check.True(content.Contains("Markdown") && content.Contains("mermaid") && content.Contains("![")
			&& content.Contains("kp-path:") && content.Contains("https://"), "Provision presentation guidance for all supported visuals");
		Check.True(content.IndexOf("TurboPilot application instructions") > content.IndexOf("ENABLED_INSTRUCTION_SENTINEL"),
			"Append app guidance after enabled instructions.");
		Check.True(!content.Contains("description: 'Presentation"), "Do not send instruction front matter.");
		SessionConfiguration.Apply(new SessionConfig(), options, path);
		Check.True(initial.SequenceEqual(File.ReadAllBytes(path)), "Do not rewrite an existing file.");

		File.WriteAllText(path, "USER_EDITED_APP_GUIDANCE");
		var resume = new ResumeSessionConfig();
		SessionConfiguration.Apply(resume, options with { ApplyInstructions = false, PreloadSkills = false }, path);
		Check.True(resume.SystemMessage!.Content!.Contains("USER_EDITED_APP_GUIDANCE")
			&& !resume.SystemMessage.Content.Contains("ENABLED_INSTRUCTION_SENTINEL"), "Reload user edits on resume, independently of workspace instruction loading.");
		SessionConfiguration.Apply(config, options, path);
		Check.True(config.SystemMessage!.Content!.Contains("USER_EDITED_APP_GUIDANCE"), "Reload edits for new sessions too.");
		File.WriteAllText(path, "");
		SessionConfiguration.Apply(config, options, path);
		Check.Equal("", File.ReadAllText(path), "An intentionally empty file must not restore the defaults.");
		File.WriteAllText(path, "---\ndescription: [broken\n---\nbody");
		Check.Throws<InvalidOperationException>(() => SessionConfiguration.Apply(config, options, path));
		using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
			Check.Throws<InvalidOperationException>(() => SessionConfiguration.Apply(config, options, path));
		File.Delete(path);
		SessionConfiguration.Apply(config, options, path);
		Check.True(initial.SequenceEqual(File.ReadAllBytes(path)), "Recreate missing defaults.");
	}

	private static void CheckExternalTools()
	{
		using var workspace = new TestWorkspace();
		var path = workspace.ScriptsPath;
		var scripts = ExternalTools.EnsureScripts(path);
		Check.Equal(path, scripts, "Use the supplied helper path");
		var initial = File.ReadAllBytes(path);
		Check.True(Encoding.UTF8.GetString(initial).Contains("function current_root"), "Provision the bundled helper functions.");
		File.WriteAllText(path, "function fixture_helper {}");
		ExternalTools.EnsureScripts(path);
		Check.Equal("function fixture_helper {}", File.ReadAllText(path), "Never overwrite an edited helper file");
		File.Delete(path);
		ExternalTools.EnsureScripts(path);
		Check.True(initial.SequenceEqual(File.ReadAllBytes(path)), "Recreate a deleted helper file from the defaults.");

		var quoted = Path.Combine(workspace.Root, "scripts", "o'brien.ps1");
		File.Copy(path, quoted);
		var shell = ExternalTools.BuildPowerShell(workspace.Workspace, quoted);
		Check.Equal($"-NoExit -Command \". '{quoted.Replace("'", "''")}'\"", shell.Arguments, "Dot the helper file, escaping quotes");
		Check.Equal(workspace.Workspace, shell.WorkingDirectory, "Open the shell in the workspace");
		Check.True(shell.UseShellExecute, "Let the shell own its own window.");
		Check.True(shell.FileName.EndsWith("pwsh.exe", StringComparison.OrdinalIgnoreCase)
			|| shell.FileName == "powershell.exe", "Prefer PowerShell 7 and fall back to Windows PowerShell.");
		Check.Equal("-NoExit", ExternalTools.BuildPowerShell(workspace.Workspace, null).Arguments,
			"Open a plain shell when there are no helper functions");
		Check.Equal("-NoExit", ExternalTools.BuildPowerShell(workspace.Workspace, Path.Combine(workspace.Root, "gone.ps1")).Arguments,
			"Open a plain shell when the helper file is missing");

		var explorer = ExternalTools.BuildExplorer(workspace.Workspace);
		Check.Equal("explorer.exe", explorer.FileName, "Open File Explorer");
		Check.Equal($"\"{workspace.Workspace}\"", explorer.Arguments, "Open Explorer on the workspace");
		var editor = ExternalTools.BuildVsCode(workspace.Workspace);
		Check.Equal("code", editor.FileName, "Resolve the VS Code launcher on PATH");
		Check.Equal($"\"{workspace.Workspace}\"", editor.Arguments, "Open VS Code on the workspace");
		Check.True(editor.UseShellExecute, "A PATH shim needs the shell to resolve it.");

		var file = workspace.Write("workspace\\src\\editor file.cs", "class Fixture {}");
		var defaultEditor = ExternalTools.BuildDefaultEditor(file);
		Check.Equal(file, defaultEditor.FileName, "Give a file to its registered application");
		Check.Equal("open", defaultEditor.Verb, "Use the registered open verb");
		Check.True(defaultEditor.UseShellExecute, "Let Windows resolve the registered file application.");

		var vsCodeFile = ExternalTools.BuildVsCodeFile(file);
		Check.Equal("code", vsCodeFile.FileName, "Use the VS Code launcher as the file fallback");
		Check.Equal($"\"{file}\"", vsCodeFile.Arguments, "Give the fallback the exact file path");
		Check.True(vsCodeFile.UseShellExecute, "Let the shell resolve the VS Code launcher.");

		var launches = new List<ProcessStartInfo>();
		ExternalTools.OpenFile(file, startInfo =>
		{
			launches.Add(startInfo);
			if (launches.Count == 1)
				throw new System.ComponentModel.Win32Exception(1155);
		});
		Check.Equal(2, launches.Count, "Retry a file exactly once when Windows has no association");
		Check.Equal(file, launches[0].FileName, "Try the registered application first");
		Check.Equal("code", launches[1].FileName, "Fall back to VS Code when no application is registered");
	}

	private static void CheckWorkspaceReadme()
	{
		using var workspace = new TestWorkspace();
		Check.True(WorkspaceReadme.Find(workspace.Workspace) is null, "A workspace without a readme must offer nothing.");
		Check.True(WorkspaceReadme.Find(null) is null, "No workspace means no readme.");
		Check.True(WorkspaceReadme.Find(Path.Combine(workspace.Root, "gone")) is null, "A missing folder must not throw.");
		workspace.Write("workspace\\docs\\README.md", "nested");
		Check.True(WorkspaceReadme.Find(workspace.Workspace) is null, "Only the workspace root describes the project.");

		var text = workspace.Write("workspace\\README.txt", "plain");
		Check.Equal(text, WorkspaceReadme.Find(workspace.Workspace), "Fall back to a plain-text readme");
		var markdown = workspace.Write("workspace\\README.md", "markdown");
		Check.Equal(markdown, WorkspaceReadme.Find(workspace.Workspace), "Prefer the markdown readme");
		Check.True(WorkspaceReadme.Find(workspace.Workspace.ToUpperInvariant())?.EndsWith("README.md", StringComparison.Ordinal) == true,
			"Match the workspace path as Windows does, without regard to case.");

		Check.True(WorkspaceReadme.Question(markdown).Contains("README.md"), "Name the file being offered.");
		var prompt = WorkspaceReadme.Prompt(markdown);
		Check.True(prompt.Contains("README.md") && prompt.Contains("wait for my instructions")
			&& prompt.Contains("do not start any work yet"), "Ask only for orientation, then a stop.");
	}

	/// <summary>
	/// The shortening behind the session badge and the Past Sessions
	/// rows. Model IDs and descriptions are what drive a dialog past the
	/// width it was given, so the guarantee is a hard ceiling, not a
	/// tidier average.
	/// </summary>
	private static void CheckShortText()
	{
		Check.Equal("short", ShortText.Clip("  short  ", 20), "Leave text within budget alone, trimmed");
		Check.Equal("", ShortText.Clip("anything", 0), "A budget of nothing yields nothing");
		Check.Equal(10, ShortText.Clip(new string('x', 400), 10).Length, "Never exceed the budget, ellipsis included");
		Check.True(ShortText.Clip(new string('x', 400), 10).EndsWith("...", StringComparison.Ordinal), "Mark text that was cut.");
		Check.Equal("ab", ShortText.Clip("abcdef", 2), "A budget too small for an ellipsis just cuts");

		Check.Equal("qwen3-coder-30b:4",
			ShortText.Model("Qwen3-Coder-30B-A3B-Instruct-GGUF/qwen3-coder-30b:4"),
			"Keep the segment that distinguishes one model from another");
		Check.Equal("gpt-5", ShortText.Model("gpt-5"), "Leave an unqualified model alone");
		Check.Equal("publisher/", ShortText.Model("publisher/", 34), "A trailing separator is not a segment break");
		Check.Equal(34, ShortText.Model("vendor/" + new string('m', 200)).Length, "Clip the segment too");

		Check.Equal("TurboPilot", ShortText.Workspace(@"D:\dev\projects\TurboPilot"),
			"A workspace is known by its folder, not by the path every project shares");
		Check.Equal("TurboPilot", ShortText.Workspace(@"D:\dev\projects\TurboPilot\"),
			"A trailing separator is not a folder of its own");
		Check.Equal("work", ShortText.Workspace("/home/me/work"), "Either separator ends a segment");
		Check.Equal("D:", ShortText.Workspace(@"D:\"), "A drive root has no leaf to take and stands for itself");
		Check.Equal("", ShortText.Workspace(null), "No workspace yields nothing to show");
		Check.Equal(24, ShortText.Workspace(new string('w', 90)).Length, "A long folder name is clipped like the rest");

		Check.Equal(@"D:\dev\projects\TurboPilot", ShortText.WorkspacePath(@"D:\dev\projects\TurboPilot"),
			"A workspace path within budget is shown whole");
		var longPath = @"D:\" + new string('d', 80) + @"\project";
		Check.Equal(48, ShortText.WorkspacePath(longPath, 48).Length, "A long path never exceeds its budget");
		Check.True(ShortText.WorkspacePath(longPath, 48).StartsWith("...", StringComparison.Ordinal),
			"A path is cut from the front so its tail stays visible");
		Check.True(ShortText.WorkspacePath(longPath, 48).EndsWith(@"\project", StringComparison.Ordinal),
			"The distinguishing tail of a path survives the cut");
		Check.Equal("", ShortText.WorkspacePath(null), "No workspace path yields nothing to show");

		var record = new SessionRecord
		{
			SessionId = "workspace-" + new string('9', 60),
			Options = new ChatSessionOptions
			{
				Model = "registry.example.com/org/" + new string('m', 120),
				WorkspaceFolder = @"D:\dev\projects\TurboPilot",
			},
			Description = new string('d', 400),
		};
		Check.True(record.DisplayLabel.Length < 140, "A Past Sessions row must stay a predictable width.");
		Check.True(record.DisplayLabel.Contains("TurboPilot"), "A row must name the folder the session ran against.");
		Check.True(!record.DisplayLabel.Contains('m'), "The model belongs in the details, not in the row.");

		record.Summary = "Reworked the Past Sessions listing";
		Check.True(record.DisplayLabel.EndsWith("Reworked the Past Sessions listing", StringComparison.Ordinal),
			"A summary says what the session turned out to be, so it wins over the opening prompt.");

		record.Summary = "1.";
		record.Description = "Rework the listing";
		Check.True(record.DisplayLabel.EndsWith("Rework the listing", StringComparison.Ordinal),
			"A fragment stored by an earlier build is declined rather than shown.");

		record.Summary = "";
		record.Description = "";		Check.True(record.DisplayLabel.Length < 90 && record.DisplayLabel.Contains("workspace-"),
			"A row with nothing said about it still names its session.");

		var homeless = new SessionRecord { SessionId = "s1", Options = new ChatSessionOptions() };
		Check.True(homeless.DisplayLabel.Contains("no workspace"),
			"A session without a workspace says so rather than leaving the column blank.");
	}

	/// <summary>
	/// The one sentence kept for the archive. The summarizer writes prose
	/// with markdown in it, and a list row shows whatever it is given
	/// literally, so what matters is that one plain sentence comes out.
	/// </summary>
	/// <summary>
	/// The one line the archive keeps. The model is asked for a short
	/// label, but an answer can still arrive narrated, decorated or
	/// stepped, and a list row shows whatever it is given literally. What
	/// has to hold is that one short plain label comes out, and that
	/// nothing which is not one is stored at all.
	/// </summary>
	private static void CheckArchiveLine()
	{
		Check.Equal("Reworked the Past Sessions listing",
			ChatService.ArchiveLine("## Overview\r\n\r\nThe session reworked the Past Sessions listing. It also added tests."),
			"Take the first sentence, leave the heading behind and drop the subject every row shares");

		// The reported failure: a numbered step's marker was read as a
		// whole sentence and the row recorded "1.".
		Check.Equal("Reworked the Past Sessions listing to lead with the summary",
			ChatService.ArchiveLine("1. Reworked the Past Sessions listing to lead with the summary. 2. Added tests."),
			"A step number is structure, not a sentence");
		Check.Equal("Reworked the Past Sessions listing to lead with the summary",
			ChatService.ArchiveLine("## Work done\r\n\r\n1) **Reworked** the Past Sessions listing to lead with the summary.\r\n2) Added tests."),
			"Either step marker comes off, with the emphasis around it");
		Check.Equal("Reworked the listing and moved the model into the details",
			ChatService.ArchiveLine("- Reworked the listing and moved the model into the details."),
			"A bullet is structure too");

		Check.Equal("Added a summary written at shutdown",
			ChatService.ArchiveLine("- **The session** added a `summary` written at shutdown."),
			"Strip the decoration a row would otherwise show literally");
		Check.Equal("Work continued on the e.g. archive line",
			ChatService.ArchiveLine("Work continued on the e.g. archive line. More followed."),
			"An abbreviation is not the end of the sentence");

		// A row is scanned among others, so the subject it shares with
		// every other row is width spent saying nothing.
		Check.Equal("Read and summarized README then wrote a short story about a robot assistant",
			ChatService.ArchiveLine("I read and summarized README then wrote a short story about a robot assistant."),
			"A narrated opener is dropped and the line reads as a label");
		Check.Equal("Reworked the archive summary",
			ChatService.ArchiveLine("In this session we reworked the archive summary."),
			"A wordier opener comes off the same way");

		Check.Equal("", ChatService.ArchiveLine(""), "Nothing said yields nothing stored");
		Check.Equal("", ChatService.ArchiveLine("# Heading\r\n\r\n## Another"), "Headings alone say nothing about a session");
		Check.Equal("", ChatService.ArchiveLine("Summary:\r\n\r\n1.\r\n2."), "A row must never record a bare step marker");
		Check.Equal("", ChatService.ArchiveLine("Done."), "A fragment is not a label");
		Check.Equal("", ChatService.ArchiveLine(new string('w', 400)),
			"One unbroken word is not a label however long it runs");

		var long_ = ChatService.ArchiveLine(string.Join(" ", Enumerable.Repeat("work continued steadily", 60)));
		Check.True(long_.Length is > 0 and <= 100, "A line that never ends is cut to what a row can show: " + long_);

		foreach (var sample in new[]
		{
			"## Overview\r\n\r\n1. Reworked the Past Sessions listing to lead with the summary.\r\n2. Added tests.",
			"First line\r\nsecond line of the same thought. Third.",
			"> Quoted the session summary across two lines\r\n> of a wrapped block quote.",
			"I read and summarized README then wrote a short story about a robot assistant.",
		})
		{
			var line = ChatService.ArchiveLine(sample);
			Check.True(!line.Contains('\n') && !line.Contains('\r'),
				"A row is one line, so the label must never carry a break: " + line);
			Check.True(line.Length == 0 || ChatService.ArchiveLine(line) == line,
				"A stored label must survive being distilled again: " + line);
		}
	}

	/// <summary>
	/// The restart context for a session that ended with its transcript
	/// alone. No model summarized it, so the transcript is what a
	/// continuation gets: its tail within a bound, the user's own
	/// requests quoted, and nothing at all when the saved session holds
	/// nothing usable.
	/// </summary>
	private static void CheckTranscriptBootstrap()
	{
		var options = new ChatSessionOptions { WorkspaceFolder = @"D:\dev\work\site", Model = "test-model" };
		var record = new SessionRecord { SessionId = "t-1", Options = options };
		record.Requests.AddRange(["Fix the parser.", "Add tests for it."]);

		var bootstrap = ChatService.TranscriptBootstrap(record, "You: Fix the parser.\r\nParser fixed and building.")
			?? throw new InvalidOperationException("A saved transcript must carry a continuation.");
		Check.Equal("t-1", bootstrap.SourceSessionId, "Name the session the transcript came from");
		Check.Equal(@"D:\dev\work\site", bootstrap.Workspace, "Transcript context belongs to the saved workspace");
		Check.True(bootstrap.Summary.Contains("Parser fixed and building"),
			"The transcript tail is the context: " + bootstrap.Summary);
		Check.True(bootstrap.Summary.Contains("no model summary"),
			"The model must be told the context is a raw transcript, not a summary");
		Check.Equal(2, bootstrap.RecentRequests.Count, "Carry the user's own requests exactly");
		Check.Equal("Fix the parser.", bootstrap.RecentRequests[0], "Keep the opening request first");

		var huge = ChatService.TranscriptBootstrap(record, new string('3', 2000) + new string('7', ChatService.TranscriptHandoffChars + 8000))
			?? throw new InvalidOperationException("A long transcript still carries its tail.");
		Check.True(huge.Summary.Contains(ChatService.TranscriptOmitted),
			"An omitted earlier part is said, not silently dropped");
		Check.True(huge.Summary.Contains('7') && !huge.Summary.Contains('3'),
			"The tail survives the cut and the earlier part does not");
		Check.True(huge.Summary.Length <= ChatService.TranscriptHandoffChars + 400,
			"A resumed session must not spend its whole context before it starts");

		var nothing = ChatService.TranscriptBootstrap(
			new SessionRecord { SessionId = "t-2", Options = options }, "   ");
		Check.True(nothing is null, "A saved session with no transcript and no requests carries nothing");

		var requestsOnly = ChatService.TranscriptBootstrap(record, "")
			?? throw new InvalidOperationException("Requests alone are worth carrying.");
		Check.True(requestsOnly.Summary.Length > 0 && !requestsOnly.Summary.Contains("follows"),
			"With no transcript kept, the summary says so without promising one");

		Check.True(ChatService.TranscriptBootstrap(
			new SessionRecord { SessionId = "t-3", Options = new ChatSessionOptions() }, "text") is null,
			"A session without a workspace cannot be resumed with context");
	}

	/// <summary>
	/// The settings a session carries: the customization lists it ran
	/// with and the permissions in force, saved with the record and given
	/// back on resume. Without these a resumed session silently adopts
	/// whatever is configured at the moment it is reopened.
	/// </summary>
	private static void CheckSessionSnapshot()
	{
		using var workspace = new TestWorkspace();
		var library = new CustomizationLibrary();
		Check.True(!library.HasItems, "An empty library has nothing to restore.");
		var instruction = workspace.Write("instructions\\house.instructions.md", "House rules.");
		library.Instructions[instruction] = new() { Name = "house", FilePath = instruction, Enabled = false };
		Check.True(library.HasItems, "A library with an item has something to restore.");

		var options = new ChatSessionOptions { WorkspaceFolder = workspace.Workspace, Model = "test-model" };
		var record = workspace.Store.Create("snapshot-1", options, "");
		record.Customizations = library.Clone();
		record.Permissions = new PermissionScope
		{
			Folders = [new PermissionEntry { FolderPath = workspace.Root, Access = PermissionAccess.Read }],
			Operations = ["shell"],
		};
		workspace.Store.Save(record);

		var loaded = workspace.Store.Load("snapshot-1");
		Check.Equal(1, loaded.Customizations.Instructions.Count, "Save the customization lists with the session");
		Check.True(!loaded.Customizations.Instructions[instruction].Enabled, "Restore the enabled state, not just the item.");
		Check.Equal(workspace.Root, loaded.Permissions.Folders.Single().FolderPath, "Save the folder grants with the session");
		Check.Equal("shell", loaded.Permissions.Operations!.Single(), "Save the approved operations with the session");

		var restored = MainWindow.RestoreSessionOptions(loaded, new Settings());
		Check.Equal(1, restored.Customizations.Instructions.Count, "Resume on the session's own lists");
		var bare = workspace.Store.Create("snapshot-2", options, "");
		Check.True(!MainWindow.RestoreSessionOptions(bare, new Settings()).Customizations.HasItems,
			"A session saved without a snapshot must fall back to a fresh scan.");
	}

	private static void CheckStorage()
	{
		using var workspace = new TestWorkspace();
		var options = new ChatSessionOptions
		{
			WorkspaceFolder = workspace.Workspace, Model = "test-model", Mode = "Plan",
			UseByok = true, ByokEndpoint = "http://127.0.0.1:5001/v1", ByokApiKey = "DO_NOT_PERSIST_FIXTURE_KEY",
		};
		var runCustomizations = new CustomizationLibrary();
		var runInstruction = workspace.Write(
			"workspace\\.github\\instructions\\run.instructions.md",
			"Run snapshot.");
		runCustomizations.Instructions[runInstruction] = new()
		{
			Name = "run",
			FilePath = runInstruction,
		};
		var record = workspace.Store.Create("saved-123", options, "**You:** first\r\n");
		record.CoordinatedRun = new CoordinatedRunRecord
		{
			ManifestPath = Path.Combine(workspace.Workspace, "phase-manifest.json"),
			RoadmapId = "storage-roadmap",
			StatePath = Path.Combine(workspace.Workspace, "orchestration-state.json"),
			Profile = options,
			ProfileCustomizations = runCustomizations,
			StartedAt = DateTimeOffset.UtcNow,
			Status = CoordinatedRunStatuses.Suspended,
			ActivePhaseId = "02",
			ActiveRole = "executor",
			Checkpoint = "Implementation paused.",
			PendingQuestion = "Choose the durable storage format.",
			PendingQuestionRole = "executor",
		};
		workspace.Store.AppendTranscript(record.SessionId, "streamed answer\r\n");
		record.Prompts.Add("first");
		record.AicNano = 13_000_000_000;
		record.ContextUsedTokens = 20480;
		record.ContextWindowTokens = 131072;
		workspace.Store.Save(record);
		var loaded = workspace.Store.Load(record.SessionId);
		Check.True(loaded.CoordinatedRun!.StartedAt > DateTimeOffset.MinValue,
			"Persist the overall coordinated-run start time.");
		var runClock = loaded.CoordinatedRun.StartedAt;
		Check.Equal(TimeSpan.FromMinutes(12), loaded.CoordinatedRun.Elapsed(runClock.AddMinutes(12)),
			"Calculate elapsed time from the coordinated-run start, not the current role context.");
		Check.Equal(options.Mode, loaded.Options.Mode, "Restore the mode");
		Check.Equal("", loaded.Options.ByokApiKey, "Do not restore keys from transcript metadata");
		Check.Equal("first", loaded.Prompts.Single(), "Restore prompt history");
		Check.Equal(13_000_000_000L, loaded.AicNano, "Restore credit usage");
		Check.True(loaded.UsesApiKey, "Remember when resuming needs credentials without storing the credentials.");
		Check.Equal("storage-roadmap", loaded.CoordinatedRun!.RoadmapId,
			"Persist one coordinated-run identity with the logical session.");
		Check.Equal(CoordinatedRunStatuses.Suspended, loaded.CoordinatedRun.Status,
			"Persist coordinated-run suspension state.");
		Check.Equal("Choose the durable storage format.", loaded.CoordinatedRun.PendingQuestion,
			"Persist the unanswered coordinated-run question.");
		Check.Equal(1, loaded.CoordinatedRun.ProfileCustomizations.Instructions.Count,
			"Persist the coordinated run's customization snapshot.");
		Check.True(loaded.DisplayLabel.Contains("[Suspended Phase 02]", StringComparison.Ordinal),
			"Show coordinated-run state in Past Sessions.");
		Check.Equal("**You:** first\r\nstreamed answer\r\n", workspace.Store.ReadTranscript(record.SessionId), "Restore exactly the saved transcript");
		var savedPages = workspace.Store.ReadOutputPages(loaded);
		Check.Equal(1, savedPages.Count, "A new saved transcript starts with one indexed output page.");
		Check.Equal(workspace.Store.ReadTranscript(record.SessionId), savedPages[0].Raw,
			"The page index must preserve the complete Raw transcript.");
		Check.True(!File.ReadAllText(Path.Combine(workspace.HistoryDirectory, "saved-123.json")).Contains("DO_NOT_PERSIST"), "Do not persist provider credentials.");
		Check.True(!Directory.EnumerateFiles(workspace.HistoryDirectory, "*.tmp").Any(), "Atomic saves must not leave temporary files.");
		workspace.Write("history\\broken.json", "{broken");
		Check.Equal(1, workspace.Store.List(out var errors).Count, "A corrupt entry must not hide healthy sessions");
		Check.Equal(1, errors.Count, "Report corrupt history explicitly");
		workspace.Write("history\\null.json", """{"sessionId":"null","options":{},"description":null}""");
		Check.Equal(1, workspace.Store.List(out errors).Count, "Reject invalid null fields before opening a dialog");
		Check.Equal(2, errors.Count, "Report invalid metadata shapes");

		// A coordinated run saved before StartedAt existed carries its
		// default value. That is a legacy record, not a corrupt one: the
		// dialog must still open, and the first connect backfills the time.
		var preStartJson = System.Text.RegularExpressions.Regex.Replace(
			File.ReadAllText(Path.Combine(workspace.HistoryDirectory, "saved-123.json")),
			"\"startedAt\"\\s*:\\s*\"[^\"]*\",\\s*", "");
		preStartJson = System.Text.RegularExpressions.Regex.Replace(
			preStartJson, "(\"sessionId\"\\s*:\\s*)\"saved-123\"", "$1\"legacy-run\"");
		Check.True(!preStartJson.Contains("\"startedAt\"", StringComparison.Ordinal),
			"Strip the start time to recreate a pre-StartedAt record.");
		workspace.Write("history\\legacy-run.json", preStartJson);
		Check.True(workspace.Store.Load("legacy-run").CoordinatedRun is { } legacyRun
			&& legacyRun.StartedAt == default
			&& legacyRun.Elapsed(DateTimeOffset.UtcNow) >= TimeSpan.Zero,
			"Open a coordinated run saved before its start time existed.");
		Check.Equal(2, workspace.Store.List(out errors).Count,
			"Legacy coordinated-run records stay listed without errors.");
		Check.Equal(2, errors.Count, "A missing start time is not a read error.");
		var badRunJson = System.Text.RegularExpressions.Regex.Replace(preStartJson,
			"(\"sessionId\"\\s*:\\s*)\"legacy-run\"", "$1\"bad-run\"");
		badRunJson = System.Text.RegularExpressions.Regex.Replace(badRunJson,
			"(\"status\"\\s*:\\s*)\"suspended\"", "$1\"teleported\"");
		workspace.Write("history\\bad-run.json", badRunJson);
		Check.Equal(2, workspace.Store.List(out errors).Count,
			"A corrupt coordinated run must not hide healthy sessions.");
		Check.Equal(3, errors.Count, "Report invalid coordinated-run metadata as a read error.");
		Check.True(errors.Any(error => error.Contains("bad-run.json", StringComparison.Ordinal)),
			"Name the session file that could not be read.");

		Check.Throws<ArgumentException>(() => workspace.Store.ReadTranscript("..\\escape"));
		Check.Throws<IOException>(() => workspace.Store.Create(record.SessionId, options, "replacement"));

		var settings = new Settings { ByokEndpoint = options.ByokEndpoint, ByokApiKey = "current-fixture-key" };
		Check.Equal("current-fixture-key", MainWindow.RestoreSessionOptions(loaded, settings).ByokApiKey, "Resume with the current matching credential");
		settings.ByokEndpoint = "http://127.0.0.1:5002/v1";
		Check.Throws<InvalidOperationException>(() => MainWindow.RestoreSessionOptions(loaded, settings));
		var publicEndpoint = new SessionRecord { SessionId = "public", Options = options, UsesApiKey = false };
		Check.Equal("", MainWindow.RestoreSessionOptions(publicEndpoint, settings).ByokApiKey, "Never reuse a credential belonging to another endpoint");

		var legacy = workspace.Store.Create("legacy-pages", options, "");
		legacy.OutputPageFormatVersion = 0;
		legacy.OutputPages = null;
		legacy.Prompts = ["first", "2", "second"];
		legacy.Requests = ["first", "second"];
		var raw = "session preamble\r\n"
			+ "\r\n**You:** first\r\n\r\nfirst reply\r\n"
			+ "\r\n**You:** 2\r\n\r\ncontinued reply\r\n"
			+ "\r\n**You:** second\r\n\r\nsecond reply\r\n";
		static string RenderedPrompt(string prompt) =>
			$"\r\n<!--kp-user-prompt-start-->\r\n\r\n**You:** {prompt}"
			+ "\r\n\r\n<!--kp-user-prompt-end-->\r\n\r\n";
		var rendered = "rendered preamble\r\n"
			+ RenderedPrompt("first") + "first reply\r\n"
			+ RenderedPrompt("2") + "continued reply\r\n"
			+ RenderedPrompt("second") + "second reply\r\n";
		workspace.Store.WriteTranscript(legacy.SessionId, raw);
		workspace.Store.WriteRenderedTranscript(legacy.SessionId, rendered);
		workspace.Store.Save(legacy);
		var legacyPages = workspace.Store.ReadOutputPages(workspace.Store.Load(legacy.SessionId));
		Check.Equal(3, legacyPages.Count, "Infer a preamble and one page per legacy top-level request.");
		Check.True(legacyPages[1].Raw.Contains("**You:** 2")
			&& !legacyPages[1].Raw.Contains("**You:** second"),
			"Keep a question answer on the request page that caused it.");
		Check.True(legacyPages[2].Rendered.Contains("second reply"),
			"Keep Raw and Rendered legacy page boundaries aligned.");

		var ambiguous = workspace.Store.Create("ambiguous-pages", options, "unmatched legacy transcript");
		ambiguous.OutputPageFormatVersion = 0;
		ambiguous.OutputPages = null;
		ambiguous.Prompts = ["missing prompt"];
		workspace.Store.Save(ambiguous);
		var ambiguousPages = workspace.Store.ReadOutputPages(workspace.Store.Load(ambiguous.SessionId));
		Check.Equal(1, ambiguousPages.Count, "Ambiguous legacy transcripts must fall back to one page.");
		Check.Equal("unmatched legacy transcript", ambiguousPages[0].Raw,
			"Legacy fallback must not change transcript content.");

		var duplicate = workspace.Store.Create("duplicate-legacy-pages", options, "");
		duplicate.OutputPageFormatVersion = 0;
		duplicate.OutputPages = null;
		duplicate.Prompts = ["same", "same"];
		duplicate.Requests = ["same"];
		workspace.Store.WriteTranscript(duplicate.SessionId,
			"preamble" + "\r\n**You:** same\r\n\r\nanswer\r\n"
			+ "\r\n**You:** same\r\n\r\nrequest\r\n");
		workspace.Store.WriteRenderedTranscript(duplicate.SessionId,
			"preamble" + RenderedPrompt("same") + "answer\r\n"
			+ RenderedPrompt("same") + "request\r\n");
		workspace.Store.Save(duplicate);
		Check.Equal(1, workspace.Store.ReadOutputPages(workspace.Store.Load(duplicate.SessionId)).Count,
			"Ambiguous duplicate legacy prompts must use the lossless single-page fallback.");
	}

	private static void CheckPhaseManifest()
	{
		using var workspace = new TestWorkspace();
		var master = workspace.Write("workspace\\plans\\master.md", "# Master");
		var phase1 = workspace.Write("workspace\\plans\\phase-01.md", "# Phase 01");
		var phase2 = workspace.Write("workspace\\plans\\phase-02.md", "# Phase 02");
		var manifestPath = workspace.Write(
			"workspace\\plans\\phase-manifest.json",
			JsonSerializer.Serialize(new
			{
				schemaVersion = "1.0",
				generatedAt = "2026-11-21T00:00:00Z",
				roadmapId = "manifest-roadmap",
				masterDocument = "master.md",
				workspace = workspace.Workspace,
				phases = new object[]
				{
					new
					{
						phaseId = "01",
						phaseNumber = 1,
						title = "First",
						goal = "First goal",
						predecessors = Array.Empty<string>(),
						successor = "02",
						document = "phase-01.md",
					},
					new
					{
						phaseId = "02",
						phaseNumber = 2,
						title = "Second",
						goal = "Second goal",
						predecessors = new[] { "01" },
						successor = (string?)null,
						document = "phase-02.md",
					},
				},
			}));

		var validated = PhaseManifestLoader.Load(manifestPath);
		Check.Equal("manifest-roadmap", validated.Manifest.RoadmapId,
			"Load the roadmap identity.");
		Check.Equal(Path.GetFullPath(master), validated.MasterDocument,
			"Resolve the master document relative to the manifest.");
		Check.Equal(Path.GetFullPath(phase1), validated.PhaseDocuments["01"],
			"Resolve the first phase document.");
		Check.Equal(Path.GetFullPath(phase2), validated.PhaseDocuments["02"],
			"Resolve the second phase document.");

		var outside = workspace.Write(
			"outside-manifest.json",
			File.ReadAllText(manifestPath));
		Check.Throws<InvalidDataException>(() => PhaseManifestLoader.Load(outside));
	}

	private static void CheckPhaseRunnerState()
	{
		using var workspace = new TestWorkspace();
		var requestPath = workspace.Write(
			"workspace\\run\\launch-request.json",
			JsonSerializer.Serialize(new { mode = "phase-orchestrator.agent" }));
		var runDirectory = Path.GetDirectoryName(requestPath)!;
		var statePath = workspace.Write(
			"workspace\\run\\orchestration-state.json",
			JsonSerializer.Serialize(new
			{
				schemaVersion = "1.0",
				roadmapId = "state-roadmap",
				manifestPath = Path.Combine(workspace.Workspace, "phase-manifest.json"),
				executablePath = "TurboPilot.exe",
				runDirectory,
				controlPath = Path.Combine(runDirectory, "session-control.json"),
				mode = "phase-executor.agent",
				processId = Environment.ProcessId,
				activePhaseId = "03",
				activeLaunchId = "launch-03",
				activeRequestPath = requestPath,
				activeSessionStatusPath = Path.Combine(runDirectory, "session-status.json"),
				activeResultPath = Path.Combine(runDirectory, "phase-03.json"),
				phaseState = "completed",
				completedPhases = new[] { "01", "02" },
				progress = new
				{
					task = (string?)null,
					message = "Ready for review.",
					updatedAt = "2026-11-21T00:00:00Z",
				},
				pendingReplacement = (object?)null,
				closeCommandId = (string?)null,
				createdAt = "2026-11-21T00:00:00Z",
				updatedAt = "2026-11-21T00:00:00Z",
			}));
		var client = new PhaseRunnerClient(
			runnerPath: Path.Combine(workspace.Root, "runner.py"),
			executablePath: Path.Combine(workspace.Root, "TurboPilot.exe"));
		var state = client.ReadState(statePath);

		Check.Equal("state-roadmap", state.RoadmapId, "Read coordinated runner identity.");
		Check.Equal("03", state.ActivePhaseId, "Read the active coordinated phase.");
		Check.Equal("orchestrator", state.ActiveRole, "Resolve role from the active request.");
		Check.Equal(
			Path.Combine(runDirectory, "orchestrator-decision.json"),
			state.DecisionPath,
			"Resolve the coordinated decision sidecar.");
	}

	private static void CheckCoordinatedRunResume()
	{
		Check.True(CoordinatedRunStatuses.IsValid(CoordinatedRunStatuses.Superseded),
			"Accept the superseded coordinated-run status.");
		using var workspace = new TestWorkspace();
		var options = new ChatSessionOptions { WorkspaceFolder = workspace.Workspace };
		var record = workspace.Store.Create("supersede-1", options, "");
		record.CoordinatedRun = new CoordinatedRunRecord
		{
			ManifestPath = Path.Combine(workspace.Workspace, "phase-manifest.json"),
			RoadmapId = "resume-roadmap",
			StatePath = Path.Combine(workspace.Workspace, "orchestration-state.json"),
			Profile = options,
			ProfileCustomizations = new CustomizationLibrary(),
			Status = CoordinatedRunStatuses.Superseded,
			ActivePhaseId = "03",
			ActiveRole = "orchestrator",
		};
		workspace.Store.Save(record);
		var stored = workspace.Store.Load("supersede-1");
		Check.Equal(CoordinatedRunStatuses.Superseded, stored.CoordinatedRun!.Status,
			"Persist the superseded coordinated-run status through store validation.");
		Check.True(stored.DisplayLabel.Contains("[Superseded Phase 03]", StringComparison.Ordinal),
			"Label a superseded run in the Past Sessions row.");

		// Mirrors the JSON shape the runner's list command prints.
		var json = """
			{
			  "manifestPath": "C:\\work\\phase-manifest.json",
			  "roadmapId": "resume-roadmap",
			  "runs": [
			    {
			      "statePath": "C:\\work\\.mighty-ai-runs\\resume-roadmap-coordinated-abc\\orchestration-state.json",
			      "runDirectory": "C:\\work\\.mighty-ai-runs\\resume-roadmap-coordinated-abc",
			      "runId": "abc",
			      "roadmapId": "resume-roadmap",
			      "activePhaseId": "03",
			      "activeRole": "executor",
			      "phaseState": "running",
			      "processId": null,
			      "processAlive": false,
			      "cancelRequested": false,
			      "completedPhases": ["01", "02"],
			      "lastPassingPhaseId": "02",
			      "phaseCount": 5,
			      "progress": { "task": "P03-T01", "message": "Wiring.", "updatedAt": "2026-12-27T01:00:00Z" },
			      "updatedAt": "2026-12-27T01:00:00Z",
			      "resumable": true
			    },
			    {
			      "statePath": "C:\\work\\.mighty-ai-runs\\resume-roadmap-coordinated-old\\orchestration-state.json",
			      "runDirectory": "C:\\work\\.mighty-ai-runs\\resume-roadmap-coordinated-old",
			      "runId": null,
			      "roadmapId": "resume-roadmap",
			      "activePhaseId": "01",
			      "activeRole": "orchestrator",
			      "phaseState": "canceled",
			      "processId": 4242,
			      "processAlive": false,
			      "cancelRequested": true,
			      "completedPhases": [],
			      "lastPassingPhaseId": null,
			      "phaseCount": 5,
			      "progress": { "task": null, "message": "Canceled.", "updatedAt": "2026-12-26T01:00:00Z" },
			      "updatedAt": "2026-12-26T01:00:00Z",
			      "resumable": false
			    }
			  ]
			}
			""";
		var parsed = JsonSerializer.Deserialize<Orchestration.PhaseRunnerRunListResponse>(
			json,
			new JsonSerializerOptions
			{
				PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
				PropertyNameCaseInsensitive = true,
			});
		Check.Equal(2, parsed!.Runs.Count, "Parse the coordinated run list.");
		var resumable = parsed.Runs[0];
		Check.Equal("abc", resumable.RunId, "Read the persisted run identity.");
		Check.True(resumable.Resumable, "Read the resumable flag.");
		Check.Equal("02", resumable.LastPassingPhaseId, "Read the last passing phase.");
		Check.Equal("Wiring.", resumable.Progress.Message, "Read the run progress.");
		Check.True(!parsed.Runs[1].Resumable, "Read a finished run as not resumable.");
		Check.True(parsed.Runs[1].RunId is null, "Tolerate a missing run identity.");
	}

	private static async Task CheckQuestionsAsync()
	{
		await using var chat = new ChatService();
		var first = chat.HandleUserInputRequestAsync(
			new UserInputRequest { Question = "First?", Choices = ["red", "blue"], AllowFreeform = false }, new());
		var second = chat.HandleUserInputRequestAsync(
			new UserInputRequest { Question = "Second?", Choices = ["small", "large"], AllowFreeform = true }, new());
		Check.True(chat.HasPendingQuestion, "Questions must remain pending until answered.");
		Check.True(!chat.Transcript.Contains("Second?"), "Present only the oldest unanswered question.");
		Check.True(chat.TryAnswerPending("custom color"), "Accept a custom answer even when the request disables freeform input.");
		Check.Equal("custom color", (await first).Answer, "Return the custom answer to the runtime");
		Check.Equal(true, (await first).WasFreeform, "Mark a custom answer as freeform");
		Check.True(chat.Transcript.Contains("Second?"), "Show the next queued question.");
		chat.TryAnswerPending("2");
		Check.Equal("large", (await second).Answer, "Resolve numbered choices to their text");
		Check.Equal(false, (await second).WasFreeform, "A numbered choice is not freeform");
		Check.True(!chat.HasPendingQuestion, "Clear answered questions immediately.");
		Check.Equal("yes", ChatService.ResolveAnswer("1", ["yes", "no"], false, true)!.Answer, "Numbered permission approval");
		Check.Equal("no", ChatService.ResolveAnswer("deny", ["yes", "no"], false, true)!.Answer, "Permission denial alias");
		Check.True(ChatService.ResolveAnswer("use a safer command", ["yes", "no"], false, true) is null,
			"Leave unmatched control text available for the normal prompt path.");
		var workflow = chat.HandlePermissionRequestAsync(new PermissionRequestWorkflow
		{
			ApprovalKey = "workflow:release",
			CanPersistApproval = true,
			Description = "Build and review the release.",
			Name = "release",
			Operation = new WorkflowPermissionOperation("run"),
			Phases =
			[
				new WorkflowPermissionPhase { Title = "Build", Detail = "Compile and test." },
				new WorkflowPermissionPhase { Title = "Review" },
			],
			MaxAiCredits = 12.5,
			MaxConcurrentSubagents = 4,
			MaxTotalSubagents = 20,
			TimeoutSeconds = 600,
		}, new());
		Check.True(chat.Transcript.Contains("Workflow: release")
			&& chat.Transcript.Contains("Operation: run")
			&& chat.Transcript.Contains("AI credits: 12.5")
			&& chat.Transcript.Contains("Active time: 600 seconds")
			&& chat.Transcript.Contains("1. Build: Compile and test."),
			"Present workflow identity, phases, and effective limits before approval.");
		chat.TryAnswerPending("Use a read-only validation instead.");
		Check.True(await workflow is GitHub.Copilot.Rpc.PermissionDecisionReject
			{
				Feedback: "Use a read-only validation instead.",
			}, "Reject a permission safely while forwarding custom feedback to the model.");
		var plan = chat.HandleExitPlanModeRequestAsync(new ExitPlanModeRequest
		{
			Summary = "Implement the plan?", Actions = ["interactive", "autopilot"],
		}, new());
		chat.TryAnswerPending("1");
		Check.True((await plan).Approved, "Confirm a plan in chat.");
		Check.Equal("interactive", (await plan).SelectedAction, "Return the selected plan action");
		var stay = chat.HandleExitPlanModeRequestAsync(new ExitPlanModeRequest
		{
			Summary = "Keep planning?", Actions = ["interactive", "autopilot"],
		}, new());
		chat.TryAnswerPending("3");
		Check.True(!(await stay).Approved, "Allow remaining in Plan without executing.");
		var revise = chat.HandleExitPlanModeRequestAsync(new ExitPlanModeRequest
		{
			Summary = "Revise the plan?", Actions = ["interactive", "autopilot"],
		}, new());
		chat.TryAnswerPending("Add a rollback step before implementation.");
		var revision = await revise;
		Check.True(!revision.Approved
			&& revision.SelectedAction is null
			&& revision.Feedback == "Add a rollback step before implementation.",
			"Return custom plan feedback without approving an action.");
		var switchMode = chat.HandleAutoModeSwitchRequestAsync(new(), new());
		Check.True(!chat.TryAnswerPending("Work on a different task instead.")
			&& chat.HasPendingQuestion,
			"Leave custom auto-switch text available for the normal prompt path.");
		chat.TryAnswerPending("3");
		Check.Equal(AutoModeSwitchResponse.No, await switchMode, "Keep explicit automatic-switch choices working.");
		var beforeAuthentication = chat.Transcript;
		var canceledAuthentication = await chat.HandleShellAuthenticationRequestAsync(
			new ShellAuthenticationRequest
			{
				SessionId = "session",
				RequestId = "auth-1",
				Program = "ssh",
				Prompt = "Passphrase:",
				InputKind = ShellAuthenticationInputKind.Secret,
				Command = "ssh host",
				Cwd = @"C:\work",
			},
			CancellationToken.None);
		Check.Equal(ShellAuthenticationResponseAction.Cancel, canceledAuthentication.Action,
			"Cancel shell authentication when no UI handler is registered.");
		chat.SetShellAuthenticationHandler((_, _) =>
			Task.FromResult(ShellAuthenticationResponse.Accept("secret-value")));
		var acceptedAuthentication = await chat.HandleShellAuthenticationRequestAsync(
			new ShellAuthenticationRequest
			{
				SessionId = "session",
				RequestId = "auth-2",
				Program = "ssh",
				Prompt = "Passphrase:",
				InputKind = ShellAuthenticationInputKind.Secret,
				Command = "ssh host",
				Cwd = @"C:\work",
			},
			CancellationToken.None);
		Check.Equal(ShellAuthenticationResponseAction.Accept, acceptedAuthentication.Action,
			"Forward a shell authentication answer to the requesting process.");
		Check.Equal("secret-value", acceptedAuthentication.Value,
			"Preserve the exact shell authentication answer.");
		Check.Equal(beforeAuthentication, chat.Transcript,
			"Never write shell authentication prompts or answers to the transcript.");
		var canceled = chat.HandleUserInputRequestAsync(new UserInputRequest { Question = "Canceled?" }, new());
		await chat.DisposeAsync();
		Check.Equal("(user canceled)", (await canceled).Answer, "Disposal must release question handlers");
	}

	private static async Task CheckEventsAsync()
	{
		await using var chat = new ChatService();
		var displayed = new StringBuilder();
		var errors = new List<string>();
		chat.TranscriptReceived += text => displayed.Append(text);
		chat.ErrorReceived += errors.Add;
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.turn_start","data":{"turnId":"turn-1"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.error","data":{"message":"Provider call still running","errorType":"provider","errorCode":"ETIMEDOUT"}}"""));
		Check.True(chat.IsWorking, "A timeout event must not end work that the runtime is still performing.");
		Check.True(!displayed.ToString().Contains("still running"), "Do not report a timeout before the operation actually ends.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.message_delta","data":{"messageId":"m1","deltaContent":"streamed"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.message","data":{"messageId":"m1","content":"streamed"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.message","data":{"messageId":"m2","content":"final only"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.message","agentId":"child","data":{"messageId":"m3","content":"do not duplicate subagent output"}}"""));
		Check.Equal("streamed\r\n\r\nfinal only\r\n\r\n", displayed.ToString(), "Deduplicate by message, not by turn");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.usage","data":{"model":"fixture","inputTokens":20480,"copilotUsage":{"totalNanoAiu":13000000000}}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.usage","agentId":"child","data":{"model":"fixture","initiator":"sub-agent","inputTokens":7,"copilotUsage":{"totalNanoAiu":1000000000}}}"""));
		Check.Equal(20480, chat.ContextUsedTokens, "Subagent usage must not replace the main context meter");
		Check.Equal(14d, chat.AicUsed, "Accumulate credits from all calls");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.usage_info","data":{"currentTokens":21504,"tokenLimit":131072,"messagesLength":3}}"""));
		Check.Equal(21504, chat.ContextUsedTokens, "Use runtime context snapshots");
		Check.Equal(131072, chat.ContextWindowTokens, "Use the runtime context limit");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.idle","data":{}}"""));
		Check.True(!chat.IsWorking, "Idle must end the working state.");
		Check.True(!displayed.ToString().Contains("still running"), "Later progress must discard a transient timeout.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.turn_start","data":{"turnId":"turn-2"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.error","data":{"message":"Terminal request timeout","errorType":"timeout","errorCode":"ETIMEDOUT","statusCode":408}}"""));
		Check.True(chat.IsWorking, "A deferred timeout must preserve the working state until idle.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.idle","data":{}}"""));
		Check.True(displayed.ToString().Contains("Terminal request timeout"), "Report a deferred timeout once the operation ends without progress.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.turn_start","data":{"turnId":"turn-3"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"tool.execution_start","data":{"toolCallId":"shell-progress","toolName":"shell","arguments":{"command":"build"}}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.error","data":{"message":"Shell progress timeout","errorType":"timeout","errorCode":"ETIMEDOUT","statusCode":408}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"tool.shell_output","data":{"toolCallId":"shell-progress","sequence":0,"stream":"stdout","text":"still building"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"tool.execution_complete","data":{"toolCallId":"shell-progress","success":true,"result":{"content":"build complete"}}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.idle","data":{}}"""));
		Check.True(!chat.IsWorking, "Completed tools must allow the confirmed idle state.");
		Check.True(!displayed.ToString().Contains("Shell progress timeout"),
			"Live shell output must count as substantive progress and clear a transient timeout.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.mcp_server_status_changed","data":{"serverName":"fixture","status":"failed","error":"Connection refused"}}"""));
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.mcp_servers_loaded","data":{"servers":[{"name":"fixture","status":"failed","error":"Connection refused"}]}}"""));
		Check.Equal(1, chat.Transcript.Split("Connection refused").Length - 1, "Surface server failures without duplicate notices");
		Check.Equal(0, errors.Count, "All event fixtures must be processed");
	}

	private static async Task CheckTurnStallDetectionAsync()
	{
		var checkTime = DateTimeOffset.UtcNow;
		Check.True(!SessionLiveness.IsToolCpuCheckDue(checkTime, checkTime.AddMinutes(9)),
			"Do not poll shell CPU before the configured monitoring interval.");
		Check.True(SessionLiveness.IsToolCpuCheckDue(checkTime, checkTime.AddMinutes(10)),
			"Poll shell CPU when its monitoring interval elapses.");
		Check.True(!SessionLiveness.IsTaskRefreshDue(checkTime, checkTime.AddSeconds(59))
			&& SessionLiveness.IsTaskRefreshDue(checkTime, checkTime.AddMinutes(1)),
			"Refresh shell task identities occasionally instead of at each progress tick.");
		Check.True(SessionLiveness.HasCpuActivity(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(11)),
			"Increasing process CPU time means the shell is still doing work.");
		Check.True(!SessionLiveness.HasCpuActivity(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
			&& !SessionLiveness.HasCpuActivity(null, TimeSpan.FromMilliseconds(10)),
			"Require a later CPU sample before treating a process as active.");

		await using var chat = new ChatService();
		var notices = new StringBuilder();
		chat.TranscriptReceived += text => notices.Append(text);
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.turn_start","data":{"turnId":"turn-1"}}"""));
		Check.True(chat.IsWorking, "A turn must mark the session working.");
		Check.True(!chat.IsTurnStalled, "A fresh turn must not read as stalled.");

		chat.TurnStallWarning = TimeSpan.FromMilliseconds(60);
		await Task.Delay(140);
		Check.True(chat.IsTurnStalled, "A turn silent past the threshold must read as stalled.");

		static int StallNotices(string text) => (text.Split("[warning] No response").Length) - 1;

		await chat.NoticeTurnStallIfDueAsync();
		Check.Equal(1, StallNotices(notices.ToString()),
			"The first stall must be diagnosed in the transcript.");
		await chat.NoticeTurnStallIfDueAsync();
		Check.Equal(1, StallNotices(notices.ToString()), "One stall must produce exactly one notice.");

		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"assistant.message_delta","data":{"messageId":"m1","deltaContent":"back"}}"""));
		Check.True(!chat.IsTurnStalled, "Streaming must clear the stall.");
		await Task.Delay(140);
		await chat.NoticeTurnStallIfDueAsync();
		Check.Equal(2, StallNotices(notices.ToString()), "New activity must re-arm the stall notice.");

		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"tool.execution_start","data":{"toolCallId":"stall-tool","toolName":"shell","arguments":{"command":"build"}}}"""));
		var shellCheckTime = DateTimeOffset.UtcNow;
		Check.True(!chat.ObserveShellCpuSample(1234, running: true, TimeSpan.FromMilliseconds(10), shellCheckTime),
			"An initial process sample only establishes its CPU baseline.");
		Check.True(chat.ObserveShellCpuSample(1234, running: true, TimeSpan.FromMilliseconds(20), shellCheckTime.AddMinutes(10)),
			"A still-running shell process with increasing CPU time counts as progress.");
		Check.True(!chat.IsTurnStalled, "A running tool command is progress, not a stall.");
		await Task.Delay(140);
		Check.True(!chat.IsTurnStalled, "A running tool must stay exempt from the stall clock.");
		Check.True(!chat.ObserveShellCpuSample(1234, running: true, TimeSpan.FromMilliseconds(20), shellCheckTime.AddMinutes(19)),
			"Unchanged process CPU time does not extend the stall clock.");
		Check.True(chat.ObserveShellCpuSample(1234, running: true, TimeSpan.FromMilliseconds(21), shellCheckTime.AddMinutes(20)),
			"Increasing process CPU time resets the stall clock at the next check.");
		Check.True(!chat.ObserveShellCpuSample(1234, running: false, TimeSpan.FromMilliseconds(22), shellCheckTime.AddMinutes(30)),
			"An exited shell process is not active progress.");
		await chat.NoticeTurnStallIfDueAsync();
		Check.Equal(2, StallNotices(notices.ToString()), "A running tool must not be reported as a stall.");
		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"tool.execution_complete","data":{"toolCallId":"stall-tool","success":true,"result":{"content":"build complete"}}}"""));
		await Task.Delay(140);
		Check.True(chat.IsTurnStalled, "Once the tool settles, the silent turn stalls again.");

		chat.HandleSessionEvent(SessionEvent.FromJson("""{"type":"session.idle","data":{}}"""));
		Check.True(!chat.IsTurnStalled, "An idle session is never stalled.");
	}

	/// <summary>
	/// Tool calls as the two tabs show them. What matters is that an
	/// answer handed back through the finishing tool reads as a reply
	/// rather than as one more shut row, failures stay in Raw, and tool
	/// activity remains visible until its real completion.
	/// </summary>
	private static async Task CheckToolRowsAsync()
	{
		await using var chat = new ChatService();
		var errors = new List<string>();
		chat.ErrorReceived += errors.Add;
		void Send(string json) => chat.HandleSessionEvent(SessionEvent.FromJson(json));

		Send("""{"type":"assistant.turn_start","data":{"turnId":"turn-1"}}""");
		Send("""{"type":"tool.execution_start","data":{"toolCallId":"c1","toolName":"view","arguments":{"path":"missing.md"}}}""");
		Send("""{"type":"tool.execution_complete","data":{"toolCallId":"c1","success":false,"error":{"message":"Path does not exist"}}}""");
		Send("""{"type":"tool.execution_start","data":{"toolCallId":"c2","toolName":"powershell","arguments":{"command":"download"}}}""");
		Check.True(chat.IsWorking, "A tool start must put an otherwise idle session into working state.");
		Send("""{"type":"session.idle","data":{}}""");
		Check.True(chat.IsWorking && chat.RenderedTranscript.Contains("kp-tool-running"),
			"Do not accept an idle signal while a tool call is unfinished.");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c2","sequence":0,"stream":"stdout","text":"DOWNLOAD-IN-PROGRESS"}}""");
		Send("""{"type":"tool.execution_complete","data":{"toolCallId":"c2","success":true,"result":{"content":"download complete"}}}""");
		Check.True(chat.IsWorking && chat.RenderedTranscript.Contains("DOWNLOAD-IN-PROGRESS"),
			"Activity after an early idle must require a fresh completion signal.");
		Send("""{"type":"session.idle","data":{}}""");
		Check.True(!chat.IsWorking,
			"The fresh idle after tool completion must return the session to ready.");
		Send("""{"type":"tool.execution_start","data":{"toolCallId":"c4","toolName":"shell","arguments":{"command":"build"}}}""");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c4","sequence":1,"stream":"stderr","text":"LIVE-ERR-1"}}""");
		Check.True(!chat.RenderedTranscript.Contains("LIVE-ERR-1"),
			"Hold shell output until all earlier sequence numbers arrive.");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c4","sequence":0,"stream":"stdout","text":"LIVE-OUT-0"}}""");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c4","sequence":0,"stream":"stdout","text":"DUPLICATE"}}""");
		Check.True(chat.RenderedTranscript.Contains("LIVE-OUT-0&#10;[stderr]&#10;LIVE-ERR-1")
			&& !chat.RenderedTranscript.Contains("DUPLICATE")
			&& chat.RenderedTranscript.Contains("kp-tool-running"),
			"Stream ordered stdout and stderr into the running tool row once.");
		Send("""{"type":"tool.execution_complete","data":{"toolCallId":"c4","success":true,"result":{"content":"FINAL-SHELL-OUTPUT"}}}""");
		Send("""{"type":"tool.execution_start","data":{"toolCallId":"c3","toolName":"task_complete","arguments":{"summary":"**Finished.** Nothing was left to do."}}}""");
		Send("""{"type":"tool.execution_complete","data":{"toolCallId":"c3","success":true,"result":{"content":"**Finished.** Nothing was left to do."}}}""");
		Send("""{"type":"session.idle","data":{}}""");
		Check.True(!chat.IsWorking, "A fully completed turn must become ready.");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c4","sequence":3,"stream":"stdout","text":"LATE-SHELL-OUTPUT-3"}}""");
		Check.True(chat.IsWorking && !chat.RenderedTranscript.Contains("LATE-SHELL-OUTPUT-3"),
			"An out-of-order late shell chunk must restore working state while waiting for its gap.");
		Send("""{"type":"tool.shell_output","data":{"toolCallId":"c4","sequence":2,"stream":"stdout","text":"LATE-SHELL-OUTPUT-2"}}""");
		Send("""{"type":"session.idle","data":{}}""");
		Check.True(!chat.IsWorking, "The later session idle must finish continued shell output.");
		await chat.WhenRenderedAsync();

		var raw = chat.Transcript;
		var rendered = chat.RenderedTranscript;
		Check.True(raw.Contains("\r\n[tool] view failed: Path does not exist\r\n"),
			"Raw keeps the failure line: " + raw);
		Check.True(rendered.Contains("<div class=\"kp-tool kp-tool-failed\">") && !rendered.Contains("view failed:"),
			"Rendered marks a failure in its row, not in a notice between rows: " + rendered);
		Check.True(raw.Contains("\r\n**Finished.** Nothing was left to do.\r\n") && !raw.Contains("[tool] task_complete"),
			"Raw shows the finishing answer as a reply, not as a tool line: " + raw);
		Check.Equal(1, rendered.Split("**Finished.** Nothing was left to do.").Length - 1,
			"Rendered shows the finishing answer once, as markdown, and not its echo");
		Check.True(!rendered.Contains(">task_complete<"), "The finishing tool is not drawn as a row: " + rendered);
		Check.True(!rendered.Contains("kp-tool-running"),
			"No completed tool row may remain in working state: " + rendered);
		Check.Equal(1, rendered.Split("FINAL-SHELL-OUTPUT").Length - 1,
			"Completion shows the final outcome once");
		Check.True(rendered.Contains("LIVE-OUT-0") && rendered.Contains("LIVE-ERR-1"),
			"Keep distinct live shell output alongside the final outcome.");
		Check.True(rendered.Contains("LATE-SHELL-OUTPUT-2")
			&& rendered.Contains("LATE-SHELL-OUTPUT-3")
			&& raw.Contains("LIVE-OUT-0")
			&& raw.Contains("LIVE-ERR-1")
			&& raw.Contains("LATE-SHELL-OUTPUT-2")
			&& raw.Contains("LATE-SHELL-OUTPUT-3"),
			"Preserve shell chunks that arrive after tool completion in both output views.");
		Check.Equal(0, errors.Count, "All tool fixtures must be processed: " + string.Join("; ", errors));
	}

	private static void CheckHistoryAndStatus()
	{
		var history = new PromptHistory();
		history.Add("first");
		history.Add("second");
		Check.Equal("second", history.NavigateBack("draft"), "Recall newest prompt");
		Check.Equal("first", history.NavigateBack("second"), "Recall older prompt");
		Check.True(!history.CanGoBack, "Disable the oldest boundary.");
		Check.Equal("second", history.NavigateForward(), "Move toward newer prompts");
		Check.Equal("draft", history.NavigateForward(), "Restore the unsent draft");
		Check.True(!history.CanGoForward, "Disable the draft boundary.");
		Check.Equal("Working.. 20/128K AiC=13", MainWindow.FormatStatus("Working..", 20480, 131072, 13, true), "Compact cloud status");
		Check.Equal("Ready.. 20/128K", MainWindow.FormatStatus("Ready..", 20480, 131072, 13, false), "Hide credits for other providers");
		Check.Equal("Waiting..", MainWindow.FormatStatus("Waiting..", 0, 0, 0, false), "Do not invent an unknown context limit");
		Check.Equal("Working.. 30s 20/128K",
			MainWindow.FormatStatus("Working..", 20480, 131072, 0, false, elapsed: TimeSpan.FromSeconds(30)),
			"Report elapsed time for a long-running operation");
		Check.Equal("Warming.. 2m", MainWindow.FormatStatus("Warming..", 0, 0, 0, false,
			elapsed: TimeSpan.FromMinutes(2)), "Keep long local warmups visible");
		Check.Equal(TimeSpan.FromSeconds(16.875), MainWindow.StatusMarqueeDuration(360, 720),
			"Move the complete marquee distance at the configured 64 pixels per second");
		var local = new ChatSessionOptions
		{
			UseByok = true,
			ByokEndpoint = "http://localhost:1234/v1",
			Model = "fixture",
		};
		Check.Equal("http://localhost:1234/v1/chat/completions",
			SessionLiveness.WarmupUri(local)?.AbsoluteUri, "Build the loopback warmup route");
		Check.True(SessionLiveness.WarmupUri(local with { ByokEndpoint = "https://models.example.com/v1" }) is null,
			"Never send keep-alive inference to a remote provider");
		Check.True(SessionLiveness.WarmupUri(local with { UseByok = false }) is null,
			"Never send keep-alive inference for a cloud session");
		CheckTaskProgress();
	}

	/// <summary>
	/// Where the agent is in its plan. The status line is the only place
	/// progress can go in a narrow window, so the fragment has to be both
	/// short and correct about which step is current.
	/// </summary>
	private static void CheckTaskProgress()
	{
		Check.True(TaskProgress.From([]) is null, "No plan means no progress to report.");
		Check.True(TaskProgress.From([new("Only step", "pending")]) is null,
			"One step is not a plan worth a position.");

		var steps = new PlanStep[]
		{
			new("Reading the code", "done"),
			new("Writing tests", "in_progress"),
			new("Updating docs", "pending"),
		};
		var progress = TaskProgress.From(steps)!;
		Check.Equal(2, progress.Position, "The running step is the position");
		Check.Equal(3, progress.Total, "Count every step");
		Check.Equal("[2/3] Writing tests", progress.StatusFragment, "Say which step, out of how many, and its name");
		Check.Equal("Working.. [2/3] Writing tests 20/128K",
			MainWindow.FormatStatus("Working..", 20480, 131072, 0, false, progress),
			"Put progress before the numbers, where it is read");

		// Nothing marked running: the first unfinished step is where the
		// work stands, whether it is merely pending or actually blocked.
		Check.Equal(2, TaskProgress.From([new("A", "done"), new("B", "pending"), new("C", "pending")])!.Position,
			"Fall back to the first unfinished step");
		Check.Equal(2, TaskProgress.From([new("A", "done"), new("B", "blocked"), new("C", "pending")])!.Position,
			"A blocked step is still where the work stands");

		var finished = TaskProgress.From([new("A", "done"), new("B", "done")])!;
		Check.True(finished.Complete, "Recognize a finished plan.");
		Check.Equal("", finished.StatusFragment, "A finished plan is not where the user is");
		Check.Equal("Ready.. 20/128K", MainWindow.FormatStatus("Ready..", 20480, 131072, 0, false, finished),
			"Leave the status line alone once the plan is done");

		Check.True(TaskProgress.From([new("A", "done"), new(new string('t', 200), "in_progress")])!
			.StatusFragment.Length < 44, "A long step title must not push the status line out of the window.");

		var (text, rendered) = NoticeFormatter.Checklist(steps);
		Check.Equal("Plan:\r\n[x] Reading the code\r\n[>] Writing tests\r\n[ ] Updating docs", text,
			"Raw shows the plan as an ASCII checklist");
		Check.True(rendered.Contains("kp-plan-done") && rendered.Contains("kp-plan-running")
			&& rendered.Contains("kp-plan-pending"), "Rendered must mark each step with its state.");
		Check.True(NoticeFormatter.Checklist([new("<b>not markup</b>", "pending")]).Rendered
			.Contains("&lt;b&gt;not markup&lt;/b&gt;"), "A step title must never be read as markup.");
	}
}
