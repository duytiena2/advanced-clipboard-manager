using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ClipboardManager.Core.Platform;
using ClipboardManager.Mac.Native;

namespace ClipboardManager.Mac.Platform;

/// <summary>
/// macOS local data protector using AES-256-GCM with the master key stored in the user's macOS Login Keychain
/// (never left alongside clipboard.db on disk). Automatically migrates any legacy .master.key file into Keychain.
/// </summary>
public sealed class MacDataProtector : IDataProtector, IDisposable
{
    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private static readonly byte[] ServiceName = Encoding.UTF8.GetBytes("com.duytiena2.advancedclipboardmanager");
    private static readonly byte[] AccountName = Encoding.UTF8.GetBytes("db-master-key");

    private readonly byte[] _masterKey;
    private bool _disposed;

    public MacDataProtector(string dataFolder)
    {
        Directory.CreateDirectory(dataFolder);
        var legacyKeyPath = Path.Combine(dataFolder, ".master.key");

        if (OperatingSystem.IsMacOS())
        {
            _masterKey = LoadOrCreateKeychainKey(legacyKeyPath);
        }
        else
        {
            // Non-macOS development/test fallback: create atomically with 0600 permissions; never overwrite corrupt keys.
            _masterKey = LoadOrCreateFallbackKey(legacyKeyPath);
        }
    }

    private static byte[] LoadOrCreateKeychainKey(string legacyKeyPath)
    {
        if (TryReadFromKeychain(out var existingKey))
        {
            ShredFileIfExists(legacyKeyPath);
            return existingKey!;
        }

        // Migrate legacy .master.key into Keychain if present so existing encrypted databases remain readable.
        byte[] key;
        if (File.Exists(legacyKeyPath))
        {
            var raw = File.ReadAllBytes(legacyKeyPath);
            if (raw.Length != KeySizeBytes)
                throw new CryptographicException("Legacy encryption key file is corrupted (unexpected length). Refusing to overwrite.");
            key = raw;
        }
        else
        {
            key = RandomNumberGenerator.GetBytes(KeySizeBytes);
        }

        StoreInKeychain(key);
        ShredFileIfExists(legacyKeyPath);
        return key;
    }

    private static bool TryReadFromKeychain(out byte[]? key)
    {
        key = null;
        int status = MacNative.SecKeychainFindGenericPassword(
            IntPtr.Zero,
            (uint)ServiceName.Length, ServiceName,
            (uint)AccountName.Length, AccountName,
            out uint len,
            out IntPtr dataPtr,
            out IntPtr itemRef);

        try
        {
            if (status == MacNative.ErrSecItemNotFound) return false;
            if (status != MacNative.ErrSecSuccess)
                throw new CryptographicException($"macOS Keychain lookup failed (OSStatus {status}).");
            if (len != KeySizeBytes || dataPtr == IntPtr.Zero)
                throw new CryptographicException("macOS Keychain entry has unexpected key length.");

            key = new byte[KeySizeBytes];
            Marshal.Copy(dataPtr, key, 0, KeySizeBytes);
            return true;
        }
        finally
        {
            if (dataPtr != IntPtr.Zero) MacNative.SecKeychainItemFreeContent(IntPtr.Zero, dataPtr);
            if (itemRef != IntPtr.Zero) MacNative.CFRelease(itemRef);
        }
    }

    private static void StoreInKeychain(byte[] key)
    {
        int status = MacNative.SecKeychainAddGenericPassword(
            IntPtr.Zero,
            (uint)ServiceName.Length, ServiceName,
            (uint)AccountName.Length, AccountName,
            (uint)key.Length, key,
            out IntPtr itemRef);

        if (itemRef != IntPtr.Zero) MacNative.CFRelease(itemRef);
        if (status != MacNative.ErrSecSuccess)
            throw new CryptographicException($"Failed to store encryption key in macOS Keychain (OSStatus {status}).");
    }

    private static byte[] LoadOrCreateFallbackKey(string keyPath)
    {
        if (File.Exists(keyPath))
        {
            var raw = File.ReadAllBytes(keyPath);
            if (raw.Length != KeySizeBytes)
                throw new CryptographicException("Encryption key file is corrupted (unexpected length). Refusing to overwrite.");
            return raw;
        }

        var key = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var opts = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var fs = new FileStream(keyPath, opts);
        fs.Write(key);
        return key;
    }

    private static void ShredFileIfExists(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var len = new FileInfo(path).Length;
            if (len > 0 && len <= 4096)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                fs.Write(new byte[len]);
                fs.Flush(true);
            }
            File.Delete(path);
        }
        catch { /* best-effort cleanup */ }
    }

    public byte[] Protect(byte[] plain)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var nonce = new byte[NonceSizeBytes];
        RandomNumberGenerator.Fill(nonce);

        var tag = new byte[TagSizeBytes];
        var cipher = new byte[plain.Length];

        using var aes = new AesGcm(_masterKey, TagSizeBytes);
        aes.Encrypt(nonce, plain, cipher, tag);

        var result = new byte[NonceSizeBytes + TagSizeBytes + plain.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, NonceSizeBytes);
        Buffer.BlockCopy(tag, 0, result, NonceSizeBytes, TagSizeBytes);
        Buffer.BlockCopy(cipher, 0, result, NonceSizeBytes + TagSizeBytes, plain.Length);
        return result;
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (protectedData.Length < NonceSizeBytes + TagSizeBytes)
            throw new CryptographicException("Ciphertext too short.");

        var nonce = protectedData[..NonceSizeBytes];
        var tag = protectedData[NonceSizeBytes..(NonceSizeBytes + TagSizeBytes)];
        var cipher = protectedData[(NonceSizeBytes + TagSizeBytes)..];

        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(_masterKey, TagSizeBytes);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_masterKey);
    }
}
