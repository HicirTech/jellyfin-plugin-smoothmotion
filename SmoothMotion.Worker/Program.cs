using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace SmoothMotion.Worker;

/// <summary>
/// The interpolation worker: takes jobs from the SmoothMotion plugin and streams the interpolated video back.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Starts the worker.
    /// </summary>
    /// <param name="args">The command line.</param>
    public static void Main(string[] args)
    {
        var options = WorkerOptions.FromEnvironment();
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<JobStore>();

        var app = builder.Build();
        app.MapGet("/health", Endpoints.Health);
        app.MapPost("/jobs", Endpoints.CreateJob);
        app.MapGet("/jobs/{id}/stream", Endpoints.StreamJobAsync);
        app.Run();
    }
}
