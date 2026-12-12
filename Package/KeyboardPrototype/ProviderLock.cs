/// <summary>
/// Machine-wide lock that allows one HID provider at a time. It is a named semaphore of count one rather than a
/// mutex because async code may release it on another thread. Windows destroys the object when its last handle
/// closes, so a crashed helper never leaves the lock behind: only running helpers keep handles open.
/// </summary>
internal sealed class ProviderLock : IDisposable
{
    private readonly Semaphore semaphore;
    private int released;

    private ProviderLock(Semaphore semaphore) => this.semaphore = semaphore;

    internal static ProviderLock? TryAcquire(string name = HelperProtocol.ProviderLockName)
    {
        var semaphore = new Semaphore(1, 1, name);
        if (semaphore.WaitOne(0))
            return new ProviderLock(semaphore);
        semaphore.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return;
        semaphore.Release();
        semaphore.Dispose();
    }
}
