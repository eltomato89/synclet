using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Accounts;

/// <summary>
/// The signed-in accounts in <c>&lt;directory&gt;/accounts.json</c> (written atomically: temp file + move) and their
/// state directories <c>&lt;directory&gt;/&lt;Key16&gt;/</c>. Thread-safe within one process.
/// Directories are always derived from <see cref="Account.Key"/>; a stored or passed <see cref="Account.Key16"/>
/// is never trusted (a tampered file must not point outside the store).
/// </summary>
public sealed partial class AccountStore
{
    private const string FileName = "accounts.json";

    private readonly string _directory;
    private readonly Lock _lock = new();

    public AccountStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    private string FilePath => Path.Combine(_directory, FileName);

    /// <summary>First 16 hex characters (lowercase) of <c>sha256(key)</c>, like SyncletKit.</summary>
    public static string Key16(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex Key16Format();

    /// <summary>
    /// All accounts in the order they were first saved, with <see cref="Account.Key16"/> recomputed from the key;
    /// empty without a file. A corrupt file throws.
    /// </summary>
    public IReadOnlyList<Account> Load()
    {
        lock (_lock) return Read();
    }

    /// <summary>
    /// Adds or replaces (by <see cref="Account.Key"/>) an account. A new account does not inherit whatever a
    /// previous sign-in left in its state directory.
    /// </summary>
    public void Save(Account account)
    {
        account = Normalized(account);
        lock (_lock)
        {
            var accounts = Read().ToList();
            var index = accounts.FindIndex(a => a.Key == account.Key);
            if (index >= 0)
            {
                accounts[index] = account;
            }
            else
            {
                DeleteDirectory(account.Key16);
                accounts.Add(account);
            }
            Write(accounts);
        }
    }

    /// <summary>
    /// Stores the certificate the user accepted for <paramref name="origin"/>; everything else of the account stays.
    /// Null when there is no such account at this origin (any more).
    /// </summary>
    public Account? AcceptCertificate(string key, Uri origin, string sha256)
    {
        lock (_lock)
        {
            var accounts = Read().ToList();
            var index = accounts.FindIndex(a => a.Key == key && ServerUrl.SameOrigin(a.Origin, origin));
            if (index < 0) return null;
            accounts[index] = accounts[index] with { CertificateSha256 = sha256 };
            Write(accounts);
            return accounts[index];
        }
    }

    /// <summary>Removes the account and (best effort) its state directory.</summary>
    public void Remove(string key)
    {
        lock (_lock)
        {
            var accounts = Read().ToList();
            var removed = accounts.Where(a => a.Key == key).ToList();
            if (removed.Count > 0)
            {
                accounts.RemoveAll(a => a.Key == key);
                Write(accounts);
            }
            DeleteDirectory(Key16(key));
        }
    }

    /// <summary><c>&lt;directory&gt;/&lt;Key16(Key)&gt;/</c> (with trailing separator), created if missing.</summary>
    public string DataDirectory(Account account)
    {
        var path = Path.Combine(_directory, Key16(account.Key)) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(path);
        return path;
    }

    private List<Account> Read()
    {
        if (!File.Exists(FilePath)) return [];
        using var stream = File.OpenRead(FilePath);
        var file = JsonSerializer.Deserialize(stream, AccountsJsonContext.Default.AccountsFile)
            ?? throw new InvalidDataException($"{FilePath} is empty.");
        return (file.Accounts ?? []).Select(Normalized).ToList();
    }

    private static Account Normalized(Account account)
    {
        var key16 = Key16(account.Key);
        return account.Key16 == key16 ? account : account with { Key16 = key16 };
    }

    private void Write(List<Account> accounts)
    {
        Directory.CreateDirectory(_directory);
        var temp = Path.Combine(_directory, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new AccountsFile(1, accounts), AccountsJsonContext.Default.AccountsFile);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Deletes <c>&lt;directory&gt;/&lt;key16&gt;</c>; anything but 16 lowercase hex characters is refused.</summary>
    private void DeleteDirectory(string key16)
    {
        if (!Key16Format().IsMatch(key16)) throw new ArgumentException($"'{key16}' is not an account directory name.", nameof(key16));
        var path = Path.Combine(_directory, key16);
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // A file still open (Windows): leave the rest, a later sign-in clears it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record AccountsFile(int Version, List<Account>? Accounts);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AccountsFile))]
internal sealed partial class AccountsJsonContext : JsonSerializerContext;
