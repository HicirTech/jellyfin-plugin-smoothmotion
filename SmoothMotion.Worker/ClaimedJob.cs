using System.Threading;

namespace SmoothMotion.Worker;

/// <summary>
/// A job taken out of the store to run.
/// </summary>
/// <param name="Job">The job.</param>
/// <param name="Stop">Signals that the device's next job has replaced this one.</param>
internal sealed record ClaimedJob(JobRequest Job, CancellationToken Stop);
