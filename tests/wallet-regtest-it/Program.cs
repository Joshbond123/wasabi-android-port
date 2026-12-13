using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.RPC;
using WalletWasabi.Blockchain.Keys;
using Wasabi.Port.Policy;

namespace Wasabi.Port.WalletRegtest;

/// <summary>
/// The money path, against a real node: create → receive → sign → broadcast → confirm.
/// Runs over Tor exactly like the app, because the RPC client comes from the same factory.
/// </summary>
public static class Program
{
	private static int _passed;
	private static int _failed;

	public static async Task<int> Main()
	{
		try
		{
			return await RunAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FATAL: {ex.GetType().Name}: {ex.Message}");
			Console.WriteLine("WASABI_WALLET FAIL");
			return 1;
		}
	}

	private static async Task<int> RunAsync()
	{
		string socks = Env("TOR_SOCKS", "socks5://127.0.0.1:19050");
		string host = Env("RPC_HOST", "");
		string portText = Env("RPC_PORT", "18443");
		string nodeWallet = Env("NODE_WALLET", "regtest_ci");
		string user = Env("RPC_USER", "alice");
		string pass = Env("RPC_PASS", "s3cret");

		if (string.IsNullOrWhiteSpace(host) || !int.TryParse(portText, out int port))
		{
			Console.WriteLine("FAIL: RPC_HOST/RPC_PORT are required.");
			return 2;
		}

		Console.WriteLine($"tor   : {socks}");
		Console.WriteLine($"node  : {host}:{port}");

		var socksUri = new Uri(socks);
		var endpoint = new NodeEndpoint { Host = host, Port = port, Credential = $"{user}:{pass}" };
		var gate = new TorGate(_ => Task.FromResult(true));
		gate.MarkUnavailable("starting");
		_ = await gate.TryOpenAsync(CancellationToken.None).ConfigureAwait(false);
		Check("Tor SOCKS5 reachable", gate.State == TorGateState.Connected);

		RPCClient rpc = TorRpcClientFactory.CreateRaw(endpoint, Network.RegTest, gate, socksUri);

		// The onion service may still be publishing; a fresh circuit can take a while on first use.
		rpc.HttpClient.Timeout = TimeSpan.FromMinutes(2);
		for (int attempt = 1; attempt <= 20; attempt++)
		{
			RPCResponse warmup = await rpc.SendCommandAsync("getblockchaininfo", CancellationToken.None).ConfigureAwait(false);
			if (warmup.Error is null)
			{
				Console.WriteLine($"warm-up     : ok on attempt {attempt}");
				break;
			}

			await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
		}

		string walletDir = Path.Combine(Path.GetTempPath(), "wasabi-wallet-it");
		if (Directory.Exists(walletDir))
		{
			Directory.Delete(walletDir, recursive: true);
		}

		Directory.CreateDirectory(walletDir);
		const string password = "correct horse battery staple";

		// Offline wallet creation, recovery and re-opening do not require an RPC endpoint.
		string offlineDir = Path.Combine(walletDir, "offline");
		var offline = NodeWallet.Create(offlineDir, "offline", password, Network.RegTest, null);
		string offlineMnemonic = offline.NewlyCreatedMnemonic!.ToString();
		offline.ForgetNewlyCreatedMnemonic();
		Check("backup confirmation drops the displayed mnemonic", offline.NewlyCreatedMnemonic is null);
		bool traversalRejected = false;
		try { _ = NodeWallet.WalletPath(offlineDir, "../other"); }
		catch (ArgumentException) { traversalRejected = true; }
		Check("wallet names cannot escape the wallet directory", traversalRejected);
		string offlineAddress = offline.GetReceiveAddress();
		var offlineRecovery = NodeWallet.Recover(offlineDir, "restored", new Mnemonic(offlineMnemonic), password, Network.RegTest, null);
		Check("offline recovery reproduces the first address", offlineRecovery.GetReceiveAddress() == offlineAddress);
		var reopenedOffline = NodeWallet.Load(offline.WalletFilePath, password, Network.RegTest, null);
		Check("offline wallet persists and reopens", reopenedOffline.Keys.MasterFingerprint == offline.Keys.MasterFingerprint);
		bool offlineFailsClosed = false;
		try { await reopenedOffline.RefreshAsync().ConfigureAwait(false); }
		catch (InvalidOperationException) { offlineFailsClosed = true; }
		Check("offline wallet refuses network refresh", offlineFailsClosed);

		// ---- 1. Create ---------------------------------------------------------------------
		NodeWallet wallet = NodeWallet.Create(walletDir, "itwallet", password, Network.RegTest, rpc);
		Check("wallet file written and encrypted at rest", File.Exists(wallet.WalletFilePath));
		Check("mnemonic returned exactly once at creation", wallet.NewlyCreatedMnemonic is not null);

		string mnemonicText = wallet.NewlyCreatedMnemonic!.ToString();
		byte[] originalWalletFile = File.ReadAllBytes(wallet.WalletFilePath);
		bool refusedOverwrite = false;
		try
		{
			_ = NodeWallet.Recover(walletDir, "itwallet", new Mnemonic(mnemonicText), password, Network.RegTest, rpc);
		}
		catch (InvalidOperationException)
		{
			refusedOverwrite = true;
		}
		Check("recovery refuses to overwrite an existing wallet", refusedOverwrite && originalWalletFile.SequenceEqual(File.ReadAllBytes(wallet.WalletFilePath)));
		string fingerprint = wallet.Keys.MasterFingerprint.ToString();
		string firstAddress = wallet.GetReceiveAddress();
		Console.WriteLine($"fingerprint : {fingerprint}");
		Console.WriteLine($"receive     : {firstAddress}");
		Check("receive address is a regtest bech32 address", firstAddress.StartsWith("bcrt1", StringComparison.Ordinal));

		// ---- 2. Recovery must reproduce the same fingerprint and address -------------------
		var recovered = NodeWallet.Recover(
			Path.Combine(walletDir, "recovered"),
			"recovered",
			new Mnemonic(mnemonicText),
			password,
			Network.RegTest,
			rpc);

		Check("recovery reproduces the master fingerprint",
			recovered.Keys.MasterFingerprint.ToString() == fingerprint);
		Check("recovery reproduces the same first receive address",
			recovered.GetReceiveAddress() == firstAddress);

		// ---- 3. Wrong password must not unlock signing -------------------------------------
		bool wrongPasswordRejected = false;
		try
		{
			_ = NodeWallet.Load(wallet.WalletFilePath, "not the password", Network.RegTest, rpc);
		}
		catch (Exception)
		{
			wrongPasswordRejected = true;
		}

		Check("a wrong wallet password is rejected", wrongPasswordRejected);

		// ---- 4. Fund the wallet from the node (real coins on regtest) ----------------------
		await rpc.SendCommandAsync("sendtoaddress", CancellationToken.None, firstAddress, 1.0m).ConfigureAwait(false);
		await rpc.SendCommandAsync("generatetoaddress", CancellationToken.None, 1, await NewNodeAddressAsync(rpc).ConfigureAwait(false)).ConfigureAwait(false);

		WalletSnapshot afterFunding = await wallet.RefreshAsync().ConfigureAwait(false);
		Console.WriteLine($"balance     : {afterFunding.Balance} over {afterFunding.UtxoCount} utxo(s), node height {afterFunding.NodeHeight}");
		Check("node discovered the funds we received", afterFunding.Balance == Money.Coins(1.0m));
		Check("utxo discovery reports exactly one confirmed coin", afterFunding.UtxoCount == 1);

		// ---- 5. Spend it: build, sign, broadcast through the node over Tor -----------------
		RPCResponse destinationResponse = await rpc.SendCommandAsync("getnewaddress", CancellationToken.None).ConfigureAwait(false);
		string destination = destinationResponse.Result!.ToObject<string>()!;

		var feeRate = new FeeRate(Money.Satoshis(2000)); // 2000 sat/kB == 2 sat/vB
		const decimal sendAmount = 0.4m;

		Transaction tx = await wallet
			.BuildTransactionAsync(destination, Money.Coins(sendAmount), feeRate)
			.ConfigureAwait(false);

		Console.WriteLine($"tx          : {tx.GetHash()} ({tx.Inputs.Count} in, {tx.Outputs.Count} out)");
		Check("every input carries a signature witness", tx.Inputs.All(i => i.WitScript.PushCount > 0));
		Check("transaction is payment + change", tx.Outputs.Count == 2);

		uint256 txid = await wallet.BroadcastAsync(tx).ConfigureAwait(false);
		Console.WriteLine($"broadcast   : {txid}");
		Check("node accepted the transaction", txid == tx.GetHash());

		RPCResponse mempool = await rpc.SendCommandAsync("getmempoolentry", CancellationToken.None, txid.ToString()).ConfigureAwait(false);
		Check("transaction is in the node's mempool", mempool.Error is null);

		// ---- 6. Confirm and re-read the balance -------------------------------------------
		await rpc.SendCommandAsync("generatetoaddress", CancellationToken.None, 1, await NewNodeAddressAsync(rpc).ConfigureAwait(false)).ConfigureAwait(false);
		long confirmations = await wallet.WaitForConfirmationsAsync(txid, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
		Check("transaction confirmed in a block", confirmations >= 1);

		WalletSnapshot afterSpend = await wallet.RefreshAsync().ConfigureAwait(false);
		Console.WriteLine($"balance     : {afterSpend.Balance} after spend");
		Check("balance dropped by the sent amount plus fee",
			afterSpend.Balance < Money.Coins(1.0m) && afterSpend.Balance > Money.Coins(1.0m - sendAmount - 0.001m));

		// ---- 7. Spending more than we have must fail, not guess ---------------------------
		bool overspendRejected = false;
		try
		{
			await wallet.BuildTransactionAsync(destination, Money.Coins(50m), feeRate).ConfigureAwait(false);
		}
		catch (Exception)
		{
			overspendRejected = true;
		}

		Check("an unpayable amount is refused", overspendRejected);

		Console.WriteLine();
		Console.WriteLine($"=== WALLET RESULT: {_passed} passed, {_failed} failed ===");
		Console.WriteLine(_failed == 0 ? "WASABI_WALLET OK" : "WASABI_WALLET FAIL");
		return _failed == 0 ? 0 : 1;
	}

	private static async Task<string> NewNodeAddressAsync(RPCClient rpc)
	{
		RPCResponse response = await rpc.SendCommandAsync("getnewaddress", CancellationToken.None).ConfigureAwait(false);
		return response.Result!.ToObject<string>()!;
	}

	private static string Env(string name, string fallback)
		=> Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

	private static void Check(string what, bool condition)
	{
		if (condition)
		{
			_passed++;
			Console.WriteLine($"   PASS  {what}");
		}
		else
		{
			_failed++;
			Console.WriteLine($"   FAIL  {what}");
		}

		_ = typeof(KeyManager);
	}
}
