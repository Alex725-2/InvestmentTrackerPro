using InvestmentTracker.Server.Data;
using InvestmentTracker.Server.Models;
using InvestmentTracker.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InvestmentTracker.Server.Tests;

[CollectionDefinition("Backup environment", DisableParallelization = true)]
public sealed class BackupEnvironmentCollection;

[Collection("Backup environment")]
public sealed class BackupServiceTests : IDisposable
{
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();
    private readonly string? _originalEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "InvestmentTracker-backup-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _provider;
    private readonly SaveFailureInterceptor _interceptor = new();
    private readonly BackupService _service;
    private string BackupFolder => Path.Combine(_directory, "app-data", "backups");

    public BackupServiceTests()
    {
        Directory.CreateDirectory(BackupFolder);
        Directory.SetCurrentDirectory(_directory);
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        _connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options
            .UseSqlite(_connection).AddInterceptors(_interceptor));
        _provider = services.BuildServiceProvider();
        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreated();
        _service = new BackupService(_provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackupService>.Instance);
    }

    [Fact]
    public async Task CreateBackup_RotatesRegisteredCopies_AndPreservesOtherFiles()
    {
        await AddOldBackupAsync("backup_20260101000000.db");
        await AddOldBackupAsync("backup_20260102000000.db");
        await AddOldBackupAsync("backup_20260103000000.db");
        File.Delete(Path.Combine(BackupFolder, "backup_20260103000000.db"));
        var source = Path.Combine(_directory, "investmenttracker-dev.db");
        await File.WriteAllTextAsync(source, "synthetic database contents");
        var protectedNames = new[] { "investmenttracker-dev.db", "investmenttracker-dev.db-wal", "investmenttracker-dev.db-shm", "backup_20260101000000.db-wal", "notes.txt" };
        foreach (var name in protectedNames)
            await File.WriteAllTextAsync(Path.Combine(BackupFolder, name), "keep");

        var first = await _service.CreateBackupAsync();
        var second = await _service.CreateBackupAsync();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.FileName, second.FileName);
        var retained = Assert.Single(await _service.GetBackupsAsync());
        Assert.Equal(second.Id, retained.Id);
        Assert.Equal("synthetic database contents", await File.ReadAllTextAsync(Path.Combine(BackupFolder, retained.FileName)));
        Assert.False(File.Exists(Path.Combine(BackupFolder, first.FileName)));
        Assert.False(File.Exists(Path.Combine(BackupFolder, "backup_20260101000000.db")));
        Assert.False(File.Exists(Path.Combine(BackupFolder, "backup_20260102000000.db")));
        Assert.Equal("synthetic database contents", await File.ReadAllTextAsync(source));
        foreach (var name in protectedNames)
            Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(BackupFolder, name)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("copy")]
    [InlineData("save")]
    public async Task CreateBackup_WhenCreationFails_PreservesPreviousBackup(string failure)
    {
        const string oldName = "backup_20260101000000.db";
        await AddOldBackupAsync(oldName);
        if (failure != "missing")
            await File.WriteAllTextAsync(Path.Combine(_directory, "investmenttracker-dev.db"), "synthetic data");
        _interceptor.Fail = failure == "save";
        using var lockedSource = failure == "copy"
            ? new FileStream(Path.Combine(_directory, "investmenttracker-dev.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            : null;

        if (failure == "missing")
            Assert.Null(await _service.CreateBackupAsync());
        else
            await Assert.ThrowsAnyAsync<Exception>(() => _service.CreateBackupAsync());

        Assert.Equal(oldName, Assert.Single(await _service.GetBackupsAsync()).FileName);
        Assert.Equal("old backup", await File.ReadAllTextAsync(Path.Combine(BackupFolder, oldName)));
    }

    [Theory]
    [InlineData("../investmenttracker-dev.db")]
    [InlineData("investmenttracker-dev.db")]
    [InlineData("backup_20260101000000.db-wal")]
    [InlineData("backup_20260101000000.db-shm")]
    public async Task DeleteBackup_RejectsFilesOtherThanBackups(string name)
    {
        var id = await AddOldBackupAsync(name);

        Assert.False(await _service.DeleteBackupAsync(id));

        Assert.Single(await _service.GetBackupsAsync());
        Assert.Equal("old backup", await File.ReadAllTextAsync(Path.Combine(BackupFolder, name)));
    }

    private async Task<int> AddOldBackupAsync(string name)
    {
        await File.WriteAllTextAsync(Path.Combine(BackupFolder, name), "old backup");
        using var scope = _provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var backup = new DbBackup { FileName = name, CreatedAt = DateTime.UtcNow.AddDays(-1), SizeBytes = 10 };
        context.DbBackups.Add(backup);
        await context.SaveChangesAsync();
        return backup.Id;
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
        Directory.SetCurrentDirectory(_originalDirectory);
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", _originalEnvironment);
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class SaveFailureInterceptor : SaveChangesInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new InvalidOperationException("Simulated backup registration failure");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
