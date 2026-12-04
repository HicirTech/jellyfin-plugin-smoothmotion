using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// Registers interpolation jobs with the worker.
/// </summary>
internal sealed class WorkerClient
{
    // Registering a job only stores it; anything slower means the worker is not there.
    private static readonly TimeSpan RegisterTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkerClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The server's HTTP client factory.</param>
    public WorkerClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Registers a job.
    /// </summary>
    /// <param name="worker">The worker.</param>
    /// <param name="job">The job.</param>
    /// <param name="cancellationToken">Cancels the registration.</param>
    /// <returns>The address the interpolated video streams from; reading it starts the job.</returns>
    /// <exception cref="HttpRequestException">The worker refused the job or could not be reached.</exception>
    /// <exception cref="OperationCanceledException">The worker did not answer in time.</exception>
    public async Task<Uri> RegisterAsync(WorkerSettings worker, InterpolationJob job, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RegisterTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(worker.Worker, "jobs"))
        {
            Content = JsonContent.Create(job)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", worker.Token);

        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreatedJob>(timeout.Token).ConfigureAwait(false)
            ?? throw new HttpRequestException("The worker accepted the job without naming it.");
        return new Uri(worker.Worker, "jobs/" + Uri.EscapeDataString(created.Id) + "/stream");
    }

    private sealed record CreatedJob(string Id);
}
