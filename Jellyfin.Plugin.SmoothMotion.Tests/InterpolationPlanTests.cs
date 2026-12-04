using System;
using Jellyfin.Plugin.SmoothMotion.Transcoding;
using Xunit;

namespace Jellyfin.Plugin.SmoothMotion.Tests;

public class InterpolationPlanTests
{
    // The command Jellyfin 12.4 built for an HLS transcode with VA-API on AMD, paths shortened.
    private const string VaapiCommand =
        "-analyzeduration 200M -probesize 1G -ss 00:30:47.460 -f mov,mp4,m4a,3gp,3g2,mj2 "
        + "-init_hw_device drm=dr:/dev/dri/renderD128 -init_hw_device vaapi=va@dr -init_hw_device vulkan=vk@dr -filter_hw_device vk "
        + "-hwaccel vaapi -hwaccel_output_format vaapi -noautorotate -i file:\"/media/av/A B.mp4\" -noautoscale -map_metadata -1 "
        + "-map_chapters -1 -threads 0 -map 0:0 -map 0:1 -map -0:s -codec:v:0 hevc_vaapi -tag:v:0 hvc1 -rc_mode VBR -b:v 294412 "
        + "-maxrate 294412 -bufsize 588824 -profile:v:0 main -sei -a53_cc -force_key_frames:0 \"expr:gte(t,n_forced*3)\" "
        + "-flags:v -global_header -bsf:v extract_extradata=remove=0 "
        + "-vf \"setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=w=960:h=540:format=nv12\" "
        + "-codec:a:0 copy -bsf:a noise=drop='lt(pts*tb\\,1847.460)' -copyts -avoid_negative_ts disabled -max_muxing_queue_size 2048 "
        + "-f hls -max_delay 5000000 -hls_time 3 -hls_segment_type fmp4 -hls_fmp4_init_filename \"abc-1.mp4\" -start_number 615 "
        + "-hls_segment_filename \"/cache/transcodes/abc%d.mp4\" -hls_playlist_type vod -hls_list_size 0 "
        + "-hls_segment_options movflags=+frag_discont+skip_sidx -y \"/cache/transcodes/abc.m3u8\"";

    // The live HLS path of 12.4 when it asks for 60 fps: an output rate, and no device named.
    private const string LiveVaapiCommand =
        "-analyzeduration 200M -probesize 1G -f matroska -hwaccel vaapi -hwaccel_output_format vaapi -noautorotate "
        + "-i file:\"/media/av/sample.mkv\" -noautoscale -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 -map -0:s "
        + "-codec:v:0 hevc_vaapi -tag:v:0 hvc1 -rc_mode VBR -b:v 19814060 -maxrate 19814060 -bufsize 39628120 -r 60 -sei -a53_cc "
        + "-force_key_frames:0 \"expr:gte(t,n_forced*3)\" -vf \"setparams=color_primaries=bt709,scale_vaapi=format=nv12\" "
        + "-codec:a:0 copy -copyts -avoid_negative_ts disabled -f hls -hls_time 3 -hls_playlist_type event -y \"/cache/transcodes/l.m3u8\"";

    private const string SoftwareCommand =
        "-analyzeduration 200M -probesize 1G -i file:\"/media/av/x.mp4\" -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 "
        + "-codec:v:0 libx264 -preset veryfast -crf 23 -vf \"setparams=color_primaries=bt709,scale=trunc(min(max(iw\\,ih*a)\\,1920)/2)*2:trunc(ow/a/2)*2,format=yuv420p\" "
        + "-codec:a:0 aac -f hls -hls_time 3 -y \"/cache/transcodes/x.m3u8\"";

    private static readonly Uri Stream = new("http://worker:8791/jobs/abc/stream");

    private static readonly InterpolationPlan Plan = new("/media/av/A B.mp4", "00:30:47.460", 0, 1920, 1080, new FrameRate(30000, 1001));

    [Fact]
    public void Rewrite_ReadsTheVideoFromTheWorkerDecodedLikeTheSource()
    {
        var rewritten = Plan.Rewrite(FfmpegCommand.Parse(VaapiCommand), Stream, 1847.476733m);

        Assert.Contains(
            "-i file:\"/media/av/A B.mp4\" -hwaccel vaapi -hwaccel_output_format vaapi -itsoffset 1847.476733 "
            + "-f mpegts -analyzeduration 500000 -probesize 2000000 -rw_timeout 30000000 -i \"http://worker:8791/jobs/abc/stream\" -noautoscale",
            rewritten,
            StringComparison.Ordinal);
        var command = FfmpegCommand.Parse(rewritten);
        Assert.Equal(2, command.CountOf("-i"));
        Assert.Equal("1:0", command.ValueOf("-map"));
        Assert.True(command.Contains("-map", "0:1"));
    }

    [Fact]
    public void Rewrite_DropsTheServersFpsFilterAndKeepsTheRestOfTheChain()
    {
        var command = VaapiCommand.Replace("-vf \"setparams=", "-vf \"fps=60,setparams=", StringComparison.Ordinal);

        var rewritten = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(command), Stream, 1847.476733m));

        Assert.Equal("setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=w=960:h=540:format=nv12", rewritten.ValueOf("-vf"));
    }

    [Fact]
    public void Rewrite_KeepsEscapedCommasInsideFilterArguments()
    {
        var command = SoftwareCommand.Replace("-vf \"setparams=", "-vf \"fps=60,setparams=", StringComparison.Ordinal);

        var rewritten = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(command), Stream, 1847.476733m));

        Assert.Equal("setparams=color_primaries=bt709,scale=trunc(min(max(iw\\,ih*a)\\,1920)/2)*2:trunc(ow/a/2)*2,format=yuv420p", rewritten.ValueOf("-vf"));
    }

    [Fact]
    public void Rewrite_KeepsTheServersFiltersAudioAndOutput()
    {
        var rewritten = Plan.Rewrite(FfmpegCommand.Parse(VaapiCommand), Stream, 1847.476733m);

        Assert.Contains("-vf \"setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709,scale_vaapi=w=960:h=540:format=nv12\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("-codec:a:0 copy -bsf:a noise=drop='lt(pts*tb\\,1847.460)' -copyts", rewritten, StringComparison.Ordinal);
        Assert.EndsWith("-hls_segment_options movflags=+frag_discont+skip_sidx -y \"/cache/transcodes/abc.m3u8\"", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void Rewrite_DropsTheOutputRateBecauseTheStreamCarriesIt()
    {
        var command = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(LiveVaapiCommand), Stream, 0));

        Assert.False(command.Contains("-r"));
        Assert.Equal("hevc_vaapi", command.ValueOf("-codec:v:0"));
    }

    [Fact]
    public void Rewrite_DecodesInSoftwareAndWithoutAnOffsetWhenTheSourceIs()
    {
        var plan = Plan with { Seek = null };

        var rewritten = plan.Rewrite(FfmpegCommand.Parse(SoftwareCommand), Stream, 0);

        Assert.Contains("-i file:\"/media/av/x.mp4\" -f mpegts -analyzeduration 500000 -probesize 2000000 -rw_timeout 30000000 -i \"http://worker:8791/jobs/abc/stream\"", rewritten, StringComparison.Ordinal);
        Assert.Equal("1:0", FfmpegCommand.Parse(rewritten).ValueOf("-map"));
    }

    [Fact]
    public void ToJob_CarriesSizeRatesSeekAndDevice()
    {
        var job = Plan.ToJob(new Uri("http://jellyfin:8096/SmoothMotion/Source/t"), "phone");

        Assert.Equal(new InterpolationJob(new Uri("http://jellyfin:8096/SmoothMotion/Source/t"), "00:30:47.460", 0, 1920, 1080, "30000/1001", "60000/1001", "phone"), job);
    }

    [Fact]
    public void Parse_KeepsQuotedArgumentsWhole()
    {
        var command = FfmpegCommand.Parse(VaapiCommand);

        Assert.Equal("/media/av/A B.mp4", command.ValueOf("-i")?["file:".Length..]);
        Assert.Equal("expr:gte(t,n_forced*3)", command.ValueOf("-force_key_frames:0"));
        Assert.Equal(VaapiCommand, command.ToString());
    }
}
