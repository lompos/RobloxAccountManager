using Microsoft.Data.Sqlite;
using Ram.Core;

namespace Ram.Storage.Tests;

/// <summary>Cases in which users would lose access or protection. Invented data only.</summary>
public sealed class ReviewTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ram-store-").FullName;
    private string Database => Path.Combine(_folder, "accounts.db");
    private string Backups => Path.Combine(_folder, "backups");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    private async Task<AccountStore> OpenAsync()
    {
        var store = new AccountStore(_folder);
        await store.OpenAsync();
        return store;
    }

    private async Task<Account> SeedWithBackupAsync()
    {
        var account = new Account { Username = "invented_one" };
        await using (var store = await OpenAsync())
            await store.SaveAccountsAsync([(account, new AccountSecrets { Password = "invented-pw", Session = "invented-session" })]);
        await using (await OpenAsync()) { } // The daily backup is written on opening.
        Assert.Single(Directory.GetFiles(Backups, "accounts-*.db"));
        return account;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Vanished_or_emptied_database_is_restored(bool delete)
    {
        var account = await SeedWithBackupAsync();
        if (delete) File.Delete(Database);
        else File.WriteAllBytes(Database, []);

        await using var store = await OpenAsync();
        Assert.Equal(account.Id, Assert.Single(await store.LoadAccountsAsync()).Id);
        Assert.NotNull(store.RecoveryNotice);
    }

    [Fact]
    public async Task App_can_start_again_after_damage_without_backup()
    {
        await using (await OpenAsync()) { }
        File.WriteAllBytes(Database, [1, 2, 3]);
        await using (var store = await OpenAsync())
            await store.SaveAccountAsync(new Account { Username = "invented_new" });
        await using var again = await OpenAsync();
        Assert.Single(await again.LoadAccountsAsync());
        Assert.Null(again.RecoveryNotice);
    }

    [Fact]
    public async Task Failing_daily_backup_does_not_block_the_start()
    {
        await using (var store = await OpenAsync())
            await store.SaveAccountAsync(new Account { Username = "invented_one" });
        File.WriteAllText(Backups, "a file where the folder should be");
        await using var again = await OpenAsync();
        Assert.Single(await again.LoadAccountsAsync());
        Assert.Contains("Sicherung", again.RecoveryNotice);
    }

    [Fact]
    public async Task Master_password_also_protects_existing_backups()
    {
        var account = await SeedWithBackupAsync();
        await using (var store = await OpenAsync())
        {
            await store.ChangeMasterPasswordAsync(null, "invented-master");
            Assert.Null(store.RecoveryNotice);
        }
        File.WriteAllBytes(Database, [1, 2, 3]);

        await using var restored = await OpenAsync();
        Assert.Equal(VaultState.Locked, restored.State);
        Assert.False(await restored.UnlockAsync("wrong"));
        Assert.True(await restored.UnlockAsync("invented-master"));
        Assert.Equal("invented-pw", (await restored.GetSecretsAsync(account.Id)).Password);
    }

    [Fact]
    public async Task Backups_of_an_earlier_database_keep_their_own_key()
    {
        var account = await SeedWithBackupAsync();
        var old = Directory.GetFiles(Backups).Single();
        var parked = Path.Combine(_folder, "parked.db");
        File.Move(old, parked);
        File.Delete(Database);
        await using (var store = await OpenAsync())
        {
            File.Move(parked, old);
            await store.ChangeMasterPasswordAsync(null, "invented-master");
        }
        File.WriteAllBytes(Database, [1, 2, 3]);
        await using var restored = await OpenAsync();
        Assert.Equal("invented-pw", (await restored.GetSecretsAsync(account.Id)).Password);
    }

    [Fact]
    public async Task Outdated_copy_cannot_reset_the_flags()
    {
        await using var store = await OpenAsync();
        var account = new Account { Username = "invented_one" };
        await store.SaveAccountsAsync([(account, new AccountSecrets { Password = "invented-pw" })]);
        await store.UpdateSecretsAsync(account.Id, s => s.Session = "invented-session");
        account.HasPassword = account.HasSession = false;
        await store.SaveAccountAsync(account);
        var loaded = Assert.Single(await store.LoadAccountsAsync());
        Assert.True(loaded.HasPassword && loaded.HasSession);
        Assert.True(account.HasSession);
    }

    [Fact]
    public async Task Damaged_settings_are_reset_and_accounts_stay()
    {
        await using (var store = await OpenAsync())
        {
            await store.SaveAccountAsync(new Account { Username = "invented_one" });
            await store.SaveDocumentAsync(DocumentKeys.Settings, new AppSettings());
        }
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE documents SET value = x'010203'";
            command.ExecuteNonQuery();
        }
        await using var again = await OpenAsync();
        Assert.Null(await again.LoadDocumentAsync<AppSettings>(DocumentKeys.Settings));
        Assert.NotNull(again.RecoveryNotice);
        Assert.Single(await again.LoadAccountsAsync());
        await again.SaveDocumentAsync(DocumentKeys.Settings, new AppSettings { LaunchDelaySeconds = 9 });
        Assert.Equal(9, (await again.LoadDocumentAsync<AppSettings>(DocumentKeys.Settings))!.LaunchDelaySeconds);
    }
}