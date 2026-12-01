using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace TurboPilot.Ai;

internal enum ProviderWarmupResult
{
	Skipped,
	Warmed,
	Unsupported,
	Failed,
}

/// <summary>
/// Keeps the two local parts of a BYOK session ready: the SDK runtime
/// connection and, when the provider is on this machine, the selected
/// model. The provider request is deliberately outside the conversation,
/// so it cannot add messages or consume the session context.
/// </summary>
internal static class SessionLiveness
{
	internal static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(15);
	internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMinutes(4);
	internal static readonly TimeSpan ToolCpuCheckInterval = TimeSpan.FromMinutes(10);
	internal static readonly TimeSpan ShellTaskRefreshInterval = TimeSpan.FromMinutes(1);
	internal static readonly TimeSpan TurnStallWarning = TimeSpan.FromMinutes(60);

	internal static bool HasCpuActivity(TimeSpan? previous, TimeSpan current) =>
		previous is { } prior && current > prior;

	internal static bool IsToolCpuCheckDue(DateTimeOffset previousCheck, DateTimeOffset now) =>
		now - previousCheck >= ToolCpuCheckInterval;

	internal static bool IsTaskRefreshDue(DateTimeOffset previousRefresh, DateTimeOffset now) =>
		now - previousRefresh >= ShellTaskRefreshInterval;

	private static readonly HttpClient Http = new()
	{
		// A local model may need several minutes to load. The caller owns
		// cancellation; an HTTP deadline would only report that ongoing
		// load as a failure while the server continued doing the work.
		Timeout = Timeout.InfiniteTimeSpan,
	};

	internal static Uri? WarmupUri(ChatSessionOptions options)
	{
		if (!options.UseByok
			|| string.IsNullOrWhiteSpace(options.Model)
			|| !Uri.TryCreate(options.ByokEndpoint, UriKind.Absolute, out var endpoint)
			|| !endpoint.IsLoopback)
			return null;

		var builder = new UriBuilder(endpoint)
		{
			Path = endpoint.AbsolutePath.TrimEnd('/') + "/chat/completions",
			Query = "",
			Fragment = "",
		};
		return builder.Uri;
	}

	/// <summary>
	/// Asks the BYOK endpoint whether it will answer a fresh request.
	/// Returns null when the session does not talk to a directly
	/// reachable HTTP provider. A live answer during a stalled turn
	/// means the in-flight request itself is stuck rather than the
	/// service being down.
	/// </summary>
	internal static async Task<bool?> ProbeProviderAsync(ChatSessionOptions options)
	{
		if (!options.UseByok
			|| !Uri.TryCreate(options.ByokEndpoint, UriKind.Absolute, out var endpoint)
			|| (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
			return null;

		var builder = new UriBuilder(endpoint)
		{
			Path = endpoint.AbsolutePath.TrimEnd('/') + "/models",
			Query = "",
			Fragment = "",
		};
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		try
		{
			using var response = await Http.SendAsync(
				new HttpRequestMessage(HttpMethod.Get, builder.Uri), timeout.Token).ConfigureAwait(false);
			return true;
		}
		catch (HttpRequestException)
		{
			return false;
		}
		catch (TaskCanceledException)
		{
			return false;
		}
	}

	internal static async Task<ProviderWarmupResult> WarmProviderAsync(
		ChatSessionOptions options, CancellationToken cancellationToken)
	{
		var uri = WarmupUri(options);
		if (uri is null)
			return ProviderWarmupResult.Skipped;

		using var request = new HttpRequestMessage(HttpMethod.Post, uri)
		{
			Content = JsonContent.Create(new
			{
				model = options.Model,
				messages = new[] { new { role = "user", content = "." } },
				max_tokens = 1,
				stream = false,
			}),
		};
		request.Headers.TryAddWithoutValidation("X-TurboPilot-Keep-Alive", "1");
		if (!string.IsNullOrWhiteSpace(options.ByokApiKey))
			request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + options.ByokApiKey.Trim());

		try
		{
			using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
			if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
				return ProviderWarmupResult.Unsupported;
			return response.IsSuccessStatusCode
				? ProviderWarmupResult.Warmed
				: ProviderWarmupResult.Failed;
		}
		catch (HttpRequestException)
		{
			return ProviderWarmupResult.Failed;
		}
	}
}
