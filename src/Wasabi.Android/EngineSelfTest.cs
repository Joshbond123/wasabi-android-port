using System;
using System.Collections.Generic;
using System.Text;
using NBitcoin;
using WalletWasabi.Blockchain.Analysis.Clustering;
using WalletWasabi.Blockchain.Keys;

namespace Wasabi.Android;

/// <summary>
/// Offline verification that the GENUINE Wasabi wallet engine executes on Android.
/// <para>
/// This runs entirely without a network: BIP39 mnemonic generation, BIP32 derivation,
/// Wasabi's account key paths, and P2WPKH address encoding all come from unmodified
/// upstream code (<see cref="KeyManager"/>) and NBitcoin. A recovery round-trip proves
/// the derivation is deterministic, which is the property that makes a seed phrase a
/// backup at all.
/// </para>
/// </summary>
public static class EngineSelfTest
{
	public sealed record Result(bool Ok, string Summary, IReadOnlyList<string> Lines);

	public static Result RunOfflineWalletTest()
	{
		var lines = new List<string>();
		try
		{
			// TestNet only. This build performs no mainnet activity.
			Network network = Network.TestNet;

			string password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

			KeyManager keyManager = KeyManager.CreateNew(out Mnemonic mnemonic, password, network);
			HdPubKey receiveKey = keyManager.GetNextReceiveKey(new LabelsArray("android-self-test"), ScriptPubKeyType.Segwit);
			string address = receiveKey.GetP2wpkhAddress(network).ToString();
			string fingerprint = keyManager.MasterFingerprint?.ToString() ?? "(null)";

			lines.Add($"engine assembly   : {typeof(KeyManager).Assembly.GetName().Name} v{typeof(KeyManager).Assembly.GetName().Version}");
			lines.Add($"network           : {network}");
			lines.Add($"master fingerprint: {fingerprint}");
			lines.Add($"derived address   : {address}");
			lines.Add($"derivation path   : {receiveKey.FullKeyPath}");

			// Recovery: the same mnemonic must reproduce the same fingerprint and address.
			KeyManager recovered = KeyManager.CreateNew(mnemonic, password, network);
			HdPubKey recoveredKey = recovered.GetNextReceiveKey(new LabelsArray("android-self-test"), ScriptPubKeyType.Segwit);
			string recoveredAddress = recoveredKey.GetP2wpkhAddress(network).ToString();
			string recoveredFingerprint = recovered.MasterFingerprint?.ToString() ?? "(null)";

			bool fingerprintMatches = fingerprint == recoveredFingerprint;
			bool addressMatches = address == recoveredAddress;

			lines.Add($"recovered address : {recoveredAddress}");
			lines.Add($"fingerprint match : {fingerprintMatches}");
			lines.Add($"address match     : {addressMatches}");

			// A TestNet segwit address must be tb1… ; guards against an unexpected network mix-up.
			bool looksLikeTestnet = address.StartsWith("tb1", StringComparison.Ordinal);

			bool ok = fingerprintMatches && addressMatches && looksLikeTestnet;
			string summary = ok
				? $"wallet create+recover OK ({address})"
				: $"wallet self-test FAILED (fp={fingerprintMatches}, addr={addressMatches}, tb1={looksLikeTestnet})";

			return new Result(ok, summary, lines);
		}
		catch (Exception ex)
		{
			lines.Add($"exception: {ex.GetType().Name}: {ex.Message}");
			lines.Add(ex.StackTrace ?? string.Empty);
			return new Result(false, "wallet self-test threw: " + ex.Message, lines);
		}
	}

	/// <summary>One-line marker for CI logcat assertions. Never contains seed material.</summary>
	public static string ToMarker(Result result)
		=> result.Ok ? "WASABI_SELFTEST OK | " + result.Summary : "WASABI_SELFTEST FAIL | " + result.Summary;

	public static string Format(IEnumerable<string> lines)
	{
		var sb = new StringBuilder();
		foreach (string line in lines)
		{
			sb.AppendLine(line);
		}

		return sb.ToString();
	}
}
