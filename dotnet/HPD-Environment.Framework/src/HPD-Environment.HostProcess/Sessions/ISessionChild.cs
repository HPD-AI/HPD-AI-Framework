namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// A process the session launcher started in its session (<see cref="PosixChild"/> on macOS and Linux,
/// <see cref="WindowsSessionChild"/> on Windows): its standard streams, its exit, and ending it with its descendants.
/// </summary>
internal interface ISessionChild : IDisposable
{
    int Pid { get; }
    Stream? StandardInput { get; }
    Stream StandardOutput { get; }
    Stream? StandardError { get; }

    /// <summary>Waits (blocking) for the child; the exit code, or the signal that ended it.</summary>
    (int? Code, int? Signal) WaitForExit();

    /// <summary>Delivers a signal to the child and its descendants; false when it could not.</summary>
    bool SignalGroup(int signal);

    void CloseStandardInput();
}
