using System.Net;
using System.Net.Sockets;

namespace TurboPilot.Tools;

/// <summary>
/// Decides whether a BYOK endpoint may host a sandboxed session, and derives
/// the exact egress grants the MXC policy needs when it may.
///
/// The sandbox denies all outbound traffic except the model endpoint, and
/// Windows ProcessContainer rules are IP/CIDR based with no durable DNS
/// names, so the hostname is resolved once at session start and the result
/// is pinned for the life of the session. A later DNS change does not move
/// the allowlist; starting a new session does. If any resolved address falls
/// outside the private space the whole endpoint is rejected rather than
/// quietly allowlisting the safe subset.
///
/// Accepted addresses are loopback, RFC1918 (IPv4), and unique-local
/// (fc00::/7, IPv6). Everything else fails closed: public, link-local
/// (including the 169.254.169.254 metadata address), multicast, unspecified,
/// malformed input, unsupported schemes, and empty DNS results.
/// </summary>
internal static class LocalEndpointAdmission
{
	internal enum Rejection
	{
		None,
		Empty,
		Malformed,
		UnsupportedScheme,
		UnsupportedPort,
		NoAddresses,
		PublicAddress,
		LinkLocal,
		Multicast,
		Unspecified,
	}

	/// <summary>
	/// One address the sandbox may be granted, always paired with the
	/// session's service port; TCP only, as the policy has no way to
	/// express a service on any other transport.
	/// </summary>
	internal sealed record EgressGrant(IPAddress Address, int Port);

	internal sealed record Decision(
		bool Accepted,
		Rejection Rejection,
		string Message,
		string Host,
		int Port,
		bool Tls,
		IReadOnlyList<EgressGrant> Grants)
	{
		public static Decision Deny(Rejection rejection, string message) =>
			new(false, rejection, message, "", 0, false, Array.Empty<EgressGrant>());
	}

	/// <summary>
	/// Parses and classifies <paramref name="endpoint"/>. The resolver is
	/// injectable so the table of admission cases can be tested without a
	/// network; production calls resolve through the system DNS once.
	/// </summary>
	internal static async Task<Decision> EvaluateAsync(
		string? endpoint,
		Func<string, Task<IPAddress[]>>? resolver = null,
		CancellationToken token = default)
	{
		if (string.IsNullOrWhiteSpace(endpoint))
			return Decision.Deny(Rejection.Empty, "No inference endpoint is configured.");

		if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || uri is null)
			return Decision.Deny(Rejection.Malformed, $"'{endpoint}' is not an absolute endpoint URL.");
		if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
			return Decision.Deny(Rejection.UnsupportedScheme, $"Endpoint scheme '{uri.Scheme}' is not http or https.");

		var port = uri.Port;
		if (port <= 0 || port > 65535)
			return Decision.Deny(Rejection.UnsupportedPort, $"Endpoint port {port} is out of range.");
		var tls = uri.Scheme == Uri.UriSchemeHttps;

		var host = uri.IdnHost.TrimEnd('.');
		if (host.Length == 0)
			return Decision.Deny(Rejection.Malformed, "Endpoint has no host.");

		IPAddress[] addresses;
		if (IPAddress.TryParse(host, out var literal))
		{
			addresses = [literal];
		}
		else
		{
			try
			{
				addresses = await (resolver ?? (h => Dns.GetHostAddressesAsync(h, token)))(host);
			}
			catch (Exception ex) when (ex is SocketException or ArgumentException)
			{
				return Decision.Deny(Rejection.NoAddresses, $"Endpoint host '{host}' did not resolve: {ex.Message}");
			}
		}

		if (addresses.Length == 0)
			return Decision.Deny(Rejection.NoAddresses, $"Endpoint host '{host}' resolved to no addresses.");

		// One pass over every address before any grant is produced: a single
		// unusable answer rejects the whole endpoint, so a partially public
		// name never yields a partially usable sandbox policy.
		var firstRejection = Rejection.None;
		foreach (var address in addresses)
		{
			var rejection = Classify(address);
			if (rejection != Rejection.None && firstRejection == Rejection.None)
				firstRejection = rejection;
		}
		if (firstRejection != Rejection.None)
			return Decision.Deny(firstRejection, Describe(firstRejection, host, addresses));

		var grants = addresses
			.Select(a => new EgressGrant(Normalize(a), port))
			.Distinct()
			.ToArray();
		return new Decision(true, Rejection.None, "", host, port, tls, grants);
	}

	/// <summary>
	/// Loopback and private space return None; every other answer is a
	/// reason the endpoint must not host a sandboxed session.
	/// </summary>
	private static Rejection Classify(IPAddress address)
	{
		var v6Mapped = address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6
			? address.MapToIPv4()
			: null;
		var effective = v6Mapped ?? address;

		if (IPAddress.IsLoopback(effective))
			return Rejection.None;
		if (effective.AddressFamily == AddressFamily.InterNetwork)
		{
			if (effective.Equals(IPAddress.Any))
				return Rejection.Unspecified;
			if (effective.GetAddressBytes()[0] == 169 && effective.GetAddressBytes()[1] == 254)
				return Rejection.LinkLocal;
			if (MulticastV4(effective) || effective.Equals(IPAddress.Broadcast))
				return Rejection.Multicast;
			return IsPrivateV4(effective) ? Rejection.None : Rejection.PublicAddress;
		}
		// IPv6
		if (effective.Equals(IPAddress.IPv6Any))
			return Rejection.Unspecified;
		var bytes = effective.GetAddressBytes();
		if ((bytes[0] & 0xFE) == 0xFC) // fc00::/7 unique-local
			return Rejection.None;
		if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) // fe80::/10
			return Rejection.LinkLocal;
		if (bytes[0] >= 0xFF) // ff00::/8
			return Rejection.Multicast;
		return Rejection.PublicAddress;
	}

	private static bool MulticastV4(IPAddress address)
	{
		var first = address.GetAddressBytes()[0];
		return first >= 224 && first <= 239;
	}

	private static bool IsPrivateV4(IPAddress address)
	{
		var b = address.GetAddressBytes();
		return b[0] == 10
			|| (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
			|| (b[0] == 192 && b[1] == 168);
	}

	/// <summary>
	/// Grants are written as the OS will match them: an IPv4-mapped v6 form
	/// collapses to its v4 address so the policy carries one shape.
	/// </summary>
	private static IPAddress Normalize(IPAddress address) =>
		address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6
			? address.MapToIPv4()
			: address;

	private static string Describe(Rejection rejection, string host, IPAddress[] addresses)
	{
		var list = string.Join(", ", addresses.Select(a => a.ToString()));
		return rejection switch
		{
			Rejection.PublicAddress => $"Endpoint '{host}' resolves to a public address ({list}); sandboxed sessions allow only loopback or private endpoints.",
			Rejection.LinkLocal => $"Endpoint '{host}' resolves to a link-local or metadata address ({list}); these are never allowlisted.",
			Rejection.Multicast => $"Endpoint '{host}' resolves to a multicast or broadcast address ({list}).",
			Rejection.Unspecified => $"Endpoint '{host}' resolves to the unspecified address ({list}); the allowlist needs a concrete destination.",
			_ => $"Endpoint '{host}' was rejected ({list}).",
		};
	}
}
