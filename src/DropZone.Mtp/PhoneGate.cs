namespace DropZone.Mtp;

/// <summary>
/// Who is working with the phone. A scan, an import and the automatic import exclude each other,
/// and everything smaller keeps out of the way while one of them runs.
/// </summary>
public sealed class PhoneGate
{
    int _taken;

    public bool IsBusy => Volatile.Read(ref _taken) == 1;

    /// <summary>Null when somebody else is at it. Dispose to let go.</summary>
    public IDisposable? TryEnter() =>
        Interlocked.Exchange(ref _taken, 1) == 0 ? new Lease(this) : null;

    sealed class Lease(PhoneGate gate) : IDisposable
    {
        int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Volatile.Write(ref gate._taken, 0);
        }
    }
}
