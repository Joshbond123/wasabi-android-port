using System;
using System.Threading;
using System.Threading.Tasks;

namespace Wasabi.Port.Policy;

/// <summary>
/// Externally observable Tor state, matching the states the Android UI must render.
/// </summary>
public enum TorGateState
{
	NotStarted,
	Starting,
	Bootstrapping,
	Connected,
	Reconnecting,
	Unavailable,
}

/// <summary>
/// Thrown whenever a component attempts network activity while the Tor gate is not open.
/// This is the fail-closed mechanism: there is no code path that "falls back" to clearnet.
/// </summary>
public sealed class ClearnetBlockedException : Exception
{
	public ClearnetBlockedException(string message) : base(message)
	{
	}

	public ClearnetBlockedException(string message, Exception innerException) : base(message, innerException)
	{
	}
}

/// <summary>
/// Single authority on whether the application may talk to the network.
/// <para>
/// Every network-initiating component in the mobile build (HTTP factory, Bitcoin RPC,
/// NBitcoin P2P nodes, CoinJoin coordinator client, fee providers, update checks)
/// must call <see cref="EnsureTrafficAllowed"/> before it is constructed or used.
/// </para>
/// <para>
/// The gate is deliberately <em>closed by default</em> and re-closes on every network
/// transition (Wi-Fi → mobile data, airplane mode, Tor exit, process restore from death).
/// </para>
/// </summary>
public sealed class TorGate
{
	private readonly Func<CancellationToken, Task<bool>> _probe;
	private readonly SemaphoreSlim _transition = new(1, 1);
	private volatile TorGateState _state = TorGateState.NotStarted;

	/// <param name="probe">
	/// Tor readiness probe. Must perform a real SOCKS5 handshake against the local Tor
	/// proxy (upstream <c>TorProcessManager.IsTorRunningAsync</c> semantics) — not a cached flag.
	/// </param>
	public TorGate(Func<CancellationToken, Task<bool>> probe)
	{
		_probe = probe ?? throw new ArgumentNullException(nameof(probe));
	}

	public TorGateState State => _state;

	/// <summary>Human-readable reason for the last non-connected state.</summary>
	public string? LastError { get; private set; }

	public event Action<TorGateState>? StateChanged;

	/// <summary>
	/// Runs the readiness probe and opens the gate only if Tor really bootstrapped.
	/// Safe to call repeatedly; concurrent callers serialize.
	/// </summary>
	public async Task<TorGateState> TryOpenAsync(CancellationToken cancellationToken)
	{
		await _transition.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			SetState(_state == TorGateState.Connected ? TorGateState.Reconnecting : TorGateState.Bootstrapping);

			bool ready;
			try
			{
				ready = await _probe(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				LastError = "Cancelled.";
				SetState(TorGateState.Unavailable);
				throw;
			}
			catch (Exception ex)
			{
				LastError = ex.Message;
				SetState(TorGateState.Unavailable);
				return _state;
			}

			if (ready)
			{
				LastError = null;
				SetState(TorGateState.Connected);
			}
			else
			{
				LastError ??= "SOCKS5 handshake to the local Tor proxy failed.";
				SetState(TorGateState.Unavailable);
			}

			return _state;
		}
		finally
		{
			_transition.Release();
		}
	}

	/// <summary>
	/// Closes the gate immediately. MUST be called on: Android connectivity change,
	/// screen-off/battery saver transitions where the foreground service loses its
	/// network, Tor process exit, and app process restore.
	/// </summary>
	public void MarkUnavailable(string reason)
	{
		LastError = reason;
		SetState(TorGateState.Unavailable);
	}

	public void MarkStarting() => SetState(TorGateState.Starting);

	/// <summary>
	/// Throws <see cref="ClearnetBlockedException"/> unless Tor is fully connected.
	/// This is the only permitted way to authorise network activity.
	/// </summary>
	public void EnsureTrafficAllowed()
	{
		if (_state != TorGateState.Connected)
		{
			throw new ClearnetBlockedException(
				$"Tor is not ready (state: {_state}). All network activity is paused to protect your privacy. " +
				"Refusing to connect outside the Tor transport.");
		}
	}

	private void SetState(TorGateState next)
	{
		if (_state == next)
		{
			return;
		}

		_state = next;
		StateChanged?.Invoke(next);
	}
}
