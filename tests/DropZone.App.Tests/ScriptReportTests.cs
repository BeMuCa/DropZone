using System.IO;
using System.Text;
using DropZone.Core;

namespace DropZone.App.Tests;

public sealed class ScriptReportTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("dropzone-report-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("a")]
    [InlineData("ä")]
    [InlineData("€")]
    [InlineData("😀")]
    [InlineData("a😀\n")]
    public void Long_output_is_cut_from_the_front_to_fit(string piece)
    {
        var report = ScriptReport.Fit("head", string.Concat(Enumerable.Repeat(piece, 9000)) + "END", 8192);

        Assert.InRange(Encoding.UTF8.GetByteCount(report), 8192 - 8, 8192);
        Assert.StartsWith("head\n\n…", report);
        Assert.EndsWith("END", report);
        Assert.DoesNotContain("\uFFFD", Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(report)));
    }

    [Fact]
    public void Output_that_fits_exactly_is_not_cut() =>
        Assert.Equal("head\n\n" + new string('x', 94), ScriptReport.Fit("head", new string('x', 94), 100));

    [Fact]
    public async Task A_report_tells_running_and_ended_apart()
    {
        var registry = new ScriptRegistry(_dir, Path.Combine(_dir, "scripts.json"));
        var run = registry.Run(registry.Create("slow.cmd", "@ping -n 3 127.0.0.1 >nul\r\n@echo over\r\n@exit /b 4"));

        await run.WaitAsync(0, default);
        Assert.StartsWith("DropZone: script still running: slow", ScriptReport.Of(run, 8192));
        Assert.False(ScriptReport.IsEndReport(ScriptReport.Of(run, 8192)));

        await run.WaitAsync(20, default);
        Assert.Equal("DropZone: script ended: slow, exit code 4\n\nover", ScriptReport.Of(run, 8192));
        Assert.True(ScriptReport.IsEndReport(ScriptReport.Of(run, 8192)));
    }

    [Fact]
    public async Task Only_an_answer_is_taken_for_one()
    {
        var replies = new PendingReplies();
        var asked = replies.AskAsync("10.0.0.9", _ => Task.CompletedTask, TimeSpan.FromSeconds(10));

        Assert.False(replies.TryAnswer("10.0.0.9", ScriptReport.EndedPrefix + "slow, exit code 0"));
        Assert.False(replies.TryAnswer("10.0.0.8", "DropZone: from somebody else"));
        Assert.False(replies.TryAnswer("10.0.0.9", "backup"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => replies.AskAsync("10.0.0.9", _ => Task.CompletedTask, TimeSpan.FromSeconds(1)));
        Assert.True(replies.TryAnswer("10.0.0.9", "DropZone: the answer"));

        Assert.Equal("DropZone: the answer", await asked);
        Assert.False(replies.TryAnswer("10.0.0.9", "DropZone: one more"));
    }

    [Fact]
    public async Task A_device_that_never_takes_the_question_does_not_block_the_next_one()
    {
        var replies = new PendingReplies();

        Assert.Null(await replies.AskAsync(
            "10.0.0.9", limit => Task.Delay(Timeout.Infinite, limit), TimeSpan.FromMilliseconds(100)));
        Assert.Null(await replies.AskAsync("10.0.0.9", _ => Task.CompletedTask, TimeSpan.FromMilliseconds(100)));
    }
}
