using System;
using System.Text.Json;
using Android.Content;

namespace Wasabi.Android;

/// <summary>
/// Everything the user has to configure, in one place. Deliberately small: a node, a network,
/// and whether to use bridges. There is no analytics endpoint, no coordinator default, and no
/// telemetry key to accidentally fill in.
/// </summary>
public sealed record AppConfig
{
	public string Network { get; init; } = "TestNet4";

	public string NodeHost { get; init; } = "";

	public int NodePort { get; init; } = 48332;

	public string NodeCredential { get; init; } = "";

	public string NodeWalletName { get; init; } = "wasabi-mobile";

	public string WalletName { get; init; } = "wallet";

	public bool RequireTor { get; init; } = true;

	public static AppConfig Default { get; } = new();

	public bool IsNodeConfigured => !string.IsNullOrWhiteSpace(NodeHost) && NodePort > 0;

	public string RedactedDescription => IsNodeConfigured
		? $"{NodeHost}:{NodePort} on {Network} (credentials stored, never displayed)"
		: "no node configured";

	public static int DefaultPortFor(string network) => network.ToLowerInvariant() switch
	{
		"mainnet" => 8332,
		"testnet" => 18332,
		"testnet4" => 48332,
		"signet" => 38332,
		"regtest" => 18443,
		_ => 48332,
	};
}

public static class AppConfigStore
{
	private const string Prefs = "wasabi.config";
	private const string Key = "app_config_v1";

	public static AppConfig Load(Context context)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences(Prefs, FileCreationMode.Private);
		string? json = prefs?.GetString(Key, null);
		if (string.IsNullOrWhiteSpace(json))
		{
			return AppConfig.Default;
		}

		try
		{
			return JsonSerializer.Deserialize<AppConfig>(json) ?? AppConfig.Default;
		}
		catch (JsonException)
		{
			return AppConfig.Default;
		}
	}

	public static void Save(Context context, AppConfig config)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences(Prefs, FileCreationMode.Private);
		using var editor = prefs?.Edit();
		editor?.PutString(Key, JsonSerializer.Serialize(config));
		editor?.Apply();
	}
}
