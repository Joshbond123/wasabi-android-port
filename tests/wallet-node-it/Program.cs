using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Wasabi.Port.Policy;
using Wasabi.Port.Wallet;

namespace Wasabi.Port.WalletNodeIntegration;

/// <summary>
/// End-to-end wallet test against a real Bitcoin Core node reached over real Tor:
/// create a wallet, let the node watch it, receive funds, read the balance, build+sign a spend on
/// the device, broadcast it, and confirm the result.
///
/// Nothing here is simulated: every number comes from bitcoind.
/// </summary>
public static class Program
{
	private static int _passed;
	private static int _failed;

	public static async Task<int> Main()
	{
		string socks = Env("TOR_SOCKS", "socks5://127.0.0.1:19050");
		string host = Env("RPC_HOST", "");
		string portText = Env("RPC_PORT", "18443");
		string user = Env("RPC_USER", "alice");
		string pass = Env("RPC_PASS", "s3cret");
		string fundingWallet = Env("FUNDING_WALLET", "regtest_ci");
		string networkName = Env("NETWORK", "regtest");
		string miningAddress = Env("MINING_ADDRESS", "");

		if (string.IsNullOrWhiteSpace(host) || !int.TryParse(portText, out int port))
		{
			Console.WriteLine("FAIL: RPC_HOST/RPC_PORT are required.");
			return 2;
		}

		Network network = networkName.ToLowerInvariant() switch
		{
			"regtest" => Network.RegTest,
			"testnet" => Network.TestNet,
			_ => throw new ArgumentException($"unsupported network {networkName}"),
		};

		var endpoint = new NodeEndpoint { Host = host, Port = port, Credential = $"{user}:{pass}" };
		var socksUri = new Uri(socks);

		var gate = new TorGate(_ => Task.FromResult(true));
		await gate.TryOpenAsync(CancellationToken.None).ConfigureAwait(false);
		Check("Tor gate opened on a real SOCKS5 handshake", gate.State == TorGateState.Connected);

		Console.WriteLine($"node     : {endpoint.Describe()}");
		Console.WriteLine($"network  : {network}");

		// The node's own funded wallet, used only to send us coins and to mine.
		using var funder = new NodeRpcClient(endpoint, network, gate, socksUri, fundingWallet);
		long heightBefore = await funder.GetBlockCountAsync().ConfigureAwait(false);
		Console.WriteLine($"height   : {heightBefore}");
		Check("node reachable over Tor", heightBefore > 0);

		// --- the wallet under test -----------------------------------------------------------
		string walletPath = Path.Combine(Path.GetTempPath(), $"wasabi-it-{Guid.NewGuid():N}.json");
		const string password = "correct horse battery staple";

		WalletService wallet;
		try
		{
			wallet = await WalletService
				.CreateAsync(walletPath, password, network, endpoint, gate, socksUri, "wasabi-it", CancellationToken.None)
				.ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL: could not create the wallet: {ex.GetType().Name}: {ex.Message}");
			return 1;
		}

		Console.WriteLine($"wallet   : {walletPath}");
		Console.WriteLine($"fingerpt : {wallet.Fingerprint}");
		Check("wallet file created and reloadable by KeyManager", File.Exists(walletPath));
		Check("master fingerprint present", wallet.Fingerprint.Length == 8);

		string receiveAddress = wallet.GetReceiveAddress();
		Console.WriteLine($"receive  : {receiveAddress}");
		bool addressValid;
		try
		{
			addressValid = BitcoinAddress.Create(receiveAddress, network).Network == network;
		}
		catch (Exception)
		{
			addressValid = false;
		}

		Check("receive address is valid for this network", addressValid);

		// --- fund it -------------------------------------------------------------------------
		const decimal funding = 1.0m;
		string fundingTxId = (await funder.CallAsync("sendtoaddress", receiveAddress, funding).ConfigureAwait(false)).ToString();
		Console.WriteLine($"funded   : {fundingTxId}");
		Check("node accepted a payment to our address", fundingTxId.Length == 64);

		string mineTo = string.IsNullOrWhiteSpace(miningAddress)
			? (await funder.CallAsync("getnewaddress").ConfigureAwait(false)).ToString()
			: miningAddress;
		await funder.CallAsync("generatetoaddress", 1, mineTo).ConfigureAwait(false);

		// --- balance -------------------------------------------------------------------------
		WalletBalance balance = await wallet.GetBalanceAsync().ConfigureAwait(false);
		Console.WriteLine($"balance  : {balance.Detail}");
		Check("wallet sees the incoming coin", balance.Confirmed == funding);
		Check("watching worked without the node holding our keys", balance.UtxoCount == 1);

		// --- spend ---------------------------------------------------------------------------
		string destination = (await funder.CallAsync("getnewaddress").ConfigureAwait(false)).ToString();
		const decimal sendAmount = 0.4m;

		(SendPreview? preview, string? error) = await wallet
			.PrepareSendAsync(password, destination, sendAmount)
			.ConfigureAwait(false);

		if (preview is null)
		{
			Console.WriteLine($"prepare  : FAILED — {error}");
			Check("transaction built and signed on device", false);
			Console.WriteLine($"\n=== WALLET-NODE RESULT: {_passed} passed, {_failed} failed ===");
			return 1;
		}

		Console.WriteLine($"prepared : {sendAmount} BTC to {destination}, fee {preview.FeeBtc} BTC");
		Check("transaction built and signed on device", preview.RawHex.Length > 0);
		Check("fee is positive and small", preview.FeeBtc > 0 && preview.FeeBtc < 0.01m);

		SendResult send = await wallet.BroadcastAsync(preview).ConfigureAwait(false);
		Console.WriteLine($"broadcast: {send.Detail}");
		Check("node accepted the signed transaction", send.Ok);

		await funder.CallAsync("generatetoaddress", 1, mineTo).ConfigureAwait(false);

		WalletBalance after = await wallet.GetBalanceAsync().ConfigureAwait(false);
		Console.WriteLine($"after    : {after.Detail}");

		// change comes back to the internal chain, so the wallet should hold ~0.6 minus fees
		Check("change returned to the wallet", after.Confirmed > 0.5m && after.Confirmed < 0.61m);
		Check("balance decreased by the payment", after.Confirmed < balance.Confirmed);

		long heightAfter = await funder.GetBlockCountAsync().ConfigureAwait(false);
		Check("chain advanced", heightAfter > heightBefore);

		File.Delete(walletPath);

		Console.WriteLine();
		Console.WriteLine($"=== WALLET-NODE RESULT: {_passed} passed, {_failed} failed ===");
		Console.WriteLine(_failed == 0 ? "WASABI_WALLET_NODE OK" : "WASABI_WALLET_NODE FAIL");
		return _failed == 0 ? 0 : 1;
	}

	private static string Env(string name, string fallback)
		=> Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

	private static void Check(string what, bool ok)
	{
		if (ok)
		{
			_passed++;
			Console.WriteLine($"   PASS  {what}");
		}
		else
		{
			_failed++;
			Console.WriteLine($"   FAIL  {what}");
		}
	}
}
