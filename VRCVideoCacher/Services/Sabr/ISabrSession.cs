namespace VRCVideoCacher.Services.Sabr;

/// <summary>
/// What <see cref="Services.SabrRestreamService"/> needs from a session, regardless of whether it is a
/// finite VOD (<see cref="SabrHlsSession"/>) or a live broadcast (<see cref="SabrLiveSession"/>).
///
/// Kept deliberately small: everything else about the two differs, and anything wider would push VOD
/// concepts (a total duration, a complete fetch, a cached file) onto live, where none of them exist.
/// </summary>
internal interface ISabrSession : IDisposable
{
    /// <summary>How long since a request last touched this session — what the idle reaper reads.</summary>
    TimeSpan IdleFor { get; }

    /// <summary>
    /// The session can no longer fetch media (e.g. YouTube keeps rejecting the PO token). The service
    /// tears such a session down at once and sends the video through the legacy path instead, rather
    /// than letting every segment request wait out a timeout while the player keeps the session "alive".
    /// </summary>
    bool Failed => false;

    /// <summary>Marks the session as in use. HLS requests are the only liveness signal we get.</summary>
    void Touch();

    /// <summary>Materialises the requested file (playlist, init or segment) before it is served.</summary>
    Task EnsureAsync(string fileName);
}
