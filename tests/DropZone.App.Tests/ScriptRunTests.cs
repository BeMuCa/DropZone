using System.Diagnostics;
using System.IO;
using System.Text;
using DropZone.Core;

namespace DropZone.App.Tests;

public sealed class ScriptRunTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("dropzone-runs-").FullName;
    readonly ScriptRegistry _registry;

    public ScriptRunTests() => _registry = new ScriptRegistry(_dir, Path.Combine(_dir, "scripts.json"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    ScriptRun Start(string name, string content, string? arguments = null) =>
        _registry.Run(_registry.Create(name, content), arguments);

    static async Task<ScriptRun> Ended(ScriptRun run)
    {
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        return run;
    }

    [Fact]
    public async Task Both_streams_and_the_exit_code_are_captured()
    {
        var run = await Ended(Start("a.cmd", "@echo out %1\r\n@echo err 1>&2\r\n@exit /b 3", "word"));

        Assert.Contains("out word\n", run.Output);
        Assert.Contains("err", run.Output);
        Assert.Equal(3, run.ExitCode);
        Assert.Equal("failed, exit code 3", run.Status);
        Assert.NotNull(run.Ended);
    }

    [Fact]
    public async Task Megabytes_on_both_streams_neither_block_nor_pile_up()
    {
        var run = await Ended(Start("big.ps1",
            "$l = 'x' * 1MB; 1..4 | % { [Console]::Out.Write($l); [Console]::Error.Write($l) }; [Console]::Out.Write(\"`nend\")"));

        Assert.Equal(0, run.ExitCode);
        Assert.EndsWith("end", run.Output);
        Assert.InRange(run.Output.Length, 1, OutputTail.Capacity + 100);
    }

    [Fact]
    public async Task Reading_the_keyboard_does_not_hang() =>
        Assert.Contains("after", (await Ended(Start("ask.cmd", "@set /p x=name?\r\n@echo after"))).Output);

    [Fact]
    public async Task Stopping_ends_the_children_too()
    {
        var run = Start("tree.cmd", "@powershell -NoProfile -Command \"Write-Output $PID; Start-Sleep 60\"");

        for (var i = 0; i < 100 && run.Output.Length == 0; i++) await Task.Delay(100);
        using var child = Process.GetProcessById(int.Parse(run.Output));

        run.Stop();
        await Ended(run);

        Assert.Equal("stopped", run.Status);
        Assert.True(child.WaitForExit(5000));
        run.Stop(); // a second press is harmless
    }

    [Fact]
    public async Task A_program_left_behind_does_not_keep_the_run_going()
    {
        var watch = Stopwatch.StartNew();
        var run = await Ended(Start("leave.cmd", "@start /b ping -n 9 127.0.0.1\r\n@echo done"));

        Assert.Equal("finished", run.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task The_last_runs_are_kept_newest_first_and_changes_are_announced()
    {
        var changes = 0;
        _registry.RunsChanged += () => Interlocked.Increment(ref changes);
        var script = _registry.Create("n.cmd", "@exit /b 0");

        for (var i = 0; i < 22; i++) await Ended(_registry.Run(script, i.ToString()));

        Assert.Equal(20, _registry.RecentRuns.Count);
        Assert.Equal("21", _registry.RecentRuns[0].Arguments);
        Assert.True(changes >= 43);
    }

    [Fact]
    public void The_tail_drops_whole_lines_from_the_front()
    {
        var tail = new OutputTail();
        for (var i = 0; i < 20_000; i++) tail.Append(Encoding.UTF8.GetBytes($"zeile-ä-{i}\r\n"));

        var lines = tail.ToString().Split('\n');
        Assert.StartsWith("…", lines[0]);
        Assert.StartsWith("zeile-ä-", lines[1]);
        Assert.Equal("zeile-ä-19999", lines[^2]);
    }

    [Fact]
    public void A_line_that_is_not_utf8_is_read_in_the_console_code_page()
    {
        var tail = new OutputTail();
        tail.Append(Encoding.UTF8.GetBytes("ä\n"));
        tail.Append([0x84, (byte)'\n']);

        var lines = tail.ToString().Split('\n');
        Assert.Equal("ä", lines[0]);
        Assert.Equal(1, lines[1].Length);
        Assert.NotEqual("\uFFFD", lines[1]);
    }
}
