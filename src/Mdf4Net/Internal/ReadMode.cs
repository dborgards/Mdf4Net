using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Mdf4Net.Internal;

/// <summary>
/// Selects the stream primitive for a complete operation. Even a non-cancellable asynchronous
/// read must use ReadAsync. The default mode always uses Read and completes inline.
/// </summary>
internal readonly struct ReadMode
{
    internal ReadMode(CancellationToken token)
    {
        Asynchronous = true;
        Token = token;
    }

    internal bool Asynchronous { get; }
    internal CancellationToken Token { get; }
}

/// <summary>Adapters for the synchronous API. Never block a thread waiting for an asynchronous operation.</summary>
internal static class SynchronousRead
{
    internal static T Completed<T>(this ValueTask<T> operation)
    {
        if (!operation.IsCompleted) throw new InvalidOperationException("The synchronous reader attempted asynchronous I/O.");
        return operation.GetAwaiter().GetResult();
    }

    internal static void Completed(this ValueTask operation)
    {
        if (!operation.IsCompleted) throw new InvalidOperationException("The synchronous reader attempted asynchronous I/O.");
        operation.GetAwaiter().GetResult();
    }

    internal static IEnumerable<T> Synchronous<T>(this IAsyncEnumerable<T> source)
    {
        IAsyncEnumerator<T> iterator = source.GetAsyncEnumerator();
        try
        {
            while (iterator.MoveNextAsync().Completed())
            {
                yield return iterator.Current;
            }
        }
        finally
        {
            iterator.DisposeAsync().Completed();
        }
    }
}
