using System.Diagnostics;
using System.Text.Json;
using OrdersApi.Services;
using Xunit;

namespace OrdersApi.Tests;

public class SourceWatchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _scriptPath;

    public SourceWatchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"source-watch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _scriptPath = Path.Combine(ResolveRepoRoot(), "scripts", "watch.py");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private (int ExitCode, string Stdout) RunWatch(string lockPath, string watchDir, string date, string? fixturesMap = null)
    {
        var args = $"\"{_scriptPath}\" --lock \"{lockPath}\" --watch-dir \"{watchDir}\" --date \"{date}\" --timeout 2";
        if (!string.IsNullOrEmpty(fixturesMap))
            args += $" --fixtures-map \"{fixturesMap}\"";

        var psi = new ProcessStartInfo("python3", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout);
    }

    [Fact]
    public void WatchScript_UnchangedFixture_WritesNoDatedFile()
    {
        var htmlFile = Path.Combine(_tempDir, "source.html");
        File.WriteAllText(htmlFile, "<html><body><p>Standard rate is 15 percent</p></body></html>");
        var lockFile = Path.Combine(_tempDir, "sources.lock.json");
        var url = "https://example.invalid/tax";
        File.WriteAllText(lockFile, JsonSerializer.Serialize(new { nz = new[] { new { id = "NZ-RATE", url } } }));
        var mapFile = Path.Combine(_tempDir, "map.json");
        File.WriteAllText(mapFile, JsonSerializer.Serialize(new Dictionary<string, string> { [url] = htmlFile }));
        var watchDir = Path.Combine(_tempDir, "watch");

        var first = RunWatch(lockFile, watchDir, "2026-12-18", mapFile);
        Assert.Equal(0, first.ExitCode);
        var second = RunWatch(lockFile, watchDir, "2026-12-19", mapFile);
        Assert.Equal(0, second.ExitCode);

        var nzDir = Path.Combine(watchDir, "nz");
        Assert.False(Directory.Exists(nzDir) && Directory.GetFiles(nzDir, "*.json").Length > 0);
    }

    [Fact]
    public void WatchScript_ChangedByOneLine_WritesExactlyOneDatedFile()
    {
        var htmlFile = Path.Combine(_tempDir, "source.html");
        File.WriteAllText(htmlFile, "<html><body><p>Standard rate is 15 percent</p></body></html>");
        var lockFile = Path.Combine(_tempDir, "sources.lock.json");
        var url = "https://example.invalid/tax";
        File.WriteAllText(lockFile, JsonSerializer.Serialize(new { nz = new[] { new { id = "NZ-RATE", url } } }));
        var mapFile = Path.Combine(_tempDir, "map.json");
        File.WriteAllText(mapFile, JsonSerializer.Serialize(new Dictionary<string, string> { [url] = htmlFile }));
        var watchDir = Path.Combine(_tempDir, "watch");

        Assert.Equal(0, RunWatch(lockFile, watchDir, "2026-12-18", mapFile).ExitCode);
        File.WriteAllText(htmlFile, "<html><body><p>Standard rate is 16 percent</p></body></html>");
        var changedRun = RunWatch(lockFile, watchDir, "2026-12-19", mapFile);
        Assert.Equal(0, changedRun.ExitCode);

        var files = Directory.GetFiles(Path.Combine(watchDir, "nz"), "*.json");
        Assert.Single(files);
        Assert.EndsWith("2026-12-19.json", files[0]);
        var latest = JsonDocument.Parse(File.ReadAllText(Path.Combine(watchDir, "latest.json")));
        Assert.Equal("2026-12-19", latest.RootElement.GetProperty("countries").GetProperty("nz").GetProperty("last_changed").GetString());
    }

    [Fact]
    public void WatchScript_UnreachableSource_ExitsZeroAndRecordsError()
    {
        var lockFile = Path.Combine(_tempDir, "sources.lock.json");
        File.WriteAllText(lockFile, JsonSerializer.Serialize(new { nz = new[] { new { id = "NZ-BAD", url = "file:///nonexistent/source.html" } } }));
        var watchDir = Path.Combine(_tempDir, "watch");

        var res = RunWatch(lockFile, watchDir, "2026-12-19");
        Assert.Equal(0, res.ExitCode);
        using var summary = JsonDocument.Parse(res.Stdout);
        Assert.Single(summary.RootElement.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public void SourceWatchService_WarnsWhenRulesOlderThanLatestChange()
    {
        var latestPath = Path.Combine(_tempDir, "latest.json");
        File.WriteAllText(latestPath, JsonSerializer.Serialize(new { countries = new { nz = new { last_changed = "2099-01-01", changed_id = "NZ-IRD-GST-STANDARD-RATE" } } }));
        var svc = new SourceWatchService(watchLatestPath: latestPath);

        var warning = svc.CheckFreshness(new RuleWatchSettings("nz", null));
        Assert.NotNull(warning);
        Assert.Contains("older than source change", warning!.Message);
        Assert.Equal(TimeZoneInfo.Local.Id, warning.TimeZoneId);
    }

    [Fact]
    public void SourceWatchService_ReturnsNullWhenRulesAreCurrent()
    {
        var latestPath = Path.Combine(_tempDir, "latest.json");
        File.WriteAllText(latestPath, JsonSerializer.Serialize(new { countries = new { nz = new { last_changed = "2020-01-01", changed_id = "NZ-IRD-GST-STANDARD-RATE" } } }));
        var svc = new SourceWatchService(watchLatestPath: latestPath);

        Assert.Null(svc.CheckFreshness(new RuleWatchSettings("nz", "UTC")));
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "sources.lock.json")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
