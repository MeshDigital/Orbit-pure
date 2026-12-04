using System;
using System.Collections.Generic;
using System.Threading;

namespace SLSKDONET.Services.Audio.Separation;

/// <summary>
/// One inference session per model file, used by one caller at a time. Running a DirectML session from two
/// threads, or running one another thread has disposed, crashes the process natively (no exception to catch),
/// so a session is only ever reachable inside <see cref="Run{TResult}"/>, under the lock. When a GPU session
/// fails it is replaced by a CPU one there and then, and the same work runs again on it.
/// </summary>
internal sealed class ExclusiveSessions<TSession> : IDisposable where TSession : class, IDisposable
{
    private readonly Func<string, bool, (TSession Session, bool OnGpu)> _create;
    private readonly Func<Exception, bool> _isSessionFailure;
    private readonly Action<string, Exception> _onFallback;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (TSession Session, bool OnGpu)> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gpuFailed = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="create">Makes the session for a model path; the flag says whether the GPU may be used.</param>
    /// <param name="isSessionFailure">Which exceptions mean the GPU session can't be used.</param>
    /// <param name="onFallback">Told when a model moves to the CPU.</param>
    public ExclusiveSessions(Func<string, bool, (TSession Session, bool OnGpu)> create, Func<Exception, bool> isSessionFailure, Action<string, Exception> onFallback)
    {
        _create = create;
        _isSessionFailure = isSessionFailure;
        _onFallback = onFallback;
    }

    /// <summary>Runs <paramref name="use"/> with the model's session. Don't keep the session beyond the call.</summary>
    public TResult Run<TResult>(string modelPath, Func<TSession, TResult> use, CancellationToken ct)
    {
        _lock.Wait(ct);
        try
        {
            var (session, onGpu) = GetOrCreate(modelPath);
            try
            {
                return use(session);
            }
            catch (Exception ex) when (onGpu && _isSessionFailure(ex))
            {
                _gpuFailed.Add(modelPath);
                _sessions.Remove(modelPath);
                session.Dispose();
                _onFallback(modelPath, ex);
                return use(GetOrCreate(modelPath).Session);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private (TSession Session, bool OnGpu) GetOrCreate(string modelPath)
    {
        if (!_sessions.TryGetValue(modelPath, out var session))
            _sessions[modelPath] = session = _create(modelPath, !_gpuFailed.Contains(modelPath));
        return session;
    }

    /// <summary>Waits for the running call, if any, then frees the sessions.</summary>
    public void Dispose()
    {
        _lock.Wait();
        try
        {
            foreach (var (session, _) in _sessions.Values) session.Dispose();
            _sessions.Clear();
        }
        finally
        {
            _lock.Release();
        }
    }
}
