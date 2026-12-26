using System.Security.Cryptography;

namespace DropZone.LocalSend;

public sealed class SessionBusyException : Exception
{
    public SessionBusyException() : base("Another transfer session is already active.") { }
}

public sealed record ReceiveSession(
    string SessionId,
    string RemoteAddress,
    DeviceInfo Sender,
    IReadOnlyDictionary<string, FileDto> Files,
    IReadOnlyDictionary<string, string> FileTokens,
    bool SenderVerified = false);

/// <summary>
/// Tracks the single in-flight receive session. The spec allows only one at a time —
/// a second concurrent prepare-upload is answered with 409.
/// </summary>
public sealed class SessionStore(TimeProvider? time = null)
{
    /// <summary>A sender that vanished never cancels, so a silent session stops blocking others after this.</summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(30);

    readonly TimeProvider _time = time ?? TimeProvider.System;
    long _lastActivity;
    int _uploadsRunning;
    bool _lastUploadFailed;

    readonly Lock _gate = new();
    ReceiveSession? _active;
    readonly HashSet<string> _completedFileIds = [];

    public ReceiveSession? Active
    {
        get { lock (_gate) return _active; }
    }

    public ReceiveSession Create(
        IReadOnlyDictionary<string, FileDto> files, string remoteAddress, DeviceInfo? sender = null,
        bool senderVerified = false)
    {
        lock (_gate)
        {
            if (_active is not null && !IsAbandoned())
                throw new SessionBusyException();

            var tokens = files.Keys.ToDictionary(id => id, _ => RandomToken());
            _completedFileIds.Clear();
            _uploadsRunning = 0;
            _lastUploadFailed = false;
            _lastActivity = _time.GetTimestamp();
            _active = new ReceiveSession(
                RandomToken(), remoteAddress, sender ?? new DeviceInfo { Alias = "Unknown" }, files, tokens,
                senderVerified);
            return _active;
        }
    }

    bool IsAbandoned() =>
        _uploadsRunning == 0 && (_lastUploadFailed || _time.GetElapsedTime(_lastActivity) >= IdleLimit);

    public void UploadStarted(string sessionId)
    {
        lock (_gate)
        {
            if (_active?.SessionId != sessionId) return;
            _uploadsRunning++;
            _lastUploadFailed = false;
        }
    }

    public void UploadEnded(string sessionId, bool succeeded)
    {
        lock (_gate)
        {
            if (_active?.SessionId != sessionId) return;
            _uploadsRunning--;
            _lastUploadFailed = !succeeded;
            _lastActivity = _time.GetTimestamp();
        }
    }

    public bool TryValidate(string sessionId, string fileId, string token, string remoteAddress, out FileDto? file)
    {
        file = null;
        lock (_gate)
        {
            if (_active is null || _active.SessionId != sessionId)
                return false;

            if (!string.Equals(_active.RemoteAddress, remoteAddress, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!_active.FileTokens.TryGetValue(fileId, out var expected))
                return false;

            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(expected),
                    System.Text.Encoding.UTF8.GetBytes(token)))
                return false;

            return _active.Files.TryGetValue(fileId, out file);
        }
    }

    /// <summary>Records a finished upload. Returns the session when that was the last file.</summary>
    public ReceiveSession? MarkReceived(string sessionId, string fileId)
    {
        lock (_gate)
        {
            if (_active is null || _active.SessionId != sessionId) return null;

            _completedFileIds.Add(fileId);
            if (_completedFileIds.Count < _active.Files.Count) return null;

            var finished = _active;
            _active = null;
            _completedFileIds.Clear();
            return finished;
        }
    }

    public void Cancel(string sessionId)
    {
        lock (_gate)
        {
            if (_active?.SessionId == sessionId)
            {
                _active = null;
                _completedFileIds.Clear();
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _active = null;
            _completedFileIds.Clear();
        }
    }

    static string RandomToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
