using System.Collections.Concurrent;

namespace PS4Trophy.App.Bridge;

public sealed record JobSnapshot(
    string Id,
    string Title,
    string Detail,
    int Done,
    int Total,
    string Status,
    string? ErrorMessage)
{
    public int Percent => Total > 0 ? Math.Clamp((int)Math.Round(Done * 100.0 / Total), 0, 100) : 0;
}

/// <summary>
/// Fila sequencial de jobs em segundo plano com progresso em tempo real e cancelamento,
/// permitindo operar PS4, FTP, Portfólio e PSNProfiles sem travar a interface.
/// </summary>
public sealed class BackgroundJobQueue : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _tokens = new();

    public event Action<JobSnapshot>? OnJobUpdated;

    public Task<T> EnqueueAsync<T>(
        string title,
        Func<IProgress<(int done, int total, string detail)>, CancellationToken, Task<T>> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        string jobId = Guid.NewGuid().ToString("N")[..8];
        var cts = new CancellationTokenSource();
        _tokens[jobId] = cts;

        Publish(new JobSnapshot(jobId, title, "Na fila de execução...", 0, 0, "queued", null));

        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                Publish(new JobSnapshot(jobId, title, "Iniciando...", 0, 0, "running", null));
                bool finished = false;
                var progress = new SyncProgress<(int done, int total, string detail)>(p =>
                {
                    if (!Volatile.Read(ref finished))
                        Publish(new JobSnapshot(jobId, title, p.detail, p.done, p.total, "running", null));
                });

                T result = await work(progress, cts.Token).ConfigureAwait(false);
                Volatile.Write(ref finished, true);
                Publish(new JobSnapshot(jobId, title, "Concluído!", 1, 1, "completed", null));
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                Publish(new JobSnapshot(jobId, title, "Cancelado pelo usuário.", 0, 0, "cancelled", null));
                tcs.TrySetCanceled(cts.Token);
            }
            catch (Exception ex)
            {
                Publish(new JobSnapshot(jobId, title, ex.Message, 0, 0, "error", ex.Message));
                tcs.TrySetException(ex);
            }
            finally
            {
                _tokens.TryRemove(jobId, out _);
                cts.Dispose();
                _gate.Release();
            }
        });

        return tcs.Task;
    }

    public bool Cancel(string jobId)
    {
        if (_tokens.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
            return true;
        }
        return false;
    }

    public void CancelAll()
    {
        foreach (var kv in _tokens)
        {
            try { kv.Value.Cancel(); } catch { }
        }
    }

    private void Publish(JobSnapshot snapshot) => OnJobUpdated?.Invoke(snapshot);

    public void Dispose()
    {
        CancelAll();
        _gate.Dispose();
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;
        public SyncProgress(Action<T> handler) => _handler = handler;
        public void Report(T value) => _handler(value);
    }
}
