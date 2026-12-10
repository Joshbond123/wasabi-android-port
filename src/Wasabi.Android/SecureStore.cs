using System;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Wasabi.Android;

/// <summary>
/// Small AES-GCM store backed by a non-exportable Android Keystore key.
/// <para>
/// Used for the Bitcoin Core RPC credential and, later, anything else that must survive a restart
/// but must never sit in plaintext on disk. The key never leaves the TEE/StrongBox; the value in
/// shared preferences is ciphertext plus its IV.
/// </para>
/// </summary>
public static class SecureStore
{
	private const string KeyAlias = "wasabi.node.credentials.v1";
	private const string Transformation = "AES/GCM/NoPadding";
	private const int TagBits = 128;

	public static string? Get(Context context, string name)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.secure", FileCreationMode.Private);
		string? packed = prefs?.GetString(name, null);
		if (string.IsNullOrWhiteSpace(packed))
		{
			return null;
		}

		string[] parts = packed.Split(':', 2);
		if (parts.Length != 2)
		{
			return null;
		}

		try
		{
			byte[] iv = Convert.FromBase64String(parts[0]);
			byte[] payload = Convert.FromBase64String(parts[1]);
			Cipher cipher = Cipher.GetInstance(Transformation)!;
			cipher.Init(CipherMode.DecryptMode, GetOrCreateKey(), new GCMParameterSpec(TagBits, iv));
			byte[] plain = cipher.DoFinal(payload)!;
			return Encoding.UTF8.GetString(plain);
		}
		catch (Exception)
		{
			// A key that was invalidated (device credential change, restore to a new device) makes
			// old ciphertext useless. Report "not configured" rather than pretending.
			return null;
		}
	}

	public static void Put(Context context, string name, string value)
	{
		Cipher cipher = Cipher.GetInstance(Transformation)!;
		cipher.Init(CipherMode.EncryptMode, GetOrCreateKey());
		byte[] ciphertext = cipher.DoFinal(Encoding.UTF8.GetBytes(value))!;
		byte[] iv = cipher.GetIV()!;

		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.secure", FileCreationMode.Private);
		using var editor = prefs?.Edit();
		editor?.PutString(name, $"{Convert.ToBase64String(iv)}:{Convert.ToBase64String(ciphertext)}");
		editor?.Apply();
	}

	public static void Remove(Context context, string name)
	{
		using ISharedPreferences? prefs = context.GetSharedPreferences("wasabi.secure", FileCreationMode.Private);
		using var editor = prefs?.Edit();
		editor?.Remove(name);
		editor?.Apply();
	}

	private static ISecretKey GetOrCreateKey()
	{
		KeyStore keyStore = KeyStore.GetInstance("AndroidKeyStore")!;
		keyStore.Load(null);

		if (keyStore.GetEntry(KeyAlias, null) is KeyStore.SecretKeyEntry existing)
		{
			return existing.SecretKey!;
		}

		KeyGenerator generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
		var builder = new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
			.SetBlockModes(KeyProperties.BlockModeGcm)
			.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
			.SetKeySize(256);

		generator.Init(builder.Build());
		return generator.GenerateKey()!;
	}
}
