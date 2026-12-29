using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ram.Core;
using Ram.Storage;

namespace Ram.Storage.Tests;

public sealed class AccountStoreTests
{
    [Fact]
    public async Task RoundTripPreservesAllFields()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = CompleteAccount();
        var secrets = CompleteSecrets();
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, secrets) });

        var loaded = Assert.Single(await store.LoadAccountsAsync());
        var loadedSecrets = await store.GetSecretsAsync(account.Id);

        Assert.Equal(JsonSerializer.Serialize(account), JsonSerializer.Serialize(loaded));
        Assert.Equal(JsonSerializer.Serialize(secrets), JsonSerializer.Serialize(loadedSecrets));
    }

    [Fact]
    public async Task ReopeningStoreRestoresAccountsAndSecrets()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("wieder öffnen");
        var secrets = CompleteSecrets();
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, secrets) });
        await store.DisposeAsync();

        await using var reopened = new AccountStore(folder.Path);
        await reopened.OpenAsync();
        Assert.Equal(account.Id, Assert.Single(await reopened.LoadAccountsAsync()).Id);
        Assert.Equal(secrets.Password, (await reopened.GetSecretsAsync(account.Id)).Password);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task DatabaseWalAndBackupsDoNotContainPlaintextSecrets()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("Geheim_ÄÖÜ_\"Name\",12345");
        const string password = "00123456789012345678901234567890";
        var secrets = CompleteSecrets();
        secrets.Password = password;
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, secrets) });
        AssertPlaintextAbsent(folder.Path, account.Username, password);
        await store.DisposeAsync();

        await using var reopened = new AccountStore(folder.Path);
        await reopened.OpenAsync();
        AssertPlaintextAbsent(folder.Path, account.Username, password);
        await reopened.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task SaveAccountKeepsExistingSecretsAndInitializesNewOnes()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("alt");
        var secrets = CompleteSecrets();
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, secrets) });

        account.Alias = "neu";
        await store.SaveAccountAsync(account);
        Assert.Equal(JsonSerializer.Serialize(secrets), JsonSerializer.Serialize(await store.GetSecretsAsync(account.Id)));

        var added = NewAccount("neu");
        await store.SaveAccountAsync(added);
        Assert.Equal("", (await store.GetSecretsAsync(added.Id)).Password);
    }

    [Fact]
    public async Task SaveAccountsRollsBackWhenAnItemFails()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var first = NewAccount("erste");
        var duplicate = NewAccount("zweite");
        duplicate.Id = first.Id;
        var items = new List<(Account Account, AccountSecrets? Secrets)>
        {
            (first, CompleteSecrets()),
            (duplicate, CompleteSecrets()),
        };

        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveAccountsAsync(items));
        Assert.Empty(await store.LoadAccountsAsync());
    }

    [Fact]
    public async Task FiveHundredAccountsLoadQuickly()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var items = Enumerable.Range(0, 500).Select(i =>
        {
            var account = NewAccount($"Account {i:D3}");
            account.SortOrder = i;
            return (account, (AccountSecrets?)null);
        }).ToList();
        await store.SaveAccountsAsync(items);

        var watch = Stopwatch.StartNew();
        var loaded = await store.LoadAccountsAsync();
        watch.Stop();

        Assert.Equal(500, loaded.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Loading took {watch.Elapsed}.");
    }

    [Fact]
    public async Task MasterPasswordCanBeSetUnlockedChangedAndRemoved()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("Passwort");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });

        await store.ChangeMasterPasswordAsync(null, "erste");
        Assert.True(store.HasMasterPassword);
        store.Lock();
        Assert.Equal(VaultState.Locked, store.State);
        var locked = await Assert.ThrowsAsync<RamException>(() => store.LoadAccountsAsync());
        Assert.Equal(ErrorCode.VaultLocked, locked.Code);
        Assert.False(await store.UnlockAsync("falsch"));
        Assert.True(await store.UnlockAsync("erste"));

        var wrongChange = await Assert.ThrowsAsync<RamException>(() => store.ChangeMasterPasswordAsync("falsch", "zweite"));
        Assert.Equal(ErrorCode.WrongPassword, wrongChange.Code);
        await store.ChangeMasterPasswordAsync("erste", "zweite");
        store.Lock();
        Assert.True(await store.UnlockAsync("zweite"));

        await store.ChangeMasterPasswordAsync("zweite", null);
        Assert.False(store.HasMasterPassword);
        await store.DisposeAsync();

        await using var reopened = new AccountStore(folder.Path);
        await reopened.OpenAsync();
        Assert.Equal(VaultState.Unlocked, reopened.State);
        Assert.False(reopened.HasMasterPassword);
        Assert.Equal(account.Id, Assert.Single(await reopened.LoadAccountsAsync()).Id);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task SwappingEncryptedBlobsIsDetected()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var first = NewAccount("erste");
        var second = NewAccount("zweite");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)>
        {
            (first, CompleteSecrets()),
            (second, CompleteSecrets()),
        });
        await store.DisposeAsync();
        SwapRows(folder.DatabasePath, first.Id, second.Id);

        await using var damaged = new AccountStore(folder.Path);
        await damaged.OpenAsync();
        Assert.Empty(await damaged.LoadAccountsAsync());
        Assert.Contains("2", damaged.RecoveryNotice);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task OneDamagedRowDoesNotStopOtherAccounts()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var first = NewAccount("erste");
        var second = NewAccount("zweite");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)>
        {
            (first, CompleteSecrets()),
            (second, CompleteSecrets()),
        });
        await store.DisposeAsync();
        using (var connection = OpenConnection(folder.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE accounts SET meta = $meta WHERE id = $id";
            command.Parameters.AddWithValue("$meta", new byte[] { 1, 2, 3 });
            command.Parameters.AddWithValue("$id", first.Id.ToString());
            command.ExecuteNonQuery();
        }

        await using var damaged = new AccountStore(folder.Path);
        await damaged.OpenAsync();
        var loaded = await damaged.LoadAccountsAsync();
        Assert.Equal(second.Id, Assert.Single(loaded).Id);
        Assert.Contains("1", damaged.RecoveryNotice);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task DamagedDatabaseIsMovedAsideAndNewestGoodBackupRestored()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("wiederherstellen");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        await store.DisposeAsync();
        await using (var backupStore = new AccountStore(folder.Path))
        {
            await backupStore.OpenAsync();
        }
        File.WriteAllBytes(folder.DatabasePath, new byte[] { 0, 1, 2, 3, 4, 5 });

        await using var recovered = new AccountStore(folder.Path);
        await recovered.OpenAsync();
        Assert.Equal(account.Id, Assert.Single(await recovered.LoadAccountsAsync()).Id);
        Assert.Contains("Sicherung", recovered.RecoveryNotice);
        var damagedFolders = Directory.GetDirectories(folder.Path, "damaged-*");
        Assert.NotEmpty(damagedFolders);
        Assert.Contains(damagedFolders, d => File.Exists(Path.Combine(d, "accounts.db")));
        await store.DisposeAsync();
    }

    [Fact]
    public async Task DamagedDatabaseWithoutBackupStartsEmptyAndKeepsDamagedFile()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        await store.DisposeAsync();
        File.WriteAllBytes(folder.DatabasePath, new byte[] { 9, 8, 7, 6 });
        var damaged = new AccountStore(folder.Path);

        await damaged.OpenAsync();
        Assert.Equal(VaultState.Unlocked, damaged.State);
        Assert.Contains("beschädigt", damaged.RecoveryNotice);
        var damagedFolders = Directory.GetDirectories(folder.Path, "damaged-*");
        Assert.Contains(damagedFolders, d => File.Exists(Path.Combine(d, "accounts.db")));
        await damaged.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task CopyOfOpenDatabaseAndWalContainsSavedData()
    {
        using var folder = new TempFolder();
        var copyFolder = Path.Combine(folder.Path, "copy");
        Directory.CreateDirectory(copyFolder);
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("Absturz");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        File.Copy(folder.DatabasePath, Path.Combine(copyFolder, "accounts.db"), true);
        if (File.Exists(folder.DatabasePath + "-wal"))
            File.Copy(folder.DatabasePath + "-wal", Path.Combine(copyFolder, "accounts.db-wal"), true);
        await using var copy = new AccountStore(copyFolder);
        await copy.OpenAsync();
        Assert.Equal(account.Id, Assert.Single(await copy.LoadAccountsAsync()).Id);
        await copy.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task ParallelUpdatesAndSavesLoseNothing()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("parallel");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        var tasks = new List<Task>();
        for (var i = 0; i < 50; i++)
        {
            var number = i;
            if (i % 2 == 0)
                tasks.Add(store.UpdateSecretsAsync(account.Id, s => s.AdditionalNote += $"[{number}];"));
            else
                tasks.Add(store.SaveAccountAsync(NewAccount($"parallel-{number}")));
        }
        await Task.WhenAll(tasks);

        var secrets = await store.GetSecretsAsync(account.Id);
        for (var i = 0; i < 50; i += 2) Assert.Contains($"[{i}];", secrets.AdditionalNote);
        Assert.Equal(25, (await store.LoadAccountsAsync()).Count(a => a.Id != account.Id));
    }

    [Fact]
    public async Task BackupRotationKeepsTenFiles()
    {
        using var folder = new TempFolder();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new AccountStore(folder.Path, time);
        await store.OpenAsync();
        var account = NewAccount("Rotation");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        await store.DisposeAsync();
        for (var i = 0; i < 11; i++)
        {
            time.Advance(TimeSpan.FromDays(1));
            await using var next = new AccountStore(folder.Path, time);
            await next.OpenAsync();
        }
        Assert.Equal(10, Directory.GetFiles(Path.Combine(folder.Path, "backups"), "accounts-*.db").Length);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task ExportImportRoundTripSkipsExistingAndDoesNotImportSessions()
    {
        using var folder = new TempFolder();
        var sourceFolder = Path.Combine(folder.Path, "source");
        var targetFolder = Path.Combine(folder.Path, "target");
        Directory.CreateDirectory(sourceFolder);
        Directory.CreateDirectory(targetFolder);
        var source = new AccountStore(sourceFolder);
        await source.OpenAsync();
        var existingRemotely = NewAccount("Gleich");
        var addedRemotely = NewAccount("Neu");
        var remoteSecrets = CompleteSecrets();
        remoteSecrets.Session = "invented-session-cookie";
        await source.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)>
        {
            (existingRemotely, remoteSecrets),
            (addedRemotely, remoteSecrets),
        });
        var existingGroup = new AccountGroup { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "remote" };
        var newGroup = new AccountGroup { Id = Guid.Parse("22222222-2222-2222-2222-222222222222"), Name = "new" };
        await source.SaveDocumentAsync(DocumentKeys.Groups, new List<AccountGroup> { existingGroup, newGroup });
        await source.SaveDocumentAsync(DocumentKeys.Games, new List<GameEntry> { new() { Name = "Spiel" } });
        await source.SaveDocumentAsync(DocumentKeys.Profiles, new List<LaunchProfile> { new() { Name = "Profil" } });
        var backupPath = Path.Combine(folder.Path, "backup.rambackup");
        await source.ExportBackupAsync(backupPath, "export-password");
        AssertExportHasNoSessions(backupPath, "export-password", "invented-session-cookie");
        await source.DisposeAsync();

        var target = new AccountStore(targetFolder);
        await target.OpenAsync();
        var local = NewAccount("Gleich");
        local.Alias = "lokal";
        var localSecrets = CompleteSecrets();
        localSecrets.Password = "local-password";
        await target.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (local, localSecrets) });
        await target.SaveDocumentAsync(DocumentKeys.Groups, new List<AccountGroup>
        {
            new() { Id = existingGroup.Id, Name = "local" },
        });

        var wrong = await Assert.ThrowsAsync<RamException>(() => target.ImportBackupAsync(backupPath, "wrong"));
        Assert.Equal(ErrorCode.WrongPassword, wrong.Code);
        Assert.Equal(local.Id, Assert.Single(await target.LoadAccountsAsync()).Id);
        var added = await target.ImportBackupAsync(backupPath, "export-password");
        Assert.Equal(1, added);

        var accounts = await target.LoadAccountsAsync();
        Assert.Equal(2, accounts.Count);
        Assert.Equal("lokal", accounts.Single(a => a.Id == local.Id).Alias);
        Assert.Equal("local-password", (await target.GetSecretsAsync(local.Id)).Password);
        var imported = accounts.Single(a => a.Id == addedRemotely.Id);
        Assert.False(imported.HasSession);
        Assert.Equal("", (await target.GetSecretsAsync(imported.Id)).Session);
        var groups = await target.LoadDocumentAsync<List<AccountGroup>>(DocumentKeys.Groups) ?? [];
        Assert.Equal("local", groups.Single(g => g.Id == existingGroup.Id).Name);
        Assert.Contains(groups, g => g.Id == newGroup.Id);
        Assert.Single(await target.LoadDocumentAsync<List<GameEntry>>(DocumentKeys.Games) ?? []);
        Assert.Single(await target.LoadDocumentAsync<List<LaunchProfile>>(DocumentKeys.Profiles) ?? []);
        await target.DisposeAsync();
        await source.DisposeAsync();
    }

    [Fact]
    public async Task ImportRejectsANonBackupFile()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var path = Path.Combine(folder.Path, "not-a-backup.rambackup");
        await File.WriteAllTextAsync(path, "this is not a backup");
        var error = await Assert.ThrowsAsync<RamException>(() => store.ImportBackupAsync(path, "password"));
        Assert.NotEqual(ErrorCode.WrongPassword, error.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.Hint));
    }

    [Fact]
    public async Task AccountsAreSortedAndSecretFlagsFollowSecrets()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var later = NewAccount("alpha");
        later.SortOrder = 2;
        var first = NewAccount("Beta");
        first.SortOrder = 1;
        var second = NewAccount("alpha");
        second.SortOrder = 1;
        var secrets = CompleteSecrets();
        secrets.Password = "";
        secrets.Session = "session";
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)>
        {
            (later, null),
            (first, secrets),
            (second, null),
        });

        var loaded = await store.LoadAccountsAsync();
        Assert.Equal(new[] { second.Id, first.Id, later.Id }, loaded.Select(a => a.Id));
        Assert.False(first.HasPassword);
        Assert.True(first.HasSession);
        Assert.False(loaded.Single(a => a.Id == first.Id).HasPassword);
        Assert.True(loaded.Single(a => a.Id == first.Id).HasSession);
        await store.UpdateSecretsAsync(first.Id, s => s.Session = "");
        Assert.False((await store.LoadAccountsAsync()).Single(a => a.Id == first.Id).HasSession);
    }

    [Fact]
    public async Task ReopenWithMasterPasswordStartsLocked()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("gesperrt");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        await store.ChangeMasterPasswordAsync(null, "master");
        await store.DisposeAsync();

        await using var reopened = new AccountStore(folder.Path);
        await reopened.OpenAsync();
        Assert.Equal(VaultState.Locked, reopened.State);
        Assert.True(reopened.HasMasterPassword);
        Assert.False(await reopened.UnlockAsync("wrong"));
        Assert.True(await reopened.UnlockAsync("master"));
        Assert.Equal(account.Id, Assert.Single(await reopened.LoadAccountsAsync()).Id);
        await store.DisposeAsync();
    }

    [Fact]
    public async Task NewerSchemaVersionIsNotTreatedAsCorruption()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        await store.DisposeAsync();
        using (var connection = OpenConnection(folder.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version = 2";
            command.ExecuteNonQuery();
        }
        var newer = new AccountStore(folder.Path);
        var error = await Assert.ThrowsAsync<RamException>(() => newer.OpenAsync());
        Assert.Equal(ErrorCode.StorageUnavailable, error.Code);
        Assert.True(File.Exists(folder.DatabasePath));
        Assert.Empty(Directory.GetDirectories(folder.Path, "damaged-*"));
        await newer.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task ExportUsesTheDocumentedEnvelope()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var path = Path.Combine(folder.Path, "envelope.rambackup");
        await store.ExportBackupAsync(path, "password");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var root = document.RootElement;
        Assert.Equal("ram-backup", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(600000, root.GetProperty("iterations").GetInt32());
        Assert.Equal(16, Convert.FromBase64String(root.GetProperty("salt").GetString()!).Length);
        Assert.True(root.GetProperty("data").GetString()!.Length > 0);
    }

    [Fact]
    public async Task DpapiFailureDoesNotTriggerDatabaseRecovery()
    {
        using var folder = new TempFolder();
        var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var account = NewAccount("DPAPI");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        await store.DisposeAsync();
        using (var connection = OpenConnection(folder.DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE vault SET value = $value WHERE key = 'dataKey'";
            command.Parameters.AddWithValue("$value", new byte[] { 1, 2, 3, 4 });
            command.ExecuteNonQuery();
        }
        var otherUser = new AccountStore(folder.Path);
        var error = await Assert.ThrowsAsync<RamException>(() => otherUser.OpenAsync());
        Assert.Equal(ErrorCode.StorageUnavailable, error.Code);
        Assert.True(File.Exists(folder.DatabasePath));
        Assert.Empty(Directory.GetDirectories(folder.Path, "damaged-*"));
        await otherUser.DisposeAsync();
        await store.DisposeAsync();
    }

    [Fact]
    public async Task RepeatedOpenUsesTheDailyBackupSchedule()
    {
        using var folder = new TempFolder();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero));
        await using var store = new AccountStore(folder.Path, time);
        await store.OpenAsync();
        var account = NewAccount("täglich");
        await store.SaveAccountsAsync(new List<(Account Account, AccountSecrets? Secrets)> { (account, CompleteSecrets()) });
        await store.OpenAsync();
        Assert.Single(Directory.GetFiles(Path.Combine(folder.Path, "backups"), "accounts-*.db"));
        time.Advance(TimeSpan.FromDays(1));
        await store.OpenAsync();
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder.Path, "backups"), "accounts-*.db").Length);
    }

    [Fact]
    public async Task ExportAddsRambackupExtensionWhenMissing()
    {
        using var folder = new TempFolder();
        await using var store = new AccountStore(folder.Path);
        await store.OpenAsync();
        var path = Path.Combine(folder.Path, "backup-without-extension");
        await store.ExportBackupAsync(path, "password");
        Assert.True(File.Exists(path + ".rambackup"));
    }

    private static Account CompleteAccount() => new()
    {
        Id = Guid.Parse("12345678-1234-4321-8765-123456789abc"),
        Username = "Müller_\"Test\", ÄÖÜ",
        Alias = "Alias, mit \"Anführungszeichen\"",
        Notes = "Notiz mit Umlauten ÄÖÜ und Komma,",
        GroupId = Guid.Parse("22222222-2222-4222-8222-222222222222"),
        RobloxUserId = 123456789,
        DisplayName = "Anzeige Name",
        AvatarUrl = "https://example.invalid/avatar.png",
        HasPassword = true,
        HasSession = true,
        SessionExpired = true,
        SortOrder = 7,
        CreatedAt = new DateTimeOffset(2024, 2, 3, 4, 5, 6, TimeSpan.FromHours(2)),
        LastLaunchedAt = new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero),
        LastValidatedAt = new DateTimeOffset(2025, 4, 5, 6, 7, 8, TimeSpan.Zero),
        BrowserTrackerId = 1234567890123,
        DefaultTarget = new LaunchTarget
        {
            Kind = LaunchTargetKind.PrivateServer,
            PlaceId = 123456,
            JobId = "job-id",
            LinkCode = "link-code",
            ShareCode = "share-code",
            FollowUserId = 42,
            DisplayName = "Ziel",
        },
    };

    private static AccountSecrets CompleteSecrets() => new()
    {
        Password = "00123456789012345678901234567890",
        Session = "Sitzungscookie_ÄÖÜ_\"Wert\",123",
        G2GCodeId = "g2g-id",
        CharacterId = "character-id",
        SecretQuestion = "Geheime Frage?",
        SecretAnswer = "Antwort, mit Komma",
        FirstName = "Vorname",
        LastName = "Nachname",
        Country = "Deutschland",
        DateOfBirth = "01.02.2000",
        Email = "invented@example.invalid",
        EmailPassword = "E-Mail-Passwort",
        AdditionalNote = "Zusätzliche Notiz",
    };

    private static Account NewAccount(string username) => new()
    {
        Username = username,
        Alias = "Alias",
        Notes = "Notiz",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static void AssertExportHasNoSessions(string path, string password, string cookie)
    {
        using var envelope = JsonDocument.Parse(File.ReadAllText(path));
        var root = envelope.RootElement;
        var salt = Convert.FromBase64String(root.GetProperty("salt").GetString()!);
        var blob = Convert.FromBase64String(root.GetProperty("data").GetString()!);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, root.GetProperty("iterations").GetInt32(), HashAlgorithmName.SHA256, 32);
        Assert.Equal(1, blob[0]);
        var nonce = blob.AsSpan(1, 12).ToArray();
        var tag = blob.AsSpan(13, 16).ToArray();
        var ciphertext = blob.AsSpan(29).ToArray();
        var plaintext = new byte[ciphertext.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes("ram-backup"));
        var json = Encoding.UTF8.GetString(plaintext);
        Assert.DoesNotContain(cookie, json);
        using var payload = JsonDocument.Parse(json);
        foreach (var item in payload.RootElement.GetProperty("accounts").EnumerateArray())
        {
            Assert.Equal("", item.GetProperty("secrets").GetProperty("session").GetString());
            Assert.False(item.GetProperty("account").GetProperty("hasSession").GetBoolean());
        }
    }

    private static SqliteConnection OpenConnection(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void SwapRows(string path, Guid first, Guid second)
    {
        using var connection = OpenConnection(path);
        byte[] firstMeta, firstSecrets, secondMeta, secondSecrets;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT meta, secrets FROM accounts WHERE id = $id";
            command.Parameters.AddWithValue("$id", first.ToString());
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            firstMeta = (byte[])reader.GetValue(0);
            firstSecrets = (byte[])reader.GetValue(1);
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT meta, secrets FROM accounts WHERE id = $id";
            command.Parameters.AddWithValue("$id", second.ToString());
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            secondMeta = (byte[])reader.GetValue(0);
            secondSecrets = (byte[])reader.GetValue(1);
        }
        WriteRow(connection, first, secondMeta, secondSecrets);
        WriteRow(connection, second, firstMeta, firstSecrets);
    }

    private static void WriteRow(SqliteConnection connection, Guid id, byte[] meta, byte[] secrets)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE accounts SET meta = $meta, secrets = $secrets WHERE id = $id";
        command.Parameters.AddWithValue("$meta", meta);
        command.Parameters.AddWithValue("$secrets", secrets);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }

    private static void AssertPlaintextAbsent(string folder, params string[] values)
    {
        var files = new List<string> { Path.Combine(folder, "accounts.db"), Path.Combine(folder, "accounts.db-wal") };
        var backups = Path.Combine(folder, "backups");
        if (Directory.Exists(backups)) files.AddRange(Directory.GetFiles(backups, "*.db", SearchOption.AllDirectories));
        foreach (var file in files.Where(File.Exists))
        {
            byte[] bytes;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                bytes = memory.ToArray();
            }
            foreach (var value in values)
            {
                Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(value)), $"Plaintext found in {file}.");
                Assert.False(Contains(bytes, Encoding.Unicode.GetBytes(value)), $"UTF-16 plaintext found in {file}.");
            }
        }
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return false;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] == needle[j]) continue;
                match = false;
                break;
            }
            if (match) return true;
        }
        return false;
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opencode", "ram-storage-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public string DatabasePath => System.IO.Path.Combine(Path, "accounts.db");

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }
}
