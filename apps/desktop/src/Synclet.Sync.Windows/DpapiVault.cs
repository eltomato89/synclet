using System.Security.Cryptography;
using System.Text;
using Synclet.Sync.Core.Accounts;

namespace Synclet.Sync.Windows;

/// <summary>
/// Device tokens encrypted with DPAPI for the current Windows user (<see cref="DataProtectionScope.CurrentUser"/>), one
/// file per account: <c>&lt;directory&gt;\&lt;Key16&gt;.bin</c> (<c>%LOCALAPPDATA%\Synclet\tokens</c>). Only this user
/// on this machine can decrypt them; a file that cannot be read or decrypted (copied from elsewhere, damaged, locked) reads as
/// no token.
/// Writes are atomic (temp file + move).
/// </summary>
public sealed class DpapiVault : ITokenVault
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Synclet device token v1");

    private readonly string _directory;

    public DpapiVault(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    /// <summary>The file holding the token of <paramref name="key"/>.</summary>
    public string FileOf(string key) => Path.Combine(_directory, AccountStore.Key16(key) + ".bin");

    public async Task<string?> GetAsync(string key)
    {
        var file = FileOf(key);
        if (!File.Exists(file)) return null;
        byte[] data;
        try
        {
            data = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Gone meanwhile, or locked/unreadable: no usable token (the app asks to sign in again).
            return null;
        }
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public async Task SetAsync(string key, string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        Directory.CreateDirectory(_directory);
        var file = FileOf(key);
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(data).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public Task DeleteAsync(string key)
    {
        var file = FileOf(key);
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }
}
