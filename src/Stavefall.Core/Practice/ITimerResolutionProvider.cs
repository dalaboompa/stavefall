namespace Stavefall.Core.Practice;

/// <summary>Abstracts platform-specific OS timer resolution requests without direct P/Invoke in <c>Stavefall.Core</c>.</summary>
public interface ITimerResolutionProvider
{
    /// <summary>Acquires a high-resolution timer period scope for <paramref name="periodMs"/>.</summary>
    IDisposable AcquireHighResolution(uint periodMs = 1);
}

/// <summary>Zero-allocation no-op implementation of <see cref="ITimerResolutionProvider"/>.</summary>
public sealed class NullTimerResolutionProvider : ITimerResolutionProvider
{
    private NullTimerResolutionProvider()
    {
    }

    /// <summary>Gets the singleton <see cref="NullTimerResolutionProvider"/> instance.</summary>
    public static NullTimerResolutionProvider Instance { get; } = new();

    /// <inheritdoc />
    public IDisposable AcquireHighResolution(uint periodMs = 1) => NoOpScope.Instance;

    private sealed class NoOpScope : IDisposable
    {
        public static readonly NoOpScope Instance = new();
        public void Dispose()
        {
        }
    }
}
