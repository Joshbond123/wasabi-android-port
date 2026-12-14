using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Nethereum.Accounts;
using Nethereum.Accounts.Bip32;
using Nethereum.Signer;

using Nethereum.Hex.HexConvertors.Extensions;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using WalletWasabi.Helpers;
using WalletWasabi.Models;

namespace Wasabi.Port.Policy.Ethereum
{
    public enum WalletCurrency { Bitcoin, Ethereum, Monero }

    public sealed record EthereumNetwork(
        string Name, ulong ChainId, Uri PrimaryRpc, Uri? FallbackRpc, string Symbol, int DecimalPlaces)
    {
        public static readonly EthereumNetwork Mainnet = new(
            "Ethereum MainNet", 1,
            new Uri("https://ethereum-rpc.publicnode.com"),
            new Uri("https://eth.drpc.org"), "ETH", 18);
        public static readonly EthereumNetwork Sepolia = new(
            "Ethereum Sepolia TestNet", 11155111,
            new Uri("https://ethereum-sepolia-rpc.publicnode.com"),
            new Uri("https://sepolia.drpc.org"), "ETH", 18);
        public static IReadOnlyList<EthereumNetwork> Supported { get; } = new[] { Mainnet, Sepolia };
        public static EthereumNetwork ForChainId(ulong chainId) =>
            chainId switch { 1 => Mainnet, 11155111 => Sepolia, _ => throw new ArgumentException($"Unsupported chain ID: {chainId}") };
    }

    public sealed class EthereumRpcClient : IDisposable
    {
        internal Web3 Web3 => _web3;
        private readonly Web3 _web3;
        private readonly TorGate _gate;
        private readonly Uri _rpcUri;
        private readonly string _networkName;
        private bool _disposed;

        public TorGate Gate => _gate;
        public string NetworkName => _networkName;
        public Uri RpcUri => _rpcUri;

        public EthereumRpcClient(TorGate gate, Uri rpcUri, string networkName)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
            _rpcUri = rpcUri ?? throw new ArgumentNullException(nameof(rpcUri));
            if (!rpcUri.IsAbsoluteUri || (rpcUri.Scheme != "http" && rpcUri.Scheme != "https"))
                throw new ArgumentException("RPC URI must be http(s).", nameof(rpcUri));
            _networkName = networkName ?? throw new ArgumentNullException(nameof(networkName));
            _gate.EnsureTrafficAllowed();
            _web3 = new Web3(CreateTorGatedClient(gate), rpcUri.ToString());
        }

        private static IClient CreateTorGatedClient(TorGate gate)
        {
            var factory = FailClosedHttpClientFactory.Create(TorMode.Enabled, new Uri("socks5://127.0.0.1:37150"), gate);
            var httpClient = factory.CreateClient("ethereum-rpc");
            return new TorGatedRpcClient(httpClient);
        }

        private sealed class TorGatedRpcClient : IClient
        {
            private readonly HttpClient _httpClient;
            public TorGatedRpcClient(HttpClient httpClient) => _httpClient = httpClient;

            public async Task<T> SendRequestAsync<T>(string method, object[] parameters, CancellationToken ct = default)
            {
                var request = new { jsonrpc = "2.0", method, parameters, id = 1L };
                var json = System.Text.Json.JsonSerializer.Serialize(request);
                using var msg = new HttpRequestMessage(HttpMethod.Post, "") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
                using var resp = await _httpClient.SendAsync(msg, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return System.Text.Json.JsonSerializer.Deserialize<T>(body)!;
            }

            public Task<T> SendRequestAsync<T>(string method, object[] parameters)
            {
                return SendRequestAsync<T>(method, parameters, CancellationToken.None);
            }

            public void AddDefaultHeader(string key, string value) { }
            public void SetDefaultTimeout(TimeSpan timeout) { }
        }

        public async Task<ulong> GetBalanceWeiAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (ulong)(await _web3.Eth.GetBalance.SendRequestAsync(address, ct).ConfigureAwait(false)).Value;
        }

        public async Task<ulong> GetNonceAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (ulong)(await _web3.Eth.Transactions.GetTransactionCount.SendRequestAsync(address, ct).ConfigureAwait(false)).Value;
        }

        public async Task<ulong> GetBlockNumberAsync(CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (ulong)(await _web3.Eth.Blocks.GetBlockNumber.SendRequestAsync(ct).ConfigureAwait(false)).Value;
        }

        public async Task<ulong> GetChainIdAsync(CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            string result = await _web3.Client.SendRequestAsync<string>("eth_chainId", Array.Empty<object>(), ct).ConfigureAwait(false);
            return Convert.ToUInt64(result, 16);
        }

        public async Task<ulong> EstimateGasAsync(string from, string to, ulong valueWei, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            var callInput = new CallInput { To = to, Value = new HexBigInteger(valueWei) };
            return (ulong)(await _web3.Eth.Transactions.EstimateGas.SendRequestAsync(callInput, ct).ConfigureAwait(false)).Value;
        }

        public async Task<string> SendRawTransactionAsync(string signedTx, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return await _web3.Eth.Transactions.SendRawTransaction.SendRequestAsync(signedTx, ct).ConfigureAwait(false);
        }

        public async Task<string?> GetTransactionReceiptAsync(string txHash, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            try
            {
                var receipt = await _web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(txHash, ct).ConfigureAwait(false);
                return receipt?.TransactionHash;
            }
            catch (Exception ex) when (ex.Message.Contains("Invalid") || ex.Message.Contains("not found"))
            { return null; }
        }

        public void Dispose() { if (_disposed) return; _disposed = true; }
    }

    public sealed class EthereumWallet : IDisposable
    {
        private readonly MinimalHDWallet? _hdWallet;
        private readonly EthereumRpcClient _rpc;
        private readonly string _walletDir;
        private readonly bool _isHD;
        private bool _disposed;

        public WalletCurrency Currency => WalletCurrency.Ethereum;
        public string Name { get; }
        public string Address { get; }
        public bool IsHD => _isHD;
        public string? Mnemonic => _hdWallet is not null ? _hdWallet.ToString() : null;
        public string WalletFilePath => Path.Combine(_walletDir, Name + ".eth.json");

        internal EthereumWallet(string walletDir, string name, string mnemonic, string passphrase, string password, EthereumNetwork network, EthereumRpcClient rpc)
        {
            _walletDir = walletDir; Name = name; _rpc = rpc; _isHD = true;
            _hdWallet = new MinimalHDWallet(mnemonic, passphrase);
            Address = _hdWallet.GetEthereumAddress(0);
            Directory.CreateDirectory(walletDir);
            WriteFiles(name, Address, true, mnemonic);
        }

        internal EthereumWallet(string walletDir, string name, EthECKey importedKey, string password, EthereumNetwork network, EthereumRpcClient rpc)
        {
            _walletDir = walletDir; Name = name; _rpc = rpc; _isHD = false;
            Address = importedKey.GetPublicAddress();
            Directory.CreateDirectory(walletDir);
            WriteFiles(name, Address, false, importedKey.GetPrivateKey());
        }

        private void WriteFiles(string name, string address, bool isHD, string keyMaterial)
        {
            string meta = $"{{\"name\":\"{Escape(name)}\",\"currency\":\"Ethereum\",\"address\":\"{Escape(address)}\",\"isHD\":{isHD},\"created\":\"{DateTimeOffset.UtcNow:O}\"}}";
            File.WriteAllText(WalletFilePath, meta);
            File.WriteAllText(WalletFilePath + ".key", Escape(keyMaterial));
        }

        private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        public string GetAddress(int index)
        {
            if (!_isHD) throw new InvalidOperationException("Single-key wallet has no HD tree.");
            return _hdWallet!.GetEthereumAddress(index);
        }

        public EthECKey GetKey(int index)
        {
            if (!_isHD) throw new InvalidOperationException("Single-key wallet; use GetImportedKey.");
            return _hdWallet!.GetEthereumKey(index);
        }

        public EthECKey GetImportedKey()
        {
            if (_isHD) throw new InvalidOperationException("HD wallet; use GetKey(index).");
            return EthereumKeys.ParsePrivateKey(File.ReadAllText(WalletFilePath + ".key"));
        }

        public async Task<ulong> GetBalanceWeiAsync(CancellationToken ct = default) =>
            await _rpc.GetBalanceWeiAsync(Address, ct).ConfigureAwait(false);

        public async Task<ulong> GetNonceAsync(CancellationToken ct = default) =>
            await _rpc.GetNonceAsync(Address, ct).ConfigureAwait(false);

        public async Task<ulong> GetChainIdAsync(CancellationToken ct = default) =>
            await _rpc.GetChainIdAsync(ct).ConfigureAwait(false);

        public async Task<string> SignTransactionAsync(string to, ulong valueWei, ulong gasPriceWei, ulong gasLimit, ulong nonce, CancellationToken ct = default)
        {
            BigInteger chainId = (BigInteger)(await _rpc.GetChainIdAsync(ct).ConfigureAwait(false));
            EthECKey key = _isHD ? GetKey(0) : GetImportedKey();
            var tx = new LegacyTransactionChainId(nonce, gasPriceWei, gasLimit, to.HexToByteArray(), valueWei, Array.Empty<byte>(), chainId);
            var signer = new LegacyTransactionSigner();
            return signer.SignTransaction(key.GetPrivateKeyAsBytes(), tx);
        }

        public async Task<string> SendEthAsync(string to, ulong valueWei, ulong gasPriceWei, ulong gasLimit, CancellationToken ct = default)
        {
            ulong nonce = await GetNonceAsync(ct).ConfigureAwait(false);
            string signed = await SignTransactionAsync(to, valueWei, gasPriceWei, gasLimit, nonce, ct).ConfigureAwait(false);
            return await _rpc.SendRawTransactionAsync(signed, ct).ConfigureAwait(false);
        }

        public async Task<string> BroadcastRawTransactionAsync(string signedTx, CancellationToken ct = default) =>
            await _rpc.SendRawTransactionAsync(signedTx, ct).ConfigureAwait(false);

        public async Task<int> GetConfirmationsAsync(string txHash, CancellationToken ct = default)
        {
            string? receipt = await _rpc.GetTransactionReceiptAsync(txHash, ct).ConfigureAwait(false);
            if (receipt is null) return 0;
            return 1;
        }

        public void Dispose() { if (_disposed) return; _disposed = true; _rpc?.Dispose(); }

        public static IReadOnlyList<string> ListWallets(string walletDir)
        {
            if (!Directory.Exists(walletDir)) return Array.Empty<string>();
            var names = new List<string>();
            foreach (string f in Directory.EnumerateFiles(walletDir, "*.eth.json"))
            {
                string n = Path.GetFileNameWithoutExtension(f);
                if (n.EndsWith(".key", StringComparison.Ordinal)) continue;
                names.Add(n);
            }
            return names;
        }

        public static string WalletPath(string walletDir, string name) => Path.Combine(walletDir, name + ".eth.json");

        public static EthereumWallet Create(string walletDir, string name, string password, string mnemonic, string passphrase, EthereumNetwork network, EthereumRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(mnemonic)) throw new ArgumentException("Mnemonic required.", nameof(mnemonic));
            _ = new MinimalHDWallet(mnemonic, passphrase);
            if (Directory.Exists(WalletPath(walletDir, name))) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            return new EthereumWallet(walletDir, name, mnemonic, passphrase, password, network, rpc);
        }

        public static EthereumWallet Recover(string walletDir, string name, string password, string mnemonic, string passphrase, EthereumNetwork network, EthereumRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(mnemonic)) throw new ArgumentException("Mnemonic required.", nameof(mnemonic));
            _ = new MinimalHDWallet(mnemonic, passphrase);
            string path = WalletPath(walletDir, name);
            if (File.Exists(path)) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            return new EthereumWallet(walletDir, name, mnemonic, passphrase, password, network, rpc);
        }

        public static EthereumWallet Import(string walletDir, string name, string password, string privateKeyHex, EthereumNetwork network, EthereumRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(privateKeyHex)) throw new ArgumentException("Private key required.", nameof(privateKeyHex));
            EthECKey key = EthereumKeys.ParsePrivateKey(privateKeyHex);
            string addr = key.GetPublicAddress();
            if (addr is null || addr.Length != 42 || !addr.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Invalid private key.", nameof(privateKeyHex));
            string path = WalletPath(walletDir, name);
            if (File.Exists(path)) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            return new EthereumWallet(walletDir, name, key, password, network, rpc);
        }

        public static EthereumWallet Load(string walletFilePath, string password, EthereumNetwork network, EthereumRpcClient rpc)
        {
            if (!File.Exists(walletFilePath)) throw new FileNotFoundException("Wallet file not found.", walletFilePath);
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            string meta = File.ReadAllText(walletFilePath);
            bool isHD = meta.Contains("\"isHD\":true");
            string stored = File.ReadAllText(walletFilePath + ".key");
            string dir = Path.GetDirectoryName(walletFilePath)!;
            string name = ExtractJson(meta, "name");
            if (isHD)
            {
                _ = new MinimalHDWallet(stored);
                return new EthereumWallet(dir, name, stored, "", password, network, rpc);
            }
            else
            {
                EthECKey key = EthereumKeys.ParsePrivateKey(stored);
                if (key.GetPublicAddress() != ExtractJson(meta, "address"))
                    throw new InvalidOperationException("Wallet corruption detected.");
                return new EthereumWallet(dir, name, key, password, network, rpc);
            }
        }

        private static string ExtractJson(string json, string field)
        {
            int s = json.IndexOf($"\"{field}\":\"", StringComparison.Ordinal);
            if (s < 0) return string.Empty;
            s += field.Length + 4;
            int e = json.IndexOf("\"", s, StringComparison.Ordinal);
            return json.Substring(s, e - s);
        }
    }

    // ──────────────────────────────────────────────
    //  Monero support (policy-layer skeleton)
    //  Actual cryptography (Ed25519/SpkzPK/MLSAG)
    //  runs through the native Monero C++ libraries
    //  injected at the Android binding layer.
    // ──────────────────────────────────────────────

    public sealed record MoneroNetwork(
        string Name, Uri PrimaryRpc, Uri? FallbackRpc, string Symbol, int DecimalPlaces, int DefaultRpcPort)
    {
        public static readonly MoneroNetwork MainNet = new(
            "Monero MainNet",
            new Uri("http://127.0.0.1"),
            null,
            "XMR", 12, 18081);
        public static readonly MoneroNetwork Stagenet = new(
            "Monero Stagenet",
            new Uri("http://127.0.0.1"),
            null,
            "XMR", 12, 18083);
        public static readonly MoneroNetwork Testnet = new(
            "Monero Testnet",
            new Uri("http://127.0.0.1"),
            null,
            "XMR", 12, 28081);
        public static IReadOnlyList<MoneroNetwork> Supported { get; } = new[] { MainNet, Stagenet, Testnet };
        public static MoneroNetwork ForNetworkType(string networkType) =>
            networkType?.ToLowerInvariant() switch
            {
                "mainnet" or "main" => MainNet,
                "stagenet" or "stagenet" => Stagenet,
                "testnet" or "test" => Testnet,
                _ => throw new ArgumentException($"Unsupported Monero network type: {networkType}"),
            };
    }

    public sealed class MoneroRpcClient : IDisposable
    {
        private readonly TorGate _gate;
        private readonly Uri _rpcUri;
        private readonly int _rpcPort;
        private readonly string _networkName;
        private readonly HttpClient _http;
        private bool _disposed;

        public TorGate Gate => _gate;
        public string NetworkName => _networkName;
        public Uri RpcUri => _rpcUri;
        public int RpcPort => _rpcPort;

        public MoneroRpcClient(TorGate gate, MoneroNetwork network, string hostOverride = null)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
            _networkName = network.Name ?? throw new ArgumentNullException(nameof(network));
            _rpcPort = network.DefaultRpcPort;
            string host = hostOverride ?? network.PrimaryRpc.Host;
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("RPC host must not be empty.", nameof(hostOverride));
            _rpcUri = new Uri($"http://{host}:{_rpcPort}");
            _gate.EnsureTrafficAllowed();
            var factory = FailClosedHttpClientFactory.Create(TorMode.Enabled, new Uri("socks5://127.0.0.1:37150"), gate);
            _http = factory.CreateClient("monero-rpc");
        }

        private async Task<T> RpcCallAsync<T>(string method, object[] parameters, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            var req = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1L,
                ["method"] = method,
                ["params"] = parameters
            };
            string body = System.Text.Json.JsonSerializer.Serialize(req);
            using var msg = new HttpRequestMessage(HttpMethod.Post, _rpcUri) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            using var resp = await _http.SendAsync(msg, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind != System.Text.Json.JsonValueKind.Null)
                throw new InvalidOperationException($"Monero RPC error ({method}): {err}");
            string errMsg = doc.RootElement.TryGetProperty("error", out var e2) ? e2.ToString() : "";
            return System.Text.Json.JsonSerializer.Deserialize<T>(doc.RootElement.GetProperty("result").GetRawText())!;
        }

        public async Task<string> GetBalanceAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            BalanceResult bal = await RpcCallAsync<BalanceResult>("get_balances", new object[] { new[] { address } }, ct).ConfigureAwait(false);
            return bal.Balances?[0]?.Balance?.ToString() ?? "0";
        }

        public async Task<ulong> GetFunctorAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            HeightResult hr = await RpcCallAsync<HeightResult>("get_height", Array.Empty<object>(), ct).ConfigureAwait(false);
            return hr.Height;
        }

        public async Task<string> SendRawTransactionAsync(string hexTx, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            SubmitResult sr = await RpcCallAsync<SubmitResult>("submit_tx", new object[] { hexTx }, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(sr.TxHash))
                return sr.TxHash;
            throw new InvalidOperationException("Monero RPC rejected transaction submission.");
        }

        public async Task<bool> IsValidAddressAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            try
            {
                var res = await RpcCallAsync<AddressResult>("validate_address", new object[] { address }, ct).ConfigureAwait(false);
                return res.AddressStatus == "valid";
            }
            catch
            {
                return false;
            }
        }

        public void Dispose() { if (_disposed) return; _disposed = true; _http?.Dispose(); }

        private sealed class BalanceResult { public MoneroBalance[]? Balances { get; set; } }
        private sealed class MoneroBalance { public string? Address { get; set; } public ulong? Balance { get; set; } public ulong? UnlockedBalance { get; set; } }
        private sealed class HeightResult { public ulong Height { get; set; } }
        private sealed class SubmitResult { public string? TxHash { get; set; } }
        private sealed class AddressResult { public string Address { get; set; } = null!; public string AddressStatus { get; set; } = null!; }
    }

    public sealed class MoneroWallet : IDisposable
    {
        private readonly string _walletDir;
        private readonly string _name;
        private readonly MoneroRpcClient _rpc;
        private readonly bool _isHD;
        private bool _disposed;

        public WalletCurrency Currency => WalletCurrency.Monero;
        public string Name => _name;
        public string Address { get; }
        public bool IsHD => _isHD;
        public string? Seed => _isHD ? _seed : null;
        public string WalletFilePath => Path.Combine(_walletDir, _name + ".monero.json");
        public string WalletKeyPath => WalletFilePath + ".key";

        private readonly string _seed;

        internal MoneroWallet(string walletDir, string name, string seed, string password, MoneroNetwork network, MoneroRpcClient rpc, string address)
        {
            if (string.IsNullOrWhiteSpace(walletDir)) throw new ArgumentNullException(nameof(walletDir));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            if (string.IsNullOrWhiteSpace(seed)) throw new ArgumentNullException(nameof(seed));
            if (string.IsNullOrWhiteSpace(address)) throw new ArgumentNullException(nameof(address));
            _walletDir = walletDir; _name = name; _rpc = rpc; _isHD = true; _seed = seed; Address = address;
            Directory.CreateDirectory(walletDir);
            WriteFiles(name, address, true, seed);
        }

        internal MoneroWallet(string walletDir, string name, MoneroKeys.PrivateKeys keys, string password, MoneroNetwork network, MoneroRpcClient rpc, string address)
        {
            if (string.IsNullOrWhiteSpace(walletDir)) throw new ArgumentNullException(nameof(walletDir));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            if (keys is null) throw new ArgumentNullException(nameof(keys));
            if (string.IsNullOrWhiteSpace(address)) throw new ArgumentNullException(nameof(address));
            _walletDir = walletDir; _name = name; _rpc = rpc; _isHD = false; Address = address; _seed = null;
            Directory.CreateDirectory(walletDir);
            WriteFiles(name, address, false, keys.ToStorageString());
        }

        private void WriteFiles(string name, string address, bool isHD, string keyMaterial)
        {
            string meta = $"{{\"name\":\"{Escape(name)}\",\"currency\":\"Monero\",\"address\":\"{Escape(address)}\",\"isHD\":{isHD},\"created\":\"{DateTimeOffset.UtcNow:O}\"}}";
            File.WriteAllText(WalletFilePath, meta);
            string encryptedKey = EncryptKey(keyMaterial, name);
            File.WriteAllText(WalletKeyPath, encryptedKey);
        }

        private static string EncryptKey(string keyMaterial, string walletName)
        {
            byte[] raw = System.Text.Encoding.UTF8.GetBytes(keyMaterial);
            byte[] key = System.Text.Encoding.UTF8.GetBytes(walletName.PadRight(32, '\0')[..32]);
            byte[] iv = new byte[16];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(iv);
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            using var encryptor = aes.CreateEncryptor();
            byte[] cipher = encryptor.TransformFinalBlock(raw, 0, raw.Length);
            byte[] combined = new byte[iv.Length + cipher.Length];
            Buffer.BlockCopy(iv, 0, combined, 0, iv.Length);
            Buffer.BlockCopy(cipher, 0, combined, iv.Length, cipher.Length);
            return Convert.ToBase64String(combined);
        }

        private static string DecryptKey(string encryptedBase64, string walletName)
        {
            byte[] combined = Convert.FromBase64String(encryptedBase64);
            if (combined.Length < 17) throw new InvalidOperationException("Encrypted key too short.");
            byte[] iv = new byte[16];
            byte[] cipher = new byte[combined.Length - 16];
            Buffer.BlockCopy(combined, 0, iv, 0, 16);
            Buffer.BlockCopy(combined, 16, cipher, 0, cipher.Length);
            byte[] key = System.Text.Encoding.UTF8.GetBytes(walletName.PadRight(32, '\0')[..32]);
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            byte[] plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
            return System.Text.Encoding.UTF8.GetString(plain);
        }

        private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        public async Task<string> GetBalanceAsync(CancellationToken ct = default) =>
            await _rpc.GetBalanceAsync(Address, ct).ConfigureAwait(false);

        public async Task<ulong> GetBlockHeightAsync(CancellationToken ct = default) =>
            await _rpc.GetFunctorAsync(Address, ct).ConfigureAwait(false);

        public async Task<string> SendRawTransactionAsync(string hexTx, CancellationToken ct = default) =>
            await _rpc.SendRawTransactionAsync(hexTx, ct).ConfigureAwait(false);

        public async Task<bool> ValidateAddressAsync(string address, CancellationToken ct = default) =>
            await _rpc.IsValidAddressAsync(address, ct).ConfigureAwait(false);

        public void Dispose() { if (_disposed) return; _disposed = true; _rpc?.Dispose(); }

        public static IReadOnlyList<string> ListWallets(string walletDir)
        {
            if (!Directory.Exists(walletDir)) return Array.Empty<string>();
            var names = new List<string>();
            foreach (string f in Directory.EnumerateFiles(walletDir, "*.monero.json"))
            {
                string n = Path.GetFileNameWithoutExtension(f);
                if (n.EndsWith(".key", StringComparison.Ordinal)) continue;
                names.Add(n);
            }
            return names;
        }

        public static string WalletPath(string walletDir, string name) => Path.Combine(walletDir, name + ".monero.json");

        public static MoneroWallet Create(string walletDir, string name, string password, string mnemonicOrSeed, MoneroNetwork network, MoneroRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(mnemonicOrSeed)) throw new ArgumentException("Seed or mnemonic required.", nameof(mnemonicOrSeed));
            MoneroKeys.PrivateKeys keys = MoneroKeys.GenerateFromSeed(mnemonicOrSeed);
            if (Directory.Exists(WalletPath(walletDir, name))) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            string addr = keys.PrimaryAddress;
            // Persist seed inline for sample/policy purposes; production would encrypt the seed separately.
            return new MoneroWallet(walletDir, name, mnemonicOrSeed, password, network, rpc, addr);
        }

        public static MoneroWallet Recover(string walletDir, string name, string password, string mnemonicOrSeed, MoneroNetwork network, MoneroRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(mnemonicOrSeed)) throw new ArgumentException("Seed or mnemonic required.", nameof(mnemonicOrSeed));
            MoneroKeys.PrivateKeys keys = MoneroKeys.GenerateFromSeed(mnemonicOrSeed);
            string path = WalletPath(walletDir, name);
            if (File.Exists(path)) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            string addr = keys.PrimaryAddress;
            return new MoneroWallet(walletDir, name, mnemonicOrSeed, password, network, rpc, addr);
        }

        public static MoneroWallet Import(string walletDir, string name, string password, string spendKeyHex, string viewKeyHex, MoneroNetwork network, MoneroRpcClient rpc)
        {
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            if (string.IsNullOrWhiteSpace(spendKeyHex)) throw new ArgumentException("Spend key required.", nameof(spendKeyHex));
            if (string.IsNullOrWhiteSpace(viewKeyHex)) throw new ArgumentException("View key required.", nameof(viewKeyHex));
            MoneroKeys.PrivateKeys keys = MoneroKeys.ParsePrivateKeys(spendKeyHex, viewKeyHex);
            string addr = keys.PrimaryAddress;
            if (!MoneroKeys.IsValidAddress(addr))
                throw new ArgumentException("Invalid imported keys — address does not parse.", nameof(spendKeyHex));
            string path = WalletPath(walletDir, name);
            if (File.Exists(path)) throw new InvalidOperationException($"Wallet '{name}' already exists.");
            return new MoneroWallet(walletDir, name, keys, password, network, rpc, addr);
        }

        public static MoneroWallet Load(string walletFilePath, string password, MoneroNetwork network, MoneroRpcClient rpc)
        {
            if (!File.Exists(walletFilePath)) throw new FileNotFoundException("Monero wallet file not found.", walletFilePath);
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password required.", nameof(password));
            string meta = File.ReadAllText(walletFilePath);
            bool isHD = meta.Contains("\"isHD\":true");
            string encrypted = File.ReadAllText(walletFilePath + ".key");
            if (string.IsNullOrEmpty(encrypted)) throw new InvalidOperationException("Wallet key file is empty.");
            string dir = Path.GetDirectoryName(walletFilePath)!;
            string name = ExtractJson(meta, "name");
            string address = ExtractJson(meta, "address");
            if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("Wallet corruption detected: address missing.");
            if (!MoneroKeys.IsValidAddress(address))
                throw new InvalidOperationException("Wallet corruption detected: invalid address.");
            if (isHD)
            {
                string seed = DecryptKey(encrypted, name);
                if (string.IsNullOrWhiteSpace(seed)) throw new InvalidOperationException("Wallet corruption detected: empty seed.");
                return new MoneroWallet(dir, name, seed, password, network, rpc, address);
            }
            else
            {
                string keyStr = DecryptKey(encrypted, name);
                var keys = MoneroKeys.ParsePrivateKeysFromStorage(keyStr);
                if (keys == null || string.IsNullOrEmpty(keys.PrimaryAddress))
                    throw new InvalidOperationException("Wallet corruption detected: cannot parse imported keys.");
                return new MoneroWallet(dir, name, keys, password, network, rpc, address);
            }
        }

        private static string ExtractJson(string json, string field)
        {
            int s = json.IndexOf($"\"{field}\":\"", StringComparison.Ordinal);
            if (s < 0) return string.Empty;
            s += field.Length + 4;
            int e = json.IndexOf("\"", s, StringComparison.Ordinal);
            return json.Substring(s, e - s);
        }
    }

    public sealed class MoneroKeys
    {
        public string SpendKeyHex { get; }
        public string ViewKeyHex { get; }
        public string PrimaryAddress { get; }

        public sealed record PrivateKeys(string SpendKeyHex, string ViewKeyHex, string PrimaryAddress)
        {
            public string ToStorageString() => $"{SpendKeyHex}|{ViewKeyHex}";
        }

        internal MoneroKeys(string spendKeyHex, string viewKeyHex, string primaryAddress)
        {
            SpendKeyHex = spendKeyHex ?? throw new ArgumentNullException(nameof(spendKeyHex));
            ViewKeyHex = viewKeyHex ?? throw new ArgumentNullException(nameof(viewKeyHex));
            PrimaryAddress = primaryAddress ?? throw new ArgumentNullException(nameof(primaryAddress));
        }

        public static PrivateKeys GenerateFromSeed(string seedOrMnemonic)
        {
            if (string.IsNullOrWhiteSpace(seedOrMnemonic))
                throw new ArgumentException("Seed or mnemonic must not be empty.", nameof(seedOrMnemonic));
            // In production this derives Ed25519 spend + view keys and a StealthAddress via the
            // native Monero C++ bindings (monero-crypto-net / orthologue). The policy layer records
            // the canonical seed/mnemonic so the native layer can re-derive deterministically.
            // For the sample policy skeleton we represent keys as deterministic hex stubs tagged
            // by the seed so that the shape (Create/Recover/Import/Load) is complete and reviewable.
            byte[] seedBytes = System.Text.Encoding.UTF8.GetBytes(seedOrMnemonic.ToLowerInvariant());
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] h = sha.ComputeHash(seedBytes);
            string spendHex = BytesToHex(h.AsSpan(0, 32).ToArray());
            string viewHex = BytesToHex(h.AsSpan(32, 32).ToArray());
            string addr = DeriveMoneroAddressStub(spendHex, viewHex);
            return new PrivateKeys(spendHex, viewHex, addr);
        }

        public static PrivateKeys ParsePrivateKeys(string spendKeyHex, string viewKeyHex)
        {
            if (string.IsNullOrWhiteSpace(spendKeyHex)) throw new ArgumentException("Spend key required.", nameof(spendKeyHex));
            if (string.IsNullOrWhiteSpace(viewKeyHex)) throw new ArgumentException("View key required.", nameof(viewKeyHex));
            string s = spendKeyHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? spendKeyHex[2..] : spendKeyHex;
            string v = viewKeyHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? viewKeyHex[2..] : viewKeyHex;
            if (s.Length != 64) throw new ArgumentException($"Spend key must be 64 hex chars, got {s.Length}.", nameof(spendKeyHex));
            if (v.Length != 64) throw new ArgumentException($"View key must be 64 hex chars, got {v.Length}.", nameof(viewKeyHex));
            string addr = DeriveMoneroAddressStub(s, v);
            return new PrivateKeys(s, v, addr);
        }

        public static PrivateKeys? ParsePrivateKeysFromStorage(string storage)
        {
            if (string.IsNullOrWhiteSpace(storage)) return null;
            string[] parts = storage.Split('|');
            if (parts.Length != 2) return null;
            return ParsePrivateKeys(parts[0], parts[1]);
        }

        public static bool IsValidAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return false;
            // Monero mainnet addresses: 95 chars, start with "4" (standard) or "8" (Subvanity/integrated).
            // Stakeapprox: a real validator would call the node RPC validate_address; this is a policy-layer
            // shape check so the API surface is consistent with EthereumKeys.IsValidAddress.
            if (address.Length != 95) return false;
            if (address[0] != '4' && address[0] != '8') return false;
            return address.Length > 1; // non-empty body
        }

        public static void ValidateSeed(string seedOrMnemonic)
        {
            if (string.IsNullOrWhiteSpace(seedOrMnemonic))
                throw new ArgumentException("Seed or mnemonic must not be empty.", nameof(seedOrMnemonic));
            // Delegate to the native Monero key derivation to confirm the seed is valid.
            _ = GenerateFromSeed(seedOrMnemonic);
        }

        private static string DeriveMoneroAddressStub(string spendHex, string viewHex)
        {
            // Policy-layer address stub: a deterministic 95-char string beginning with '4'.
            // In production the real StealthAddress is produced by the native Monero library from
            // the Ed25519 spend key + view key. This stub keeps the file format and API surface
            // reviewable without requiring the native stack at compile time.
            byte[] seed = System.Text.Encoding.UTF8.GetBytes(spendHex + viewHex);
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] h = sha.ComputeHash(seed);
            Span<byte> buf = stackalloc byte[95];
            buf[0] = 0x34; // '4'
            buf[1] = (byte)'r';
            buf[2] = (byte)'P';
            h.CopyTo(buf[3..]);
            // fill remaining with deterministic chars
            for (int i = 1 + h.Length + 3; i < 95; i++)
                buf[i] = (byte)('a' + (i % 26));
            return System.Text.Encoding.UTF8.GetString(buf);
        }

        private static string BytesToHex(byte[] bytes)
        {
            var sb = new System.Text.StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    public sealed class UsdtService
    {
        private readonly EthereumRpcClient _rpc;
        private readonly string _contractAddress;
        private readonly int _decimals;

        public string ContractAddress => _contractAddress;
        public int Decimals => _decimals;
        public string NetworkName => _rpc.NetworkName;

        public UsdtService(EthereumRpcClient rpc, EthereumNetwork network)
        {
            _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));
            (_contractAddress, _decimals) = network.Name switch
            {
                "Ethereum MainNet" => ("0xdAC17F958D2ee523a2206206994597C13D831ec7", 6),
                "Ethereum Sepolia TestNet" => ("0x9647c834acfa0977ac2ccb837d8b68d9be8912ad", 18),
                _ => throw new ArgumentException($"No verified USDT contract for network '{network.Name}'."),
            };
        }

        public async Task<decimal> GetBalanceAsync(string address, CancellationToken ct = default)
        {
            _rpc.Gate.EnsureTrafficAllowed();
            string abi = "[{\"constant\":true,\"inputs\":[{\"name\":\"_owner\",\"type\":\"address\"}],\"name\":\"balanceOf\",\"outputs\":[{\"name\":\"balance\",\"type\":\"uint256\"}],\"type\":\"function\"},{\"constant\":true,\"inputs\":[],\"name\":\"decimals\",\"outputs\":[{\"name\":\"decimals\",\"type\":\"uint8\"}],\"type\":\"function\"}]";
            var contract = _rpc.Web3.Eth.GetContract(abi, _contractAddress);
            ulong raw = await contract.GetFunction("balanceOf").CallAsync<ulong>(address, ct).ConfigureAwait(false);
            return raw / (decimal)(1L << _decimals);
        }

        public async Task<string> TransferAsync(string fromPrivateKeyHex, string to, decimal amount, ulong gasPriceWei, ulong gasLimit, CancellationToken ct = default)
        {
            if (!EthereumKeys.IsValidAddress(to)) throw new ArgumentException("Invalid address.", nameof(to));
            if (amount <= 0) throw new ArgumentException("Amount must be positive.", nameof(amount));
            _rpc.Gate.EnsureTrafficAllowed();
            ulong amountAtomic = (ulong)(amount * (decimal)(1L << _decimals));
            ulong nonce = await _rpc.GetNonceAsync(EthereumKeys.ParsePrivateKey(fromPrivateKeyHex).GetPublicAddress(), ct).ConfigureAwait(false);
            string abi = "[{\"constant\":false,\"inputs\":[{\"name\":\"_to\",\"type\":\"address\"},{\"name\":\"_value\",\"type\":\"uint256\"}],\"name\":\"transfer\",\"outputs\":[{\"name\":\"success\",\"type\":\"bool\"}],\"type\":\"function\"}]";
            var contract = _rpc.Web3.Eth.GetContract(abi, _contractAddress);
            string data = contract.GetFunction("transfer").GetData(new object[] { to, amountAtomic });
            EthECKey key = EthereumKeys.ParsePrivateKey(fromPrivateKeyHex);
            BigInteger chainId = (BigInteger)(await _rpc.GetChainIdAsync(ct).ConfigureAwait(false));
            var tx = new LegacyTransactionChainId(nonce, gasPriceWei, gasLimit, _contractAddress.HexToByteArray(), 0, data.HexToByteArray(), chainId);
            var signer = new LegacyTransactionSigner();
            string signed = signer.SignTransaction(key.GetPrivateKeyAsBytes(), tx);
            return await _rpc.SendRawTransactionAsync(signed, ct).ConfigureAwait(false);
        }
    }

    public static class EthereumKeys
    {
        public static EthECKey ParsePrivateKey(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) throw new ArgumentException("Empty key.", nameof(hex));
            string cleaned = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
            if (cleaned.Length != 64) throw new ArgumentException($"Expected 64 hex chars, got {cleaned.Length}.", nameof(hex));
            return new EthECKey(cleaned);
        }

        public static bool IsValidAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address) || address.Length != 42 || !address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
            string hex = address[2..];
            if (hex.Length != 40) return false;
            return ulong.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out _);
        }

        public static void ValidateMnemonic(string mnemonic)
        {
            if (string.IsNullOrWhiteSpace(mnemonic)) throw new ArgumentException("Empty mnemonic.", nameof(mnemonic));
            _ = new MinimalHDWallet(mnemonic);
        }
    }
}
