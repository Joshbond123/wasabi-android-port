using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Android.Content;

namespace Wasabi.Android;

/// <summary>
/// Pluggable-transport configuration: whether tor should use bridges, and which ones.
/// <para>
/// Why this exists: a plain Tor connection is recognisable as Tor to anyone who can watch the
/// link. An obfs4 bridge hides the Tor handshake inside an obfuscated stream to an unlisted
/// bridge, so traffic does not look like Tor on the wire. It does not make the user invisible —
/// see <c>docs/06-anonymity-boundary.md</c> — but it removes the "this is definitely Tor"
/// signal that a censoring network filters on.
/// </para>
/// </summary>
public sealed record BridgeOptions
{
	public bool UseBridges { get; init; }

	/// <summary>
	/// Bridge lines exactly as BridgeDB/email hands them out, e.g.
	/// <c>obfs4 192.0.2.10:443 1A2B... cert=abcd... iat-mode=0</c>. The transport name is the
	/// first token; anything tor understands is accepted, but only obfs4 has a bundled transport
	/// binary in this build.
	/// </summary>
	public IReadOnlyList<string> BridgeLines { get; init; } = Array.Empty<string>();

	/// <summary>No bridges: plain Tor. Still Tor-only, still fail-closed.</summary>
	public static BridgeOptions Direct { get; } = new();

	public bool IsConfigured => UseBridges && BridgeLines.Count > 0;

	public IEnumerable<string> Obfs4Lines =>
		BridgeLines.Where(l => l.TrimStart().StartsWith("obfs4 ", StringComparison.OrdinalIgnoreCase));

	public string Describe() =>
		!UseBridges
			? "plain Tor (connection is identifiable as Tor on the wire)"
			: !IsConfigured
				? "bridges enabled but no bridge lines configured — Tor will be started without them"
				: $"obfs4 bridges ({BridgeLines.Count} configured)";
}

/// <summary>
/// Persists <see cref="BridgeOptions"/> in the app's private shared preferences. Bridge lines are
/// not secret the way keys are, but they are a fingerprint of how the user connects, so they stay
/// in private storage and are redacted from logs and diagnostics.
/// </summary>
public static class BridgeSettingsStore
{
	private const string PrefsName = "wasabi.bridges";
	private const string KeyJson = "bridge_options_v1";

	public static BridgeOptions Load(Context context)
	{
		ArgumentNullException.ThrowIfNull(context);

		using ISharedPreferences? prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
		string? json = prefs?.GetString(KeyJson, null);
		if (string.IsNullOrWhiteSpace(json))
		{
			return BridgeOptions.Direct;
		}

		try
		{
			return JsonSerializer.Deserialize<BridgeOptions>(json) ?? BridgeOptions.Direct;
		}
		catch (JsonException)
		{
			// Corrupt settings must not silently enable half a configuration; fall back to direct.
			return BridgeOptions.Direct;
		}
	}

	public static void Save(Context context, BridgeOptions options)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(options);

		using ISharedPreferences? prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
		if (prefs is null)
		{
			return;
		}

		// Trim, drop blanks, and de-duplicate — pasted bridge lines often carry whitespace.
		var cleaned = options.BridgeLines
			.Select(l => l.Trim())
			.Where(l => l.Length > 0)
			.Distinct(StringComparer.Ordinal)
			.ToArray();

		using var editor = prefs.Edit();
		editor?.PutString(KeyJson, JsonSerializer.Serialize(options with { BridgeLines = cleaned }));
		editor?.Apply();
	}
}
