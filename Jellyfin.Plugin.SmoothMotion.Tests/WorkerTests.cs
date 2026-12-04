using System;
using System.Collections.Generic;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmoothMotion.Configuration;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using SmoothMotion.Worker;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class WorkerTests
{
    private const string Device = "/dev/dri/renderD128";

    // What ASP.NET Core minimal APIs read request bodies with.
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly JobRequest Job = new(new Uri("http://jellyfin:8096/SmoothMotion/Source/abc"), "00:02:00.000", 0, 1920, 1080, "30000/1001", "60000/1001", "phone");

    [Fact]
    public void Decoder_DecodesOnTheGpuSeeksAndKeepsTheSourceRate()
    {
        var command = string.Join(' ', PipelineCommand.Decoder(Job, Options(device: Device)));

        Assert.Equal(
            "/usr/lib/jellyfin-ffmpeg/ffmpeg -nostdin -hide_banner -loglevel error -hwaccel vaapi -hwaccel_device /dev/dri/renderD128 "
            + "-ss 00:02:00.000 -rw_timeout 30000000 -i http://jellyfin:8096/SmoothMotion/Source/abc -map 0:0 -an -sn -dn "
            + "-vf scale=1920:1080:flags=bicubic,format=yuv420p -fps_mode cfr -r 30000/1001 -f rawvideo pipe:1",
            command);
    }

    [Fact]
    public void Decoder_DecodesInSoftwareWithoutADevice()
    {
        var command = PipelineCommand.Decoder(Job with { Seek = null }, Options(device: null));

        Assert.DoesNotContain("-hwaccel", command);
        Assert.DoesNotContain("-ss", command);
    }

    [Fact]
    public void Interpolator_PassesSizeAndBothRates()
    {
        var command = string.Join(' ', PipelineCommand.Interpolator(Job, Options(device: Device)));

        Assert.Equal("/opt/smoothmotion/runtime/smoothmotion-interp 1920 1080 30000 1001 60000 1001 /opt/smoothmotion/runtime/mvtools.so", command);
    }

    [Fact]
    public void Encoder_EncodesHevcOnTheGpuOrH264InSoftwareToMpegTsFromZero()
    {
        var hardware = string.Join(' ', PipelineCommand.Encoder(Job, Options(device: Device)));
        var software = string.Join(' ', PipelineCommand.Encoder(Job, Options(device: null)));

        Assert.Contains("-framerate 60000/1001 -i pipe:0 -vaapi_device /dev/dri/renderD128 -vf format=nv12,hwupload -c:v hevc_vaapi -rc_mode CQP", hardware, StringComparison.Ordinal);
        Assert.Contains("-c:v libx264", software, StringComparison.Ordinal);
        Assert.EndsWith("-f mpegts -muxdelay 0 -muxpreload 0 pipe:1", hardware, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_QuotesEveryWord()
    {
        var job = Job with { Source = new Uri("http://jellyfin:8096/a'b") };

        var script = PipelineCommand.Script(job, Options(device: Device));

        Assert.Contains("'http://jellyfin:8096/a'\\''b'", script, StringComparison.Ordinal);
        Assert.Equal(2, script.Split(" | ").Length - 1);
    }

    [Theory]
    [InlineData("ftp://jellyfin/a", "00:00:01", 1920, "30/1")]
    [InlineData("http://jellyfin/a", "1; rm -rf /", 1920, "30/1")]
    [InlineData("http://jellyfin/a", null, 1921, "30/1")]
    [InlineData("http://jellyfin/a", null, 1920, "0/1")]
    [InlineData("http://jellyfin/a", null, 1920, "30")]
    public void IsValid_RefusesWhatThePipelineCannotUse(string source, string? seek, int width, string rate)
    {
        var job = Job with { Source = new Uri(source), Seek = seek, Width = width, SourceRate = rate };

        Assert.False(job.IsValid);
    }

    [Fact]
    public void IsValid_TakesAWellFormedJobFromANamedDevice()
    {
        Assert.True(Job.IsValid);
        Assert.True((Job with { Seek = null }).IsValid);
        Assert.False((Job with { Client = string.Empty }).IsValid);
    }

    [Fact]
    public async Task Store_RefusesOtherDevicesWhenFullAndTakesTheSlotBack()
    {
        using var store = new JobStore(Options(device: null, maxJobs: 1), new ManualTime());

        var first = await store.AddAsync(Job);

        Assert.NotNull(first);
        Assert.Null(await store.AddAsync(Job with { Client = "tv" }));
        Assert.Equal(Job, store.Claim(first)?.Job);
        Assert.Null(store.Claim(first));
        store.Release(first);
        Assert.NotNull(await store.AddAsync(Job with { Client = "tv" }));
    }

    [Fact]
    public async Task Store_FreesTheSlotOfAJobNobodyClaims()
    {
        var time = new ManualTime();
        using var store = new JobStore(Options(device: null, maxJobs: 1), time);
        var stale = await store.AddAsync(Job);

        time.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull(await store.AddAsync(Job with { Client = "tv" }));
        Assert.Null(store.Claim(stale!));
    }

    [Fact]
    public async Task Store_LetsADeviceReplaceItsRunningJob()
    {
        using var store = new JobStore(Options(device: null, maxJobs: 1), new ManualTime());
        var first = await store.AddAsync(Job);
        var running = store.Claim(first!)!;

        var second = store.AddAsync(Job);

        Assert.True(running.Stop.IsCancellationRequested);
        Assert.False(second.IsCompleted);
        store.Release(first!);
        Assert.NotNull(await second);
    }

    [Fact]
    public async Task Store_LetsADeviceReplaceItsWaitingJob()
    {
        using var store = new JobStore(Options(device: null, maxJobs: 1), new ManualTime());
        var stale = await store.AddAsync(Job);

        var fresh = await store.AddAsync(Job);

        Assert.NotNull(fresh);
        Assert.Null(store.Claim(stale!));
    }

    [Fact]
    public void Options_NeedTheTokenAndSkipAMissingDevice()
    {
        Assert.Throws<InvalidOperationException>(() => WorkerOptions.From(_ => null, _ => true));

        var options = WorkerOptions.From(name => name == "SMOOTHMOTION_TOKEN" ? "secret" : null, _ => false);

        Assert.Null(options.VaapiDevice);
        Assert.Equal(1, options.MaxJobs);
        Assert.True(options.Authorizes("Bearer secret"));
        Assert.False(options.Authorizes("Bearer other"));
        Assert.False(options.Authorizes(null));
    }

    [Fact]
    public async Task Contract_WhatThePluginSendsIsWhatTheWorkerReads()
    {
        var sent = new InterpolationJob(new Uri("http://jellyfin:8096/SmoothMotion/Source/abc"), "00:02:00.000", 3, 1280, 720, "24000/1001", "60000/1001", "phone");

        var json = await JsonContent.Create(sent).ReadAsStringAsync();
        var read = JsonSerializer.Deserialize<JobRequest>(json, WebJson);

        Assert.Equal(new JobRequest(sent.Source, sent.Seek, sent.VideoIndex, sent.Width, sent.Height, sent.SourceRate, sent.TargetRate, sent.Client), read);
    }

    [Fact]
    public void Settings_NeedAllThreeValuesAndAppendToTheAddresses()
    {
        Assert.Null(WorkerSettings.From(new PluginConfiguration { WorkerAddress = "http://worker:8791", ServerAddress = "http://jellyfin:8096" }));

        var settings = WorkerSettings.From(new PluginConfiguration
        {
            WorkerAddress = "http://worker:8791",
            WorkerToken = "secret",
            ServerAddress = "http://host/jellyfin"
        });

        Assert.NotNull(settings);
        Assert.Equal("http://host/jellyfin/SmoothMotion/Source/t", new Uri(settings.Server, "SmoothMotion/Source/t").AbsoluteUri);
        Assert.DoesNotContain("secret", settings.ToString(), StringComparison.Ordinal);
    }

    private static WorkerOptions Options(string? device, int maxJobs = 1)
    {
        var variables = new Dictionary<string, string>
        {
            ["SMOOTHMOTION_TOKEN"] = "secret",
            ["SMOOTHMOTION_MAX_JOBS"] = maxJobs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["SMOOTHMOTION_VAAPI_DEVICE"] = device ?? string.Empty
        };
        return WorkerOptions.From(name => variables.GetValueOrDefault(name), path => path == Device);
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
