using SteamRip.Core.Catalog;
using SteamRip.Core.Data;
using SteamRip.Core.Updates;

namespace SteamRip.Core.Tests;

public class InstallRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "sr-recover-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _dbPath;

    public InstallRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "t.db");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // temp cleanup is best effort
        }
    }

    [Fact]
    public void Stuck_downloading_with_an_existing_install_becomes_installed()
    {
        using var db = Seed(InstallState.Downloading, version: "Build 1", dirExists: true);
        var n = UpdateService.RecoverInterruptedInstalls(db, _root);
        Assert.Equal(1, n);
        Assert.Equal(InstallState.Installed, db.GetInstall(1)!.State);
    }

    [Fact]
    public void Stuck_first_install_with_no_files_is_removed()
    {
        using var db = Seed(InstallState.Queued, version: null, dirExists: false);
        var n = UpdateService.RecoverInterruptedInstalls(db, _root);
        Assert.Equal(1, n);
        Assert.Null(db.GetInstall(1));
    }

    [Fact]
    public void Installed_rows_are_left_alone()
    {
        using var db = Seed(InstallState.Installed, version: "Build 1", dirExists: true);
        Assert.Equal(0, UpdateService.RecoverInterruptedInstalls(db, _root));
        Assert.Equal(InstallState.Installed, db.GetInstall(1)!.State);
    }

    private Database Seed(InstallState state, string? version, bool dirExists)
    {
        var db = new Database(_dbPath);
        db.UpsertPosts([
            new CatalogPost(
                1,
                "g",
                "https://steamrip.com/g/",
                "G Free Download",
                "G",
                null,
                null,
                null,
                DateTime.UtcNow,
                DateTime.UtcNow,
                null,
                []
            ),
        ]);
        if (dirExists)
            Directory.CreateDirectory(Path.Combine(_root, "g"));
        db.UpsertInstall(
            new InstalledGame(1, "g", "G", version, "", DateTime.UtcNow, true, state, null)
        );
        return db;
    }
}
