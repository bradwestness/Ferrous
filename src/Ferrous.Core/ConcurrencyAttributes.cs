namespace Ferrous;

/// <summary>
/// Marks a type as thread-confined (<c>!Send</c>): instances must not be captured across
/// thread boundaries such as <c>Task.Run</c>, <c>Parallel.ForEach</c>, or
/// <c>ThreadPool.QueueUserWorkItem</c> (enforced by <c>Ferrous.Concurrency.Analyzers</c> <c>FE0500</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface, Inherited = true)]
public sealed class ThreadConfinedAttribute : Attribute
{
}
