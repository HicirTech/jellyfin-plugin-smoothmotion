using System;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class TrackCommandTests
{
    // The command Jellyfin 12.4 built for the start of a session that asks for 60 fps in MPEG-TS segments,
    // paths shortened.
    private const string StartCommand =
        "-analyzeduration 200M -probesize 1G -f mov,mp4,m4a,3gp,3g2,mj2 -init_hw_device drm=dr:/dev/dri/renderD128 "
        + "-init_hw_device vaapi=va@dr -init_hw_device vulkan=vk@dr -filter_hw_device vk -hwaccel vaapi -hwaccel_output_format vaapi "
        + "-noautorotate -i file:\"/media/av/A B.mp4\" -noautoscale -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 "
        + "-map -0:s -codec:v:0 h264_vaapi -rc_mode VBR -b:v 5742230 -maxrate 5742230 -bufsize 11484460 -r 60 -profile:v:0 high -sei -a53_cc "
        + "-force_key_frames:0 \"expr:gte(t,n_forced*1)\" "
        + "-vf \"fps=60,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12\" "
        + "-codec:a:0 copy -copyts -avoid_negative_ts disabled -max_muxing_queue_size 2048 -f hls -max_delay 5000000 -hls_time 1 "
        + "-hls_segment_type mpegts -start_number 0 -hls_segment_filename \"/cache/transcodes/abc%d.ts\" "
        + "-hls_playlist_type vod -hls_list_size 0 -y \"/cache/transcodes/abc.m3u8\"";

    // The same session after a seek: the server seeks, drops the audio before the position and numbers from the segment.
    private static readonly string SeekCommand = StartCommand
        .Replace("-probesize 1G -f mov", "-probesize 1G -ss 00:01:40.200 -f mov", StringComparison.Ordinal)
        .Replace("-codec:a:0 copy", "-codec:a:0 copy -bsf:a noise=drop='lt(pts*tb\\,100.200)'", StringComparison.Ordinal)
        .Replace("-start_number 0", "-start_number 100", StringComparison.Ordinal);

    private static readonly Uri Stream = new("http://worker:8791/jobs/abc/stream");

    private static readonly InterpolationPlan Plan = new("/media/av/A B.mp4", null, 0, 1920, 1080, new FrameRate(30000, 1001));

    private static readonly SegmentTiming Timing = new(10_020_000, new SourceTiming(0, 0.066733m, new FrameRate(30000, 1001)));

    private const decimal Runtime = 302.6m;

    // The same commands as the server builds them once audio copy is ruled out, which these playbacks do.
    private static readonly string EncodedAudioCommand = StartCommand.Replace("-codec:a:0 copy", "-codec:a:0 libfdk_aac -ac 2 -ab 256000", StringComparison.Ordinal);

    private static readonly SessionSetup Setup = new(Plan, StartCommand, Timing, 302, Runtime, ".ts", "1/1");

    private static readonly SessionSetup EncodedAudioSetup = Setup with { Template = EncodedAudioCommand };

    [Fact]
    public void ForServer_KeepsTheSourcesRateAndPutsKeyframesOnThePlaylistsGrid()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup));

        Assert.False(command.Contains("-r"));
        Assert.Equal("fps=30000/1001:start_time=0.066733,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
        Assert.Equal("expr:gte(t,n_forced*1.002-0.066733)", command.ValueOf("-force_key_frames:0"));
        Assert.Equal("0:0", command.ValueOf("-map"));
        Assert.Equal(1, command.CountOf("-i"));
    }

    [Fact]
    public void ForServer_RepeatsTheFirstPictureFromTheSegmentItStartsAtOn()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup with { Template = SeekCommand }));

        // The first frame at or after 100.2 seconds; a decoder that starts at a later keyframe leaves a gap before its own.
        Assert.StartsWith("fps=30000/1001:start_time=100.2001,setparams=", command.ValueOf("-vf"), StringComparison.Ordinal);
    }

    [Fact]
    public void ForServer_LeavesATranscodeThatSeeksToBeforeTheEndInsteadOfItsSegmentUncut()
    {
        // Segment 300 starts at 300.6 seconds; the server seeks to five seconds before the end of 302.6.
        var ending = EncodedAudioCommand
            .Replace("-probesize 1G -f mov", "-probesize 1G -ss 00:04:57.600 -f mov", StringComparison.Ordinal)
            .Replace("-start_number 0", "-start_number 300", StringComparison.Ordinal);

        var command = FfmpegCommand.Parse(TrackCommand.ForServer(EncodedAudioSetup with { Template = ending }));

        Assert.Equal("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
        Assert.Equal("aresample=async=1", command.ValueOf("-af"));
        Assert.Equal("00:04:57.600", command.ValueOf("-ss"));
    }

    [Fact]
    public void ForServer_LeavesTheFramesOfASourceWhoseTimingIsUnknownAsTheyCome()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup with { Timing = new SegmentTiming(10_020_000, null) }));

        Assert.Equal("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
    }

    [Fact]
    public void ForServer_NamesASegmentOnlyOnceItIsComplete()
    {
        var line = TrackCommand.ForServer(Setup);

        Assert.EndsWith("-hls_playlist_type vod -hls_list_size 0 -hls_flags temp_file -y \"/cache/transcodes/abc.m3u8\"", line, StringComparison.Ordinal);
        Assert.Equal("/cache/transcodes/abc%d.ts", FfmpegCommand.Parse(line).ValueOf("-hls_segment_filename"));
    }

    [Fact]
    public void ForServer_StartsASegmentAtEveryKeyframe()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup));

        // Half of the playlist's 1.002 seconds: a transcode's first segment can be a frame short of a whole one.
        Assert.Equal("0.501", command.ValueOf("-hls_time"));
    }

    [Fact]
    public void ForServer_EncodesWithoutBFramesSoThatASegmentsAudioStartsWithItsPicture()
    {
        var line = TrackCommand.ForServer(Setup);

        Assert.Contains("-codec:v:0 h264_vaapi -bf:v:0 0 -rc_mode VBR", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ForServer_TurnsOffTheBFramesACommandAsksFor()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup with { Template = StartCommand.Replace("-rc_mode VBR", "-bf 3 -rc_mode VBR", StringComparison.Ordinal) }));

        Assert.Equal("0", command.ValueOf("-bf"));
        Assert.False(command.Contains("-bf:v:0"));
    }

    [Fact]
    public void ForServer_StopsQuicklyWhenItIsAskedTo()
    {
        var line = TrackCommand.ForServer(Setup);

        Assert.StartsWith("-stats_period 0.1 -analyzeduration 200M ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ForServer_CountsKeyframesFromTheSegmentItStartsAt()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(Setup with { Template = SeekCommand }));

        // Segment 100 starts at 100.2 seconds, a tenth of a millisecond before a frame.
        Assert.Equal("expr:gte(t,n_forced*1.002-0.0001)", command.ValueOf("-force_key_frames:0"));
        Assert.Equal("00:01:40.200", command.ValueOf("-ss"));
    }

    [Fact]
    public void ForServer_StartsTheAudioItEncodesWithTheTranscodeFillsItAndPadsItToTheEndOfTheVideo()
    {
        var line = TrackCommand.ForServer(EncodedAudioSetup);

        Assert.Contains("-codec:a:0 libfdk_aac -af aresample=sample_rate=48000:async=1:first_pts=0,apad=whole_dur=302.6 -ac 2", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ForServer_CountsTheAudiosStartAndLengthFromTheSegmentItStartsAt()
    {
        var seek = EncodedAudioCommand
            .Replace("-probesize 1G -f mov", "-probesize 1G -ss 00:01:40.200 -f mov", StringComparison.Ordinal)
            .Replace("-start_number 0", "-start_number 100", StringComparison.Ordinal);

        // Segment 100 starts at 100.2 seconds, sample 4,809,600 at 48 kHz.
        Assert.Equal("aresample=sample_rate=48000:async=1:first_pts=4809600,apad=whole_dur=202.4", FfmpegCommand.Parse(TrackCommand.ForServer(EncodedAudioSetup with { Template = seek })).ValueOf("-af"));
    }

    [Fact]
    public void ForServer_AddsToTheAudioFiltersTheServerChose()
    {
        var louder = EncodedAudioCommand.Replace("-ab 256000", "-ab 256000 -af \"volume=2\"", StringComparison.Ordinal);

        Assert.Equal("volume=2,aresample=sample_rate=48000:async=1:first_pts=0,apad=whole_dur=302.6", FfmpegCommand.Parse(TrackCommand.ForServer(EncodedAudioSetup with { Template = louder })).ValueOf("-af"));
    }

    [Fact]
    public void ForServer_DoesNotPadTheAudioOfAVideoOfUnknownLength()
    {
        Assert.Equal("aresample=sample_rate=48000:async=1:first_pts=0", FfmpegCommand.Parse(TrackCommand.ForServer(EncodedAudioSetup with { Runtime = null })).ValueOf("-af"));
    }

    [Fact]
    public void ForServer_OnlyFillsGapsInTheAudioOfASourceWhoseTimingIsUnknown()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForServer(EncodedAudioSetup with { Timing = new SegmentTiming(10_020_000, null) }));

        Assert.Equal("aresample=async=1,apad=whole_dur=302.6", command.ValueOf("-af"));
    }

    [Fact]
    public void ForServer_LeavesCopiedAudioAsItIs()
    {
        Assert.False(FfmpegCommand.Parse(TrackCommand.ForServer(Setup)).Contains("-af"));
    }

    [Theory]
    [InlineData(249, 120, "first_pts=11975904,apad=whole_dur=53.102")]
    [InlineData(10, 20, "first_pts=480960,apad=whole_dur=20.04")]
    public void ForPass_PadsTheAudioToTheEndOfThePassOrOfTheVideo(int segment, int count, string expected)
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForPass(EncodedAudioSetup, segment, count, "/cache/transcodes/smoothmotion-abc/original"));

        Assert.Equal("aresample=sample_rate=48000:async=1:" + expected, command.ValueOf("-af"));
    }

    [Fact]
    public void ForInterpolation_PadsTheAudioToTheEndOfTheVideo()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForInterpolation(EncodedAudioSetup, 249, "/cache/transcodes/smoothmotion-abc", Stream));

        Assert.Equal("aresample=sample_rate=48000:async=1:first_pts=11975904,apad=whole_dur=53.102", command.ValueOf("-af"));
    }

    [Fact]
    public void ForPass_TranscodesTheSourceAsItIsFromTheSegmentForSoManySegments()
    {
        var line = TrackCommand.ForPass(Setup, 249, 120, "/cache/transcodes/smoothmotion-abc/original");

        Assert.Contains("-noautorotate -ss 00:04:09.498 -t 120.24 -i file:\"/media/av/A B.mp4\" -noautoscale", line, StringComparison.Ordinal);
        var command = FfmpegCommand.Parse(line);
        Assert.Equal(1, command.CountOf("-i"));
        Assert.Equal("0:0", command.ValueOf("-map"));
        Assert.False(command.Contains("-r"));
        Assert.Equal("fps=30000/1001:start_time=249.515933,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
        Assert.Equal("249", command.ValueOf("-start_number"));
        Assert.Equal("expr:gte(t,n_forced*1.002-0.017933)", command.ValueOf("-force_key_frames:0"));
        Assert.Equal("noise=drop='lt(pts*tb\\,249.498)'", command.ValueOf("-bsf:a"));
    }

    [Fact]
    public void ForPass_CutsItsSegmentsAsTheServersTranscodeDoes()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForPass(Setup, 249, 120, "/cache/transcodes/smoothmotion-abc/original"));

        Assert.Equal("0.501", command.ValueOf("-hls_time"));
        Assert.Equal("0", command.ValueOf("-bf:v:0"));
    }

    [Fact]
    public void ForPass_WritesFinishedSegmentsIntoThePluginsFolder()
    {
        var line = TrackCommand.ForPass(Setup, 249, 120, "/cache/transcodes/smoothmotion-abc/original");

        Assert.Equal("/cache/transcodes/smoothmotion-abc/original/abc%d.ts", FfmpegCommand.Parse(line).ValueOf("-hls_segment_filename"));
        Assert.EndsWith("-hls_playlist_type vod -hls_list_size 0 -hls_flags temp_file -y \"/cache/transcodes/smoothmotion-abc/original/abc.m3u8\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ForInterpolation_StartsTheServersCommandAtTheSegment()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForInterpolation(Setup, 249, "/cache/transcodes/smoothmotion-abc", Stream));

        Assert.Equal("00:04:09.498", command.ValueOf("-ss"));
        Assert.Equal("249", command.ValueOf("-start_number"));
        Assert.Equal("expr:gte(t,n_forced*1.002-0.017933)", command.ValueOf("-force_key_frames:0"));
        Assert.Equal("noise=drop='lt(pts*tb\\,249.498)'", command.ValueOf("-bsf:a"));
    }

    [Fact]
    public void ForInterpolation_CutsItsSegmentsAsTheServersTranscodeDoes()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForInterpolation(Setup, 249, "/cache/transcodes/smoothmotion-abc", Stream));

        Assert.Equal("0.501", command.ValueOf("-hls_time"));
        Assert.Equal("0", command.ValueOf("-bf:v:0"));
    }

    [Fact]
    public void ForInterpolation_SeeksTheSourceNotTheWorkersStream()
    {
        var line = TrackCommand.ForInterpolation(Setup, 249, "/cache/transcodes/smoothmotion-abc", Stream);

        Assert.Contains(
            "-noautorotate -ss 00:04:09.498 -i file:\"/media/av/A B.mp4\" -hwaccel vaapi -hwaccel_output_format vaapi -itsoffset 249.515933 "
            + "-f mpegts -analyzeduration 500000 -probesize 2000000 -rw_timeout 30000000 -i \"http://worker:8791/jobs/abc/stream\" -noautoscale",
            line,
            StringComparison.Ordinal);
        var command = FfmpegCommand.Parse(line);
        Assert.Equal("1:0", command.ValueOf("-map"));
        Assert.False(command.Contains("-r"));
        Assert.Equal("setsar=sar=1/1,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
    }

    [Fact]
    public void ForInterpolation_LeavesThePixelShapeAloneWhenTheSourceNamesNone()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForInterpolation(Setup with { PixelAspect = null }, 249, "/cache/transcodes/smoothmotion-abc", Stream));

        Assert.Equal("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=format=nv12", command.ValueOf("-vf"));
    }

    [Fact]
    public void ForInterpolation_WritesFinishedSegmentsIntoItsOwnFolder()
    {
        var line = TrackCommand.ForInterpolation(Setup, 249, "/cache/transcodes/smoothmotion-abc", Stream);

        var command = FfmpegCommand.Parse(line);
        Assert.Equal("/cache/transcodes/smoothmotion-abc/abc%d.ts", command.ValueOf("-hls_segment_filename"));
        Assert.EndsWith("-hls_playlist_type vod -hls_list_size 0 -hls_flags temp_file -y \"/cache/transcodes/smoothmotion-abc/abc.m3u8\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ForInterpolation_MovesASeekAndItsAudioDropToTheSegment()
    {
        var command = FfmpegCommand.Parse(TrackCommand.ForInterpolation(Setup with { Template = SeekCommand, PixelAspect = null }, 104, "/cache/transcodes/smoothmotion-abc", Stream));

        Assert.Equal("00:01:44.208", command.ValueOf("-ss"));
        Assert.Equal(1, command.CountOf("-ss"));
        Assert.Equal("noise=drop='lt(pts*tb\\,104.208)'", command.ValueOf("-bsf:a"));
        Assert.Equal(1, command.CountOf("-bsf:a"));
        Assert.Equal("104", command.ValueOf("-start_number"));
    }
}
