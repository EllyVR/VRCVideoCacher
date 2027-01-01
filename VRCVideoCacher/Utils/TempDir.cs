namespace VRCVideoCacher.Utils;

public class TempDir : IDisposable
{
    private const String Prefix = "VRCVideoCacher-";

    private readonly DirectoryInfo _di = Directory.CreateTempSubdirectory(Prefix);
    private bool _disposed;

    ~TempDir()
    {
        Dispose(false);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public string FullName => _di.FullName;

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        try
        {
            // A failed download leaves its partial files behind, which can be several GB.
            _di.Delete(true);
        }
        catch
        {
            // If we couldn't delete it (e.g. because a file is still open), there is nothing more we can do here.
        }
        _disposed = true;
    }
}