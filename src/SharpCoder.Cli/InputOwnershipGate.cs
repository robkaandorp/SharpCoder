using System;
using System.Threading;

namespace SharpCoder.Cli;

/// <summary>
/// Coordinates exclusive access to the terminal input stream. Foreground readers (the REPL
/// prompt, model picker and structured questions) enter with <see cref="EnterForeground"/>
/// (blocking). Background readers that must not steal a keystroke, such as a sub-agent's
/// tool-confirmation prompt, use <see cref="TryEnterBackground"/> and fail closed when a
/// foreground reader owns input.
/// </summary>
/// <remarks>
/// A terminal input lease is held across <c>await</c> points, so it must not depend on a
/// thread-affine lock such as <c>Monitor</c>. The underlying semaphore can be released by the
/// continuation thread; <see cref="AsyncLocal{T}"/> detects reentrancy within the same logical
/// async flow without allowing an unrelated background flow to enter.
/// </remarks>
internal sealed class InputOwnershipGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<OwnerScope?> _foregroundScope = new();
    private int _ownerCount;

    /// <summary>True while any reader owns the terminal input stream.</summary>
    public bool IsOwned => Volatile.Read(ref _ownerCount) > 0;

    /// <summary>
    /// Acquires input for a foreground reader, waiting for any current owner unless
    /// <paramref name="cancellationToken"/> cancels the wait.
    /// </summary>
    public IDisposable EnterForeground(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryEnterReentrant(out var reentrant))
            return reentrant;

        _gate.Wait(cancellationToken);
        var scope = new OwnerScope();
        _foregroundScope.Value = scope;
        Volatile.Write(ref _ownerCount, 1);
        return new Lease(this, scope, releaseScope: true);
    }

    /// <summary>
    /// Tries to acquire input for a background reader without waiting. Returns <c>null</c>
    /// when another flow owns the terminal; the caller must fail closed rather than read keys
    /// from under the foreground UI. Background leases are never reentrant through the ambient
    /// foreground scope: a child task inherits that scope, but it is still a background reader.
    /// </summary>
    public IDisposable? TryEnterBackground()
    {
        if (!_gate.Wait(0))
            return null;

        Volatile.Write(ref _ownerCount, 1);
        return new Lease(this, scope: null, releaseScope: false);
    }

    private bool TryEnterReentrant(out IDisposable lease)
    {
        if (_foregroundScope.Value is { } scope && !scope.Released)
        {
            scope.Depth++;
            lease = new Lease(this, scope, releaseScope: true);
            return true;
        }

        lease = null!;
        return false;
    }

    private void Release(OwnerScope? scope, bool releaseScope)
    {
        if (releaseScope)
        {
            // Only the flow that owns the scope may release it. A lease disposed without the
            // original execution context still releases the semaphore (below), but must not clear
            // a scope that belongs to another flow.
            if (scope is { Released: false } && ReferenceEquals(_foregroundScope.Value, scope))
            {
                if (--scope.Depth > 0)
                    return;

                scope.Released = true;
                _foregroundScope.Value = null;
            }
            else if (scope is { Released: false })
            {
                // The scope lives in another async flow. The owning flow will clear it when its
                // own lease is disposed; this lease only holds the semaphore.
                scope = null;
            }
        }

        Volatile.Write(ref _ownerCount, 0);
        _gate.Release();
    }

    private sealed class OwnerScope
    {
        public int Depth = 1;
        public bool Released;
    }

    private sealed class Lease(InputOwnershipGate owner, OwnerScope? scope, bool releaseScope) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.Release(scope, releaseScope);
        }
    }
}