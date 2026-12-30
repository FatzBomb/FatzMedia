#!/bin/sh
# Runs the fuzz targets built in a FA_FUZZ tree (see CMakeLists.txt).
#   tests/fuzz/run.sh BUILD_DIR OUT_DIR [EXECS] [target...]
# Targets: stream_<fmt> (aac mp3 flac mkv mp4 caf avi flv mpeg wavpack ogg asf dolby dts ape, seeded from tests/data; wav midi
# tracker dsd, seeded from seeds/), tags, zip, archive (tar, gz, bz2, xz, ZIP methods), hls (playlists, .pls / .m3u, TS), net (cookies, a loopback web server), sound, soundfont, cue,
# cdg (seeds/), font (tests/data/fonts). stream_zip runs the ZIP seeds through the stream and tag readers.
# cdg runs EXECS / 20 times: each input is drawn with scaling and effects, about 3 a second under the sanitizers.
# Needs python3 for make_seeds.py.
set -e
B=${1:?build dir}; OUT=${2:?out dir}; N=${3:-1000000}; shift 3 2>/dev/null || shift $#
D=$(cd "$(dirname "$0")" && pwd); DATA=$D/../data
python3 "$D/make_seeds.py"
export ASAN_OPTIONS=detect_leaks=1:max_allocation_size_mb=1024:abort_on_error=1:handle_abort=0
export UBSAN_OPTIONS=print_stacktrace=1:halt_on_error=1:abort_on_error=1
[ $# -gt 0 ] || set -- stream_aac stream_mp3 stream_flac stream_mkv stream_mp4 stream_caf stream_avi stream_flv stream_mpeg stream_wavpack stream_ogg stream_asf stream_ape \
  stream_dolby stream_dts stream_wav stream_midi stream_tracker stream_dsd stream_zip tags zip archive hls net sound soundfont cue cdg font
for t in "$@"; do
  n=$N
  case $t in
    stream_aac) bin=fuzz_stream; seeds="$DATA/aac $DATA/net/tone.aac $DATA/tone.aac $DATA/aac.m4a $DATA/aac51.m4a $DATA/aac_switch.aac" ;;
    stream_mp3) bin=fuzz_stream; seeds="$DATA/mp3 $DATA/tone.mp3 $DATA/net" ;;
    stream_flac) bin=fuzz_stream; seeds="$DATA/flac $DATA/alac" ;;
    stream_mkv) bin=fuzz_stream; seeds="$DATA/av_tracks.mkv $DATA/opus.webm $DATA/flac/tone_flac.mkv $DATA/alac/alac16.mkv" ;;
    stream_mp4) bin=fuzz_stream; seeds="$DATA/av_tracks.mp4 $DATA/frag.mp4 $DATA/pcm.mov $DATA/alac.m4a $DATA/flac/tone_flac.mp4" ;;
    stream_caf) bin=fuzz_stream; seeds="$DATA/caf" ;;
    stream_avi) bin=fuzz_stream; seeds="$DATA/avi" ;;
    stream_flv) bin=fuzz_stream; seeds="$DATA/flv" ;;
    stream_mpeg) bin=fuzz_stream; seeds="$DATA/mpeg/ps_*.* $DATA/mpeg/vcd.dat $DATA/mpeg/ts_[a-m]*.ts $DATA/mpeg/m2ts_ac3.m2ts $DATA/mpeg/ts_two_audio.ts $DATA/mpeg/dvrms_*" ;;
    stream_wavpack) bin=fuzz_stream; seeds="$DATA/wavpack" ;;
    stream_ogg) bin=fuzz_stream; seeds="$DATA/ogg $DATA/flac/tone.oga $DATA/flac/surround.oga $DATA/tags/tags.opus" ;;
    stream_asf) bin=fuzz_stream; seeds="$DATA/asf" ;;
    stream_ape) bin=fuzz_stream; seeds="$DATA/ape" ;;
    stream_dolby) bin=fuzz_stream; seeds="$DATA/tone.ac3 $DATA/tone.eac3 $DATA/dolby/tone_ac3.mp4 $DATA/dolby/tone_eac3.mkv $DATA/dolby/*.ec3" ;;
    stream_dts) bin=fuzz_stream; seeds="$DATA/dts $DATA/mpeg/ts_dts.ts" ;;
    stream_wav) bin=fuzz_stream; seeds="$D/seeds/wav $DATA/tags/tags.aiff" ;;
    stream_midi) bin=fuzz_stream; seeds="$D/seeds/midi" ;;
    stream_tracker) bin=fuzz_stream; seeds="$D/seeds/tracker" ;;
    stream_dsd) bin=fuzz_stream; seeds="$D/seeds/dsd" ;;
    stream_zip) bin=fuzz_stream; seeds="$D/seeds/zip" ;;
    tags) bin=fuzz_tags; seeds="$DATA/tags $D/seeds/tags $D/seeds/midi $D/seeds/dsd $D/seeds/zip $DATA/mp3 $DATA/flac $DATA/caf" ;;
    zip) bin=fuzz_zip; seeds="$D/seeds/zip" ;;
    archive) bin=fuzz_archive; seeds="$D/seeds/archive $D/seeds/zip" ;;
    hls) bin=fuzz_hls; seeds="$D/seeds/hls" ;;
    net) bin=fuzz_net; seeds="$D/seeds/net" ;;
    sound) bin=fuzz_sound; seeds="$D/seeds/sound" ;;
    soundfont) bin=fuzz_soundfont; seeds="$D/seeds/soundfont" ;;
    cue) bin=fuzz_cue; seeds="$D/seeds/cue" ;;
    cdg) bin=fuzz_cdg; seeds="$D/seeds/cdg"; n=$(( (N + 19) / 20 )) ;;
    font) bin=fuzz_font; seeds="$DATA/fonts/*.ttf $DATA/fonts/*.otf $DATA/fonts/*.ttc" ;;
    *) echo "unknown target $t"; exit 2 ;;
  esac
  echo "== $t"
  "$B/bin/$bin" -n "$n" -m "${FUZZ_MAXLEN:-131072}" -s "${FUZZ_SEED:-1}" -o "$OUT/$t" $seeds
done
