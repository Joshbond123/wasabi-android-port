using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethereum.Accounts;
using Nethereum.Accounts.Bip32;
using Nethereum.ECDSA;
using Nethereum.Hex.HexTypes;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using Nethereum.Web3.Accounts;
using WalletWasabi.Helpers;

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

        private static HttpClient CreateTorGatedClient(TorGate gate)
        {
            var factory = FailClosedHttpClientFactory.Create(TorMode.Enabled, new Uri("socks5://127.0.0.1:37150"), gate);
            return factory.CreateClient("ethereum-rpc");
        }

        public async Task<ulong> GetBalanceWeiAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (await _web3.Eth.GetBalance.SendRequestAsync(address, ct).ConfigureAwait(false)).Value;
        }

        public async Task<ulong> GetNonceAsync(string address, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (await _web3.Eth.GetTransactionCount.SendRequestAsync(address, ct).ConfigureAwait(false)).Value;
        }

        public async Task<ulong> GetBlockNumberAsync(CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return (await _web3.Eth.GetBlockNumber.SendRequestAsync(ct).ConfigureAwait(false)).Value;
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
            return (await _web3.Eth.EstimateGas.SendRequestAsync(new GasEstimateRequest(to, valueWei), ct).ConfigureAwait(false)).Value;
        }

        public async Task<string> SendRawTransactionAsync(string signedTx, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            return await _web3.Eth.SendRawTransaction.SendRequestAsync(signedTx, ct).ConfigureAwait(false);
        }

        public async Task<string?> GetTransactionReceiptAsync(string txHash, CancellationToken ct = default)
        {
            _gate.EnsureTrafficAllowed();
            try
            {
                var receipt = await _web3.Eth.GetTransactionReceipt.SendRequestAsync(txHash, ct).ConfigureAwait(false);
                return receipt?.TransactionHash;
            }
            catch (Exception ex) when (ex.Message.Contains("Invalid") || ex.Message.Contains("not found"))
            { return null; }
        }

        public void Dispose() { if (_disposed) return; _disposed = true; _web3?.Dispose(); }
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
            WriteFiles(name, Address, false, importedKey.PrivateKey.ToHex());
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
            ulong chainId = await _rpc.GetChainIdAsync(ct).ConfigureAwait(false);
            EthECKey key = _isHD ? GetKey(0) : GetImportedKey();
            var account = new Account(key.PrivateKey.ToHex(), key.GetPublicAddress());
            return account.SignTransaction(chainId, nonce, gasPriceWei, gasLimit, to, valueWei, Array.Empty<byte>());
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
            string data = contract.GetFunction("transfer").EncodeToCallData(new object[] { to, amountAtomic });
            EthECKey key = EthereumKeys.ParsePrivateKey(fromPrivateKeyHex);
            ulong chainId = await _rpc.GetChainIdAsync(ct).ConfigureAwait(false);
            var account = new Account(key.PrivateKey.ToHex(), key.GetPublicAddress());
            string signed = account.SignTransaction(chainId, nonce, gasPriceWei, gasLimit, _contractAddress, 0, data);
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
