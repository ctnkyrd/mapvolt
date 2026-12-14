namespace Mapvolt.Host;

/// <summary>What ends the process by itself: the exit code.</summary>
internal sealed class Outcome
{
    private int _exitCode;

    public int ExitCode => Volatile.Read(ref _exitCode);

    public void Fail() => Volatile.Write(ref _exitCode, 1);
}
