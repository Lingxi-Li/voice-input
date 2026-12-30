namespace VoiceInput;

/// <summary>
/// Named Mutex guard ensuring only a single interactive instance of VoiceInput runs per user session.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\VoiceInput_SingleInstance_Mutex_v1";

    private Mutex? _mutex;
    private bool _ownsMutex;

    public bool IsPrimaryInstance => _ownsMutex;

    public SingleInstanceGuard(string mutexName = DefaultMutexName)
    {
        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
        if (createdNew)
        {
            _mutex = mutex;
            _ownsMutex = true;
            return;
        }

        // If an earlier process crashed while holding the mutex, acquire it cleanly.
        try
        {
            if (mutex.WaitOne(0, exitContext: false))
            {
                _mutex = mutex;
                _ownsMutex = true;
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            _mutex = mutex;
            _ownsMutex = true;
            return;
        }

        mutex.Dispose();
        _ownsMutex = false;
    }

    public void Dispose()
    {
        Mutex? m = Interlocked.Exchange(ref _mutex, null);
        if (m is null)
        {
            return;
        }

        try
        {
            if (_ownsMutex)
            {
                m.ReleaseMutex();
            }
        }
        catch
        {
            // Ignore release errors during shutdown.
        }
        finally
        {
            _ownsMutex = false;
            m.Dispose();
        }
    }
}
