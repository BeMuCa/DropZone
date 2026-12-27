using System.Collections.Concurrent;

namespace DropZone.Core;

/// <summary>
/// Questions sent to other devices whose answers come back as ordinary messages, matched by
/// address. Only DropZone answers, so anything else a device says meanwhile is its own message;
/// so is the report of an ended script, whenever it arrives.
/// </summary>
public sealed class PendingReplies
{
    readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _waiting = new();

    /// <summary>Null when no answer came in time, which includes the time the sending takes.</summary>
    public async Task<string?> AskAsync(string address, Func<CancellationToken, Task> send, TimeSpan timeout)
    {
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_waiting.TryAdd(address, waiter))
            throw new InvalidOperationException("That device has not answered the last question yet. Try again in a moment.");

        using var limit = new CancellationTokenSource(timeout);
        try
        {
            await send(limit.Token);
            return await waiter.Task.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _waiting.TryRemove(new(address, waiter));
        }
    }

    /// <summary>True when the message was the answer to a question and is dealt with.</summary>
    public bool TryAnswer(string address, string message) =>
        message.StartsWith("DropZone", StringComparison.Ordinal) && !ScriptReport.IsEndReport(message) &&
        _waiting.TryRemove(address, out var waiter) && waiter.TrySetResult(message);
}
