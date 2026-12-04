# jellyfin-plugin-smoothmotion

A Jellyfin plugin that plays video below 60 fps at 60 fps. A worker container interpolates the missing
frames while the server transcodes, so every client that plays the stream gets the smooth motion.

## What it does

The video player's quality list gets one more choice, "60 fps (interpolated)":

- Picking it restarts the video at the same position, now transcoded at 60 fps. The player keeps the choice
  for later videos, like any quality; picking Auto or a bitrate turns it off.
- A start or a seek is at least as fast as without interpolation: the first seconds play as they are,
  then the interpolated frames take over.
- Video at 59.94 fps or more plays as before.
- 29.97 and 23.976 fps become 59.94 fps; 30, 25 and 24 fps become 60 fps.
- Interpolated video is at most 1080p. Larger sources are scaled down to it.

The quality list belongs to the web client, which the official Android app also uses. The choice appears
once the plugin's settings name a worker.

## How it works

An interpolated playback has two tracks of the same HLS segments:

1. The source as it is. The server transcodes it as it does any video, many times faster than playback,
   and here it runs on to the end whatever the player does. Where the player seeks ahead of it, the plugin
   starts a short transcode of its own at the target. Nothing made is thrown away, so the track fills up,
   and a seek into any part of it is answered at once.
2. The interpolated video. The plugin runs the server's ffmpeg once more, with its video taken from the
   worker. The worker downloads the source from the server through a one-time address, decodes it on the
   GPU, raises the frame rate with MVTools' FlowFPS (the block-matching motion compensation TVs and SVP use)
   and sends it back as a nearly lossless HEVC stream. This run writes its segments a little faster than
   playback, starting a few segments after where the player is.
3. For each segment the player asks for, the plugin sends the interpolated one if it is ready before the
   player runs out of video, and the other one otherwise.

So a start or a seek plays the video as it is for some seconds and then turns smooth, in the same stream
and without a reload. A slow, busy or missing worker costs smoothness; it does not stall playback.

Left to the server, a seek past what it has transcoded stops its transcode and starts another at the
target. The part it was working on is never finished, and the next seek finds nothing either; that is why
the plugin answers the segment requests of these playbacks itself.

A player can only mix the two tracks if they cut their segments at the same frames and a segment of one
reads like a segment of the other:

- The server's playlist rounds a segment up to whole source frames and milliseconds, 1.002 seconds for one
  second of 29.97 fps video, while its transcodes force a keyframe every whole second from their first frame.
  A transcode that has run for ten minutes is more than a second off one started there. Every transcode of
  the plugin puts its keyframes where the playlist puts its segments.
- An MP4 segment counts time in a unit that its track's header names, and ffmpeg picks the unit by frame
  rate. A player reads all segments with the one header it loaded, so both tracks use the same unit.
- The interpolated frames get the source's own timestamps and pixel shape, which the worker's stream does
  not carry.

A browser that plays HLS by itself, as Chrome does, finishes the segment it is loading before it asks for
the one a seek needs, and that segment may be waiting for its interpolated version. The plugin's script in
the web client tells the server of a seek the moment it starts, and the server answers the waiting request
with what it has.

The worker can run on any machine that reaches the server, so moving it to stronger hardware means starting
the container there and changing its address in the plugin's settings. Without a GPU it decodes and encodes
in software.

## What it costs

Measured on a Ryzen 7 8845HS with its Radeon 780M, with the server and the worker together in a container
limited to 4 cores, playing 1080p at 29.97 fps in Chromium's own HLS player:

- A seek into what has been transcoded shows its picture after 0.1 seconds. A seek past it takes 0.5 seconds,
  0.85 at worst; the server's own transcode, without the plugin, took 0.9 to 1.7 seconds for the same seeks.
- The track of the source as it is fills at 13 times the speed of playback, so a five-minute video is
  all there after half a minute and a two-hour film after ten.
- Interpolated video comes 5 to 11 seconds after a start or a seek: a run needs 1.5 to 3 seconds for its
  first segment, and the player has loaded the next seconds by then. It is made 1.2 to 1.3 times faster than
  real time.
- The worker takes about 3.7 cores and 1.1 GiB per stream. On the server, the interpolated run's ffmpeg takes
  a twentieth of a core and 70 MiB, and the transcodes of the source as it is an eighth of a core while
  they run, all encoding on the GPU.
- Interpolated streams use one-second HLS segments, so that the first segment after a seek is ready sooner
  and the switch to interpolated video comes sooner.
- Both tracks keep their segments until playback stops, so an interpolated playback takes about twice the
  transcoding cache of a plain one.
- The worker downloads only what it decodes. Starting at 4:00 of a five-minute MP4 took 20 MB of it, and ffmpeg
  seeks into an hour of a two-hour MP4 after reading 10 MB, so a long video does not start slower.

That leaves room for one interpolated stream at a time. A device's next run, after a seek or with another
video, takes over its slot; a second device plays the video as it is until the worker is free.

## What it does not do

- It works on HLS transcodes only, which is what the web client plays.
- Video whose length the server does not know, which it plays like a live stream, plays as it is.
- It leaves HDR, deeper than 8-bit and interlaced video alone, and transcodes that burn in subtitles or
  decode on hardware other than VA-API. Those play the way the server plays them.
- Clients with their own player, such as Findroid, Android TV or the Android app's integrated player, do not
  show the choice.

## Requirements

- Jellyfin 12 on Linux.
- Docker on the machine that runs the worker, ideally with a VA-API GPU at `/dev/dri/renderD128`.

## Running the worker

```sh
docker run -d --name smoothmotion-worker --restart unless-stopped -p 8791:8791 \
  --device /dev/dri --group-add <render group id> \
  -e SMOOTHMOTION_TOKEN=<a long random secret> ghcr.io/hicirtech/smoothmotion-worker:<release>
```

- `<release>` is the plugin's release, such as `0.1.0`; the worker and the plugin of one release belong
  together.
- `SMOOTHMOTION_MAX_JOBS` (default 1) bounds the streams it interpolates at once; a server asking for more
  plays the rest without interpolation.
- `SMOOTHMOTION_VAAPI_DEVICE` (default `/dev/dri/renderD128`) picks the GPU; an empty value means software.
- `GET /health` reports whether it found the GPU and how many jobs it can still take.

## Installing the plugin

1. In the server's dashboard, add this address to the plugin repositories:
   `https://github.com/HicirTech/jellyfin-plugin-smoothmotion/releases/latest/download/manifest.json`
2. Install SmoothMotion from the plugin catalog and restart the server.
3. Open Dashboard > Plugins > SmoothMotion and fill in the worker's address, its token and this server's
   address as the worker reaches it.
4. Reload the web client once, so it fetches the page that carries the plugin's script.

To install it by hand instead of steps 1 and 2, stop the server, unpack the release's zip into
`plugins/SmoothMotion_<version>/` in the server's data directory (`0.1.0.0` is the version of release
`0.1.0`) and start the server.

## Building

```sh
dotnet build -c Release
dotnet test
docker build -f SmoothMotion.Worker/Dockerfile -t smoothmotion-worker .
```

The plugin is `Jellyfin.Plugin.SmoothMotion/bin/Release/net10.0/Jellyfin.Plugin.SmoothMotion.dll`. The image
compiles VapourSynth, zimg and MVTools at fixed releases, with the interpolator in `native/smoothmotion-interp`,
and takes ffmpeg from the Jellyfin package repository.

## Releasing

Set the version in `Directory.Build.props` and `build.yaml`, and describe the release in the `changelog` of
`build.yaml`. Once that is merged, push the version's tag: `v0.1.0` for `0.1.0.0`. The `build` workflow then
publishes the plugin's zip and its repository manifest as a GitHub release, and the worker image to the
GitHub container registry under the release's number and as `latest`.

## License

GPL-3.0. See [LICENSE](LICENSE).

The worker image also carries VapourSynth (LGPL-2.1), MVTools (GPL-2.0), zimg (WTFPL), FFTW (GPL-2.0 or
later), the .NET runtime (MIT) and Jellyfin's ffmpeg build, each under its own license. The image holds
their texts under `/opt/smoothmotion` and `/usr/share/doc`.
