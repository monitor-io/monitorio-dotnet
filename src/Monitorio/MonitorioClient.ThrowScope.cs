using System;
using System.Runtime.CompilerServices;

namespace Monitorio;

public sealed partial class MonitorioClient
{
    // The pushed scope that was active where an exception was thrown. An entry lives as long as
    // its exception does.
    private readonly ConditionalWeakTable<Exception, MonitorioScope> _thrownIn = new();

    /// <summary>
    /// Remembers the pushed scope of the current async flow as the scope
    /// <paramref name="exception"/> was thrown in. The first scope recorded for an exception is
    /// kept, so a rethrow further out does not replace it. Does nothing without a pushed scope.
    /// </summary>
    internal void RememberScopeAtThrow(Exception exception)
    {
        // Runs for every exception thrown in the process: nothing is allocated here unless a
        // pushed scope is active and this is the first throw of the exception inside one.
        var scope = _currentScope.Value?.Scope;
        if (scope is not null && !_thrownIn.TryGetValue(exception, out _))
        {
            Remember(exception, scope);
        }
    }

    private void Remember(Exception exception, MonitorioScope scope) =>
        _thrownIn.GetValue(exception, _ => scope);

    /// <summary>
    /// Makes the scope <paramref name="exception"/>, or an exception it wraps, was thrown in the
    /// active scope until the result is disposed. Returns <c>null</c>, and changes nothing, when
    /// no scope was recorded. For captures the SDK makes of an exception nothing handled: by then
    /// <c>await</c> has unwound the <see cref="PushScope"/> the exception was thrown in.
    /// </summary>
    internal IDisposable? EnterScopeAtThrow(Exception exception)
    {
        foreach (var candidate in CollectExceptionChain(exception))
        {
            if (_thrownIn.TryGetValue(candidate, out var scope))
            {
                var node = new ScopeNode(scope, _currentScope.Value);
                _currentScope.Value = node;
                return new ScopePop(this, node);
            }
        }

        return null;
    }
}
