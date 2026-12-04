# jellyfin-plugin-smoothmotion

A Jellyfin plugin that plays video below 60 fps at 60 fps, interpolating the missing frames on the server
while it transcodes, so every client that plays the stream gets the smooth motion.

## What it does

The video player's quality list gets one more choice, "60 fps (interpolated)":

- Picking it restarts the video at the same position, now transcoded at 60 fps. The player keeps the choice
  for later videos, like any quality; picking Auto or a bitrate turns it off.
- Video at 59.94 fps or more plays as before.
- 29.97 and 23.976 fps become 59.94 fps; 30, 25 and 24 fps become 60 fps.
- Interpolated video is at most 1080p. Larger sources are scaled down to it.

The server decodes the source, raises the frame rate with MVTools' FlowFPS, the block-matching motion
compensation that TVs and SVP use, and encodes the result with its own settings, VA-API included.

The quality list belongs to the web client, which the official Android app also uses.

## What it costs

Measured on a Ryzen 7 8845HS, with 4 of its cores given to the server:

- 1080p at 29.97 fps plays at 59.94 fps 1.2 times faster than real time, through the whole transcode with
  VA-API encoding.
- While it runs, the interpolation takes about three cores and up to 950 MiB of memory.

That leaves room for one interpolated stream at a time.

## What it does not do

- It works on HLS transcodes only, which is what the web client plays.
- It leaves HDR, deeper than 8-bit and interlaced video alone, and transcodes that burn in subtitles. Those
  play the way the server plays them; at 60 fps it repeats frames instead of interpolating them.
- Clients with their own player, such as Findroid, Android TV or the Android app's integrated player, do not
  show the choice.

## Requirements

- Jellyfin 12 on x86-64 Linux, from the official image or the Debian package. Both are Debian 13.
- The runtime folder: the interpolator and the libraries it runs on.

## Building

```sh
dotnet build -c Release
dotnet test
```

The plugin is `Jellyfin.Plugin.SmoothMotion/bin/Release/net10.0/Jellyfin.Plugin.SmoothMotion.dll`.

The runtime is built in a Debian 13 container. The script fetches VapourSynth, zimg and MVTools at fixed
releases and compiles the interpolator in `native/smoothmotion-interp`:

```sh
docker run --rm -v "$PWD:/src" -v /path/to/work:/work debian:trixie /src/native/build-runtime.sh
```

The runtime ends up in `/path/to/work/build/runtime`, about 11 MB.

## Installing by hand

1. Stop the server.
2. Create `plugins/SmoothMotion_0.1.0.0/` in the server's data directory and copy the DLL into it.
3. Copy the `runtime` folder next to the DLL, keeping its executable bits. The server's user has to be able
   to run `runtime/smoothmotion-interp`.
4. Start the server. Its log says `Transcodes asking for 60 fps are interpolated; runtime installed: True`
   when a transcode is first requested.
5. Reload the web client once, so it fetches the page that carries the plugin's script.

## License

GPL-3.0. See [LICENSE](LICENSE).

The runtime is not part of this repository. It is built from the upstream sources, and each part keeps its
own license: VapourSynth LGPL-2.1, MVTools GPL-2.0, zimg WTFPL and FFTW GPL-2.0 or later.
