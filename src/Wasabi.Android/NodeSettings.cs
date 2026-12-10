using System;
using Android.Content;
using Wasabi.Port.Policy;

namespace Wasabi.Android;

/// <summary>Where the user's node lives. The credential itself is kept in <see cref="SecureStore"/>.</summary>
public sealed record NodeSettings
{
	public string Host { get; init; } = "";
	public int Port { get; init; } = 8332;
	public bool UseHttps { get; init; }
	public string UserName { get; init; } = "";
	public bool HasCredential { get; init; }

	public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && Port > 0 && HasCredential;

	public NodeEndpoint ToEndpoint(string? credentialFromSecureStore)
		=> new()
		{
			Host = Host.Trim(),
			Port = Port,
			UseHttps = UseHttps,
			Credential = credentialFromSecureStore,
		};

	public string Describe() =>
		IsConfigured
			? $"{(UseHttps ? "https" : "http")}://{Host}:{Port} (via Tor, credential stored in Keystore)"
			: "no node configured";

	public static NodeSettings Load(Context context)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.node", FileCreationMode.Private);
		string? credential = SecureStore.Get(context, "rpc");
		return new NodeSettings
		{
			Host = prefs?.GetString("host", "") ?? "",
			Port = prefs?.GetInt("port", 8332) ?? 8332,
			UseHttps = prefs?.GetBoolean("https", false) ?? false,
			UserName = prefs?.GetString("user", "") ?? "",
			HasCredential = !string.IsNullOrEmpty(credential),
		};
	}

	public static string? LoadCredential(Context context) => SecureStore.Get(context, "rpc");

	public static void Save(Context context, string host, int port, bool useHttps, string userName, string password)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.node", FileCreationMode.Private);
		using var editor = prefs?.Edit();
		editor?.PutString("host", host.Trim());
		editor?.PutInt("port", port);
		editor?.PutBoolean("https", useHttps);
		editor?.PutString("user", userName.Trim());
		editor?.Apply();

		if (!string.IsNullOrEmpty(password))
		{
			SecureStore.Put(context, "rpc", $"{userName.Trim()}:{password}");
		}
	}

	public static void Clear(Context context)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.node", FileCreationMode.Private);
		using var editor = prefs?.Edit();
		editor?.Clear();
		editor?.Apply();
		SecureStore.Remove(context, "rpc");
	}
}
