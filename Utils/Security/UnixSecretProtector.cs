using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace VPetLLM.Utils.Security;

[UnsupportedOSPlatform("windows")]
internal static class UnixSecretProtector
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static string Protect(string plaintext)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var payload = new byte[NonceLength + TagLength + bytes.Length];
        var nonce = payload.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        try
        {
            using var aes = OpenCipher(createKey: true);
            aes.Encrypt(nonce, bytes, payload.AsSpan(NonceLength + TagLength), payload.AsSpan(NonceLength, TagLength));
            return SecretProtector.UnixPrefix + Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static string Unprotect(string stored)
    {
        var payload = Convert.FromBase64String(stored[SecretProtector.UnixPrefix.Length..]);
        if (payload.Length <= NonceLength + TagLength)
            throw new FormatException("Invalid settings secret.");

        var plaintext = new byte[payload.Length - NonceLength - TagLength];
        try
        {
            using var aes = OpenCipher(createKey: false);
            aes.Decrypt(payload.AsSpan(0, NonceLength), payload.AsSpan(NonceLength + TagLength),
                payload.AsSpan(NonceLength, TagLength), plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static AesGcm OpenCipher(bool createKey)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(localData))
            throw new IOException("The user data directory is unavailable.");

        // Keep the key outside the settings directory and its backups.
        var directory = Path.Combine(localData, "VPetLLM", "Secrets");
        var path = Path.Combine(directory, "settings.key");
        if (createKey && !File.Exists(path))
            CreateKey(directory, path);

        if ((File.GetUnixFileMode(path) & ~PrivateFile) != 0)
            throw new IOException("The settings key must be accessible only to the current user.");

        Span<byte> key = stackalloc byte[KeyLength];
        try
        {
            using var file = File.OpenRead(path);
            file.ReadExactly(key);
            if (file.ReadByte() != -1)
                throw new IOException("Invalid settings key length.");
            return new AesGcm(key, TagLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void CreateKey(string directory, string path)
    {
        Directory.CreateDirectory(directory, PrivateFile | UnixFileMode.UserExecute);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        Span<byte> key = stackalloc byte[KeyLength];
        RandomNumberGenerator.Fill(key);
        try
        {
            using (var file = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = PrivateFile
            }))
            {
                file.Write(key);
                file.Flush(flushToDisk: true);
            }

            // A second instance can publish its key first. Both instances then read the same file.
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(temporary);
        }
    }
}
