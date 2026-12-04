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

    private const string SoftwareCommand =
        "-analyzeduration 200M -probesize 1G -i file:\"/media/av/x.mp4\" -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 "
        + "-codec:v:0 libx264 -preset veryfast -crf 23 -vf \"setparams=color_primaries=bt709,scale=trunc(min(max(iw\\,ih*a)\\,1920)/2)*2:trunc(ow/a/2)*2,format=yuv420p\" "
        + "-codec:a:0 aac -f hls -hls_time 3 -y \"/cache/transcodes/x.m3u8\"";

    // The live HLS path of 12.4 with VA-API, when the server names no device and asks for 60 fps.
    private const string LiveVaapiCommand =
        "-analyzeduration 200M -probesize 1G -f matroska -hwaccel vaapi -hwaccel_output_format vaapi -noautorotate "
        + "-i file:\"/media/av/sample.mkv\" -noautoscale -map_metadata -1 -map_chapters -1 -threads 0 -map 0:0 -map 0:1 -map -0:s "
        + "-codec:v:0 hevc_vaapi -tag:v:0 hvc1 -rc_mode VBR -b:v 19814060 -maxrate 19814060 -bufsize 39628120 -r 60 -sei -a53_cc "
        + "-force_key_frames:0 \"expr:gte(t,n_forced*3)\" -vf \"setparams=color_primaries=bt709,scale_vaapi=format=nv12\" "
        + "-codec:a:0 copy -copyts -avoid_negative_ts disabled -f hls -hls_time 3 -hls_playlist_type event -y \"/cache/transcodes/l.m3u8\"";

    private const string Device = "/dev/dri/renderD128";

    private static readonly InterpolationPlan Plan = new("/media/av/A B.mp4", "00:30:47.460", 0, 1920, 1080, new FrameRate(30000, 1001));

    [Fact]
    public void Rewrite_OpensTheConfiguredDeviceWhenTheServerNamesNone()
    {
        var plan = Plan with { Seek = null };

        var rewritten = FfmpegCommand.Parse(plan.Rewrite(FfmpegCommand.Parse(LiveVaapiCommand), "/tmp/p", Device));

        Assert.Equal(Device, rewritten.ValueOf("-vaapi_device"));
        Assert.False(rewritten.Contains("-filter_hw_device"));
        Assert.Equal("format=nv12,hwupload", rewritten.ValueOf("-vf"));
    }

    [Fact]
    public void Rewrite_DropsTheOutputRateBecauseThePipeCarriesIt()
    {
        var rewritten = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(LiveVaapiCommand), "/tmp/p", Device));

        Assert.False(rewritten.Contains("-r"));
        Assert.Equal("60000/1001", rewritten.ValueOf("-framerate"));
    }

    [Fact]
    public void Rewrite_ReadsTheVideoFromThePipeAtTheSeekPosition()
    {
        var rewritten = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(VaapiCommand), "/cache/transcodes/abc.1.smoothmotion", Device));

        Assert.Contains(
            "-i file:\"/media/av/A B.mp4\" -f rawvideo -pix_fmt yuv420p -video_size 1920x1080 -framerate 60000/1001 "
            + "-itsoffset 00:30:47.460 -i \"/cache/transcodes/abc.1.smoothmotion\" -noautoscale",
            rewritten.ToString(),
            System.StringComparison.Ordinal);
        Assert.Equal(2, rewritten.CountOf("-i"));
        Assert.Equal("1:0", rewritten.ValueOf("-map"));
        Assert.Contains("0:1", rewritten.ValuesOf("-map"));
    }

    [Fact]
    public void Rewrite_UploadsToTheVaapiDeviceForAVaapiEncoder()
    {
        var rewritten = FfmpegCommand.Parse(Plan.Rewrite(FfmpegCommand.Parse(VaapiCommand), "/tmp/p", Device));

        Assert.Equal("format=nv12,hwupload", rewritten.ValueOf("-vf"));
        Assert.Equal("va", rewritten.ValueOf("-filter_hw_device"));
        Assert.Equal("hevc_vaapi", rewritten.ValueOf("-codec:v:0"));
    }

    [Fact]
    public void Rewrite_KeepsTheAudioAndOutputSettings()
    {
        var rewritten = Plan.Rewrite(FfmpegCommand.Parse(VaapiCommand), "/tmp/p", Device);

        Assert.Contains("-codec:a:0 copy -bsf:a noise=drop='lt(pts*tb\\,1847.460)' -copyts", rewritten, System.StringComparison.Ordinal);
        Assert.EndsWith("-hls_segment_options movflags=+frag_discont+skip_sidx -y \"/cache/transcodes/abc.m3u8\"", rewritten, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Rewrite_GivesASoftwareEncoderPlainFramesWithoutAnOffset()
    {
        var plan = Plan with { Seek = null };

        var rewritten = FfmpegCommand.Parse(plan.Rewrite(FfmpegCommand.Parse(SoftwareCommand), "/tmp/p", Device));

        Assert.Equal("format=yuv420p", rewritten.ValueOf("-vf"));
        Assert.False(rewritten.Contains("-itsoffset"));
        Assert.Equal("1:0", rewritten.ValueOf("-map"));
    }

    [Fact]
    public void DecoderCommand_SeeksScalesAndKeepsTheSourceRate()
    {
        var command = string.Join(' ', Plan.DecoderCommand("/usr/lib/jellyfin-ffmpeg/ffmpeg"));

        Assert.Equal(
            "/usr/lib/jellyfin-ffmpeg/ffmpeg -nostdin -hide_banner -loglevel error -ss 00:30:47.460 -i file:/media/av/A B.mp4 -map 0:0 "
            + "-an -sn -dn -vf scale=1920:1080:flags=bicubic,format=yuv420p -fps_mode cfr -r 30000/1001 -f rawvideo pipe:1",
            command);
    }

    [Fact]
    public void InterpolatorCommand_PassesSizeAndBothRates()
    {
        var command = string.Join(' ', Plan.InterpolatorCommand("/rt/smoothmotion-interp", "/rt/mvtools.so"));

        Assert.Equal("/rt/smoothmotion-interp 1920 1080 30000 1001 60000 1001 /rt/mvtools.so", command);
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
