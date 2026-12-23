using System.Diagnostics;
using System.Text.Json;
using EhGezly.Api.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EhGezly.Tests;

/// <summary>
/// Round 3 Task B: exercises scripts\db-tool.mjs (node:sqlite online backup, verification and
/// disposable restore test) against real file-backed SQLite databases created by the test kit.
/// </summary>
public class BackupToolTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string Tool = Path.Combine(RepoRoot, "scripts", "db-tool.mjs");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "db-tool.mjs"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("repo root (scripts/db-tool.mjs) not found above test output dir");
    }

    private sealed record ToolResult(int ExitCode, JsonElement Json, string Raw);

    private static ToolResult RunTool(params string[] args) => RunToolEnv(null, args);

    private static ToolResult RunToolEnv(string? passphrase, params string[] args)
    {
        var psi = new ProcessStartInfo("node") // Node >= 22.5 required (24 LTS recommended)
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (passphrase is not null) psi.Environment["EHGEZLY_BACKUP_PASSPHRASE"] = passphrase;
        psi.ArgumentList.Add(Tool);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // Drain both pipes concurrently: sequential reads can deadlock on a full pipe buffer.
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new InvalidOperationException("db-tool did not exit within 30s");
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim()
            ?? throw new InvalidOperationException($"no output from db-tool: {stderr}");
        return new ToolResult(p.ExitCode, JsonDocument.Parse(line).RootElement.Clone(), line);
    }

    [Fact]
    public async Task OnlineBackup_IncludesCommittedWalResidentData_AndRestoresVerifiably()
    {
        using var t = new FileTestDb();
        // Hold a second connection open so the committed marker stays in the WAL (not checkpointed).
        await using var keepOpen = new SqliteConnection($"Data Source={t.Path}");
        await keepOpen.OpenAsync();
        await using (var cmd = keepOpen.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_autocheckpoint=0";
            await cmd.ExecuteNonQueryAsync();
        }

        var marker = $"wal-marker-{Guid.NewGuid():N}";
        await using (var db = t.NewContext())
        {
            db.ContactMessages.Add(new ContactMessage
            {
                FullName = marker, Email = "marker@example.test", Subject = "s", Message = "m"
            });
            await db.SaveChangesAsync();
        }
        Assert.True(File.Exists(t.Path + "-wal") && new FileInfo(t.Path + "-wal").Length > 0);

        var backup = Path.Combine(Path.GetTempPath(), $"ehgezly-bk-{Guid.NewGuid():N}.db");
        try
        {
            var bk = RunTool("backup", t.Path, backup);
            Assert.True(bk.ExitCode == 0, bk.Raw);
            Assert.True(bk.Json.GetProperty("ok").GetBoolean());
            Assert.Equal("ok", bk.Json.GetProperty("integrity").GetString());
            Assert.Equal(0, bk.Json.GetProperty("foreignKeyViolations").GetInt32());
            Assert.Equal(0, bk.Json.GetProperty("missingTriggers").GetArrayLength());
            Assert.Equal(64, bk.Json.GetProperty("sha256").GetString()!.Length);

            // The published backup is self-contained: the WAL-resident marker is in it.
            await using var check = new SqliteConnection($"Data Source={backup};Mode=ReadOnly");
            await check.OpenAsync();
            await using var count = check.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM ContactMessages WHERE FullName = $m";
            count.Parameters.AddWithValue("$m", marker);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);

            // Restore test on a disposable copy passes and proves the overlap trigger still works.
            var restore = RunTool("restore-test", backup, "--sha256", bk.Json.GetProperty("sha256").GetString()!);
            Assert.True(restore.ExitCode == 0, restore.Raw);
            Assert.True(restore.Json.GetProperty("ok").GetBoolean());
            Assert.True(restore.Json.GetProperty("checksumMatched").GetBoolean());
            Assert.True(restore.Json.GetProperty("cleanedUp").GetBoolean());
            Assert.True(restore.Json.GetProperty("disposableWrite").GetProperty("inserted").GetBoolean());
            Assert.True(restore.Json.GetProperty("disposableWrite").GetProperty("overlapRejected").GetBoolean());
            Assert.True(restore.Json.GetProperty("disposableWrite").GetProperty("rejectedByTrigger").GetBoolean());
            Assert.True(restore.Json.GetProperty("triggersOk").GetBoolean());
            Assert.True(restore.Json.GetProperty("indexesOk").GetBoolean());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm", ".partial" })
                try { File.Delete(backup + suffix); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task CorruptedAndTruncatedBackups_AreRejected()
    {
        using var t = new FileTestDb();
        await using (var db = t.NewContext())
        {
            db.ContactMessages.Add(new ContactMessage { FullName = "x", Email = "x@example.test", Subject = "s", Message = "m" });
            await db.SaveChangesAsync();
        }
        var backup = Path.Combine(Path.GetTempPath(), $"ehgezly-bk-{Guid.NewGuid():N}.db");
        try
        {
            var bk = RunTool("backup", t.Path, backup);
            Assert.True(bk.ExitCode == 0, bk.Raw);
            var sha = bk.Json.GetProperty("sha256").GetString()!;

            // Checksum mismatch (good-looking file, wrong expected hash) is rejected by restore-test.
            var badSha = RunTool("restore-test", backup, "--sha256", new string('0', 64));
            Assert.Equal(1, badSha.ExitCode);
            Assert.False(badSha.Json.GetProperty("ok").GetBoolean());
            Assert.Equal("checksum_mismatch", badSha.Json.GetProperty("error").GetString());

            // Truncated copy: integrity check fails, verify and restore-test both reject.
            var truncated = backup + ".truncated.db";
            var bytes = await File.ReadAllBytesAsync(backup);
            await File.WriteAllBytesAsync(truncated, bytes[..(bytes.Length / 4)]);
            var v = RunTool("verify", truncated);
            Assert.Equal(1, v.ExitCode);
            Assert.False(v.Json.GetProperty("ok").GetBoolean());
            // Checksum is required: omitting it is an explicit failure, not a silent pass.
            var noSha = RunTool("restore-test", backup);
            Assert.Equal(1, noSha.ExitCode);
            Assert.Equal("checksum_required", noSha.Json.GetProperty("error").GetString());
            var r = RunTool("restore-test", truncated, "--sha256",
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    await File.ReadAllBytesAsync(truncated))).ToLowerInvariant());
            Assert.Equal(1, r.ExitCode);
            Assert.False(r.Json.GetProperty("ok").GetBoolean());
            Assert.False(r.Json.GetProperty("tablesOk").GetBoolean());
            Assert.True(r.Json.GetProperty("cleanedUp").GetBoolean());
            File.Delete(truncated);

            // Garbage copy: rejected as not a database.
            var garbage = backup + ".garbage.db";
            await File.WriteAllTextAsync(garbage, new string('x', 8192));
            var g = RunTool("verify", garbage);
            Assert.Equal(1, g.ExitCode);
            Assert.False(g.Json.GetProperty("ok").GetBoolean());
            File.Delete(garbage);
            Assert.NotEqual(badSha.Raw, sha);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm", ".partial" })
                try { File.Delete(backup + suffix); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void EncryptedBackup_RoundTrips_AndWrongPassphraseFails()
    {
        using var t = new FileTestDb();
        var backup = Path.Combine(Path.GetTempPath(), $"ehgezly-bk-{Guid.NewGuid():N}.db.enc");
        try
        {
            var bk = RunToolEnv("test-passphrase-for-backup-encryption", "backup", t.Path, backup, "--encrypt");
            Assert.True(bk.ExitCode == 0, bk.Raw);
            Assert.True(bk.Json.GetProperty("ok").GetBoolean());
            Assert.True(bk.Json.GetProperty("encrypted").GetBoolean());
            var sha = bk.Json.GetProperty("sha256").GetString()!;
            // Ciphertext must not contain the SQLite header.
            var head = File.ReadAllBytes(backup).Take(16).ToArray();
            Assert.NotEqual("SQLite format 3\0", System.Text.Encoding.ASCII.GetString(head));

            var verify = RunToolEnv("test-passphrase-for-backup-encryption", "verify", backup, "--sha256", sha);
            Assert.True(verify.ExitCode == 0, verify.Raw);
            Assert.True(verify.Json.GetProperty("ok").GetBoolean());

            var restore = RunToolEnv("test-passphrase-for-backup-encryption",
                "restore-test", backup, "--sha256", sha);
            Assert.True(restore.ExitCode == 0, restore.Raw);
            Assert.True(restore.Json.GetProperty("ok").GetBoolean());
            Assert.True(restore.Json.GetProperty("encrypted").GetBoolean());

            var wrong = RunToolEnv("wrong-passphrase", "verify", backup, "--sha256", sha);
            Assert.Equal(1, wrong.ExitCode);
            Assert.False(wrong.Json.GetProperty("ok").GetBoolean());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(backup); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void MissingSource_FailsClearly_WithoutCreatingDestination()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ehgezly-bk-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var source = Path.Combine(dir, "nope.db");
            var dest = Path.Combine(dir, "out.db");
            var r = RunTool("backup", source, dest);
            Assert.Equal(1, r.ExitCode);
            Assert.False(r.Json.GetProperty("ok").GetBoolean());
            Assert.Equal("source_missing", r.Json.GetProperty("error").GetString());
            Assert.False(File.Exists(source));       // never creates an empty source
            Assert.False(File.Exists(dest));         // never publishes anything
            Assert.Empty(Directory.GetFiles(dir));   // no partial files left behind
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }
}
