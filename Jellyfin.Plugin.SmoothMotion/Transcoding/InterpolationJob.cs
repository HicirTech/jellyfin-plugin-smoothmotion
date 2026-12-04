using System;

namespace Jellyfin.Plugin.SmoothMotion.Transcoding;

/// <summary>
/// What the worker interpolates: the body of <c>POST /jobs</c>. SmoothMotion.Worker/JobRequest.cs reads it.
/// </summary>
/// <param name="Source">Where the worker downloads the source.</param>
/// <param name="Seek">The position to start at, as ffmpeg writes it, or <c>null</c> for the start.</param>
/// <param name="VideoIndex">The index of the video stream in the source.</param>
/// <param name="Width">The output width.</param>
/// <param name="Height">The output height.</param>
/// <param name="SourceRate">The source frame rate as a fraction, such as <c>30000/1001</c>.</param>
/// <param name="TargetRate">The output frame rate as a fraction, such as <c>60000/1001</c>.</param>
/// <param name="Client">The device that plays it; its next job replaces this one.</param>
internal sealed record InterpolationJob(Uri Source, string? Seek, int VideoIndex, int Width, int Height, string SourceRate, string TargetRate, string Client);
