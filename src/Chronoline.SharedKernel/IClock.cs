namespace Chronoline.SharedKernel;

/// <summary>Abstraction over the system clock so time-dependent logic stays testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
