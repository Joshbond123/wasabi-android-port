using System;
using System.IO;

namespace Wasabi.Port.Policy;

/// <summary>
/// Encodes the Android platform constraint that blocks upstream's bundled-Tor design.
/// <para>
/// Upstream starts Tor as an OS child process:
/// <c>TorProcessManager.StartProcess</c> → <c>ProcessStartInfo { FileName = settings.TorBinaryFilePath, ... }</c>
/// with <c>LD_LIBRARY_PATH</c> pointing at the bundled folder. On Android this cannot work:
/// </para>
/// <list type="bullet">
///   <item>Since Android 10 (API 29) the W^X restriction forbids executing files from the app's
///         writable data directory; only <c>ApplicationInfo.nativeLibraryDir</c> is executable.</item>
///   <item>Only files packaged under <c>jniLibs/arm64-v8a/</c> are extracted to that directory,
///         and they must be named <c>lib*.so</c>, which is why the binary is shipped as
///         <c>libtor.so</c> and launched from there.</item>
///   <item><c>LD_LIBRARY_PATH</c> is not honoured for app-private library paths the way it is on
///         desktop Linux, so tor's <c>libevent</c>/<c>libssl</c> dependencies must be statically
///         linked into the shipped binary.</item>
/// </list>
/// <para>
/// Therefore the mobile build ships a statically linked <c>arm64-v8a/libtor.so</c> and uses an
/// <c>AndroidTorProcessManager : TorProcessManager</c> whose <c>StartProcess</c> override points
/// <c>TorBinaryFilePath</c> at <see cref="ResolveBinaryPath"/>. Tor data dir, cookie auth,
/// control port, bridge and PluggableTransport handling all stay upstream.
/// </para>
/// </summary>
public static class AndroidTorBinaryProvisioner
{
	/// <summary>
	/// File name inside <c>nativeLibraryDir</c>. Android only extracts APK entries matching
	/// <c>lib*.so</c> from <c>jniLibs/&lt;abi&gt;/</c>, so a "tor" binary would never appear here.
	/// </summary>
	public const string NativeLibraryFileName = "libtor.so";

	/// <summary>ABI directory to build for (arm64 first, as required).</summary>
	public const string PrimaryAbi = "arm64-v8a";

	public static string ResolveBinaryPath(string nativeLibraryDir)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(nativeLibraryDir);
		return Path.Combine(nativeLibraryDir, NativeLibraryFileName);
	}

	/// <summary>
	/// Verifies the Tor binary is present and located somewhere Android permits execution from.
	/// </summary>
	/// <exception cref="FileNotFoundException">Binary not packaged for this ABI.</exception>
	/// <exception cref="ClearnetBlockedException">
	/// The binary sits in a writable app directory, where Android 10+ refuses to execute it.
	/// </exception>
	public static string ValidateBinary(string nativeLibraryDir, string appFilesDir)
	{
		string path = ResolveBinaryPath(nativeLibraryDir);

		if (!IsExecutableLocation(path, appFilesDir))
		{
			throw new ClearnetBlockedException(
				$"Refusing to start Tor from '{path}': Android 10+ does not allow executing binaries from the " +
				"app's writable data directory (W^X). The Tor binary must be packaged as " +
				$"jniLibs/{PrimaryAbi}/{NativeLibraryFileName} so Android extracts it to nativeLibraryDir.");
		}

		if (!File.Exists(path))
		{
			throw new FileNotFoundException(
				$"Bundled Tor binary '{NativeLibraryFileName}' was not found in '{nativeLibraryDir}'. " +
				"The APK does not carry a Tor binary for this device's ABI, so no network activity is permitted.",
				path);
		}

		return path;
	}

	/// <summary>
	/// True when <paramref name="candidatePath"/> is outside the app's writable data directory.
	/// Mirrors the Android 10+ W^X rule that makes in-data-dir exec fail with EACCES.
	/// </summary>
	public static bool IsExecutableLocation(string candidatePath, string appFilesDir)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);
		ArgumentException.ThrowIfNullOrWhiteSpace(appFilesDir);

		string candidate = Path.GetFullPath(candidatePath);
		string files = Path.GetFullPath(appFilesDir);

		if (!files.EndsWith(Path.DirectorySeparatorChar))
		{
			files += Path.DirectorySeparatorChar;
		}

		return !candidate.StartsWith(files, StringComparison.Ordinal);
	}
}
