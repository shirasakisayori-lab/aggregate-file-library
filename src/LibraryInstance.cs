using System.Security.Principal;

namespace FileLibrary;

internal sealed class LibraryInstance : IDisposable
{
    private readonly Mutex owner;
    private readonly EventWaitHandle activation;
    private RegisteredWaitHandle? registration;

    private LibraryInstance(Mutex owner, EventWaitHandle activation)
    {
        this.owner = owner;
        this.activation = activation;
    }

    public static LibraryInstance? TryOpen()
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new InvalidOperationException("无法确定当前 Windows 用户。");
        return TryOpen(@"Local\AggregateFileLibrary-User-" + sid);
    }

    public static LibraryInstance? TryOpenForDataDirectory(string dataDirectory)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new InvalidOperationException("无法确定当前 Windows 用户。");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory)).ToUpperInvariant();
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)));
        return TryOpen(@"Local\AggregateFileLibrary-Data-" + sid + "-" + key);
    }

    internal static LibraryInstance? TryOpen(string name)
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-open");
        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(false, name);
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (acquired) return new(mutex, signal);
            signal.Set();
            return null;
        }
        finally
        {
            if (!acquired)
            {
                mutex?.Dispose();
                signal.Dispose();
            }
        }
    }

    public void Listen(Action show) =>
        registration = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => show(), null, Timeout.Infinite, false);

    public void Dispose()
    {
        registration?.Unregister(null);
        activation.Dispose();
        owner.ReleaseMutex();
        owner.Dispose();
    }
}
