using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SmoothMotion.Worker;

/// <summary>
/// The worker's HTTP endpoints.
/// </summary>
internal static class Endpoints
{
    /// <summary>
    /// Reports that the worker runs, whether it has a GPU and how many jobs it can still take.
    /// </summary>
    /// <param name="options">The worker settings.</param>
    /// <param name="store">The job store.</param>
    /// <returns>The status.</returns>
    public static IResult Health(WorkerOptions options, JobStore store)
        => Results.Ok(new { Vaapi = options.VaapiDevice is not null, options.MaxJobs, store.FreeSlots });

    /// <summary>
    /// Registers a job. Needs the token.
    /// </summary>
    /// <param name="request">The HTTP request.</param>
    /// <param name="job">The job.</param>
    /// <param name="store">The job store.</param>
    /// <param name="options">The worker settings.</param>
    /// <returns>201 with the job's id; 401, 400, or 503 when other devices hold every slot.</returns>
    public static async Task<IResult> CreateJob(HttpRequest request, JobRequest job, JobStore store, WorkerOptions options)
    {
        if (!options.Authorizes(request.Headers.Authorization.ToString()))
        {
            return Results.Unauthorized();
        }

        if (!job.IsValid)
        {
            return Results.BadRequest();
        }

        return await store.AddAsync(job).ConfigureAwait(false) is { } id
            ? Results.Created(new Uri("/jobs/" + id + "/stream", UriKind.Relative), new { Id = id })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// Runs a registered job and streams its output. The job's random id is the only permission it needs;
    /// it works once.
    /// </summary>
    /// <param name="id">The job's id.</param>
    /// <param name="context">The HTTP context.</param>
    /// <param name="store">The job store.</param>
    /// <param name="options">The worker settings.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <returns>A task that ends with the stream.</returns>
    public static async Task StreamJobAsync(string id, HttpContext context, JobStore store, WorkerOptions options, ILoggerFactory loggers)
    {
        if (store.Claim(id) is not { } claimed)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        try
        {
            await JobStream.RunAsync(claimed, options, context, loggers.CreateLogger(typeof(JobStream))).ConfigureAwait(false);
        }
        finally
        {
            store.Release(id);
        }
    }
}
