namespace Ferrous.Testing;

/// <summary>
/// Exception thrown when a Ferrous test assertion fails.
/// Framework-agnostic so it works seamlessly with xUnit, NUnit, MSTest, and TUnit.
/// </summary>
public sealed class FerrousAssertionException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FerrousAssertionException"/> class.
    /// </summary>
    public FerrousAssertionException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FerrousAssertionException"/> class with a message.
    /// </summary>
    /// <param name="message">The failure message describing the failed assertion.</param>
    public FerrousAssertionException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FerrousAssertionException"/> class with a message and inner exception.
    /// </summary>
    /// <param name="message">The failure message describing the failed assertion.</param>
    /// <param name="innerException">The inner exception that caused the failure.</param>
    public FerrousAssertionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
