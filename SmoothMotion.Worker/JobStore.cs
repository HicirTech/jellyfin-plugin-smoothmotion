using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SmoothMotion.Worker;

/// <summary>
/// The jobs registered or running, and the slots that bound how many run at once.
/// </summary>
/// <remarks>
/// A job takes its slot when it is registered, so the plugin learns at once when the worker is full and
/// can transcode without it. The slot is freed when the stream ends, or when nobody claims the job in time.
/// A device holds one job at a time: its next one, after a seek or with another video, stops the old one
/// and takes over its slot, since the server starts the new transcode before the old one has ended.
/// </remarks>
internal sealed class JobStore : IDisposable
{
    private const int IdBytes = 16;

    // The server opens the stream right after registering; a job unclaimed this long never will be.
    private static readonly TimeSpan ClaimWindow = TimeSpan.FromSeconds(30);

    // A stopped pipeline exits within a moment; waiting longer means it is stuck.
    private static readonly TimeSpan TakeoverWait = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Running> _running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="JobStore"/> class.
    /// </summary>
    /// <param name="options">The worker settings.</param>
    /// <param name="time">The clock.</param>
    public JobStore(WorkerOptions options, TimeProvider time)
    {
        _slots = new SemaphoreSlim(options.MaxJobs, options.MaxJobs);
        _time = time;
    }

    /// <summary>
    /// Gets the number of free slots.
    /// </summary>
    public int FreeSlots => _slots.CurrentCount;

    /// <summary>
    /// Registers a job and takes a slot for it, from the device's own earlier job if need be.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>The job's id, or <c>null</c> when every slot is taken by other devices.</returns>
    public async Task<string?> AddAsync(JobRequest job)
    {
        ReleaseExpired();
        if (!_slots.Wait(0) && (!StopJobsOf(job.Client) || !await _slots.WaitAsync(TakeoverWait).ConfigureAwait(false)))
        {
            return null;
        }

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(IdBytes));
        _pending[id] = new Pending(job, _time.GetTimestamp());
        return id;
    }

    /// <summary>
    /// Takes a registered job out to run it. Its slot stays taken until <see cref="Release"/>.
    /// </summary>
    /// <param name="id">The job's id.</param>
    /// <returns>The job and the token that stops it, or <c>null</c> when the id is unknown, already claimed or expired.</returns>
    public ClaimedJob? Claim(string id)
    {
        ReleaseExpired();
        if (!_pending.TryRemove(id, out var pending))
        {
            return null;
        }

        var stop = new CancellationTokenSource();
        _running[id] = new Running(pending.Job.Client, stop);
        return new ClaimedJob(pending.Job, stop.Token);
    }

    /// <summary>
    /// Frees the slot of a claimed job that has finished.
    /// </summary>
    /// <param name="id">The job's id.</param>
    public void Release(string id)
    {
        if (_running.TryRemove(id, out var running))
        {
            running.Stop.Dispose();
        }

        _slots.Release();
    }

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    // Withdraws the device's waiting jobs and stops its running ones; true when there was any.
    private bool StopJobsOf(string client)
    {
        var found = false;
        foreach (var (id, pending) in _pending)
        {
            if (pending.Job.Client == client && _pending.TryRemove(id, out _))
            {
                _slots.Release();
                found = true;
            }
        }

        foreach (var running in _running.Values)
        {
            if (running.Client == client)
            {
                try
                {
                    running.Stop.Cancel();
                    found = true;
                }
                catch (ObjectDisposedException)
                {
                    // It has just finished on its own.
                }
            }
        }

        return found;
    }

    private void ReleaseExpired()
    {
        foreach (var (id, pending) in _pending)
        {
            if (_time.GetElapsedTime(pending.Registered) > ClaimWindow && _pending.TryRemove(id, out _))
            {
                _slots.Release();
            }
        }
    }

    private sealed record Pending(JobRequest Job, long Registered);

    private sealed record Running(string Client, CancellationTokenSource Stop);
}
