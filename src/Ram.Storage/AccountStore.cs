using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Ram.Core;

namespace Ram.Storage;

public sealed class AccountStore : IAccountStore
{
    private const int SchemaVersion = 1;
    private const string DataKeyName = "dataKey";
    private const string SaltName = "salt";
    private const string IterationsName = "iterations";
    private const string BackupAad = "ram-backup";
    private const string VaultAad = "vault.dataKey";

    private readonly string _dataFolder;
    private readonly string _databasePath;
    private readonly string _backupFolder;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SqliteConnection? _connection;
    private byte[]? _dataKey;
    private volatile VaultState _state = VaultState.Uninitialized;
    private volatile bool _hasMasterPassword;
    private volatile string? _recoveryNotice;
    private DateTime _lastBackupDay;
    private bool _disposed;

    public AccountStore(string dataFolder, TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(dataFolder)) throw new ArgumentException("Ein Datenordner ist erforderlich.", nameof(dataFolder));
        _dataFolder = dataFolder;
        _databasePath = Path.Combine(dataFolder, "accounts.db");
        _backupFolder = Path.Combine(dataFolder, "backups");
        _time = time ?? TimeProvider.System;
    }

    public VaultState State => _state;
    public bool HasMasterPassword => _hasMasterPassword;
    public string? RecoveryNotice => _recoveryNotice;

    public Task OpenAsync(CancellationToken ct = default) => RunAsync(() => OpenCore(ct), ct);

    public Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default) =>
        RunAsync(() => UnlockCore(masterPassword), ct);

    public void Lock()
    {
        _gate.Wait();
        try
        {
            if (_disposed || !_hasMasterPassword) return;
            ZeroDataKey();
            _state = VaultState.Locked;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task ChangeMasterPasswordAsync(string? currentPassword, string? newPassword, CancellationToken ct = default) =>
        RunAsync(() => ChangeMasterPasswordCore(currentPassword, newPassword), ct);

    public Task<IReadOnlyList<Account>> LoadAccountsAsync(CancellationToken ct = default) =>
        RunAsync(() => LoadAccountsCore(ct), ct);

    public Task<AccountSecrets> GetSecretsAsync(Guid accountId, CancellationToken ct = default) =>
        RunAsync(() => GetSecretsCore(accountId), ct);

    public Task SaveAccountAsync(Account account, CancellationToken ct = default) =>
        RunAsync(() => SaveAccountCore(account, ct), ct);

    public Task SaveAccountsAsync(IReadOnlyList<(Account Account, AccountSecrets? Secrets)> items, CancellationToken ct = default) =>
        RunAsync(() => SaveAccountsCore(items, ct), ct);

    public Task UpdateSecretsAsync(Guid accountId, Action<AccountSecrets> change, CancellationToken ct = default) =>
        RunAsync(() => UpdateSecretsCore(accountId, change, ct), ct);

    public Task DeleteAccountsAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken ct = default) =>
        RunAsync(() => DeleteAccountsCore(accountIds, ct), ct);

    public Task<T?> LoadDocumentAsync<T>(string key, CancellationToken ct = default) where T : class =>
        RunAsync(() => LoadDocumentCore<T>(key), ct);

    public Task SaveDocumentAsync<T>(string key, T value, CancellationToken ct = default) where T : class =>
        RunAsync(() => SaveDocumentCore(key, value), ct);

    public Task ExportBackupAsync(string filePath, string password, CancellationToken ct = default) =>
        RunAsync(() => ExportBackupCore(filePath, password, ct), ct);

    public Task<int> ImportBackupAsync(string filePath, string password, CancellationToken ct = default) =>
        RunAsync(() => ImportBackupCore(filePath, password, ct), ct);

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await Task.Run(() =>
            {
                CloseConnection();
                ZeroDataKey();
                _hasMasterPassword = false;
                _state = VaultState.Uninitialized;
                _disposed = true;
            }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunAsync(Action action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                Translate(() => { action(); return true; });
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> RunAsync<T>(Func<T> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return Translate(action);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static T Translate<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            throw CorruptStorage();
        }
        catch (SqliteException)
        {
            throw StorageUnavailable("Die Änderung konnte nicht gespeichert werden.", "Prüfe, ob auf dem Laufwerk Platz frei ist, und versuche es erneut.");
        }
    }

    private void OpenCore(CancellationToken ct)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        if (_connection is not null)
        {
            DailyBackup();
            return;
        }
        try
        {
            Directory.CreateDirectory(_dataFolder);
            var databaseExisted = File.Exists(_databasePath);
            var newDatabase = !databaseExisted || new FileInfo(_databasePath).Length == 0;
            _recoveryNotice = null;
            if (newDatabase && (File.Exists(_databasePath + "-wal") || FindRestorableBackup() is not null))
            {
                // The file vanished or was emptied, for example by a power failure or another program.
                RecoverFromCorruption();
                return;
            }

            _connection = new SqliteConnection(ConnectionString(_databasePath, SqliteOpenMode.ReadWriteCreate));
            _connection.Open();
            Configure(_connection);
            ct.ThrowIfCancellationRequested();
            if (!QuickCheck(_connection))
            {
                RecoverFromCorruption();
                return;
            }
            EnsureSchema(_connection);
            var vault = ReadVaultInfo(_connection);
            if (vault.DataKey is null)
            {
                if (!newDatabase) throw CorruptStorage();
                InitializeVault(_connection);
            }
            else
            {
                LoadVaultState(vault);
            }
            ct.ThrowIfCancellationRequested();
            DailyBackup();
        }
        catch (RamException)
        {
            CloseConnection();
            ZeroDataKey();
            _hasMasterPassword = false;
            _state = VaultState.Uninitialized;
            throw;
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            RecoverFromCorruption();
        }
        catch (SqliteException)
        {
            CloseConnection();
            ZeroDataKey();
            _hasMasterPassword = false;
            _state = VaultState.Uninitialized;
            throw StorageUnavailable("Der lokale Speicher konnte nicht geöffnet werden.", "Prüfe, ob das Laufwerk erreichbar ist, und starte die App neu.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            CloseConnection();
            ZeroDataKey();
            _hasMasterPassword = false;
            _state = VaultState.Uninitialized;
            throw StorageUnavailable("Der lokale Speicher konnte nicht geöffnet werden.", "Prüfe, ob das Laufwerk erreichbar ist, und starte die App neu.");
        }
    }

    private bool UnlockCore(string masterPassword)
    {
        EnsureOpen();
        if (!_hasMasterPassword || masterPassword is null) return false;
        if (!TryUnwrapDataKey(masterPassword, out var key)) return false;
        if (key is null) throw CorruptStorage();
        ZeroDataKey();
        _dataKey = key;
        _state = VaultState.Unlocked;
        return true;
    }

    private void ChangeMasterPasswordCore(string? currentPassword, string? newPassword)
    {
        EnsureUnlocked();
        if (_hasMasterPassword)
        {
            if (currentPassword is null || !TryUnwrapDataKey(currentPassword, out var verified))
                throw WrongPassword();
            StorageCrypto.Zero(verified);
        }
        var previous = ReadVaultInfo(_connection!).DataKey ?? throw CorruptStorage();
        var wrapped = WrapDataKey(_dataKey!, newPassword);
        try
        {
            WriteVaultKey(_connection!, wrapped);
            _hasMasterPassword = newPassword is not null;
            using (var command = _connection!.CreateCommand())
            {
                // The old key must not survive in the write-ahead log.
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                command.ExecuteNonQuery();
            }
            RewrapBackups(previous, wrapped);
        }
        finally
        {
            StorageCrypto.Zero(wrapped.Value);
            StorageCrypto.Zero(wrapped.Salt);
        }
    }

    /// <summary>
    /// Older backups would otherwise still open with the previous password, or without any.
    /// Backups with a different data key belong to an earlier database and stay as they are.
    /// </summary>
    private void RewrapBackups(byte[] previous, WrappedVaultKey wrapped)
    {
        if (!Directory.Exists(_backupFolder)) return;
        foreach (var path in Directory.GetFiles(_backupFolder, "accounts-*.db"))
        {
            try
            {
                using var backup = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWrite));
                backup.Open();
                using (var command = backup.CreateCommand())
                {
                    command.CommandText = "PRAGMA secure_delete=ON";
                    command.ExecuteNonQuery();
                }
                if (ReadVaultInfo(backup).DataKey is { } key && key.AsSpan().SequenceEqual(previous)) WriteVaultKey(backup, wrapped);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or RamException)
            {
                AddRecoveryNotice("Eine ältere Sicherung konnte nicht auf das neue Master-Passwort umgestellt werden.");
            }
        }
    }

    private static void WriteVaultKey(SqliteConnection connection, WrappedVaultKey wrapped)
    {
        using var transaction = connection.BeginTransaction();
        UpsertVault(connection, transaction, DataKeyName, wrapped.Value);
        if (wrapped.Salt is null)
        {
            DeleteVault(connection, transaction, SaltName);
            DeleteVault(connection, transaction, IterationsName);
        }
        else
        {
            var iterations = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(iterations, wrapped.Iterations ?? StorageCrypto.Pbkdf2Iterations);
            UpsertVault(connection, transaction, SaltName, wrapped.Salt);
            UpsertVault(connection, transaction, IterationsName, iterations);
        }
        transaction.Commit();
    }

    private IReadOnlyList<Account> LoadAccountsCore(CancellationToken ct)
    {
        EnsureUnlocked();
        var accounts = new List<Account>();
        var skipped = 0;
        using var command = _connection!.CreateCommand();
        command.CommandText = "SELECT id, meta, secrets FROM accounts";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                accounts.Add(DeserializeRow(reader.GetString(0), (byte[])reader.GetValue(1), (byte[])reader.GetValue(2), _dataKey!).Account);
            }
            catch (Exception ex) when (IsRowException(ex))
            {
                skipped++;
            }
        }
        if (skipped > 0)
            AddRecoveryNotice($"{skipped} beschädigte Accounts wurden übersprungen. Alle anderen sind verfügbar.");
        return accounts.OrderBy(a => a.SortOrder).ThenBy(a => a.Username, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private AccountSecrets GetSecretsCore(Guid accountId)
    {
        EnsureUnlocked();
        return ReadAccountRow(_connection!, null, accountId).Secrets;
    }

    private void SaveAccountCore(Account account, CancellationToken ct)
    {
        SaveAccountsCore(new List<(Account Account, AccountSecrets? Secrets)> { (account, null) }, ct);
    }

    private void SaveAccountsCore(IReadOnlyList<(Account Account, AccountSecrets? Secrets)> items, CancellationToken ct)
    {
        EnsureUnlocked();
        if (items is null) throw new ArgumentNullException(nameof(items));
        var flagUpdates = new List<(Account Account, bool HasPassword, bool HasSession)>();
        var ids = new HashSet<Guid>();
        using var transaction = _connection!.BeginTransaction();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var account = item.Account ?? throw new ArgumentException("Ein Account ist erforderlich.", nameof(items));
            if (!ids.Add(account.Id)) throw DuplicateAccount();
            var existingSecrets = ReadExistingSecrets(_connection, transaction, account.Id);
            var accountCopy = account.Clone();
            byte[] secretsBlob;
            if (item.Secrets is not null)
            {
                var secretsCopy = CloneSecrets(item.Secrets);
                SetSecretFlags(accountCopy, secretsCopy);
                flagUpdates.Add((account, accountCopy.HasPassword, accountCopy.HasSession));
                secretsBlob = StorageCrypto.EncryptJson(secretsCopy, $"accounts.secrets:{account.Id}", _dataKey!);
            }
            else if (existingSecrets is not null)
            {
                secretsBlob = existingSecrets;
                // The caller may hold an older copy, so the flags always follow what is really stored.
                try
                {
                    if (StorageCrypto.DecryptJson<AccountSecrets>(existingSecrets, $"accounts.secrets:{account.Id}", _dataKey!) is { } stored)
                    {
                        SetSecretFlags(accountCopy, stored);
                        flagUpdates.Add((account, accountCopy.HasPassword, accountCopy.HasSession));
                    }
                }
                catch (Exception ex) when (IsRowException(ex))
                {
                    throw CorruptStorage();
                }
            }
            else
            {
                var emptySecrets = new AccountSecrets();
                SetSecretFlags(accountCopy, emptySecrets);
                flagUpdates.Add((account, false, false));
                secretsBlob = StorageCrypto.EncryptJson(emptySecrets, $"accounts.secrets:{account.Id}", _dataKey!);
            }
            var metaBlob = StorageCrypto.EncryptJson(accountCopy, $"accounts.meta:{account.Id}", _dataKey!);
            UpsertAccount(_connection, transaction, account.Id, metaBlob, secretsBlob);
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        foreach (var update in flagUpdates)
        {
            update.Account.HasPassword = update.HasPassword;
            update.Account.HasSession = update.HasSession;
        }
    }

    private void UpdateSecretsCore(Guid accountId, Action<AccountSecrets> change, CancellationToken ct)
    {
        EnsureUnlocked();
        if (change is null) throw new ArgumentNullException(nameof(change));
        using var transaction = _connection!.BeginTransaction();
        var row = ReadAccountRow(_connection, transaction, accountId);
        change(row.Secrets);
        SetSecretFlags(row.Account, row.Secrets);
        ct.ThrowIfCancellationRequested();
        var meta = StorageCrypto.EncryptJson(row.Account, $"accounts.meta:{accountId}", _dataKey!);
        var secrets = StorageCrypto.EncryptJson(row.Secrets, $"accounts.secrets:{accountId}", _dataKey!);
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE accounts SET meta = $meta, secrets = $secrets WHERE id = $id";
        command.Parameters.AddWithValue("$meta", meta);
        command.Parameters.AddWithValue("$secrets", secrets);
        command.Parameters.AddWithValue("$id", accountId.ToString());
        command.ExecuteNonQuery();
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private void DeleteAccountsCore(IReadOnlyCollection<Guid> accountIds, CancellationToken ct)
    {
        EnsureUnlocked();
        if (accountIds is null) throw new ArgumentNullException(nameof(accountIds));
        using var transaction = _connection!.BeginTransaction();
        foreach (var id in accountIds)
        {
            ct.ThrowIfCancellationRequested();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM accounts WHERE id = $id";
            command.Parameters.AddWithValue("$id", id.ToString());
            command.ExecuteNonQuery();
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private T? LoadDocumentCore<T>(string key) where T : class
    {
        EnsureUnlocked();
        if (key is null) throw new ArgumentNullException(nameof(key));
        var blob = ReadDocumentBlob(_connection!, null, key);
        if (blob is null) return null;
        try
        {
            return StorageCrypto.DecryptJson<T>(blob, $"documents:{key}", _dataKey!);
        }
        catch (Exception ex) when (IsRowException(ex))
        {
            // Settings, groups or games must not block the accounts. The damaged entry is kept under another name.
            using var command = _connection!.CreateCommand();
            command.CommandText = "UPDATE OR REPLACE documents SET key = $new WHERE key = $old";
            command.Parameters.AddWithValue("$new", "damaged:" + key);
            command.Parameters.AddWithValue("$old", key);
            command.ExecuteNonQuery();
            AddRecoveryNotice("Ein Teil der Einstellungen, Gruppen oder Spiele war beschädigt und wurde zurückgesetzt. Deine Accounts sind davon nicht betroffen.");
            return null;
        }
    }

    private void SaveDocumentCore<T>(string key, T value) where T : class
    {
        EnsureUnlocked();
        if (key is null) throw new ArgumentNullException(nameof(key));
        var blob = StorageCrypto.EncryptJson(value, $"documents:{key}", _dataKey!);
        WriteDocumentBlob(_connection!, null, key, blob);
    }

    private void ExportBackupCore(string filePath, string password, CancellationToken ct)
    {
        EnsureUnlocked();
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("Ein Pfad für die Sicherungsdatei ist erforderlich.", nameof(filePath));
        if (string.IsNullOrEmpty(Path.GetExtension(filePath))) filePath += ".rambackup";
        BackupPayload payload;
        using (var transaction = _connection!.BeginTransaction())
        {
            payload = ReadExportPayload(transaction);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        WriteExportBackup(filePath, password, payload);
    }

    private int ImportBackupCore(string filePath, string password, CancellationToken ct)
    {
        EnsureUnlocked();
        MaybeBackup(true);
        var payload = ReadBackupFile(filePath, password);
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        var added = 0;
        using var transaction = _connection!.BeginTransaction();
        using (var command = _connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id, meta, secrets FROM accounts";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var row = DeserializeRow(reader.GetString(0), (byte[])reader.GetValue(1), (byte[])reader.GetValue(2), _dataKey!);
                    usernames.Add(row.Account.Username);
                    ids.Add(row.Account.Id);
                }
                catch (Exception ex) when (IsRowException(ex))
                {
                    throw CorruptStorage();
                }
            }
        }
        foreach (var item in payload.Accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (item is null || item.Account is null || item.Secrets is null) throw NotBackup();
            var account = item.Account.Clone();
            var secrets = CloneSecrets(item.Secrets);
            account.HasSession = false;
            secrets.Session = "";
            SetSecretFlags(account, secrets);
            if (usernames.Contains(account.Username) || ids.Contains(account.Id)) continue;
            var meta = StorageCrypto.EncryptJson(account, $"accounts.meta:{account.Id}", _dataKey!);
            var secretsBlob = StorageCrypto.EncryptJson(secrets, $"accounts.secrets:{account.Id}", _dataKey!);
            InsertAccount(_connection, transaction, account.Id, meta, secretsBlob);
            usernames.Add(account.Username);
            ids.Add(account.Id);
            added++;
        }
        ImportDocuments(transaction, payload.Documents);
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return added;
    }

    private void InitializeVault(SqliteConnection connection)
    {
        var newKey = RandomNumberGenerator.GetBytes(StorageCrypto.KeySize);
        byte[]? keyToZero = newKey;
        try
        {
            var protectedKey = ProtectVault(newKey);
            try
            {
                using var transaction = connection.BeginTransaction();
                UpsertVault(connection, transaction, DataKeyName, protectedKey);
                transaction.Commit();
                _dataKey = newKey;
                keyToZero = null;
                _hasMasterPassword = false;
                _state = VaultState.Unlocked;
            }
            finally
            {
                StorageCrypto.Zero(protectedKey);
            }
        }
        finally
        {
            StorageCrypto.Zero(keyToZero);
        }
    }

    private void LoadVaultState(VaultInfo vault)
    {
        ZeroDataKey();
        if (vault.DataKey is null) throw CorruptStorage();
        _hasMasterPassword = vault.Salt is not null;
        byte[]? unprotected = null;
        try
        {
            unprotected = UnprotectVault(vault.DataKey);
            if (!_hasMasterPassword)
            {
                if (unprotected.Length != StorageCrypto.KeySize) throw CorruptStorage();
                _dataKey = unprotected;
                unprotected = null;
                _state = VaultState.Unlocked;
            }
            else
            {
                if (unprotected.Length != 1 + StorageCrypto.NonceSize + StorageCrypto.TagSize + StorageCrypto.KeySize || unprotected[0] != 1)
                    throw CorruptStorage();
                _state = VaultState.Locked;
            }
        }
        finally
        {
            StorageCrypto.Zero(unprotected);
            StorageCrypto.Zero(vault.DataKey);
            StorageCrypto.Zero(vault.Salt);
        }
    }

    private bool TryUnwrapDataKey(string password, out byte[]? dataKey)
    {
        dataKey = null;
        var vault = ReadVaultInfo(_connection!);
        if (vault.DataKey is null || vault.Salt is null || vault.Iterations is null) throw CorruptStorage();
        byte[]? outer = null;
        byte[]? derived = null;
        byte[]? decrypted = null;
        try
        {
            outer = UnprotectVault(vault.DataKey);
            if (outer.Length != 1 + StorageCrypto.NonceSize + StorageCrypto.TagSize + StorageCrypto.KeySize || outer[0] != 1)
                throw CorruptStorage();
            derived = StorageCrypto.DeriveKey(password, vault.Salt, vault.Iterations.Value);
            try
            {
                decrypted = StorageCrypto.Decrypt(outer, VaultAad, derived);
            }
            catch (CryptographicException)
            {
                return false;
            }
            if (decrypted.Length != StorageCrypto.KeySize) throw CorruptStorage();
            dataKey = decrypted;
            decrypted = null;
            return true;
        }
        finally
        {
            StorageCrypto.Zero(outer);
            StorageCrypto.Zero(derived);
            StorageCrypto.Zero(decrypted);
            StorageCrypto.Zero(vault.DataKey);
            StorageCrypto.Zero(vault.Salt);
        }
    }

    private WrappedVaultKey WrapDataKey(byte[] dataKey, string? password)
    {
        if (password is null) return new WrappedVaultKey(ProtectVault(dataKey), null, null);
        var salt = RandomNumberGenerator.GetBytes(StorageCrypto.SaltSize);
        byte[]? derived = null;
        byte[]? wrapped = null;
        try
        {
            derived = StorageCrypto.DeriveKey(password, salt, StorageCrypto.Pbkdf2Iterations);
            wrapped = StorageCrypto.Encrypt(dataKey, VaultAad, derived);
            return new WrappedVaultKey(ProtectVault(wrapped), salt, StorageCrypto.Pbkdf2Iterations);
        }
        finally
        {
            StorageCrypto.Zero(derived);
            StorageCrypto.Zero(wrapped);
        }
    }

    private BackupPayload ReadExportPayload(SqliteTransaction transaction)
    {
        var payload = new BackupPayload();
        using (var command = _connection!.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id, meta, secrets FROM accounts";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var row = DeserializeRow(reader.GetString(0), (byte[])reader.GetValue(1), (byte[])reader.GetValue(2), _dataKey!);
                    row.Account.HasSession = false;
                    row.Secrets.Session = "";
                    row.Account.HasPassword = !string.IsNullOrEmpty(row.Secrets.Password);
                    payload.Accounts.Add(new BackupAccount { Account = row.Account, Secrets = row.Secrets });
                }
                catch (Exception ex) when (IsRowException(ex))
                {
                    throw CorruptStorage();
                }
            }
        }
        foreach (var key in new[] { DocumentKeys.Groups, DocumentKeys.Games, DocumentKeys.Profiles })
        {
            try
            {
                var blob = ReadDocumentBlob(_connection, transaction, key);
                payload.Documents[key] = blob is null
                    ? EmptyArray()
                    : ParseJson(StorageCrypto.DecryptText(blob, $"documents:{key}", _dataKey!));
            }
            catch (RamException)
            {
                throw;
            }
            catch (Exception ex) when (IsRowException(ex))
            {
                throw CorruptStorage();
            }
        }
        return payload;
    }

    private void WriteExportBackup(string filePath, string password, BackupPayload payload)
    {
        var salt = RandomNumberGenerator.GetBytes(StorageCrypto.SaltSize);
        byte[]? key = null;
        byte[]? plaintext = null;
        byte[]? encrypted = null;
        var temporaryPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            key = StorageCrypto.DeriveKey(password, salt, StorageCrypto.Pbkdf2Iterations);
            plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, StorageCrypto.BackupJsonOptions));
            encrypted = StorageCrypto.Encrypt(plaintext, BackupAad, key);
            var envelope = new BackupEnvelope
            {
                Format = "ram-backup",
                Version = 1,
                Salt = Convert.ToBase64String(salt),
                Iterations = StorageCrypto.Pbkdf2Iterations,
                Data = Convert.ToBase64String(encrypted),
            };
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(envelope, StorageCrypto.BackupJsonOptions), Encoding.UTF8);
            File.Move(temporaryPath, filePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw StorageUnavailable("Die Sicherungsdatei konnte nicht geschrieben werden.", "Wähle einen anderen Ordner, zum Beispiel „Dokumente“.");
        }
        finally
        {
            StorageCrypto.Zero(key);
            StorageCrypto.Zero(plaintext);
            StorageCrypto.Zero(encrypted);
            StorageCrypto.Zero(salt);
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static BackupPayload ReadBackupFile(string filePath, string password)
    {
        string json;
        try
        {
            json = File.ReadAllText(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw StorageUnavailable("Die Sicherungsdatei konnte nicht gelesen werden.", "Prüfe, ob die Datei noch vorhanden ist, und wähle sie erneut aus.");
        }
        BackupEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<BackupEnvelope>(json, StorageCrypto.BackupJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw NotBackup();
        }
        if (envelope is null || envelope.Format != "ram-backup" || envelope.Version != 1 ||
            string.IsNullOrEmpty(envelope.Salt) || string.IsNullOrEmpty(envelope.Data) || envelope.Iterations <= 0 || envelope.Iterations > 10_000_000)
            throw NotBackup();
        byte[] salt;
        byte[] encrypted;
        try
        {
            salt = Convert.FromBase64String(envelope.Salt);
            encrypted = Convert.FromBase64String(envelope.Data);
        }
        catch (FormatException)
        {
            throw NotBackup();
        }
        if (salt.Length != StorageCrypto.SaltSize) throw NotBackup();
        if (password is null) throw WrongPassword();
        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            key = StorageCrypto.DeriveKey(password, salt, envelope.Iterations);
            try
            {
                plaintext = StorageCrypto.Decrypt(encrypted, BackupAad, key);
            }
            catch (CryptographicException)
            {
                throw WrongPassword();
            }
            BackupPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<BackupPayload>(Encoding.UTF8.GetString(plaintext), StorageCrypto.BackupJsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw NotBackup();
            }
            if (payload is null || payload.Accounts is null || payload.Documents is null) throw NotBackup();
            return payload;
        }
        finally
        {
            StorageCrypto.Zero(key);
            StorageCrypto.Zero(plaintext);
            StorageCrypto.Zero(salt);
            StorageCrypto.Zero(encrypted);
        }
    }

    private void ImportDocuments(SqliteTransaction transaction, Dictionary<string, JsonElement> documents)
    {
        if (documents.TryGetValue(DocumentKeys.Groups, out var importedGroups))
        {
            var localBlob = ReadDocumentBlob(_connection!, transaction, DocumentKeys.Groups);
            if (localBlob is null)
            {
                if (importedGroups.ValueKind != JsonValueKind.Undefined && importedGroups.ValueKind != JsonValueKind.Null)
                    WriteDocumentRaw(transaction, DocumentKeys.Groups, importedGroups);
            }
            else
            {
                List<AccountGroup> localGroups;
                try
                {
                    localGroups = DeserializeGroups(ParseJson(StorageCrypto.DecryptText(localBlob, $"documents:{DocumentKeys.Groups}", _dataKey!)));
                }
                catch (RamException)
                {
                    throw;
                }
                catch (Exception ex) when (IsRowException(ex))
                {
                    throw CorruptStorage();
                }
                var imported = DeserializeGroups(importedGroups);
                var ids = localGroups.Select(g => g.Id).ToHashSet();
                var changed = false;
                foreach (var group in imported)
                {
                    if (!ids.Add(group.Id))
                    {
                        continue;
                    }
                    localGroups.Add(group);
                    changed = true;
                }
                if (changed) WriteDocumentJson(transaction, DocumentKeys.Groups, localGroups);
            }
        }
        foreach (var key in new[] { DocumentKeys.Games, DocumentKeys.Profiles })
        {
            if (!documents.TryGetValue(key, out var imported) || imported.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                continue;
            if (ReadDocumentBlob(_connection!, transaction, key) is null) WriteDocumentRaw(transaction, key, imported);
        }
    }

    private static List<AccountGroup> DeserializeGroups(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) throw NotBackup();
        try
        {
            return JsonSerializer.Deserialize<List<AccountGroup>>(element.GetRawText(), StorageCrypto.JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw NotBackup();
        }
    }

    /// <summary>A failed daily copy must never keep the user away from the accounts.</summary>
    private void DailyBackup()
    {
        try { MaybeBackup(false); }
        catch (Exception ex) when (ex is RamException or IOException or UnauthorizedAccessException)
        {
            AddRecoveryNotice("Die tägliche Sicherung ist fehlgeschlagen. Prüfe, ob auf dem Laufwerk noch Platz frei ist.");
        }
    }

    private void MaybeBackup(bool force)
    {
        EnsureOpen();
        if (CountAccounts() == 0) return;
        var now = _time.GetUtcNow().UtcDateTime;
        var day = now.Date;
        if (!force && ShouldSkipBackup(day)) return;
        Directory.CreateDirectory(_backupFolder);
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var finalPath = Path.Combine(_backupFolder, $"accounts-{stamp}.db");
        if (File.Exists(finalPath))
        {
            if (!force)
            {
                _lastBackupDay = day;
                return;
            }
            var suffix = 1;
            do
            {
                finalPath = Path.Combine(_backupFolder, $"accounts-{stamp}-{suffix}.db");
                suffix++;
            } while (File.Exists(finalPath));
        }
        var temporaryPath = finalPath + ".tmp";
        try
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            using (var destination = new SqliteConnection(ConnectionString(temporaryPath, SqliteOpenMode.ReadWriteCreate)))
            {
                destination.Open();
                _connection!.BackupDatabase(destination);
            }
            File.Move(temporaryPath, finalPath, true);
            RotateBackups();
            _lastBackupDay = day;
        }
        catch (RamException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            throw StorageUnavailable("Die Sicherung konnte nicht geschrieben werden.", "Prüfe, ob auf dem Laufwerk Platz frei ist, und versuche es erneut.");
        }
    }

    private bool ShouldSkipBackup(DateTime day)
    {
        if (_lastBackupDay == day) return true;
        if (!Directory.Exists(_backupFolder)) return false;
        var prefix = $"accounts-{day:yyyyMMdd}-";
        var existsToday = Directory.EnumerateFiles(_backupFolder, "accounts-*.db")
            .Any(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal));
        if (existsToday) _lastBackupDay = day;
        return existsToday;
    }

    private long CountAccounts()
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM accounts";
        var result = command.ExecuteScalar();
        return result is long count ? count : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private void RotateBackups()
    {
        var files = Directory.GetFiles(_backupFolder, "accounts-*.db")
            .OrderByDescending(BackupDate)
            .ThenByDescending(path => File.GetLastWriteTimeUtc(path))
            .ThenByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();
        foreach (var path in files.Skip(10))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A later backup can retry rotation; the good copies remain available.
            }
            catch (UnauthorizedAccessException)
            {
                // A later backup can retry rotation; the good copies remain available.
            }
        }
    }

    private void RecoverFromCorruption()
    {
        CloseConnection();
        ZeroDataKey();
        _state = VaultState.Uninitialized;
        _hasMasterPassword = false;
        var damagedFolder = CreateDamagedFolder();
        MoveIfExists(_databasePath, Path.Combine(damagedFolder, "accounts.db"));
        MoveIfExists(_databasePath + "-wal", Path.Combine(damagedFolder, "accounts.db-wal"));
        MoveIfExists(_databasePath + "-shm", Path.Combine(damagedFolder, "accounts.db-shm"));
        var candidate = FindRestorableBackup();
        if (candidate is null)
        {
            // Refusing to start would lock the user out for good, and the damaged file is kept anyway.
            StartEmpty();
            AddRecoveryNotice($"Die Datenbank war beschädigt und es gab keine Sicherung. Die App beginnt mit einer leeren Liste. Die beschädigte Datei liegt im Ordner {damagedFolder}.");
            return;
        }
        var temporaryPath = Path.Combine(_dataFolder, "accounts.restore-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(candidate.Path, temporaryPath, true);
            File.Move(temporaryPath, _databasePath, true);
            _connection = new SqliteConnection(ConnectionString(_databasePath, SqliteOpenMode.ReadWriteCreate));
            _connection.Open();
            Configure(_connection);
            if (!QuickCheck(_connection)) throw CorruptStorage();
            EnsureSchema(_connection);
            var vault = ReadVaultInfo(_connection);
            if (vault.DataKey is null) throw CorruptStorage();
            LoadVaultState(vault);
        }
        catch (RamException)
        {
            CloseConnection();
            ZeroDataKey();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
        {
            CloseConnection();
            ZeroDataKey();
            throw StorageUnavailable("Die wiederhergestellte Sicherung konnte nicht geöffnet werden.", "Starte die App neu. Die beschädigte Datei wurde aufbewahrt.");
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
        _recoveryNotice = $"Die Datenbank war beschädigt. Die Sicherung vom {candidate.Date:dd.MM.yyyy HH:mm:ss} wurde wiederhergestellt.";
        DailyBackup();
    }

    private void StartEmpty()
    {
        try
        {
            _connection = new SqliteConnection(ConnectionString(_databasePath, SqliteOpenMode.ReadWriteCreate));
            _connection.Open();
            Configure(_connection);
            EnsureSchema(_connection);
            InitializeVault(_connection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            CloseConnection();
            ZeroDataKey();
            throw CorruptWithoutBackup();
        }
    }

    private BackupCandidate? FindRestorableBackup()
    {
        if (!Directory.Exists(_backupFolder)) return null;
        var files = Directory.GetFiles(_backupFolder, "accounts-*.db")
            .OrderByDescending(BackupDate)
            .ThenByDescending(path => File.GetLastWriteTimeUtc(path))
            .ThenByDescending(path => Path.GetFileName(path), StringComparer.Ordinal);
        foreach (var path in files)
        {
            try
            {
                using var connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadOnly));
                connection.Open();
                if (!QuickCheck(connection)) continue;
                using var versionCommand = connection.CreateCommand();
                versionCommand.CommandText = "PRAGMA user_version";
                if (Convert.ToInt64(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture) != SchemaVersion) continue;
                using var vaultCommand = connection.CreateCommand();
                vaultCommand.CommandText = "SELECT value FROM vault WHERE key = $key";
                vaultCommand.Parameters.AddWithValue("$key", DataKeyName);
                if (vaultCommand.ExecuteScalar() is not byte[] key || key.Length == 0) continue;
                StorageCrypto.Zero(key);
                return new BackupCandidate(path, BackupDate(path));
            }
            catch (SqliteException)
            {
                // Try the next backup.
            }
            catch (IOException)
            {
                // Try the next backup.
            }
            catch (UnauthorizedAccessException)
            {
                // Try the next backup.
            }
        }
        return null;
    }

    private string CreateDamagedFolder()
    {
        var stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var basePath = Path.Combine(_dataFolder, $"damaged-{stamp}");
        var path = basePath;
        var suffix = 1;
        while (Directory.Exists(path)) path = $"{basePath}-{suffix++}";
        Directory.CreateDirectory(path);
        return path;
    }

    private static void MoveIfExists(string source, string destination)
    {
        if (File.Exists(source)) File.Move(source, destination);
    }

    private static DateTimeOffset BackupDate(string path)
    {
        var name = Path.GetFileName(path);
        const string prefix = "accounts-";
        if (name.Length >= prefix.Length + 15)
        {
            var stamp = name.Substring(prefix.Length, 15);
            if (DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
                return new DateTimeOffset(parsed);
        }
        return new DateTimeOffset(File.GetLastWriteTimeUtc(path));
    }

    private void EnsureSchema(SqliteConnection connection)
    {
        long userVersion;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version";
            userVersion = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (userVersion > SchemaVersion)
            throw StorageUnavailable("Die Daten stammen von einer neueren Programmversion.", "Installiere die neueste Version der App.");
        using var transaction = connection.BeginTransaction();
        ExecuteDdl(connection, transaction, "CREATE TABLE IF NOT EXISTS vault(key TEXT PRIMARY KEY, value BLOB)");
        ExecuteDdl(connection, transaction, "CREATE TABLE IF NOT EXISTS accounts(id TEXT PRIMARY KEY, meta BLOB NOT NULL, secrets BLOB NOT NULL)");
        ExecuteDdl(connection, transaction, "CREATE TABLE IF NOT EXISTS documents(key TEXT PRIMARY KEY, value BLOB NOT NULL)");
        if (userVersion == 0) ExecuteDdl(connection, transaction, "PRAGMA user_version = 1");
        transaction.Commit();
    }

    private static void ExecuteDdl(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Configure(SqliteConnection connection)
    {
        foreach (var sql in new[] { "PRAGMA journal_mode=WAL", "PRAGMA synchronous=FULL", "PRAGMA secure_delete=ON", "PRAGMA busy_timeout=5000" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    private static bool QuickCheck(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check";
        using var reader = command.ExecuteReader();
        var found = false;
        while (reader.Read())
        {
            found = true;
            if (!string.Equals(reader.GetString(0).Trim(), "ok", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return found;
    }

    private VaultInfo ReadVaultInfo(SqliteConnection connection)
    {
        var values = new Dictionary<string, byte[]?>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT key, value FROM vault";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                values[reader.GetString(0)] = reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1);
        }
        values.TryGetValue(DataKeyName, out var dataKey);
        values.TryGetValue(SaltName, out var salt);
        values.TryGetValue(IterationsName, out var iterationsBytes);
        if (dataKey is null && (salt is not null || iterationsBytes is not null))
        {
            StorageCrypto.Zero(dataKey);
            StorageCrypto.Zero(salt);
            StorageCrypto.Zero(iterationsBytes);
            throw CorruptStorage();
        }
        if ((salt is null) != (iterationsBytes is null))
        {
            StorageCrypto.Zero(dataKey);
            StorageCrypto.Zero(salt);
            StorageCrypto.Zero(iterationsBytes);
            throw CorruptStorage();
        }
        int? iterations = null;
        if (salt is not null)
        {
            if (salt.Length != StorageCrypto.SaltSize || iterationsBytes is null || iterationsBytes.Length != 4)
            {
                StorageCrypto.Zero(dataKey);
                StorageCrypto.Zero(salt);
                throw CorruptStorage();
            }
            iterations = BinaryPrimitives.ReadInt32LittleEndian(iterationsBytes);
            if (iterations <= 0)
            {
                StorageCrypto.Zero(dataKey);
                StorageCrypto.Zero(salt);
                StorageCrypto.Zero(iterationsBytes);
                throw CorruptStorage();
            }
            StorageCrypto.Zero(iterationsBytes);
        }
        return new VaultInfo(dataKey, salt, iterations);
    }

    private AccountRow ReadAccountRow(SqliteConnection connection, SqliteTransaction? transaction, Guid accountId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, meta, secrets FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", accountId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw AccountNotFound();
        try
        {
            var row = DeserializeRow(reader.GetString(0), (byte[])reader.GetValue(1), (byte[])reader.GetValue(2), _dataKey!);
            if (row.Account.Id != accountId) throw CorruptStorage();
            return new AccountRow(row.Account, row.Secrets);
        }
        catch (RamException)
        {
            throw;
        }
        catch (Exception ex) when (IsRowException(ex))
        {
            throw CorruptStorage();
        }
    }

    private static (Account Account, AccountSecrets Secrets) DeserializeRow(string idText, byte[] meta, byte[] secrets, byte[] key)
    {
        var id = Guid.Parse(idText);
        var account = StorageCrypto.DecryptJson<Account>(meta, $"accounts.meta:{id}", key) ?? throw new InvalidDataException();
        var secretsObject = StorageCrypto.DecryptJson<AccountSecrets>(secrets, $"accounts.secrets:{id}", key) ?? throw new InvalidDataException();
        if (account.Id != id) throw new InvalidDataException();
        return (account, secretsObject);
    }

    private static byte[]? ReadExistingSecrets(SqliteConnection connection, SqliteTransaction transaction, Guid accountId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT secrets FROM accounts WHERE id = $id";
        command.Parameters.AddWithValue("$id", accountId.ToString());
        var result = command.ExecuteScalar();
        if (result is null) return null;
        if (result is not byte[] bytes) throw new InvalidDataException();
        return bytes;
    }

    private static byte[]? ReadDocumentBlob(SqliteConnection connection, SqliteTransaction? transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM documents WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        var result = command.ExecuteScalar();
        if (result is null) return null;
        if (result is not byte[] bytes) throw new InvalidDataException();
        return bytes;
    }

    private static void WriteDocumentBlob(SqliteConnection connection, SqliteTransaction? transaction, string key, byte[] value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO documents(key, value) VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private void WriteDocumentJson(SqliteTransaction transaction, string key, object value)
    {
        var blob = StorageCrypto.EncryptJson(value, $"documents:{key}", _dataKey!);
        WriteDocumentBlob(_connection!, transaction, key, blob);
    }

    private void WriteDocumentRaw(SqliteTransaction transaction, string key, JsonElement value)
    {
        var bytes = Encoding.UTF8.GetBytes(value.GetRawText());
        try
        {
            var blob = StorageCrypto.Encrypt(bytes, $"documents:{key}", _dataKey!);
            WriteDocumentBlob(_connection!, transaction, key, blob);
        }
        finally
        {
            StorageCrypto.Zero(bytes);
        }
    }

    private static JsonElement ParseJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw CorruptStorage();
        }
    }

    private static JsonElement EmptyArray()
    {
        using var document = JsonDocument.Parse("[]");
        return document.RootElement.Clone();
    }

    private static void UpsertAccount(SqliteConnection connection, SqliteTransaction transaction, Guid id, byte[] meta, byte[] secrets)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO accounts(id, meta, secrets) VALUES($id, $meta, $secrets) ON CONFLICT(id) DO UPDATE SET meta = excluded.meta, secrets = excluded.secrets";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$meta", meta);
        command.Parameters.AddWithValue("$secrets", secrets);
        command.ExecuteNonQuery();
    }

    private static void InsertAccount(SqliteConnection connection, SqliteTransaction transaction, Guid id, byte[] meta, byte[] secrets)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO accounts(id, meta, secrets) VALUES($id, $meta, $secrets)";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$meta", meta);
        command.Parameters.AddWithValue("$secrets", secrets);
        command.ExecuteNonQuery();
    }

    private static void UpsertVault(SqliteConnection connection, SqliteTransaction transaction, string key, byte[] value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO vault(key, value) VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static void DeleteVault(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM vault WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    private static byte[] ProtectVault(byte[] value)
    {
        try
        {
            return ProtectedData.Protect(value, null, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            throw DpapiUnavailable();
        }
    }

    private static byte[] UnprotectVault(byte[] value)
    {
        try
        {
            return ProtectedData.Unprotect(value, null, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            throw DpapiUnavailable();
        }
    }

    private static AccountSecrets CloneSecrets(AccountSecrets source) => new()
    {
        Password = source.Password,
        Session = source.Session,
        G2GCodeId = source.G2GCodeId,
        CharacterId = source.CharacterId,
        SecretQuestion = source.SecretQuestion,
        SecretAnswer = source.SecretAnswer,
        FirstName = source.FirstName,
        LastName = source.LastName,
        Country = source.Country,
        DateOfBirth = source.DateOfBirth,
        Email = source.Email,
        EmailPassword = source.EmailPassword,
        AdditionalNote = source.AdditionalNote,
    };

    private static void SetSecretFlags(Account account, AccountSecrets secrets)
    {
        account.HasPassword = !string.IsNullOrEmpty(secrets.Password);
        account.HasSession = !string.IsNullOrEmpty(secrets.Session);
    }

    private void EnsureOpen()
    {
        ThrowIfDisposed();
        if (_connection is null)
            throw StorageUnavailable("Der lokale Speicher ist nicht geöffnet.", "Starte die App neu.");
    }

    private void EnsureUnlocked()
    {
        EnsureOpen();
        if (_state != VaultState.Unlocked || _dataKey is null) throw Locked();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw StorageUnavailable("Der Speicher wurde geschlossen.", "Starte die App neu.");
    }

    private void CloseConnection()
    {
        if (_connection is null) return;
        _connection.Close();
        _connection.Dispose();
        _connection = null;
    }

    private void ZeroDataKey()
    {
        StorageCrypto.Zero(_dataKey);
        _dataKey = null;
    }

    private void AddRecoveryNotice(string notice)
    {
        if (_recoveryNotice?.Contains(notice, StringComparison.Ordinal) == true) return;
        _recoveryNotice = string.IsNullOrEmpty(_recoveryNotice) ? notice : _recoveryNotice + " " + notice;
    }

    private static string ConnectionString(string path, SqliteOpenMode mode) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = mode,
        Pooling = false,
        DefaultTimeout = 5,
    }.ToString();

    private static bool IsCorruption(SqliteException exception) => (exception.SqliteErrorCode & 0xff) is 11 or 26;

    private static bool IsRowException(Exception exception) =>
        exception is CryptographicException or JsonException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException or InvalidCastException or NotSupportedException;

    private static RamException Locked() => new(
        ErrorCode.VaultLocked,
        "Die App ist gesperrt.",
        "Gib dein Master-Passwort ein.");

    private static RamException WrongPassword() => new(
        ErrorCode.WrongPassword,
        "Das Passwort ist falsch.",
        "Prüfe Groß- und Kleinschreibung und versuche es erneut.");

    private static RamException DpapiUnavailable() => new(
        ErrorCode.StorageUnavailable,
        "Die Daten gehören zu einem anderen Windows-Benutzer oder PC.",
        "Melde dich mit dem ursprünglichen Windows-Benutzer an. Für einen Neuanfang auf diesem PC benenne den Datenordner der App um und stelle danach eine Sicherungsdatei wieder her.");

    private static RamException CorruptStorage() => new(
        ErrorCode.StorageCorrupt,
        "Die lokale Datenbank ist beschädigt.",
        "Starte die App neu. Sie stellt dann die letzte Sicherung wieder her.");

    private static RamException CorruptWithoutBackup() => new(
        ErrorCode.StorageCorrupt,
        "Die lokale Datenbank ist beschädigt und keine geeignete Sicherung wurde gefunden.",
        "Prüfe, ob das Laufwerk erreichbar ist, und starte die App neu. Die beschädigte Datei wurde aufbewahrt.");

    private static RamException StorageUnavailable(string message, string hint) => new(ErrorCode.StorageUnavailable, message, hint);

    private static RamException AccountNotFound() => new(
        ErrorCode.StorageCorrupt,
        "Der Account wurde nicht gefunden.",
        "Er wurde vermutlich gerade gelöscht.");

    private static RamException DuplicateAccount() => new(
        ErrorCode.StorageUnavailable,
        "Die Liste enthält einen Account doppelt.",
        "Versuche es erneut.");

    private static RamException NotBackup() => new(
        ErrorCode.StorageUnavailable,
        "Diese Datei ist keine Sicherung dieser App.",
        "Wähle eine Datei mit der Endung .rambackup.");

    private sealed class VaultInfo
    {
        public VaultInfo(byte[]? dataKey, byte[]? salt, int? iterations)
        {
            DataKey = dataKey;
            Salt = salt;
            Iterations = iterations;
        }
        public byte[]? DataKey { get; }
        public byte[]? Salt { get; }
        public int? Iterations { get; }
    }

    private sealed record WrappedVaultKey(byte[] Value, byte[]? Salt, int? Iterations);
    private sealed record AccountRow(Account Account, AccountSecrets Secrets);
    private sealed record BackupCandidate(string Path, DateTimeOffset Date);

    private sealed class BackupEnvelope
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("salt")] public string Salt { get; set; } = "";
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("data")] public string Data { get; set; } = "";
    }

    private sealed class BackupPayload
    {
        public List<BackupAccount> Accounts { get; set; } = [];
        public Dictionary<string, JsonElement> Documents { get; set; } = new();
    }

    private sealed class BackupAccount
    {
        public Account Account { get; set; } = new();
        public AccountSecrets Secrets { get; set; } = new();
    }
}
