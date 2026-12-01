using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace TurboPilot.Dialogs;

internal sealed class ByokProfileStore
{
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
	private readonly string _directory;

	internal sealed record Profile(string Id, string Name, string Endpoint, string ApiKey, string DashboardUrl, string FilePath)
	{
		public override string ToString() => Name;
	}

	internal string DirectoryPath => _directory;

	internal ByokProfileStore(string? directory = null)
	{
		_directory = Path.GetFullPath(directory ?? Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"TurboPilot", "byok-profiles"));
	}

	internal IReadOnlyList<Profile> List()
	{
		if (!Directory.Exists(_directory)) return [];

		var profiles = new List<Profile>();
		foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
		{
			try
			{
				var stored = JsonSerializer.Deserialize<StoredProfile>(File.ReadAllText(path));
				if (stored is null || string.IsNullOrWhiteSpace(stored.Id) || string.IsNullOrWhiteSpace(stored.Name))
					continue;
				profiles.Add(ToProfile(stored, path));
			}
			catch (Exception ex) when (ex is IOException or JsonException or CryptographicException or FormatException or InvalidOperationException or UnauthorizedAccessException)
			{
				// Ignore individual damaged profiles so others remain available.
			}
		}
		return profiles.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	internal Profile Save(string name, string endpoint, string apiKey, string dashboardUrl, string? id = null)
	{
		var existing = List().FirstOrDefault(profile => string.Equals(profile.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
		var fileName = existing?.Id ?? id ?? Guid.NewGuid().ToString("N");
		return SaveToFile(Path.Combine(_directory, fileName + ".json"), name, endpoint, apiKey, dashboardUrl, fileName);
	}

	internal Profile SaveToFile(string path, string name, string endpoint, string apiKey, string dashboardUrl, string? id = null)
	{
		name = name.Trim();
		if (name.Length == 0) throw new InvalidOperationException("Enter a name for this configuration.");
		if (!IsOptionalWebUrl(dashboardUrl))
			throw new InvalidOperationException("Dashboard URL must be an HTTP or HTTPS URL, or empty.");

		var fullPath = Path.GetFullPath(path);
		if (!string.Equals(Path.GetDirectoryName(fullPath), _directory, StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(Path.GetExtension(fullPath), ".json", StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("Choose a JSON file in the BYOK configuration folder.");

		var profiles = List();
		var atPath = profiles.FirstOrDefault(profile => string.Equals(profile.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
		id ??= atPath?.Id ?? Guid.NewGuid().ToString("N");
		if (!Guid.TryParseExact(id, "N", out _))
			throw new InvalidOperationException("Invalid saved configuration identifier.");

		var existing = profiles.FirstOrDefault(profile => string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase));
		if (existing is null && profiles.Any(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)))
			name = name + " (" + Guid.NewGuid().ToString("N")[..8] + ")";

		var stored = new StoredProfile
		{
			Id = id,
			Name = name,
			Endpoint = endpoint.Trim(),
			ProtectedApiKey = string.IsNullOrEmpty(apiKey)
				? ""
				: Convert.ToBase64String(ProtectedData.Protect(
					System.Text.Encoding.UTF8.GetBytes(apiKey), null, DataProtectionScope.CurrentUser)),
			DashboardUrl = dashboardUrl.Trim(),
		};
		Directory.CreateDirectory(_directory);
		File.WriteAllText(fullPath, JsonSerializer.Serialize(stored, JsonOptions));
		return ToProfile(stored, fullPath);
	}

	internal void Delete(string id)
	{
		if (!Guid.TryParseExact(id, "N", out _))
			throw new InvalidOperationException("Invalid saved configuration identifier.");
		var profile = List().FirstOrDefault(profile => string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase));
		if (profile is not null && File.Exists(profile.FilePath))
			File.Delete(profile.FilePath);
	}

	private static Profile ToProfile(StoredProfile stored, string path) => new(
		stored.Id,
		stored.Name,
		stored.Endpoint,
		string.IsNullOrEmpty(stored.ProtectedApiKey)
			? ""
			: System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(
				Convert.FromBase64String(stored.ProtectedApiKey), null, DataProtectionScope.CurrentUser)),
		stored.DashboardUrl,
		path);

	private static bool IsOptionalWebUrl(string value) => string.IsNullOrWhiteSpace(value)
		|| (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
			&& uri.Scheme is "http" or "https");

	private sealed class StoredProfile
	{
		public StoredProfile() { }

		public string Id { get; set; } = "";
		public string Name { get; set; } = "";
		public string Endpoint { get; set; } = "";
		public string ProtectedApiKey { get; set; } = "";
		public string DashboardUrl { get; set; } = "";
	}
}
