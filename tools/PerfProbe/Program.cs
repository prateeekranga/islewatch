using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Islewatch.Core.Contracts;
using Islewatch.Core.Notes;
using Islewatch.Core.Search;
using Islewatch.Core.SmartCopy;
using Islewatch.Core.State;
using Islewatch.Storage;
using Islewatch.Storage.Repositories;

// PerfProbe: automated performance gate harness implementing PRD §12 & §13.1
// Measures PERF-1 (state/command transition), PERF-2 (local search), PERF-5 (RAM),
// PERF-9 (new note creation), 5,000-note FTS5 search, and CPY-1 (Smart Copy latency).

var tempDir = Path.Combine(Path.GetTempPath(), $"islewatch-perfprobe-{Guid.NewGuid():N}");
Directory.CreateDirectory(tempDir);

try
{
    var results = new List<PerfMetric>();

    // 1. PERF-1: 200 shortcut-to-Command state transitions (target p95 < 50 ms)
    var sm = new IslandStateMachine();
    var p1Samples = new List<double>(200);
    for (int i = 0; i < 200; i++)
    {
        var sw = Stopwatch.StartNew();
        sm.OnMainShortcutPressed();
        sm.SetCommandContentHeight(260);
        sw.Stop();
        p1Samples.Add(sw.Elapsed.TotalMilliseconds);
        sm.OnEscapePressed(false);
    }
    results.Add(Evaluate("PERF-1", "Shortcut -> Command state transition (200x p95)", Percentile(p1Samples, 95), 50.0, "ms"));

    // 2. PERF-2: Keystroke -> ranked local search across 500 apps/settings/calc (target p95 < 30 ms)
    var syntheticCatalog = Enumerable.Range(0, 500)
        .Select(i => new SearchHit($"app:{i}", i == 42 ? "Excel" : $"Workspace App {i}", "Application", SearchHitKind.Application, $"app{i}.exe"))
        .ToList();
    string[] queries = ["exc", "work", "15% of 2400", "app 4", "72 F in C", "10 min tea", "excel", "workspace 99"];
    var p2Samples = new List<double>(200);
    for (int i = 0; i < 200; i++)
    {
        var q = queries[i % queries.Length];
        var sw = Stopwatch.StartNew();
        _ = OfflineCalculator.TryEvaluate(q);
        _ = SearchRanker.Rank(q, syntheticCatalog);
        sw.Stop();
        p2Samples.Add(sw.Elapsed.TotalMilliseconds);
    }
    results.Add(Evaluate("PERF-2", "Keystroke -> local search ranking (200x p95)", Percentile(p2Samples, 95), 30.0, "ms"));

    // 3. CPY-1: Smart Copy classification latency (target p95 < 150 ms)
    var smartCopy = new SmartCopyEngine();
    string[] snippets =
    [
        "https://example.com/blog?id=1&utm_source=x",
        "System.InvalidOperationException: Failed at Foo.Bar()\n  at App.Main()",
        "Col1\tCol2\tCol3\nA\tB\tC\nD\tE\tF",
        "123 Main Street, Seattle, WA 98101",
        "$1,299.99",
        "2026-12-27 15:00"
    ];
    var cpySamples = new List<double>(200);
    for (int i = 0; i < 200; i++)
    {
        var sw = Stopwatch.StartNew();
        _ = smartCopy.Evaluate(snippets[i % snippets.Length], CultureInfo.InvariantCulture);
        sw.Stop();
        cpySamples.Add(sw.Elapsed.TotalMilliseconds);
    }
    results.Add(Evaluate("CPY-1", "Smart Copy local classification (200x p95)", Percentile(cpySamples, 95), 150.0, "ms"));

    // 4. PERF-9: New note ready/persisted in SQLite WAL + FTS5 (100 notes, target p95 < 100 ms)
    using var db = new IslandDatabase(tempDir);
    await db.InitializeAsync();
    var noteRepo = new NoteRepository(db);
    var p9Samples = new List<double>(100);
    var now = DateTimeOffset.UtcNow;

    for (int i = 0; i < 100; i++)
    {
        var sw = Stopwatch.StartNew();
        await noteRepo.UpsertAsync(new NoteRecord(
            $"perf-{i}", NoteType.Text, $"Quick Note {i}", $"Body content {i}",
            null, null, null, null, null, new NoteStyle(), null, null, null,
            false, now, now, null, ["perf"]));
        sw.Stop();
        p9Samples.Add(sw.Elapsed.TotalMilliseconds);
    }
    results.Add(Evaluate("PERF-9", "New note create & WAL+FTS5 commit (100x p95)", Percentile(p9Samples, 95), 100.0, "ms"));

    // 5. NOTE-6 scale: 5,000-note FTS5 query latency (target < 50 ms)
    var nowStr = now.ToString("O");
    await db.RunWriteAsync(async (conn, tx) =>
    {
        for (int i = 0; i < 5000; i++)
        {
            var id = $"s-{i}";
            var t = i == 3999 ? "Hyperdrive Calibration Manual" : $"Reference Note {i}";
            var b = i == 3999 ? "Contains flux capacitor benchmark needle42" : $"Standard indexed note body {i}";
            await using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "INSERT INTO note(id,type,title,body,style_json,is_template,created_utc,updated_utc) VALUES($id,'text',$t,$b,'{}',0,$ts,$ts);";
                c.Parameters.AddWithValue("$id", id); c.Parameters.AddWithValue("$t", t); c.Parameters.AddWithValue("$b", b); c.Parameters.AddWithValue("$ts", nowStr);
                await c.ExecuteNonQueryAsync();
            }
            await using (var f = conn.CreateCommand())
            {
                f.Transaction = tx;
                f.CommandText = "INSERT INTO note_search(title,body,thoughts,source_title,note_id) VALUES($t,$b,'','',$id);";
                f.Parameters.AddWithValue("$t", t); f.Parameters.AddWithValue("$b", b); f.Parameters.AddWithValue("$id", id);
                await f.ExecuteNonQueryAsync();
            }
        }
    });
    _ = await noteRepo.SearchAsync("Reference");
    var ftsSamples = new List<double>(25);
    for (int i = 0; i < 25; i++)
    {
        var sw = Stopwatch.StartNew();
        _ = await noteRepo.SearchAsync("flux needle42");
        sw.Stop();
        ftsSamples.Add(sw.Elapsed.TotalMilliseconds);
    }
    results.Add(Evaluate("NOTE-6", "5,000-note FTS5 query (25x p95)", Percentile(ftsSamples, 95), 50.0, "ms"));

    // 6. PERF-5: Private memory working set snapshot (target < 100 MB)
    GC.Collect();
    GC.WaitForPendingFinalizers();
    var workingSetMb = Process.GetCurrentProcess().PrivateMemorySize64 / (1024.0 * 1024.0);
    results.Add(Evaluate("PERF-5", "Core + SQLite private working set", workingSetMb, 100.0, "MB"));

    db.ClosePools();

    Console.WriteLine("=== Islewatch PerfProbe Results ===");
    foreach (var r in results)
    {
        Console.WriteLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Id,-7} {r.Name,-46} {r.Measured,7:F2} {r.Unit} (target <= {r.Target:F1} {r.Unit})");
    }

    if (args.Contains("--json"))
    {
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }

    return results.All(r => r.Passed) ? 0 : 1;
}
finally
{
    try { Directory.Delete(tempDir, recursive: true); } catch { }
}

static PerfMetric Evaluate(string id, string name, double measured, double target, string unit) =>
    new(id, name, Math.Round(measured, 3), target, unit, measured <= target);

static double Percentile(List<double> values, double p)
{
    values.Sort();
    int idx = (int)Math.Ceiling((p / 100.0) * values.Count) - 1;
    return values[Math.Clamp(idx, 0, values.Count - 1)];
}

sealed record PerfMetric(string Id, string Name, double Measured, double Target, string Unit, bool Passed);
