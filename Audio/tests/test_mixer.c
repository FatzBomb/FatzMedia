/* White-box tests of the DJ mixer and deck loops. The mixer's device runs on the
 * null backend and is stopped right after it is made, so this test plays the part
 * of the audio thread (fa_device_render_output) and checks the samples. Deck
 * loops are checked sample by sample on a plain device, where the mix is exact
 * (the mixer's isolator is an allpass, so it moves samples). */
#if !defined(_WIN32)
#  define _POSIX_C_SOURCE 200809L
#endif
#include "mixer.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#if defined(__APPLE__)
#  include <TargetConditionals.h>
#endif

#include "test_util.h"

static fa_engine* g_engine;
static fa_device* g_dev;     /* plain device for the loop tests, never started */
static uint32_t g_rate;

/* ---- media ------------------------------------------------------------------ */

/* 16-bit mono WAV at `rate`. kind 0: a sawtooth whose value encodes the frame index
 * modulo 4096 (exact in float); kind 1: a sine of `hz` at amplitude 0.25. */
static uint8_t* make_wav(uint32_t rate, uint32_t frames, int kind, double hz, size_t* size)
{
    size_t data = (size_t)frames * 2, n = 44 + data;
    uint8_t* b = (uint8_t*)malloc(n);
    uint32_t i, v;
    memcpy(b, "RIFF", 4); v = (uint32_t)(n - 8); memcpy(b + 4, &v, 4); memcpy(b + 8, "WAVEfmt ", 8);
    v = 16; memcpy(b + 16, &v, 4);
    b[20] = 1; b[21] = 0; b[22] = 1; b[23] = 0;
    memcpy(b + 24, &rate, 4); v = rate * 2; memcpy(b + 28, &v, 4);
    b[32] = 2; b[33] = 0; b[34] = 16; b[35] = 0;
    memcpy(b + 36, "data", 4); v = (uint32_t)data; memcpy(b + 40, &v, 4);
    for (i = 0; i < frames; i++) {
        int16_t sv = kind == 0 ? (int16_t)((int)(i % 4096) * 8 - 16384)
                               : (int16_t)lrint(8192.0 * sin(2.0 * 3.14159265358979 * hz * i / rate));
        memcpy(b + 44 + (size_t)i * 2, &sv, 2);
    }
    *size = n;
    return b;
}

static fa_stream* open_wav(uint32_t frames, int kind, double hz)
{
    size_t n;
    uint8_t* wav = make_wav(g_rate, frames, kind, hz, &n);
    fa_stream* s = NULL;
    if (fa_stream_open_memory(g_engine, wav, n, NULL, &s) != FA_OK) s = NULL;
    free(wav);
    return s;
}

/* The sawtooth's frame index (mod 4096) of a sample. */
static int saw_index(float v) { return (int)lrintf((v * 32768.0f + 16384.0f) / 8.0f); }

/* Acts as the audio callback of the plain device for one stream. */
static void render(fa_stream* s, float* out, uint32_t frames)
{
    int i;
    for (i = 0; i < 2000; i++) {
        if (fa_ring_readable(&s->ring) >= (int64_t)frames || fa_load32(&s->eof)) break;
        fa_sleep_ms(1);
    }
    memset(out, 0, (size_t)frames * 2 * sizeof(float));
    fa_fetch_add64(&g_dev->epoch, 1);
    fa_stream_mix(s, g_dev, out, frames);
    fa_fetch_add64(&g_dev->clock, frames);
    fa_fetch_add64(&g_dev->epoch, 1);
}

/* Renders `frames` and appends the sawtooth indices (left channel) to idx[*n]. */
static void render_saw(fa_stream* s, uint32_t frames, int* idx, int* n)
{
    float out[2 * 512];
    while (frames > 0) {
        uint32_t k = frames < 512 ? frames : 512, i;
        render(s, out, k);
        for (i = 0; i < k; i++) idx[(*n)++] = saw_index(out[i * 2]);
        frames -= k;
    }
}

/* Index of the first place where idx stops counting up by one (mod 4096), from `from`. */
static int first_jump(const int* idx, int n, int from)
{
    int i;
    for (i = from + 1; i < n; i++)
        if (idx[i] != (idx[i - 1] + 1) % 4096) return i;
    return -1;
}

/* I/O over a memory WAV that counts seeks and fails them on request. */
typedef struct mem_io {
    uint8_t* data;
    int64_t size, pos;
    fa_atomic32 seeks, fail_seeks;
} mem_io;

static int64_t FA_CALL mio_read(void* user, void* buffer, size_t bytes)
{
    mem_io* m = (mem_io*)user;
    int64_t n = m->size - m->pos;
    if (n > (int64_t)bytes) n = (int64_t)bytes;
    memcpy(buffer, m->data + m->pos, (size_t)n);
    m->pos += n;
    return n;
}

static fa_result FA_CALL mio_seek(void* user, int64_t offset)
{
    mem_io* m = (mem_io*)user;
    fa_fetch_add32(&m->seeks, 1);
    if (fa_load32(&m->fail_seeks) || offset < 0 || offset > m->size) return FA_ERROR_IO;
    m->pos = offset;
    return FA_OK;
}

static int64_t FA_CALL mio_length(void* user) { return ((mem_io*)user)->size; }

/* A sawtooth stream reading through `m` (freed by the caller after the close). */
static fa_stream* open_saw_io(mem_io* m, uint32_t frames)
{
    fa_io_callbacks io;
    size_t n;
    fa_stream* s = NULL;
    memset(m, 0, sizeof(*m));
    memset(&io, 0, sizeof(io));
    m->data = make_wav(g_rate, frames, 0, 0.0, &n);
    m->size = (int64_t)n;
    io.read = mio_read;
    io.seek = mio_seek;
    io.length = mio_length;
    if (fa_stream_open_io(g_engine, &io, m, NULL, &s) != FA_OK) s = NULL;
    return s;
}

/* ---- events ----------------------------------------------------------------- */

typedef struct recorder {
    fa_mutex lock;
    int looped;
} recorder;

static void FA_CALL record(const fa_event* ev, void* user)
{
    recorder* r = (recorder*)user;
    fa_mutex_lock(&r->lock);
    if (ev->type == FA_EVENT_LOOPED) r->looped++;
    fa_mutex_unlock(&r->lock);
}

static int looped_events(recorder* r, int wait_for)
{
    int n = 0, tries;
    for (tries = 0; tries < 200; tries++) {
        fa_mutex_lock(&r->lock);
        n = r->looped;
        fa_mutex_unlock(&r->lock);
        if (n >= wait_for) break;
        fa_sleep_ms(5);
    }
    return n;
}

/* ---- deck loops (plain device, exact samples) --------------------------------- */

static fa_stream* playing_saw(uint32_t frames)
{
    fa_stream* s = open_wav(frames, 0, 0.0);
    if (!s) return NULL;
    if (fa_stream_attach(s, g_dev, NULL) != FA_OK || fa_stream_play(s) != FA_OK) { fa_stream_close(s); return NULL; }
    return s;
}

/* A loop whose out point the decoder has not reached yet is taken where it decodes. */
static void test_loop_ahead_of_decoder(void)
{
    fa_stream* s = playing_saw(400000);
    int* idx = (int*)malloc(sizeof(int) * 300000), n = 0, j;
    fa_frames pos = 0;
    recorder rec;
    CHECK(s && idx);
    memset(&rec, 0, sizeof(rec));
    fa_mutex_init(&rec.lock);
    fa_stream_set_event_callback(s, record, &rec);
    render_saw(s, 1024, idx, &n);
    CHECK_EQ(fa_stream_set_loop_region(s, 100000, 120000), FA_OK);
    render_saw(s, 140000, idx, &n);
    /* 0..119999 straight, then back to 100000. */
    j = first_jump(idx, n, 0);
    CHECK_EQ(j, 120000);
    CHECK_EQ(idx[j], 100000 % 4096);
    CHECK_EQ(first_jump(idx, n, j), 140000);   /* the second turn */
    CHECK(looped_events(&rec, 2) >= 2);
    fa_stream_get_position(s, &pos);
    CHECK(pos >= 100000 && pos < 120000);
    fa_stream_set_event_callback(s, NULL, NULL);
    fa_stream_close(s);
    fa_mutex_destroy(&rec.lock);
    free(idx);
}

/* An out point inside the decoded-ahead audio but ahead of the mix: joined exactly there. */
static void test_loop_out_inside_ring(void)
{
    fa_stream* s = playing_saw(200000);
    int idx[20000], n = 0, j, i;
    CHECK(s);
    render_saw(s, 2048, idx, &n);
    for (i = 0; i < 2000 && fa_ring_readable(&s->ring) < 8000; i++) fa_sleep_ms(1);
    CHECK(fa_ring_readable(&s->ring) >= 8000);           /* decoded well past the out point */
    CHECK_EQ(fa_stream_set_loop_region(s, 500, 3500), FA_OK);
    render_saw(s, 8000, idx, &n);
    j = first_jump(idx, n, 0);
    CHECK_EQ(j, 3500);
    CHECK_EQ(idx[j], 500);
    CHECK_EQ(first_jump(idx, n, j), 3500 + 3000);
    fa_stream_close(s);
}

/* An out point the mix just passed ("loop out" pressed late): back into the loop at
 * once, at the phase it would have had. */
static void test_loop_out_just_passed(void)
{
    fa_stream* s = playing_saw(200000);
    int idx[20000], n = 0, j, margin = (int)(g_rate * 15 / 1000), want, i;
    CHECK(s);
    render_saw(s, 3000, idx, &n);
    /* The join is a margin ahead of the mix only once the deck has decoded that far. */
    for (i = 0; i < 2000 && fa_ring_readable(&s->ring) < (uint32_t)margin + 512; i++) fa_sleep_ms(1);
    CHECK_EQ(fa_stream_set_loop_region(s, 500, 2800), FA_OK);
    render_saw(s, 6000, idx, &n);
    j = first_jump(idx, n, 0);
    CHECK_EQ(j, 3000 + margin);                       /* the join, a margin ahead of the mix */
    want = 500 + (3000 + margin - 2800) % 2300;
    CHECK_EQ(idx[j], want);
    CHECK_EQ(idx[first_jump(idx, n, j)], 500);         /* and loops at 2800 from then on */
    fa_stream_close(s);
}

/* An out point far behind: to the in point. */
static void test_loop_far_behind_goes_to_in(void)
{
    fa_stream* s = playing_saw(200000);
    int* idx = (int*)malloc(sizeof(int) * 80000), n = 0, j, margin = (int)(g_rate * 15 / 1000), i;
    fa_frames pos = 0;
    CHECK(s && idx);
    render_saw(s, 60000, idx, &n);
    for (i = 0; i < 2000 && fa_ring_readable(&s->ring) < (uint32_t)margin + 512; i++) fa_sleep_ms(1);
    CHECK_EQ(fa_stream_set_loop_region(s, 500, 2500), FA_OK);
    render_saw(s, 4000, idx, &n);
    j = first_jump(idx, n, 0);
    CHECK_EQ(j, 60000 + margin);
    CHECK_EQ(idx[j], 500);
    fa_stream_get_position(s, &pos);
    CHECK(pos >= 500 && pos < 2500);
    fa_stream_close(s);
    free(idx);
}

/* Turning the loop off after it has turned carries on from where it is, past the
 * old out point. */
static void test_loop_off_carries_on(void)
{
    fa_stream* s = playing_saw(200000);
    int idx[30000], n = 0, j, margin = (int)(g_rate * 15 / 1000);
    fa_frames in = -1, out = -1;
    CHECK(s);
    CHECK_EQ(fa_stream_set_loop_region(s, 500, 2500), FA_OK);
    render_saw(s, 3000, idx, &n);                      /* turned once: at 1000 now */
    CHECK_EQ(first_jump(idx, n, 0), 2500);
    CHECK_EQ(fa_stream_set_loop_region(s, 0, 0), FA_OK);
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(out, 0);
    render_saw(s, 6000, idx, &n);
    /* The join (margin ahead) continues the count, and 2500 passes without a turn. */
    j = first_jump(idx, n, 2600);
    CHECK_EQ(j, -1);
    CHECK_EQ(idx[n - 1], (1000 + 6000 - 1) % 4096);
    (void)margin;
    fa_stream_close(s);
}

/* A seek past the out point leaves the loop. */
static void test_seek_past_loop_leaves_it(void)
{
    fa_stream* s = playing_saw(200000);
    int idx[8000], n = 0;
    fa_frames in = -1, out = -1;
    CHECK(s);
    CHECK_EQ(fa_stream_set_loop_region(s, 500, 2500), FA_OK);
    render_saw(s, 1000, idx, &n);
    CHECK_EQ(fa_stream_seek(s, 50000), FA_OK);
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(out, 0);
    n = 0;
    render_saw(s, 4000, idx, &n);
    CHECK_EQ(idx[0], 50000 % 4096);
    CHECK_EQ(first_jump(idx, n, 0), -1);
    fa_stream_close(s);
}

/* Moving a playing loop (a beat jump with a loop on) is one join: the jump and the
 * moved loop start together, a margin ahead of the mix, and the loop turns there. A
 * call that cannot join leaves both the position and the loop alone. */
static void test_jump_moves_loop(void)
{
    fa_stream* s = playing_saw(400000);
    int* idx = (int*)malloc(sizeof(int) * 80000);
    int n = 0, n0, j, j2, margin = (int)(g_rate * 15 / 1000);
    fa_frames in = -1, out = -1, a;
    CHECK(s && idx);
    CHECK_EQ(fa_stream_set_loop_region(s, 20000, 30000), FA_OK);
    render_saw(s, 35000, idx, &n);                     /* turned once: at 25000 now */
    CHECK_EQ(first_jump(idx, n, 0), 30000);
    CHECK_EQ(fa_stream_jump_loop(s, 50000, 70000, 80000), FA_OK);
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(in, 70000);
    CHECK_EQ(out, 80000);
    n0 = n;
    render_saw(s, 30000, idx, &n);
    j = first_jump(idx, n, n0 - 1);
    CHECK(j >= n0 && j <= n0 + margin + 1);
    a = 20000 + (j - 30000) % 10000;                   /* where the old loop played at the join */
    CHECK_EQ(idx[j], (a + 50000) % 4096);
    j2 = first_jump(idx, n, j);                        /* then the moved loop turns */
    CHECK_EQ(j2, j + (80000 - (a + 50000)));
    CHECK_EQ(idx[j2], 70000 % 4096);
    CHECK_EQ(fa_stream_jump_loop(s, 1000, 90000, 90000), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_stream_jump_loop(s, 1000, 390000, 400001), FA_ERROR_INVALID_ARG);   /* past the end */
    CHECK_EQ(fa_stream_detach(s), FA_OK);
    CHECK_EQ(fa_stream_jump_loop(s, 1000, 1000, 2000), FA_ERROR_BUSY);   /* not playing: nothing moves */
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(in, 70000);
    CHECK_EQ(out, 80000);
    fa_stream_close(s);
    free(idx);
}

/* ---- deck loops and jumps, reversed ------------------------------------------- */

/* Playing backwards from `from`. */
static fa_stream* reversed_saw(uint32_t frames, fa_frames from)
{
    fa_stream* s = open_wav(frames, 0, 0.0);
    if (!s) return NULL;
    if (fa_stream_attach(s, g_dev, NULL) != FA_OK || fa_stream_seek(s, from) != FA_OK ||
        fa_stream_set_reverse(s, 1) != FA_OK || fa_stream_play(s) != FA_OK) {
        fa_stream_close(s);
        return NULL;
    }
    return s;
}

/* Index of the first place where idx stops counting down by one (mod 4096), from `from`. */
static int first_jump_down(const int* idx, int n, int from)
{
    int i;
    for (i = from + 1; i < n; i++)
        if (idx[i] != (idx[i - 1] + 4095) % 4096) return i;
    return -1;
}

static void wait_decoded(fa_stream* s, int64_t frames)
{
    int i;
    for (i = 0; i < 2000 && fa_ring_readable(&s->ring) < frames; i++) fa_sleep_ms(1);
}

/* Reversed, a deck loop turns at its in point, back up to its out point, without a
 * gap: one the decoder has not reached yet is taken where it decodes, one whose in
 * point is in the decoded-ahead audio is joined exactly there. LOOPED is raised at
 * each turn, with the in point it left and the out point it went to. */
static void test_reverse_loop_joins(void)
{
    fa_stream* s = reversed_saw(400000, 300000);
    int* idx = (int*)malloc(sizeof(int) * 300000), n = 0, j;
    fa_frames pos = 0;
    recorder rec;
    CHECK(s && idx);
    memset(&rec, 0, sizeof(rec));
    fa_mutex_init(&rec.lock);
    fa_stream_set_event_callback(s, record, &rec);
    render_saw(s, 1024, idx, &n);
    CHECK_EQ(fa_stream_set_loop_region(s, 180000, 200000), FA_OK);   /* ahead of the decoder */
    render_saw(s, 140000, idx, &n);
    /* 299999..180000 straight, then up to 199999. */
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 120000);
    CHECK_EQ(idx[j - 1], 180000 % 4096);
    CHECK_EQ(idx[j], 199999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, j), 140000);   /* the second turn */
    CHECK(looped_events(&rec, 2) >= 2);
    fa_stream_get_position(s, &pos);
    CHECK(pos >= 180000 && pos < 200000);
    fa_stream_set_event_callback(s, NULL, NULL);
    fa_stream_close(s);
    fa_mutex_destroy(&rec.lock);

    /* The in point inside the decoded-ahead audio: joined exactly there. */
    s = reversed_saw(200000, 200000);
    n = 0;
    CHECK(s);
    render_saw(s, 2048, idx, &n);
    wait_decoded(s, 8000);
    CHECK(fa_ring_readable(&s->ring) >= 8000);
    CHECK_EQ(fa_stream_set_loop_region(s, 194500, 197500), FA_OK);
    render_saw(s, 12000, idx, &n);
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 5500);
    CHECK_EQ(idx[j], 197499 % 4096);
    CHECK_EQ(first_jump_down(idx, n, j), 5500 + 3000);
    fa_stream_close(s);
    free(idx);
}

/* Reversed, an in point the mix just passed loops back at once at the phase it would
 * have had; one far behind goes to the out point; turning the loop off carries on
 * down past the old in point. */
static void test_reverse_loop_late_and_off(void)
{
    fa_stream* s = reversed_saw(200000, 200000);
    int* idx = (int*)malloc(sizeof(int) * 80000);
    int n = 0, j, margin = (int)(g_rate * 15 / 1000), a;
    CHECK(s && idx);
    render_saw(s, 3000, idx, &n);                       /* at 197000 */
    wait_decoded(s, margin + 512);
    CHECK_EQ(fa_stream_set_loop_region(s, 197200, 199500), FA_OK);
    render_saw(s, 6000, idx, &n);
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 3000 + margin);                         /* the join, a margin ahead of the mix */
    a = 200000 - (3000 + margin);                       /* the frame heard last before it */
    CHECK_EQ(idx[j], (199500 - (197200 - a) % 2300 - 1) % 4096);
    CHECK_EQ(idx[first_jump_down(idx, n, j)], 199499 % 4096);   /* turns at 197200 from then on */
    fa_stream_close(s);

    s = reversed_saw(200000, 160000);                   /* far behind: to the out point */
    n = 0;
    CHECK(s);
    render_saw(s, 20000, idx, &n);
    wait_decoded(s, margin + 512);
    CHECK_EQ(fa_stream_set_loop_region(s, 197500, 199500), FA_OK);
    render_saw(s, 4000, idx, &n);
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 20000 + margin);
    CHECK_EQ(idx[j], 199499 % 4096);
    fa_stream_close(s);

    s = reversed_saw(200000, 200000);                   /* off after it turned */
    n = 0;
    CHECK(s);
    CHECK_EQ(fa_stream_set_loop_region(s, 197500, 199500), FA_OK);
    render_saw(s, 3000, idx, &n);                       /* turned once: at 199000 */
    CHECK_EQ(first_jump_down(idx, n, 0), 2500);
    CHECK_EQ(fa_stream_set_loop_region(s, 0, 0), FA_OK);
    render_saw(s, 6000, idx, &n);
    CHECK_EQ(first_jump_down(idx, n, 2600), -1);        /* 197500 passes without a turn */
    CHECK_EQ(idx[n - 1], (199000 - 6000) % 4096);
    fa_stream_close(s);
    free(idx);
}

/* Waits until the decoder has given everything it will (it stopped at the song's end). */
static void wait_eof(fa_stream* s)
{
    int i;
    for (i = 0; i < 2000 && !fa_load32(&s->eof); i++) fa_sleep_ms(1);
}

/* A deck loop set beyond CUE_OUT (reversed: below CUE_IN) after the decoder already
 * stopped there is still reached: the decoder carries on past the cue marker. */
static void test_loop_beyond_cue_end(void)
{
    fa_stream* s = playing_saw(200000);
    int* idx = (int*)malloc(sizeof(int) * 40000), n = 0, j;
    CHECK(s && idx);
    CHECK_EQ(fa_stream_set_marker(s, FA_MARKER_CUE_OUT, 4000), FA_OK);
    render_saw(s, 1024, idx, &n);
    wait_eof(s);
    CHECK(fa_load32(&s->eof));                             /* drained at CUE_OUT */
    CHECK_EQ(fa_stream_set_loop_region(s, 3000, 6000), FA_OK);
    render_saw(s, 10000, idx, &n);
    j = first_jump(idx, n, 0);
    CHECK_EQ(j, 6000);                                     /* through CUE_OUT to the out point */
    CHECK_EQ(idx[j], 3000);
    CHECK_EQ(first_jump(idx, n, j), 6000 + 3000);
    fa_stream_close(s);

    s = reversed_saw(200000, 200000);
    n = 0;
    CHECK(s);
    CHECK_EQ(fa_stream_set_marker(s, FA_MARKER_CUE_IN, 196000), FA_OK);
    render_saw(s, 1024, idx, &n);
    wait_eof(s);
    CHECK(fa_load32(&s->eof));                             /* drained at CUE_IN */
    CHECK_EQ(fa_stream_set_loop_region(s, 194000, 198000), FA_OK);
    render_saw(s, 10000, idx, &n);
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 6000);                                     /* down through CUE_IN to the in point */
    CHECK_EQ(idx[j], 197999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, j), 6000 + 4000);
    fa_stream_close(s);
    free(idx);
}

/* Reversed, fa_stream_jump joins without a gap: a margin ahead of the mix, or where
 * playback (going down) reaches `at`; playback goes on down from there plus delta. */
static void test_reverse_jump(void)
{
    fa_stream* s = reversed_saw(400000, 300000);
    int* idx = (int*)malloc(sizeof(int) * 40000);
    int n = 0, j, margin = (int)(g_rate * 15 / 1000);
    fa_result r = FA_ERROR_BUSY;
    fa_frames pos = 0;
    CHECK(s && idx);
    render_saw(s, 1000, idx, &n);
    wait_decoded(s, margin + 512);
    CHECK_EQ(fa_stream_jump(s, -1, -20000), FA_OK);
    render_saw(s, 4000, idx, &n);
    j = first_jump_down(idx, n, 0);
    CHECK_EQ(j, 1000 + margin);
    CHECK_EQ(idx[j], (300000 - (1000 + margin) - 1 - 20000) % 4096);
    CHECK_EQ(first_jump_down(idx, n, j), -1);
    fa_stream_get_position(s, &pos);
    CHECK_EQ(pos, 300000 - 20000 - 5000);
    /* At a frame ahead: where frame 270000 is heard, on from 271999 down. */
    while (r == FA_ERROR_BUSY && n < 30000) {
        r = fa_stream_jump(s, 270000, 2000);
        render_saw(s, 512, idx, &n);
    }
    CHECK_EQ(r, FA_OK);
    render_saw(s, 10000, idx, &n);
    j = first_jump_down(idx, n, 5000);
    CHECK_EQ(idx[j - 1], 270000 % 4096);
    CHECK_EQ(idx[j], 271999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, j), -1);
    fa_stream_close(s);
    free(idx);
}

/* ---- instant reverse ------------------------------------------------------------ */

/* Turning while playing: the audio just heard plays back the other way at once, out of
 * the ring, then the decoder carries on where it ends. Every frame steps by one; the
 * turn itself plays the frame heard last again (the mirror). Both ways, with no flush. */
static void test_turn_instant(void)
{
    static mem_io m;   /* outlives a failed CHECK's early return (the stream reads it) */
    fa_stream* s = open_saw_io(&m, 400000);
    int* idx = (int*)malloc(sizeof(int) * 200000);
    int n = 0, k, hist = (int)(g_rate * 200 / 1000);
    fa_frames pos = 0;
    CHECK(s && idx);
    CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
    CHECK_EQ(fa_stream_seek(s, 100000), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    render_saw(s, 20000, idx, &n);                      /* heard up to 119999 */
    CHECK_EQ(fa_stream_set_reverse(s, 1), FA_OK);
    CHECK_EQ(fa_load32(&s->flushing), 0);
    CHECK(fa_ring_readable(&s->ring) >= hist);
    fa_stream_get_position(s, &pos);
    CHECK_EQ(pos, 120000);
    render_saw(s, 60000, idx, &n);
    CHECK_EQ(idx[20000], 119999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, 20000), -1);
    fa_stream_get_position(s, &pos);
    CHECK_EQ(pos, 60000);
    CHECK_EQ(fa_stream_set_reverse(s, 0), FA_OK);
    k = n;
    render_saw(s, 60000, idx, &n);
    CHECK_EQ(idx[k], 60000 % 4096);
    CHECK_EQ(first_jump(idx, n, k), -1);
    fa_stream_get_position(s, &pos);
    CHECK_EQ(pos, 120000);
    /* The history needs no decoder: with every seek failing it still plays, then the
     * stream ends where it runs out. */
    fa_store32(&m.fail_seeks, 1);
    fa_stream_set_reverse(s, 1);
    k = n;
    render_saw(s, (uint32_t)hist + 2000, idx, &n);
    CHECK_EQ(idx[k], 119999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, k), k + hist);
    fa_stream_close(s);
    free(idx);
}

/* Inside a deck loop the history stops where the loop last turned (what played before
 * came from its out point); reversed, the loop then turns at its in point. */
static void test_turn_in_loop(void)
{
    fa_stream* s = open_wav(400000, 0, 0.0);
    int* idx = (int*)malloc(sizeof(int) * 80000);
    int n = 0, k;
    CHECK(s && idx);
    CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    CHECK_EQ(fa_stream_set_loop_region(s, 10000, 30000), FA_OK);
    render_saw(s, 33000, idx, &n);                      /* turned at 30000: heard 10000..12999 */
    CHECK_EQ(first_jump(idx, n, 0), 30000);
    CHECK_EQ(fa_stream_set_reverse(s, 1), FA_OK);
    k = n;
    render_saw(s, 30000, idx, &n);
    CHECK_EQ(idx[k], 12999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, k), k + 3000);     /* down to 10000, then from 29999 */
    CHECK_EQ(idx[k + 3000], 29999 % 4096);
    CHECK_EQ(first_jump_down(idx, n, k + 3000), k + 23000);
    fa_stream_close(s);
    free(idx);
}

/* Largest step between neighbouring samples (left channel) of out[from, to). */
static double max_step(const float* out, int from, int to)
{
    double m = 0.0;
    int i;
    for (i = from + 1; i < to; i++) {
        double d = fabs((double)out[i * 2] - (double)out[(i - 1) * 2]);
        if (d > m) m = d;
    }
    return m;
}

/* A sine turned while playing: no step at the turn, nor where the history meets the
 * decoder, above the sine's own. Through the stretcher (TEMPO 1.25) that second join is
 * a cut, like a loop's (the stretcher starts over there), but nothing goes silent; the
 * position counts down by the frames played x TEMPO both ways. */
static void test_turn_smooth(void)
{
    static const float tempos[] = { 1.0f, 1.25f };
    float* out = (float*)malloc(sizeof(float) * 2 * 2 * 48128);
    int t;
    CHECK(out);
    for (t = 0; t < 2; t++) {
        fa_stream* s = open_wav(g_rate * 6, 1, 440.0);
        fa_frames p0 = 0, p1 = 0;
        int i, half = 48128;
        CHECK(s);
        CHECK_EQ(fa_stream_set_param(s, FA_PARAM_TEMPO, tempos[t]), FA_OK);
        CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
        CHECK_EQ(fa_stream_seek(s, g_rate * 3), FA_OK);
        CHECK_EQ(fa_stream_play(s), FA_OK);
        for (i = 0; i < half; i += 512) render(s, out + (size_t)i * 2, 512);
        fa_stream_get_position(s, &p0);
        CHECK_EQ(fa_stream_set_reverse(s, 1), FA_OK);
        for (i = half; i < 2 * half; i += 512) render(s, out + (size_t)i * 2, 512);
        fa_stream_get_position(s, &p1);
        if (t == 0) {
            double own = max_step(out, 2000, half);      /* the sine's own, steady */
            CHECK(own > 0.01);
            CHECK(max_step(out, half - 2000, 2 * half) < own * 1.01);
        }
        for (i = half - 2000; i + 128 <= 2 * half; i += 64) {   /* no silent stretch: 128-frame peaks */
            double pk = 0.0;
            int j;
            for (j = i; j < i + 128; j++) if (fabs(out[j * 2]) > pk) pk = fabs(out[j * 2]);
            if (pk < 0.2) break;
        }
        CHECK(i + 128 > 2 * half);
        CHECK_NEAR((double)p1, (double)p0 - half * tempos[t], 2.0);
        fa_stream_close(s);
    }
    free(out);
}

/* A loop change or a jump whose join fails (the decoder cannot seek) reports the
 * error and leaves the loop as it was. */
static void test_failed_join_keeps_loop(void)
{
    static mem_io m;   /* outlives a failed CHECK's early return (the stream reads it) */
    fa_stream* s = open_saw_io(&m, 400000);
    int* idx = (int*)malloc(sizeof(int) * 40000);
    int n = 0, i;
    fa_frames in = -1, out = -1;
    CHECK(s && idx);
    CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    CHECK_EQ(fa_stream_set_loop_region(s, 20000, 30000), FA_OK);
    render_saw(s, 35000, idx, &n);                     /* turned once */
    CHECK_EQ(first_jump(idx, n, 0), 30000);
    fa_store32(&m.fail_seeks, 1);
    CHECK(fa_stream_jump_loop(s, 50000, 70000, 80000) != FA_OK);
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(in, 20000);
    CHECK_EQ(out, 30000);
    fa_stream_close(s);
    free(m.data);

    s = open_saw_io(&m, 200000);
    CHECK(s);
    CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    n = 0;
    render_saw(s, 30000, idx, &n);
    for (i = 0; i < 2000 && fa_ring_readable(&s->ring) < 8000; i++) fa_sleep_ms(1);
    CHECK(fa_ring_readable(&s->ring) >= 8000);         /* decoded past the out point: joins */
    fa_store32(&m.fail_seeks, 1);
    /* In point well past the start: the first few KB stay buffered and seek without I/O. */
    CHECK(fa_stream_set_loop_region(s, 20000, 33000) != FA_OK);
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(in, 0);
    CHECK_EQ(out, 0);
    fa_stream_close(s);
    free(m.data);
    free(idx);
}

/* The audio thread reads the deck loop while it changes back to back: every reading
 * is one whole setting (run under TSan, the old reader was a data race). */
typedef struct loop_flipper {
    fa_stream* s;
    fa_atomic32 done;
    int errors;
} loop_flipper;

static void flip_loops(void* arg)
{
    loop_flipper* f = (loop_flipper*)arg;
    int i;
    for (i = 0; i < 200; i++) {
        fa_frames in = (fa_frames)(1 + i % 8) * 10000;
        if (fa_stream_set_loop_region(f->s, in, in + 5000) != FA_OK) f->errors++;
    }
    fa_store32(&f->done, 1);
}

static void test_loop_region_readers(void)
{
    loop_flipper f;
    fa_thread th;
    float out[2 * 256];
    int rounds = 0, torn = 0;
    memset(&f, 0, sizeof(f));
    f.s = playing_saw(400000);
    CHECK(f.s);
    render(f.s, out, 256);
    CHECK_EQ(fa_thread_create(&th, flip_loops, &f), 0);
    while (!fa_load32(&f.done) || rounds < 100) {
        fa_frames in = -1, o = -1;
        fa_fetch_add64(&g_dev->epoch, 1);
        fa_stream_mix(f.s, g_dev, out, 256);
        fa_fetch_add64(&g_dev->clock, 256);
        fa_fetch_add64(&g_dev->epoch, 1);
        fa_stream_get_loop_region(f.s, &in, &o);
        if (o - in != 5000 && (in != 0 || o != 0)) torn++;   /* (0, 0) before the first change */
        rounds++;
        if (rounds % 8 == 0) fa_sleep_ms(1);
    }
    fa_thread_join(&th);
    CHECK_EQ(f.errors, 0);
    CHECK_EQ(torn, 0);
    fa_stream_close(f.s);
}

/* Loops follow tempo: with the stretcher engaged the position stays in the loop. */
static void test_loop_with_tempo(void)
{
    fa_stream* s = playing_saw(400000);
    float out[2 * 512];
    fa_frames pos = 0;
    int i, inside = 1;
    CHECK(s);
    CHECK_EQ(fa_stream_set_param(s, FA_PARAM_TEMPO, 1.25f), FA_OK);
    for (i = 0; i < 40; i++) render(s, out, 512);
    CHECK_EQ(fa_stream_set_loop_region(s, 10000, 30000), FA_OK);
    for (i = 0; i < 400; i++) {
        render(s, out, 512);
        fa_stream_get_position(s, &pos);
        if (i > 100 && (pos < 10000 || pos >= 30000)) inside = 0;
    }
    CHECK(inside);
    fa_stream_close(s);
}

/* ---- the mixer -------------------------------------------------------------- */

typedef struct rig {
    fa_mixer* m;
    fa_device* dev;
    fa_deck* a;
    fa_deck* b;
    uint32_t channels;
} rig;

static int rig_open(rig* r, fa_cue_mode cue)
{
    fa_mixer_config c;
    memset(r, 0, sizeof(*r));
    fa_mixer_config_init(&c);
    c.cue_mode = cue;
    c.latency = FA_LATENCY_NORMAL;
    if (fa_mixer_create(g_engine, &c, &r->m) != FA_OK) return 0;
    fa_mixer_get_device(r->m, &r->dev);
    fa_device_stop(r->dev);   /* this test is the audio thread */
    fa_mixer_get_deck(r->m, 0, &r->a);
    fa_mixer_get_deck(r->m, 1, &r->b);
    fa_mixer_get_output_channels(r->m, &r->channels, NULL);
    return 1;
}

/* Renders `frames` of the mixer's output (all channels) after the decks' workers
 * have that much decoded. */
static void rig_render(rig* r, float* out, uint32_t frames)
{
    int i, d;
    for (i = 0; i < 2000; i++) {
        int ok = 1;
        for (d = 0; d < 2; d++) {
            fa_stream* s = NULL;
            fa_deck_get_stream(d ? r->b : r->a, &s);
            if (s && fa_ring_readable(&s->ring) < (int64_t)frames && !fa_load32(&s->eof)) ok = 0;
        }
        if (ok) break;
        fa_sleep_ms(1);
    }
    fa_fetch_add64(&r->dev->epoch, 1);
    fa_device_render_output(r->dev, out, r->channels, frames, fa_monotonic_ns());
    fa_fetch_add64(&r->dev->epoch, 1);
}

/* RMS of channel `c` over the last `n` frames of `out` (frames long). */
static double rms_of(const float* out, uint32_t channels, uint32_t frames, uint32_t n, uint32_t c)
{
    double sq = 0.0;
    uint32_t i;
    for (i = frames - n; i < frames; i++) sq += (double)out[i * channels + c] * out[i * channels + c];
    return sqrt(sq / n);
}

/* Plays a sine of `hz` on deck A and returns the steady RMS of output channel `c`. */
static double sine_rms(rig* r, uint32_t c, float* buf, uint32_t frames)
{
    uint32_t done;
    for (done = 0; done + 1024 <= frames; done += 1024) rig_render(r, buf + (size_t)done * r->channels, 1024);
    return rms_of(buf, r->channels, frames, frames / 2, c);
}

static fa_stream* load_sine(fa_deck* d, double hz)
{
    fa_stream* s = open_wav(g_rate * 4, 1, hz);
    if (!s) return NULL;
    if (fa_deck_load(d, s, 0) != FA_OK || fa_stream_play(s) != FA_OK) { fa_stream_close(s); return NULL; }
    return s;
}

static const double k_sine_rms = 0.25 / 1.41421356;   /* the test sine's own RMS */

/* At 0 dB the isolator's bands sum flat; the crossfader at A passes deck A whole. */
static void test_isolator_flat(void)
{
    static const double hz[] = { 60.0, 250.0, 1000.0, 2500.0, 8000.0 };
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 24576);
    int i;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(r.channels, 2);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 0.0f), FA_OK);
    for (i = 0; i < 5; i++) {
        fa_stream* s = load_sine(r.a, hz[i]);
        CHECK(s);
        CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 1.0, 0.01);   /* within 0.1 dB */
        CHECK_EQ(fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
        fa_stream_close(s);
    }
    fa_mixer_destroy(r.m);
    free(buf);
}

/* Kills: a killed band is gone, the others stay. */
static void test_isolator_kills(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 24576);
    fa_stream* s;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 0.0f);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_EQ_LOW_DB, -100.0f), FA_OK);   /* clamped to the kill */
    s = load_sine(r.a, 60.0);
    CHECK(s);
    CHECK(sine_rms(&r, 0, buf, 24576) / k_sine_rms < 0.01);           /* below -40 dB */
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    s = load_sine(r.a, 8000.0);                                              /* the highs untouched */
    CHECK(s);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 1.0, 0.02);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_EQ_HIGH_DB, FA_DECK_EQ_KILL_DB), FA_OK);
    CHECK(sine_rms(&r, 0, buf, 24576) / k_sine_rms < 0.01);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_EQ_HIGH_DB, 6.0f), FA_OK);       /* boost: +6 dB */
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 1.995, 0.05);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* Crossfader curves, sides, trim, fader and master gain. */
static void test_gains(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 24576);
    float v = 0.0f;
    fa_stream* s;
    fa_xfader_curve curve;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 0.7071, 0.01);   /* middle, constant power */
    CHECK_EQ(fa_mixer_set_crossfader_curve(r.m, FA_XFADER_LINEAR), FA_OK);
    CHECK_EQ(fa_mixer_get_crossfader_curve(r.m, &curve), FA_OK);
    CHECK_EQ(curve, FA_XFADER_LINEAR);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 0.5, 0.01);
    /* A curve change glides over 5 ms: the first millisecond stays near linear's 0.5
     * instead of stepping to constant power's 0.707. */
    CHECK_EQ(fa_mixer_set_crossfader_curve(r.m, FA_XFADER_CONSTANT_POWER), FA_OK);
    rig_render(&r, buf, 1024);
    CHECK(rms_of(buf, r.channels, g_rate / 1000, g_rate / 1000, 0) / k_sine_rms < 0.6);
    CHECK_NEAR(rms_of(buf, r.channels, 1024, 512, 0) / k_sine_rms, 0.7071, 0.02);
    CHECK_EQ(fa_mixer_set_crossfader_curve(r.m, FA_XFADER_LINEAR), FA_OK);
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 1.0f);                              /* all the way to B */
    CHECK(sine_rms(&r, 0, buf, 24576) / k_sine_rms < 0.001);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_XFADER_SIDE, 0.0f), FA_OK);             /* thru */
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 1.0, 0.01);
    CHECK_EQ(fa_deck_get_param(r.a, FA_DECK_XFADER_SIDE, &v), FA_OK);
    CHECK_EQ((int)v, 0);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_XFADER_SIDE, 1.5f), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_TRIM_DB, 6.0f), FA_OK);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 1.995, 0.03);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 0.5f), FA_OK);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 0.998, 0.02);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_MASTER_GAIN, 0.5f), FA_OK);
    CHECK_NEAR(sine_rms(&r, 0, buf, 24576) / k_sine_rms, 0.499, 0.01);
    CHECK_EQ(fa_mixer_get_param(r.m, FA_MIX_MASTER_GAIN, &v), FA_OK);
    CHECK_NEAR(v, 0.5, 1e-6);
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_XFADER_SIDE, 1.0f, 0, 0, NULL), FA_ERROR_INVALID_ARG);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* A crossfader ramp runs on the device clock: half way through, the middle. */
static void test_crossfader_ramp(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 48000);
    float v = 0.0f;
    fa_stream* s;
    uint32_t done;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 0.0f);
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    rig_render(&r, buf, 1024);
    CHECK_EQ(fa_mixer_ramp_param(r.m, FA_MIX_CROSSFADER, 1.0f, 1000000000, 0, NULL), FA_OK);
    for (done = 0; done < g_rate / 2; done += 512) rig_render(&r, buf, 512);
    CHECK_EQ(fa_mixer_get_param(r.m, FA_MIX_CROSSFADER, &v), FA_OK);
    CHECK_NEAR(v, 0.5, 0.02);
    for (done = 0; done < g_rate * 6 / 10; done += 512) rig_render(&r, buf, 512);
    CHECK_EQ(fa_mixer_get_param(r.m, FA_MIX_CROSSFADER, &v), FA_OK);
    CHECK_NEAR(v, 1.0, 1e-6);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* Channels 3-4: the cue is the pre-fader deck, and CUE_MIX blends in the master. */
static void test_cue_channels(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 4 * 24576);
    fa_stream* s;
    int32_t cue_ch = -1;
    CHECK(buf && rig_open(&r, FA_CUE_CHANNELS));
    CHECK_EQ(r.channels, 4);
    fa_mixer_get_output_channels(r.m, NULL, &cue_ch);
    CHECK_EQ(cue_ch, 2);
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 0.0f);
    fa_deck_set_param(r.a, FA_DECK_GAIN, 0.0f);                 /* fader down: silent in the room */
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_CUE, 1.0f), FA_OK);
    sine_rms(&r, 0, buf, 24576);
    CHECK(rms_of(buf, 4, 24576, 12288, 0) < 1e-6);
    CHECK_NEAR(rms_of(buf, 4, 24576, 12288, 2) / k_sine_rms, 1.0, 0.01);   /* but in the headphones */
    CHECK_NEAR(rms_of(buf, 4, 24576, 12288, 3) / k_sine_rms, 1.0, 0.01);
    fa_device_set_mute(r.dev, 1);                               /* the device mute takes the cue too */
    sine_rms(&r, 0, buf, 24576);
    CHECK(rms_of(buf, 4, 24576, 12288, 2) < 1e-6);
    fa_device_set_mute(r.dev, 0);
    sine_rms(&r, 0, buf, 24576);
    CHECK_NEAR(rms_of(buf, 4, 24576, 12288, 2) / k_sine_rms, 1.0, 0.01);
    fa_deck_set_param(r.a, FA_DECK_CUE, 0.0f);
    fa_deck_set_param(r.a, FA_DECK_GAIN, 1.0f);
    fa_mixer_set_param(r.m, FA_MIX_CUE_MIX, 1.0f);              /* the master in the headphones */
    fa_mixer_set_param(r.m, FA_MIX_CUE_GAIN, 0.5f);
    sine_rms(&r, 0, buf, 24576);
    CHECK_NEAR(rms_of(buf, 4, 24576, 12288, 0) / k_sine_rms, 1.0, 0.01);
    CHECK_NEAR(rms_of(buf, 4, 24576, 12288, 2) / k_sine_rms, 0.5, 0.01);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* Split cue: the master in mono on the left, the cue in mono on the right. */
static void test_cue_split(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 24576);
    fa_stream* sa;
    fa_stream* sb;
    CHECK(buf && rig_open(&r, FA_CUE_SPLIT));
    CHECK_EQ(r.channels, 2);
    sa = load_sine(r.a, 1000.0);
    sb = load_sine(r.b, 1000.0);
    CHECK(sa && sb);
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 0.0f);   /* A in the room */
    fa_deck_set_param(r.b, FA_DECK_CUE, 1.0f);            /* B in the headphones */
    fa_deck_set_param(r.b, FA_DECK_GAIN, 0.5f);           /* the cue is before the fader */
    sine_rms(&r, 0, buf, 24576);
    CHECK_NEAR(rms_of(buf, 2, 24576, 12288, 0) / k_sine_rms, 1.0, 0.01);
    CHECK_NEAR(rms_of(buf, 2, 24576, 12288, 1) / k_sine_rms, 1.0, 0.01);
    CHECK_EQ(fa_deck_load(r.a, NULL, 0), FA_ERROR_BUSY);  /* A is playing and heard */
    CHECK_EQ(fa_deck_load(r.b, NULL, 0), FA_OK);           /* B is not heard in the room */
    CHECK_EQ(fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
    fa_stream_close(sa);
    fa_stream_close(sb);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* Deck meters: after the fader, before the crossfader. */
static void test_deck_meter(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 1024);
    float peak = 0.0f, rms = 0.0f;
    fa_stream* s;
    uint32_t done;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    CHECK_EQ(fa_deck_get_levels(r.a, 50000000, &peak, &rms, 1), FA_OK);   /* starts the meter */
    fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 1.0f);                       /* closed on A: the meter still reads */
    fa_deck_set_param(r.a, FA_DECK_GAIN, 0.5f);
    for (done = 0; done < g_rate; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_get_levels(r.a, 50000000, &peak, &rms, 1), FA_OK);
    CHECK_NEAR(rms / k_sine_rms, 0.5, 0.02);
    CHECK_NEAR(peak, 0.125, 0.01);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* What the meters read against a sine of known size: left and right, a deck after its
 * fader, the master after its volume, silence as zero. */
static void test_meter_accuracy(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 1024);
    float peak[2] = { 9.0f, 9.0f }, rms[2] = { 9.0f, 9.0f };
    fa_stream* s;
    uint32_t done;
    int c;
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_XFADER_SIDE, 0.0f), FA_OK);
    for (done = 0; done < 8192; done += 1024) {   /* an empty mixer: silence, not nothing */
        rig_render(&r, buf, 1024);
        CHECK_EQ(fa_deck_get_levels(r.a, 50000000, peak, rms, 2), FA_OK);
        CHECK(peak[0] == 0.0f && peak[1] == 0.0f && rms[0] == 0.0f && rms[1] == 0.0f);
        CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
        CHECK(peak[0] == 0.0f && peak[1] == 0.0f && rms[0] == 0.0f && rms[1] == 0.0f);
    }
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 0.5f), FA_OK);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_MASTER_GAIN, 0.4f), FA_OK);
    for (done = 0; done < g_rate; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_get_levels(r.a, 50000000, peak, rms, 2), FA_OK);
    for (c = 0; c < 2; c++) {
        CHECK_NEAR(peak[c], 0.125, 0.0005);
        CHECK_NEAR(rms[c], 0.125 / 1.41421356, 0.0005);
    }
    CHECK_EQ(fa_deck_get_levels(r.b, 50000000, peak, rms, 2), FA_OK);
    CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
    for (c = 0; c < 2; c++) {
        CHECK_NEAR(peak[c], 0.05, 0.0005);
        CHECK_NEAR(rms[c], 0.05 / 1.41421356, 0.0005);
    }
    for (done = 0; done < 8192; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_get_levels(r.b, 50000000, peak, rms, 2), FA_OK);   /* the other deck is not in it */
    CHECK(peak[0] == 0.0f && peak[1] == 0.0f);
    /* A move to another device holds the mixer's lock while it opens: a meter does not wait. */
    fa_mutex_lock(&r.m->lock);
    CHECK_EQ(fa_deck_get_levels(r.a, 50000000, peak, rms, 2), FA_OK);
    fa_mutex_unlock(&r.m->lock);
    CHECK_EQ(fa_stream_pause(s), FA_OK);
    for (done = 0; done < g_rate / 2; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_get_levels(r.a, 50000000, peak, rms, 2), FA_OK);
    CHECK(peak[0] < 1e-6f && rms[0] < 1e-6f);
    CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
    CHECK(peak[0] < 1e-6f && rms[0] < 1e-6f);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* The headphones' meter: a deck with its fader down and its cue on is in it and not in the room's,
 * a deck without its cue on is not in it, and it follows the cue's gain and mix. */
static void cue_meter_in(fa_cue_mode mode)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 4 * 1024);
    float peak[2] = { 9.0f, 9.0f }, rms[2] = { 9.0f, 9.0f };
    fa_stream *sa, *sb;
    uint32_t done;
    int c;
    CHECK(buf && rig_open(&r, mode));
    CHECK_EQ(fa_mixer_get_cue_levels(NULL, 50000000, peak, rms, 2), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_get_cue_levels(r.m, 0, peak, rms, 2), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_get_cue_levels(r.m, 50000000, peak, rms, 2), FA_OK);
    CHECK(peak[0] == 0.0f && rms[1] == 0.0f);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_XFADER_SIDE, 0.0f), FA_OK);
    CHECK_EQ(fa_deck_set_param(r.b, FA_DECK_XFADER_SIDE, 0.0f), FA_OK);
    sa = load_sine(r.a, 1000.0);
    sb = load_sine(r.b, 1000.0);
    CHECK(sa && sb);

    /* A plays to the room, B nowhere yet. */
    CHECK_EQ(fa_deck_set_param(r.b, FA_DECK_GAIN, 0.0f), FA_OK);
    CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
    for (done = 0; done < g_rate / 2; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_mixer_get_cue_levels(r.m, 50000000, peak, rms, 2), FA_OK);
    CHECK(peak[0] == 0.0f && peak[1] == 0.0f && rms[0] == 0.0f && rms[1] == 0.0f);
    CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
    CHECK_NEAR(peak[0], 0.25, 0.001);

    /* B in the headphones only, at half their volume; A silent in the room so that B would show there. */
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 0.0f), FA_OK);
    CHECK_EQ(fa_deck_set_param(r.b, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_CUE_GAIN, 0.5f), FA_OK);
    for (done = 0; done < g_rate / 2; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_mixer_get_cue_levels(r.m, 50000000, peak, rms, 2), FA_OK);
    for (c = 0; c < 2; c++) {
        CHECK_NEAR(peak[c], mode == FA_CUE_NONE ? 0.0 : 0.125, 0.0005);
        CHECK_NEAR(rms[c], mode == FA_CUE_NONE ? 0.0 : 0.125 / 1.41421356, 0.0005);
    }
    CHECK_EQ(fa_device_get_levels(r.dev, 50000000, peak, rms, 2), FA_OK);
    CHECK(peak[0] < 1e-6f && rms[0] < 1e-6f);

    /* The master in the headphones, only because it was asked for. */
    CHECK_EQ(fa_deck_set_param(r.b, FA_DECK_CUE, 0.0f), FA_OK);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 1.0f), FA_OK);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_CUE_MIX, 1.0f), FA_OK);
    for (done = 0; done < g_rate / 2; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_mixer_get_cue_levels(r.m, 50000000, peak, rms, 2), FA_OK);
    CHECK_NEAR(peak[0], mode == FA_CUE_NONE ? 0.0 : 0.125, 0.0005);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_deck_load(r.b, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(sa);
    fa_stream_close(sb);
    fa_mixer_destroy(r.m);
    free(buf);
}

/* The fader closed just before the song starts: not one frame of it in the room, though the
 * fader was up until then. While it plays the same set glides. */
static void test_closed_before_play(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 4 * 1024);
    fa_stream* s = open_wav(g_rate * 4, 1, 1000.0);
    uint32_t i, done;
    int leaked = 0, heard_cue = 0, room = 0;
    double step = 0.0, last = 0.0;
    CHECK(buf && s && rig_open(&r, FA_CUE_CHANNELS));
    CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
    for (done = 0; done < 4096; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 0.0f), FA_OK);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    for (done = 0; done < 16384; done += 1024) {
        rig_render(&r, buf, 1024);
        for (i = 0; i < 1024; i++) {
            leaked |= buf[i * 4] != 0.0f || buf[i * 4 + 1] != 0.0f;
            heard_cue |= fabsf(buf[i * 4 + 2]) > 0.05f;
        }
    }
    CHECK(!leaked);
    CHECK(heard_cue);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_GAIN, 1.0f), FA_OK);
    for (done = 0; done < 8192; done += 1024) {
        rig_render(&r, buf, 1024);
        for (i = 0; i < 1024; i++) {
            step = fmax(step, fabs((double)buf[i * 4] - last));
            last = buf[i * 4];
            room |= fabsf(buf[i * 4]) > 0.05f;
        }
    }
    CHECK(room);
    CHECK(step < 0.25 * 2.0 * 3.1416 * 1000.0 / g_rate * 1.1);   /* about the sine's own steepest */

    /* The same for the crossfader side: moved to the closed side while silent, then started. */
    CHECK_EQ(fa_stream_pause(s), FA_OK);
    CHECK_EQ(fa_mixer_set_param(r.m, FA_MIX_CROSSFADER, 1.0f), FA_OK);
    for (done = 0; done < 8192; done += 1024) rig_render(&r, buf, 1024);
    CHECK_EQ(fa_deck_set_param(r.a, FA_DECK_XFADER_SIDE, 1.0f), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    leaked = 0;
    for (done = 0; done < 8192; done += 1024) {
        rig_render(&r, buf, 1024);
        for (i = 0; i < 1024; i++) leaked |= fabsf(buf[i * 4]) > 1e-6f || fabsf(buf[i * 4 + 1]) > 1e-6f;
    }
    CHECK(!leaked);
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
    free(buf);
}

static void test_cue_meter(void)
{
    cue_meter_in(FA_CUE_CHANNELS);
    cue_meter_in(FA_CUE_SPLIT);
    cue_meter_in(FA_CUE_NONE);
}

/* The FA_EVENT_RAMP_DONE a mixer raised, by tag (1..MAX_TAG). */
#define MAX_TAG 1000
typedef struct ramp_log {
    fa_atomic32 count[MAX_TAG + 1];
    fa_atomic32 reached[MAX_TAG + 1];
    fa_atomic32 index[MAX_TAG + 1];
    fa_atomic32 bad;                /* a ramp event without one of the test's tags */
    uint32_t delay;                 /* ramped: the limiter's look-ahead in frames */
} ramp_log;

static void FA_CALL on_ramp(const fa_mixer_event* ev, void* user)
{
    ramp_log* l = (ramp_log*)user;
    if (ev->type != FA_EVENT_RAMP_DONE) return;
    if (ev->value < 1 || ev->value > MAX_TAG || ev->mic) { fa_fetch_add32(&l->bad, 1); return; }
    fa_store32(&l->reached[ev->value], ev->reached);
    fa_store32(&l->index[ev->value], (int32_t)ev->index);
    fa_fetch_add32(&l->count[ev->value], 1);
}

/* Waits (up to 20 s, for a slow machine) for the ramp's event. */
static int ramp_told(ramp_log* l, int tag)
{
    int i;
    for (i = 0; i < 20000 && !fa_load32(&l->count[tag]); i++) fa_sleep_ms(1);
    return fa_load32(&l->count[tag]);
}

/* A second of a sine on deck A into `out` (stereo), a ramp of `len` frames to `target`
 * posted at frame 4096 (len 0: none). */
static void ramped(float* out, int master, float from, float target, uint32_t len, fa_curve curve, ramp_log* log)
{
    rig r;
    fa_stream* s;
    uint32_t at;
    fa_ramp ramp;
    CHECK(rig_open(&r, FA_CUE_NONE));
    fa_mixer_set_event_callback(r.m, on_ramp, log);
    log->delay = r.dev->limiter.delay;
    if (master) fa_mixer_set_param(r.m, FA_MIX_MASTER_GAIN, from);
    else fa_deck_set_param(r.a, FA_DECK_GAIN, from);
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    for (at = 0; at < 49152; at += 512) {
        if (at == 4096 && len) {
            fa_time ns = (fa_time)((double)len * 1e9 / g_rate + 0.5);
            memset(&ramp, 0, sizeof(ramp));
            ramp.curve = curve;
            ramp.tag = 1;
            CHECK_EQ(master ? fa_mixer_ramp_param(r.m, FA_MIX_MASTER_GAIN, target, ns, 0, &ramp)
                            : fa_deck_ramp_param(r.a, FA_DECK_GAIN, target, ns, 0, &ramp), FA_OK);
        }
        rig_render(&r, out + (size_t)at * 2, 512);
    }
    if (len) {
        CHECK_EQ(ramp_told(log, 1), 1);
        CHECK_EQ(fa_load32(&log->reached[1]), 1);
        CHECK_EQ(fa_load32(&log->index[1]), master ? -1 : 0);
    }
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
}

/* Volume moves run in the mixer, on their exact frames, with their curve: what is heard,
 * divided by the same sound without the move. */
static void test_ramp_is_sample_accurate(void)
{
    const uint32_t frames = 49152, len = 24000, delay_max = 2048;
    float* ref = (float*)malloc(sizeof(float) * 2 * frames);
    float* out = (float*)malloc(sizeof(float) * 2 * frames);
    int k;
    CHECK(ref && out);
    for (k = 0; k < 6; k++) {
        static const fa_curve curves[] = { FA_CURVE_LINEAR, FA_CURVE_EQUAL_POWER, FA_CURVE_LOG };
        int master = k / 3, down = k % 2;
        fa_curve curve = curves[k % 3];
        ramp_log log;
        fa_ramp ramp;
        fa_shape shape;
        uint32_t i, start = 4096, last = 0;
        double worst = 0.0;
        memset(&log, 0, sizeof(log));
        memset(&ramp, 0, sizeof(ramp));
        ramp.curve = curve;
        CHECK_EQ(fa_shape_from_ramp(&ramp, FA_CURVE_LINEAR, &shape), FA_OK);
        /* Down: 1 to 0. Up: 0.25 to 1. */
        ramped(ref, master, 1.0f, 1.0f, 0, FA_CURVE_LINEAR, &log);
        ramped(out, master, down ? 1.0f : 0.25f, down ? 0.0f : 1.0f, len, curve, &log);
        /* The limiter's look-ahead delays both by the same few frames: the best fit is it. */
        {
            uint32_t d, best = 0;
            double best_err = 1e9;
            for (d = 0; d < delay_max; d++) {
                double err = 0.0;
                for (i = start + d + 5; i < start + d + len; i += 97) {
                    double t = (double)(i - start - d) / len, a = down ? 1.0 : 0.25, b = down ? 0.0 : 1.0, g;
                    if (fabs(ref[i * 2]) < 0.05) continue;
                    g = a + (b - a) * fa_shape_eval(&shape, (float)t, b >= a);
                    err += fabs(out[i * 2] / ref[i * 2] - g);
                }
                if (err < best_err) { best_err = err; best = d; }
            }
            CHECK_EQ(best, (uint32_t)log.delay);
            start += best;
        }
        for (i = start; i < start + len; i++) {
            double t = (double)(i - start) / len, a = down ? 1.0 : 0.25, b = down ? 0.0 : 1.0, g, e;
            if (fabs(ref[i * 2]) < 0.05) continue;
            g = a + (b - a) * fa_shape_eval(&shape, (float)t, b >= a);
            e = fabs(out[i * 2] / ref[i * 2] - g);
            if (e > worst) worst = e;
        }
        for (i = 0; i < frames; i++)
            if (fabs(out[i * 2] - (down ? 0.0 : ref[i * 2])) > 1e-6) last = i;
        CHECK(worst < 0.0001);
        CHECK(last + 1 <= start + len);
        if (curve == FA_CURVE_LINEAR) CHECK(last + 1 >= start + len - 16);   /* the others end flat */
    }
    free(ref);
    free(out);
}

/* One event for every tagged ramp: at its target, or replaced by whatever comes next on
 * the same parameter. A new ramp starts from the value reached, without a step. */
static void test_ramp_events(void)
{
    rig r;
    static ramp_log log;
    float* buf = (float*)malloc(sizeof(float) * 2 * 49152);
    float v = 0.0f;
    fa_ramp ramp;
    fa_stream* s;
    uint32_t done;
    int i;
    memset(&log, 0, sizeof(log));
    memset(&ramp, 0, sizeof(ramp));
    CHECK(buf && rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_mixer_set_event_callback(r.m, on_ramp, &log), FA_OK);
    s = load_sine(r.a, 1000.0);
    CHECK(s);
    for (done = 0; done < 4096; done += 512) rig_render(&r, buf, 512);

    /* Half way down, then up again from there. */
    ramp.tag = 1;
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, 0.0f, 200000000, 0, &ramp), FA_OK);
    for (done = 0; done < g_rate / 10; done += 480) rig_render(&r, buf + (size_t)done * 2, 480);
    CHECK_EQ(fa_deck_get_param(r.a, FA_DECK_GAIN, &v), FA_OK);
    CHECK_NEAR(v, 0.5, 0.01);
    CHECK_EQ(fa_load32(&log.count[1]), 0);
    ramp.tag = 2;
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, 1.0f, 100000000, 0, &ramp), FA_OK);
    CHECK_EQ(ramp_told(&log, 1), 1);
    CHECK_EQ(fa_load32(&log.reached[1]), 0);
    for (; done < g_rate / 4; done += 480) rig_render(&r, buf + (size_t)done * 2, 480);
    CHECK_EQ(ramp_told(&log, 2), 1);
    CHECK_EQ(fa_load32(&log.reached[2]), 1);
    CHECK_EQ(fa_load32(&log.index[2]), 0);
    CHECK_EQ(fa_deck_get_param(r.a, FA_DECK_GAIN, &v), FA_OK);
    CHECK_NEAR(v, 1.0, 1e-6);
    CHECK(max_step(buf, 1, (int)done) < 0.25 * 0.7072 * 2.0 * 3.1416 * 1000.0 / g_rate * 1.02);   /* the sine's own steepest step */

    /* Without a tag: none, and it ends a tagged one like a set does. */
    ramp.tag = 3;
    CHECK_EQ(fa_mixer_ramp_param(r.m, FA_MIX_MASTER_GAIN, 0.0f, 1000000000, 0, &ramp), FA_OK);
    rig_render(&r, buf, 480);
    CHECK_EQ(fa_mixer_ramp_param(r.m, FA_MIX_MASTER_GAIN, 1.0f, 10000000, 0, NULL), FA_OK);
    CHECK_EQ(ramp_told(&log, 3), 1);
    CHECK_EQ(fa_load32(&log.reached[3]), 0);
    CHECK_EQ(fa_load32(&log.index[3]), -1);
    ramp.tag = 4;
    CHECK_EQ(fa_deck_ramp_param(r.b, FA_DECK_EQ_LOW_DB, -20.0f, 1000000000, 0, &ramp), FA_OK);
    CHECK_EQ(fa_deck_set_param(r.b, FA_DECK_EQ_LOW_DB, 0.0f), FA_OK);
    CHECK_EQ(ramp_told(&log, 4), 1);
    CHECK_EQ(fa_load32(&log.reached[4]), 0);
    CHECK_EQ(fa_load32(&log.index[4]), 1);

    /* The song leaves the deck in the middle: the move goes on to its end. */
    ramp.tag = 5;
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, 0.25f, 100000000, 0, &ramp), FA_OK);
    rig_render(&r, buf, 480);
    CHECK_EQ(fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
    for (done = 0; done < g_rate / 5; done += 480) rig_render(&r, buf, 480);
    CHECK_EQ(ramp_told(&log, 5), 1);
    CHECK_EQ(fa_load32(&log.reached[5]), 1);
    /* Of no length: at its target with the next block. */
    ramp.tag = 6;
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, 1.0f, 0, 0, &ramp), FA_OK);
    rig_render(&r, buf, 480);
    CHECK_EQ(ramp_told(&log, 6), 1);
    CHECK_EQ(fa_load32(&log.reached[6]), 1);

    /* A slider: hundreds before and between blocks, none lost, none twice. */
    for (i = 100; i <= MAX_TAG; i++) {
        ramp.tag = i;
        CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, (float)i / MAX_TAG, 50000000, 0, &ramp), FA_OK);
        if (i % 7 == 0) rig_render(&r, buf, 64);
    }
    for (done = 0; done < g_rate / 5; done += 480) rig_render(&r, buf, 480);
    for (i = 100; i <= MAX_TAG; i++) {
        CHECK_EQ(ramp_told(&log, i), 1);
        CHECK_EQ(fa_load32(&log.reached[i]), i == MAX_TAG);
    }

    /* One that waits for its time, or runs, when the mixer goes: no event, nothing left behind. */
    ramp.tag = 7;
    CHECK_EQ(fa_deck_ramp_param(r.a, FA_DECK_GAIN, 0.0f, 1000000000, 0, &ramp), FA_OK);
    rig_render(&r, buf, 480);
    fa_mixer_destroy(r.m);
    for (i = 1; i <= MAX_TAG; i++) CHECK_EQ(fa_load32(&log.count[i]), i <= 6 || i >= 100);
    CHECK_EQ(fa_load32(&log.bad), 0);
    fa_stream_close(s);
    free(buf);
}

/* Pushes `seconds` of a 440 Hz tone. */
static fa_result push_tone(fa_stream* s, double seconds)
{
    fa_frames n = (fa_frames)(seconds * g_rate), i;
    float* pcm = (float*)malloc((size_t)n * 2 * sizeof(float));
    const void* planes[1];
    fa_result r;
    if (!pcm) return FA_ERROR_OUT_OF_MEMORY;
    for (i = 0; i < n; i++)
        pcm[i * 2] = pcm[i * 2 + 1] = (float)(0.25 * sin(2.0 * 3.14159265358979 * 440.0 * (double)i / g_rate));
    planes[0] = pcm;
    r = fa_stream_push_pcm(s, planes, n, FA_PTS_NONE);
    free(pcm);
    return r;
}

static int64_t g_now = 1000000000;   /* the made-up time of rig_callback: a callback every 10 ms of it */

#define RIG_WAIT_NS 10000000000LL     /* real time a slow machine gets for each thing waited for */

static uint32_t rig_period(const rig* r)
{
    uint32_t period = r->dev->rate / 100;
    return period < 1024 ? period : 1024;
}

/* Renders deck A for 10 ms, whatever is decoded. */
static void rig_callback(rig* r)
{
    float out[2 * 1024];
    uint32_t period = rig_period(r);
    fa_fetch_add64(&r->dev->epoch, 1);
    fa_device_render_output(r->dev, out, r->channels, period, g_now);
    fa_fetch_add64(&r->dev->epoch, 1);
    g_now += (int64_t)period * 1000000000 / r->dev->rate;
}

/* Everything pushed so far has been decoded, and no worker is in the middle of it. */
static int push_used_up(fa_stream* s)
{
    int used;
    fa_mutex_lock(&s->decode_lock);
    used = !fa_push_has_input(s->push) && !fa_load32(&s->staged);
    fa_mutex_unlock(&s->decode_lock);
    return used;
}

/* The next callback's audio is decoded, or there is none left to decode. However slow the
 * workers are, a callback after this is only short when the stream has really run dry. */
static int rig_wait_decoded(rig* r, fa_stream* s)
{
    int64_t end = fa_monotonic_ns() + RIG_WAIT_NS;
    while (fa_ring_readable(&s->ring) < (int64_t)rig_period(r) && !push_used_up(s)) {
        if (fa_monotonic_ns() > end) {
            fprintf(stderr, "waited in vain for the workers to decode the next 10 ms (%d frames are)\n",
                    (int)fa_ring_readable(&s->ring));
            return 0;
        }
        fa_sleep_ms(1);
    }
    return 1;
}

/* Renders deck A until everything pushed is played and the stream waits for more. */
static int rig_run_dry(rig* r, fa_stream* s)
{
    int64_t end = fa_monotonic_ns() + RIG_WAIT_NS;
    while (fa_load32(&s->state) != FA_STATE_BUFFERING || !push_used_up(s)) {
        if (fa_monotonic_ns() > end) {
            fprintf(stderr, "waited in vain for the stream to run dry (state %d)\n", (int)fa_load32(&s->state));
            return 0;
        }
        if (!rig_wait_decoded(r, s)) return 0;
        rig_callback(r);
    }
    return 1;
}

/* Renders deck A until a stream that ran dry plays again. */
static int rig_wait_resumed(rig* r, fa_stream* s)
{
    int64_t end = fa_monotonic_ns() + RIG_WAIT_NS;
    while (fa_load32(&s->state) != FA_STATE_PLAYING) {
        if (fa_monotonic_ns() > end) {
            fprintf(stderr, "waited in vain for the stream to play on after the stall (state %d, %d frames decoded)\n",
                    (int)fa_load32(&s->state), (int)fa_ring_readable(&s->ring));
            return 0;
        }
        fa_sleep_ms(1);
        rig_callback(r);
    }
    return 1;
}

/* Renders `seconds` of deck A, each callback once its audio is decoded; counts the times the
 * stream stalls again in *stalls. */
static int rig_play(rig* r, fa_stream* s, double seconds, int* stalls)
{
    int k, calls = (int)(seconds * 100.0 + 0.5), playing = 1;
    for (k = 0; k < calls; k++) {
        int now;
        if (!rig_wait_decoded(r, s)) return 0;
        rig_callback(r);
        now = fa_load32(&s->state) == FA_STATE_PLAYING;
        if (playing && !now) (*stalls)++;
        playing = now;
    }
    return 1;
}

/* What is heard now, in rig_callback's time. */
static fa_time heard_at(fa_stream* s)
{
    int64_t t;
    fa_mutex_lock(&s->api_lock);
    t = fa_stream_clock_at(s, g_now);
    fa_mutex_unlock(&s->api_lock);
    return t;
}

/* A fed stream (a video's sound) on a deck with its tempo changed runs dry for a moment and gets
 * more audio: it plays on, and so does the clock the picture follows. A deck keeps only 60 ms
 * decoded while tempo is in use, less than the 100 ms a stalled stream once waited for. */
static void test_tempo_deck_resumes_after_stall(void)
{
    static const uint32_t latencies[] = { 0, 50, 60, 100, 150 };   /* 0: the deck's own */
    static const float tempos[] = { 0.8f, 1.0f, 1.25f };
    uint32_t i, t;
    for (i = 0; i < sizeof(latencies) / sizeof(latencies[0]); i++)
        for (t = 0; t < sizeof(tempos) / sizeof(tempos[0]); t++) {
            rig r;
            fa_audio_format f;
            fa_stream* s = NULL;
            fa_stream_state st = FA_STATE_STOPPED;
            fa_time dry = 0, on = 0;
            int back, stalls = 0;
            memset(&f, 0, sizeof(f));
            f.sample_format = FA_FORMAT_F32;
            f.sample_rate = g_rate;
            f.channels = 2;
            CHECK(rig_open(&r, FA_CUE_NONE));
            CHECK_EQ(fa_stream_open_push(g_engine, &f, NULL, &s), FA_OK);
            CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
            if (latencies[i]) {
                fa_tempo_options o;
                fa_tempo_options_init(&o);
                o.latency_ms = latencies[i];
                CHECK_EQ(fa_stream_set_tempo_options(s, &o), FA_OK);
            }
            CHECK_EQ(fa_stream_set_param(s, FA_PARAM_TEMPO, tempos[t]), FA_OK);
            CHECK_EQ(push_tone(s, 0.5), FA_OK);
            CHECK_EQ(fa_stream_play(s), FA_OK);
            CHECK(rig_run_dry(&r, s));                  /* plays the half second */
            dry = heard_at(s);
            CHECK(dry > 300000000);
            CHECK_EQ(push_tone(s, 2.0), FA_OK);         /* the sound is back */
            back = rig_wait_resumed(&r, s) && rig_play(&r, s, 1.0, &stalls);
            CHECK_EQ(fa_stream_get_state(s, &st), FA_OK);
            on = heard_at(s);
            if (!back || stalls || st != FA_STATE_PLAYING || on - dry <= 500000000)
                fprintf(stderr, "latency_ms %u, tempo %.2f: state %d, clock moved %.0f ms, stalled again %d times\n",
                        latencies[i], (double)tempos[t], (int)st, (double)(on - dry) / 1e6, stalls);
            CHECK(back);
            CHECK_EQ(stalls, 0);                        /* one gap, not a stutter */
            CHECK_EQ(st, FA_STATE_PLAYING);
            CHECK(on - dry > 500000000);
            fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
            fa_stream_close(s);
            fa_mixer_destroy(r.m);
        }
}

/* While every worker sleeps, one of them wakes before the emptiest stream could run dry: also
 * when it went to sleep (100 ms) before another worker filled that stream. A deck's 60 ms with
 * tempo in use ran dry again right after a stall otherwise. */
static void test_workers_look_in_time(void)
{
    rig r;
    fa_audio_format f;
    fa_stream* s = NULL;
    int k;
    memset(&f, 0, sizeof(f));
    f.sample_format = FA_FORMAT_F32;
    f.sample_rate = g_rate;
    f.channels = 2;
    CHECK(rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_stream_open_push(g_engine, &f, NULL, &s), FA_OK);
    CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
    CHECK_EQ(fa_stream_set_param(s, FA_PARAM_TEMPO, 1.25f), FA_OK);
    CHECK_EQ(push_tone(s, 0.5), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    for (k = 0; k < 30; k++) {
        int64_t end = fa_monotonic_ns() + RIG_WAIT_NS, wakes_in = 0;
        int64_t held = 0;
        int asleep = 0;
        CHECK(rig_run_dry(&r, s));
        fa_sleep_ms(20);                                /* the workers are asleep: nothing to decode */
        CHECK_EQ(push_tone(s, 0.5), FA_OK);
        while (!asleep && fa_monotonic_ns() < end) {
            fa_mutex_lock(&g_engine->list_lock);
            held = fa_ring_readable(&s->ring);
            asleep = held > (int64_t)g_rate * 45 / 1000 && g_engine->workers_idle == g_engine->worker_count;
            wakes_in = g_engine->work_poll_until - fa_monotonic_ns();
            fa_mutex_unlock(&g_engine->list_lock);
            if (!asleep) fa_sleep_ms(1);
        }
        if (!asleep) fprintf(stderr, "waited in vain for the workers to fill the stream and sleep (%d frames)\n", (int)held);
        CHECK(asleep);
        if (wakes_in >= held * 1000000000 / g_rate)
            fprintf(stderr, "round %d: the next look is in %.0f ms, the stream holds %.0f ms\n", k, (double)wakes_in / 1e6,
                    (double)held * 1000.0 / g_rate);
        CHECK(wakes_in < held * 1000000000 / g_rate);
        CHECK(rig_wait_resumed(&r, s));
    }
    fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE);
    fa_stream_close(s);
    fa_mixer_destroy(r.m);
}

/* Unloading a deck whose loop has turned detaches before it clears the loop, so no
 * join is made (and thrown away): the only seek is the detach's, to where it was heard. */
static void test_unload_turned_loop(void)
{
    rig r;
    static mem_io m;
    float* buf = (float*)malloc(sizeof(float) * 8 * 1024);
    fa_stream* s = open_saw_io(&m, g_rate * 4);
    int i, last = -1, quiet;
    CHECK(buf && s && rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    CHECK_EQ(fa_deck_set_loop(r.a, 1000, 5000), FA_OK);
    for (i = 0; i < 8; i++) rig_render(&r, buf, 1024);   /* past the out point: turned */
    /* The decode-ahead settles: no new seek over 5 polls in a row (one quiet poll is not enough,
     * a loaded runner can hold the decode thread off for more than 20 ms). */
    for (i = 0, quiet = 0; i < 400 && quiet < 5; i++) {
        int now = fa_load32(&m.seeks);
        quiet = now == last ? quiet + 1 : 0;
        last = now;
        fa_sleep_ms(20);
    }
    CHECK(s->jumped_back);
    fa_store32(&m.seeks, 0);
    CHECK_EQ(fa_deck_load(r.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
    CHECK(s->device == NULL);
    CHECK_EQ(fa_load32(&m.seeks), 1);
    fa_mixer_destroy(r.m);
    fa_stream_close(s);
    free(m.data);
    free(buf);
}

/* Loading moves a stream between decks; destroying the mixer leaves streams open;
 * closing the mixer's device destroys the mixer. Long callbacks run in blocks. */
static void test_decks_and_lifetime(void)
{
    rig r;
    float* buf = (float*)malloc(sizeof(float) * 2 * 5000);
    fa_stream* s = open_wav(g_rate, 1, 1000.0);
    fa_stream* got = NULL;
    fa_frames cue = -1, in = -1, out = -1;
    fa_stream_state st;
    CHECK(buf && s && rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
    CHECK_EQ(fa_deck_load(r.b, s, 0), FA_OK);              /* moves to B */
    CHECK_EQ(fa_deck_get_stream(r.a, &got), FA_OK);
    CHECK(got == NULL);
    CHECK_EQ(fa_deck_get_stream(r.b, &got), FA_OK);
    CHECK(got == s);
    CHECK(fa_load_ptr(&s->bus) != NULL);
    CHECK_EQ(fa_deck_set_cue_point(r.b, 1000), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    rig_render(&r, buf, 5000);                              /* more than a block */
    CHECK_EQ(fa_deck_cue(r.b), FA_OK);
    fa_stream_get_state(s, &st);
    CHECK_EQ(st, FA_STATE_PAUSED);
    CHECK_EQ(fa_deck_get_cue_point(r.b, &cue), FA_OK);
    CHECK_EQ(cue, 1000);
    CHECK_EQ(fa_deck_set_loop(r.b, 2000, 9000), FA_OK);
    CHECK_EQ(fa_deck_get_loop(r.b, &in, &out), FA_OK);
    CHECK_EQ(in, 2000);
    CHECK_EQ(out, 9000);
    CHECK_EQ(fa_deck_set_loop(r.a, 2000, 9000), FA_ERROR_NOT_FOUND);   /* empty deck */
    /* A stream that leaves its deck (moved elsewhere, or closed) leaves it empty. */
    CHECK_EQ(fa_stream_attach(s, g_dev, NULL), FA_OK);
    CHECK_EQ(fa_deck_get_stream(r.b, &got), FA_OK);
    CHECK(got == NULL);
    CHECK_EQ(fa_deck_load(r.b, s, 0), FA_OK);
    {
        fa_stream* s2 = open_wav(g_rate, 1, 500.0);
        CHECK(s2);
        CHECK_EQ(fa_deck_load(r.a, s2, 0), FA_OK);
        {
            fa_stream* s3 = open_wav(g_rate, 1, 500.0);   /* a deck holds one stream */
            CHECK(s3);
            CHECK_EQ(fa_crossfade(s2, s3, 1000000000LL, NULL), FA_ERROR_INVALID_ARG);
            CHECK_EQ(fa_stream_set_next(s2, s3, 0, NULL), FA_ERROR_INVALID_ARG);
            CHECK(s3->device == NULL);
            fa_stream_close(s3);
        }
        fa_stream_close(s2);
        CHECK_EQ(fa_deck_get_stream(r.a, &got), FA_OK);
        CHECK(got == NULL);
    }
    fa_stream_set_loop_region(s, 2000, 9000);
    fa_mixer_destroy(r.m);
    CHECK(s->device == NULL);                                   /* detached, still open */
    fa_stream_get_loop_region(s, &in, &out);
    CHECK_EQ(out, 0);
    CHECK(rig_open(&r, FA_CUE_NONE));
    CHECK_EQ(fa_deck_load(r.a, s, 0), FA_OK);
    fa_device_close(r.dev);                                     /* takes the mixer with it */
    CHECK(s->device == NULL);
    fa_stream_close(s);
    free(buf);
}

/* Two mixers loading each other's streams at once: every load takes the stream off the
 * other mixer's deck under that mixer's lock, so a deck never ends up holding a stream
 * another load detached, and the two locks cannot deadlock. After each load the test
 * looks at both decks under both locks (in the mixer's own order). */
typedef struct swapper {
    struct rig* mine;
    struct rig* other;
    fa_stream* first;
    fa_stream* second;
    int rounds;
    int errors, broken;
} swapper;

/* A deck's stream plays through that deck; a stream on a deck's bus is that deck's. */
static int deck_consistent(fa_deck* d)
{
    fa_stream* s = (fa_stream*)fa_load_ptr(&d->stream);
    return !s || ((fa_bus*)fa_load_ptr(&s->bus) == d->bus && s->device == d->mixer->device);
}

static int stream_consistent(fa_stream* s)
{
    fa_bus* bus = (fa_bus*)fa_load_ptr(&s->bus);
    return !bus || !bus->deck || fa_load_ptr(&bus->deck->stream) == s;
}

static int both_consistent(swapper* w)
{
    fa_mixer* lo = w->mine->m < w->other->m ? w->mine->m : w->other->m;
    fa_mixer* hi = lo == w->mine->m ? w->other->m : w->mine->m;
    int ok;
    fa_mutex_lock(&lo->lock);
    fa_mutex_lock(&hi->lock);
    ok = deck_consistent(w->mine->a) && deck_consistent(w->other->a) && stream_consistent(w->first) &&
         stream_consistent(w->second);
    fa_mutex_unlock(&hi->lock);
    fa_mutex_unlock(&lo->lock);
    return ok;
}

static void swap_proc(void* arg)
{
    swapper* w = (swapper*)arg;
    int i;
    for (i = 0; i < w->rounds; i++) {
        if (fa_deck_load(w->mine->a, w->first, FA_DECK_LOAD_FORCE) != FA_OK) w->errors++;
        if (!both_consistent(w)) w->broken++;
        if (fa_deck_load(w->mine->a, w->second, FA_DECK_LOAD_FORCE) != FA_OK) w->errors++;
        if (!both_consistent(w)) w->broken++;
    }
}

static void test_load_across_mixers(void)
{
    rig r1, r2;
    fa_stream* s1 = open_wav(g_rate * 4, 1, 1000.0);
    fa_stream* s2 = open_wav(g_rate * 4, 1, 500.0);
    swapper w1, w2;
    fa_thread t1, t2;
    CHECK(s1 && s2 && rig_open(&r1, FA_CUE_NONE) && rig_open(&r2, FA_CUE_NONE));
    CHECK_EQ(fa_deck_load(r1.a, s1, 0), FA_OK);
    CHECK_EQ(fa_deck_load(r2.a, s2, 0), FA_OK);
    memset(&w1, 0, sizeof(w1));
    memset(&w2, 0, sizeof(w2));
    w1.mine = &r1; w1.other = &r2; w1.first = s2; w1.second = s1;
    w2.mine = &r2; w2.other = &r1; w2.first = s1; w2.second = s2;
    w1.rounds = w2.rounds = 2000;
    CHECK_EQ(fa_thread_create(&t1, swap_proc, &w1), 0);
    CHECK_EQ(fa_thread_create(&t2, swap_proc, &w2), 0);
    fa_thread_join(&t1);
    fa_thread_join(&t2);
    CHECK_EQ(w1.errors + w2.errors, 0);
    CHECK_EQ(w1.broken + w2.broken, 0);
    CHECK(fa_load_ptr(&r1.a->stream) || fa_load_ptr(&r2.a->stream));   /* the last loads left a stream on a deck */
    fa_mixer_destroy(r1.m);
    fa_mixer_destroy(r2.m);
    fa_stream_close(s1);
    fa_stream_close(s2);
}

/* The second-device cue at its lowest latency never delays the master, so the master
 * has no delay line (taps keep no room for one either). */
static void test_lowest_latency_no_delay_line(void)
{
#if !(defined(__APPLE__) && TARGET_OS_IPHONE)
    fa_mixer_config c;
    fa_mixer* m = NULL;
    fa_device* dev = NULL;
    int lowest;
    for (lowest = 0; lowest < 2; lowest++) {
        fa_mixer_config_init(&c);
        c.cue_mode = FA_CUE_DEVICE;
        c.latency = FA_LATENCY_NORMAL;
        c.flags = lowest ? FA_MIXER_CUE_LOWEST_LATENCY : 0;
        CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_OK);
        fa_mixer_get_device(m, &dev);
        CHECK_EQ(m->mdelay.buf == NULL, lowest);
        CHECK_EQ(dev->align_max == 0, lowest);
        fa_mixer_destroy(m);
    }
#endif
}

/* ---- FA_MIXER_NO_FALLBACK ----------------------------------------------------------- */

#if defined(__APPLE__) && TARGET_OS_IPHONE
#  define PIN_CUE_DEVICE 0        /* no second output on iOS */
#else
#  define PIN_CUE_DEVICE 1
#endif

/* What the null devices were given to play: blocks with sound, per channel, counted in
 * the devices' own callbacks (which these tests leave running). */
static fa_atomic32 g_room_loud[4], g_ears_loud[2];
static ma_device_data_proc g_room_proc, g_ears_proc;

static void count_loud(fa_atomic32* loud, const float* x, uint32_t channels, uint32_t frames)
{
    uint32_t c, i;
    for (c = 0; c < channels && c < 4; c++)
        for (i = 0; i < frames; i++)
            if (fabsf(x[i * channels + c]) > 1e-6f) { fa_fetch_add32(&loud[c], 1); break; }
}

static void room_callback(ma_device* d, void* out, const void* in, ma_uint32 frames)
{
    g_room_proc(d, out, in, frames);
    count_loud(g_room_loud, (const float*)out, d->playback.channels, frames);
}

static void ears_callback(ma_device* d, void* out, const void* in, ma_uint32 frames)
{
    g_ears_proc(d, out, in, frames);
    count_loud(g_ears_loud, (const float*)out, 2, frames);
}

typedef struct pinned {
    fa_mixer* m;
    fa_device* dev;
    fa_deck* a;
    fa_stream* s;
    fa_mutex lock;
    int gone, cue_lost, other;   /* the mixer's events */
    int ramps, ramps_reached;
    int stream_gone;             /* the stream's DEVICE_CHANGED value 2 */
} pinned;

static void FA_CALL on_pinned_event(const fa_mixer_event* ev, void* user)
{
    pinned* p = (pinned*)user;
    fa_mutex_lock(&p->lock);
    if (ev->type == FA_EVENT_DEVICE_CHANGED && ev->value == 2 && !ev->mic && ev->mixer == p->m) p->gone++;
    else if (ev->type == FA_EVENT_CUE_LOST) p->cue_lost++;
    else if (ev->type == FA_EVENT_RAMP_DONE) { p->ramps++; p->ramps_reached += ev->reached; }
    else p->other++;
    fa_mutex_unlock(&p->lock);
}

static void FA_CALL on_pinned_stream(const fa_event* ev, void* user)
{
    pinned* p = (pinned*)user;
    fa_mutex_lock(&p->lock);
    if (ev->type == FA_EVENT_DEVICE_CHANGED && ev->value == 2) p->stream_gone++;
    fa_mutex_unlock(&p->lock);
}

/* Waits up to 10 s for *count (under the lock) to reach `want`, then a moment for more. */
static int pinned_count(pinned* p, const int* count, int want)
{
    int i, n = 0;
    for (i = 0; i < 2000 && n < want; i++) {
        fa_mutex_lock(&p->lock);
        n = *count;
        fa_mutex_unlock(&p->lock);
        if (n < want) fa_sleep_ms(5);
    }
    fa_sleep_ms(50);
    fa_mutex_lock(&p->lock);
    n = *count;
    fa_mutex_unlock(&p->lock);
    return n;
}

/* Counts what the devices play from now on (again after one was opened anew). */
static void hook_room(pinned* p)
{
    fa_device_stop(p->dev);
    g_room_proc = p->dev->device.onData;
    p->dev->device.onData = room_callback;
    fa_device_start(p->dev);
}

static void hook_ears(pinned* p)
{
    fa_cue_dev* q = p->m->cue_dev;
    fa_store32(&q->out->stopping, 1);
    ma_device_stop(&q->out->device);
    g_ears_proc = q->out->device.onData;
    q->out->device.onData = ears_callback;
    fa_store32(&q->out->stopping, 0);
    ma_device_start(&q->out->device);
}

/* A mixer on the null devices "01" (the room) and "02" (the headphones), their callbacks
 * running, with a long sine playing on deck A. */
static int pinned_open(pinned* p, fa_cue_mode cue)
{
    fa_mixer_config c;
    memset(p, 0, sizeof(*p));
    fa_mutex_init(&p->lock);
    fa_mixer_config_init(&c);
    c.device_id = "01";
    c.cue_mode = cue;
    c.cue_device_id = "02";
    c.latency = FA_LATENCY_NORMAL;
    c.flags = FA_MIXER_NO_FALLBACK;
    if (fa_mixer_create(g_engine, &c, &p->m) != FA_OK) return 0;
    fa_mixer_set_event_callback(p->m, on_pinned_event, p);
    fa_mixer_get_device(p->m, &p->dev);
    fa_mixer_get_deck(p->m, 0, &p->a);
    p->s = open_wav(g_rate * 60, 1, 440.0);
    if (!p->s) return 0;
    fa_stream_set_event_callback(p->s, on_pinned_stream, p);
    hook_room(p);
    if (cue == FA_CUE_DEVICE) hook_ears(p);
    return fa_deck_load(p->a, p->s, 0) == FA_OK && fa_stream_play(p->s) == FA_OK;
}

static void pinned_close(pinned* p)
{
    fa_mixer_destroy(p->m);
    fa_stream_close(p->s);
    fa_mutex_destroy(&p->lock);
}

/* Blocks with sound on a counted channel in the next `ms`. */
static int loud_in(fa_atomic32* loud, uint32_t ms)
{
    int32_t from = fa_load32(loud);
    fa_sleep_ms(ms);
    return fa_load32(loud) - from;
}

/* Whether sound comes on a counted channel within 10 s. */
static int heard(fa_atomic32* loud)
{
    int32_t from = fa_load32(loud);
    int i;
    for (i = 0; i < 2000 && fa_load32(loud) - from < 5; i++) fa_sleep_ms(5);
    return fa_load32(loud) - from >= 5;
}

/* Headphones that stop by themselves, or are moved by the system, as the backend reports it. */
static void lose_ears(pinned* p, int rerouted)
{
    fa_cue_dev* q = p->m->cue_dev;
    fa_mutex_lock(&p->m->lock);   /* the backend is done with them before they are closed */
    if (rerouted) {
        ma_device_notification n;
        memset(&n, 0, sizeof(n));
        n.pDevice = &q->out->device;
        n.type = ma_device_notification_type_rerouted;
        q->out->device.onNotification(&n);
    } else {
        ma_device_stop(&q->out->device);
    }
    fa_mutex_unlock(&p->m->lock);
}

/* The master is closed on the device it had, and nothing but a move starts it. */
static void check_master_gone(pinned* p)
{
    int32_t started = 1;
    fa_frames a = 0, b = 0;
    CHECK_EQ(fa_load32(&p->dev->gone), 2);
    CHECK(!p->dev->device_ok);
    CHECK(p->dev->open_has_id && ((const uint8_t*)&p->dev->open_id)[0] == 1);
    CHECK_EQ(fa_load32(&p->dev->lost), 0);                 /* no reopen pending */
    CHECK_EQ(fa_device_is_started(p->dev, &started), FA_OK);
    CHECK_EQ(started, 0);
    CHECK_EQ(fa_device_start(p->dev), FA_ERROR_DEVICE);
    fa_stream_get_position(p->s, &a);
    fa_sleep_ms(500);                                      /* past the 0.3 s reroute grace */
    fa_stream_get_position(p->s, &b);
    CHECK_EQ(a, b);
    CHECK(!p->dev->device_ok);
}

static void test_no_fallback_config(void)
{
    static const struct { const char* room; fa_cue_mode cue; const char* ears; } bad[] = {
        { NULL, FA_CUE_NONE, NULL }, { "", FA_CUE_NONE, NULL }, { NULL, FA_CUE_CHANNELS, NULL }, { NULL, FA_CUE_SPLIT, NULL },
#if PIN_CUE_DEVICE
        { NULL, FA_CUE_DEVICE, "02" }, { "01", FA_CUE_DEVICE, NULL }, { "01", FA_CUE_DEVICE, "" },
        { "01", FA_CUE_DEVICE, "01" }, { "#0", FA_CUE_DEVICE, "#0" },   /* one device for both */
#endif
    };
    fa_mixer_config c;
    fa_mixer* m = NULL;
    size_t i;
    fa_mixer_config_init(&c);
    CHECK_EQ(c.flags, 0);        /* only when asked for */
    for (i = 0; i < sizeof(bad) / sizeof(bad[0]); i++) {
        fa_mixer_config_init(&c);
        c.latency = FA_LATENCY_NORMAL;
        c.flags = FA_MIXER_NO_FALLBACK;
        c.device_id = bad[i].room;
        c.cue_mode = bad[i].cue;
        c.cue_device_id = bad[i].ears;
        CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_INVALID_ARG);
        CHECK(m == NULL);
    }
    c.device_id = "#0";          /* by index */
    c.cue_mode = FA_CUE_NONE;
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_OK);
    CHECK(m->device->no_fallback);
    fa_mixer_destroy(m);
}

/* FA_MIXER_CUE_OPTIONAL: no headphones to be had, or the room's own: the room plays, without an
 * event, and fa_mixer_set_cue_device opens headphones later. */
static void test_cue_optional(void)
{
    static const char* const none[] = { NULL, "", "01", "zz" };
    fa_mixer_config c;
    fa_mixer* m;
    size_t i;
    fa_mixer_config_init(&c);
    c.latency = FA_LATENCY_NORMAL;
    c.device_id = "01";
    c.cue_mode = FA_CUE_DEVICE;
    c.cue_device_id = "02";
    c.flags = FA_MIXER_CUE_OPTIONAL;             /* only with no fallback, */
    m = NULL;
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_INVALID_ARG);
    c.flags = FA_MIXER_NO_FALLBACK | FA_MIXER_CUE_OPTIONAL;
    c.cue_mode = FA_CUE_NONE;                    /* and a second device */
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_INVALID_ARG);
    c.cue_mode = FA_CUE_DEVICE;
#if PIN_CUE_DEVICE
    for (i = 0; i < sizeof(none) / sizeof(none[0]); i++) {
        pinned p;
        memset(&p, 0, sizeof(p));
        fa_mutex_init(&p.lock);
        c.cue_device_id = none[i];
        CHECK_EQ(fa_mixer_create(g_engine, &c, &p.m), FA_OK);
        if (!p.m) return;
        fa_mixer_set_event_callback(p.m, on_pinned_event, &p);
        fa_mixer_get_device(p.m, &p.dev);
        fa_mixer_get_deck(p.m, 0, &p.a);
        p.s = open_wav(g_rate * 60, 1, 440.0);
        hook_room(&p);
        CHECK_EQ(fa_deck_load(p.a, p.s, 0), FA_OK);
        CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
        CHECK_EQ(fa_stream_play(p.s), FA_OK);
        CHECK(heard(&g_room_loud[0]));
        CHECK(!fa_load32(&p.m->cue_dev->running));
        CHECK_EQ(fa_mixer_set_latency_mode(p.m, FA_LATENCY_LOW), FA_OK);   /* opens nothing */
        CHECK(!fa_load32(&p.m->cue_dev->running));
        CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_ERROR_INVALID_ARG);
        CHECK(!fa_load32(&p.m->cue_dev->running));
        CHECK_EQ(fa_mixer_set_device(p.m, "01"), FA_OK);   /* the refused id is not the headphones' */
        CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
        CHECK(fa_load32(&p.m->cue_dev->running));
        hook_ears(&p);
        CHECK(heard(&g_ears_loud[0]));
        fa_mutex_lock(&p.lock);
        CHECK_EQ(p.cue_lost, 0);
        CHECK_EQ(p.gone, 0);
        fa_mutex_unlock(&p.lock);
        pinned_close(&p);
    }
#else
    (void)none; (void)i;
#endif
}

/* The room's output goes away (or the system moves it): silent, closed, stopped and
 * reported once; the headphones never carry the room's sound, stay on their own device and
 * go silent; only fa_mixer_set_device brings it back. */
static void master_lost(fa_cue_mode cue, int rerouted)
{
    pinned p;
    fa_latency_mode mode = FA_LATENCY_NORMAL;
    fa_stream* on = NULL;
    fa_frames before = 0, after = 0;
    fa_atomic32* ears = cue == FA_CUE_DEVICE ? &g_ears_loud[0] : cue == FA_CUE_CHANNELS ? &g_room_loud[2] : &g_room_loud[1];
    int32_t quiet;
    uint32_t channels = 0;
    int32_t cue_ch = 0;
    CHECK(pinned_open(&p, cue));
    CHECK(heard(&g_room_loud[0]));
    fa_sleep_ms(100);
    /* Deck A is in the room only: from here to the end of the loss, not one block of it in the headphones. */
    quiet = fa_load32(ears);
    fa_device_simulate(p.dev, !rerouted);
    CHECK(fa_load32(&p.dev->gone) >= 1);                   /* silent from the next callback on */
    CHECK_EQ(pinned_count(&p, &p.gone, 1), 1);
    CHECK_EQ(pinned_count(&p, &p.stream_gone, 1), 1);
    check_master_gone(&p);
    CHECK_EQ(loud_in(&g_room_loud[0], 100), 0);
    if (cue != FA_CUE_NONE) CHECK_EQ(fa_load32(ears), quiet);
    CHECK_EQ(fa_mixer_get_output_channels(p.m, &channels, &cue_ch), FA_OK);
    CHECK_EQ(channels, 0);
    CHECK_EQ(cue_ch, -1);
    /* A latency mode is only noted; it opens nothing. */
    CHECK_EQ(fa_mixer_set_latency_mode(p.m, FA_LATENCY_LOW), FA_OK);
    CHECK_EQ(fa_mixer_get_latency_mode(p.m, &mode), FA_OK);
    CHECK_EQ(mode, FA_LATENCY_LOW);
    check_master_gone(&p);
    if (cue == FA_CUE_DEVICE) {
        CHECK(p.m->cue_dev->out);                    /* where they were, not on another output */
        CHECK_EQ(((const uint8_t*)&p.m->cue_dev->id)[0], 2);
        CHECK_EQ(fa_load32(&p.m->cue_dev->running), 1);
        hook_ears(&p);                                     /* reopened for the new mode */
        CHECK_EQ(loud_in(ears, 200), 0);
        CHECK_EQ(fa_mixer_set_device(p.m, "02"), FA_ERROR_INVALID_ARG);   /* the room never on them */
        CHECK_EQ(fa_device_move(p.dev, "02"), FA_ERROR_INVALID_ARG);
    }
    CHECK_EQ(fa_mixer_set_device(p.m, NULL), FA_ERROR_INVALID_ARG);       /* nor on the default */
    CHECK_EQ(fa_mixer_set_device(p.m, ""), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_device(p.m, "zz"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_device_move(p.dev, NULL), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_load32(&p.dev->gone), 2);
    CHECK_EQ(pinned_count(&p, &p.gone, 1), 1);             /* still told once */

    /* Back, because the app says so: the deck plays on from where it was. */
    fa_stream_get_position(p.s, &before);
    CHECK_EQ(fa_mixer_set_device(p.m, "01"), FA_OK);
    CHECK_EQ(p.dev->open_mode, FA_LATENCY_LOW);
    CHECK(p.dev->no_fallback);
    hook_room(&p);
    CHECK(heard(&g_room_loud[0]));
    fa_stream_get_position(p.s, &after);
    CHECK(after > before);
    CHECK_EQ(fa_deck_get_stream(p.a, &on), FA_OK);
    CHECK(on == p.s);
    CHECK_EQ(fa_mixer_get_output_channels(p.m, &channels, NULL), FA_OK);
    CHECK_EQ(channels, cue == FA_CUE_CHANNELS ? 4 : 2);
    if (cue != FA_CUE_NONE) {
        fa_sleep_ms(100);
        CHECK_EQ(loud_in(ears, 100), 0);                   /* the room's sound still only in the room */
        CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
        CHECK(heard(ears));                                /* the cue works again */
    }

    /* Lost again with the decks empty: the mixer still says so. The cue it carried goes silent. */
    CHECK_EQ(fa_deck_load(p.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
    fa_device_simulate(p.dev, !rerouted);
    CHECK_EQ(pinned_count(&p, &p.gone, 2), 2);
    CHECK_EQ(p.stream_gone, 1);
    /* Another device: also only when told to. */
    CHECK_EQ(fa_mixer_set_device(p.m, "03"), FA_OK);
    CHECK_EQ(((const uint8_t*)&p.dev->open_id)[0], 3);
    CHECK(ma_device_is_started(&p.dev->device));
    CHECK_EQ(p.cue_lost, 0);
    CHECK_EQ(p.other, 0);
    pinned_close(&p);
}

static void test_no_fallback_master_lost(void)
{
    static const fa_cue_mode modes[] = { FA_CUE_NONE, FA_CUE_CHANNELS, FA_CUE_SPLIT, FA_CUE_DEVICE };
    int i, rerouted, before = g_failures;
    for (i = 0; i < 3 + PIN_CUE_DEVICE; i++)
        for (rerouted = 0; rerouted < 2; rerouted++) {
            master_lost(modes[i], rerouted);
            if (g_failures != before) { fprintf(stderr, "  cue mode %d, rerouted %d\n", (int)modes[i], rerouted); return; }
        }
}

#if PIN_CUE_DEVICE
/* The headphones go away (or the system moves them): silent, closed, reported once, and
 * the room plays on; only fa_mixer_set_cue_device brings them back. */
static void test_no_fallback_cue_lost(void)
{
    int rerouted;
    for (rerouted = 0; rerouted < 2; rerouted++) {
        pinned p;
        fa_cue_dev* q;
        CHECK(pinned_open(&p, FA_CUE_DEVICE));
        q = p.m->cue_dev;
        CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
        CHECK(heard(&g_room_loud[0]));
        CHECK(heard(&g_ears_loud[0]));
        lose_ears(&p, rerouted);
        CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
        CHECK(!q->out);
        CHECK_EQ(loud_in(&g_ears_loud[0], 500), 0);
        CHECK(heard(&g_room_loud[0]));                     /* the room plays on */
        CHECK_EQ(fa_load32(&p.dev->gone), 0);
        CHECK_EQ(((const uint8_t*)&p.dev->open_id)[0], 1);
        /* Not back by a latency mode, the default, or the room's own device. */
        CHECK_EQ(fa_mixer_set_latency_mode(p.m, FA_LATENCY_LOW), FA_OK);
        CHECK(!q->out);
        CHECK_EQ(fa_mixer_set_cue_device(p.m, NULL), FA_ERROR_INVALID_ARG);
        CHECK_EQ(fa_mixer_set_cue_device(p.m, ""), FA_ERROR_INVALID_ARG);
        CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_ERROR_INVALID_ARG);
        CHECK(!q->out);
        CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);     /* told once */
        CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
        hook_ears(&p);
        CHECK(heard(&g_ears_loud[0]));
        /* A refused device leaves headphones that play as they are. */
        CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_ERROR_INVALID_ARG);
        CHECK(heard(&g_ears_loud[0]));
        CHECK_EQ(p.gone, 0);
        CHECK_EQ(p.other, 0);
        pinned_close(&p);
    }
}

/* The headphones go while the room is on its way down, and with nothing on the decks at all:
 * told once each time; the moves and the meters go on for the room. */
static void test_cue_lost_during_moves(void)
{
    pinned p;
    fa_ramp ramp;
    float peak = 0.0f, rms = 0.0f, v = 1.0f;
    int i;
    CHECK(pinned_open(&p, FA_CUE_DEVICE));
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK(heard(&g_ears_loud[0]));
    memset(&ramp, 0, sizeof(ramp));
    ramp.tag = 1;
    CHECK_EQ(fa_deck_ramp_param(p.a, FA_DECK_GAIN, 0.5f, 1000000000, 0, &ramp), FA_OK);
    CHECK_EQ(fa_mixer_ramp_param(p.m, FA_MIX_MASTER_GAIN, 0.5f, 1000000000, 0, &ramp), FA_OK);
    lose_ears(&p, 0);
    CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
    for (i = 0; i < 10; i++) if (pinned_count(&p, &p.ramps, 2) == 2) break;
    CHECK_EQ(p.ramps, 2);
    CHECK_EQ(p.ramps_reached, 2);
    CHECK_EQ(fa_deck_get_param(p.a, FA_DECK_GAIN, &v), FA_OK);
    CHECK_NEAR(v, 0.5, 1e-6);
    for (i = 0; i < 2000 && peak < 0.05f; i++) { fa_deck_get_levels(p.a, 50000000, &peak, &rms, 1); fa_sleep_ms(5); }
    CHECK(peak > 0.05f && rms > 0.0f);
    peak = 0.0f;
    for (i = 0; i < 2000 && peak < 0.02f; i++) { fa_device_get_levels(p.dev, 50000000, &peak, &rms, 1); fa_sleep_ms(5); }
    CHECK(peak > 0.02f);
    CHECK(heard(&g_room_loud[0]));

    /* Idle: the decks empty. */
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
    CHECK_EQ(fa_deck_load(p.a, NULL, FA_DECK_LOAD_FORCE), FA_OK);
    lose_ears(&p, 0);
    CHECK_EQ(pinned_count(&p, &p.cue_lost, 2), 2);
    CHECK_EQ(fa_deck_ramp_param(p.a, FA_DECK_GAIN, 1.0f, 50000000, 0, &ramp), FA_OK);
    for (i = 0; i < 10; i++) if (pinned_count(&p, &p.ramps, 3) == 3) break;
    CHECK_EQ(p.ramps_reached, 3);
    CHECK_EQ(p.gone, 0);
    CHECK_EQ(p.other, 0);
    pinned_close(&p);
}

/* Whether the headphones' meter gets above (or down to) silence within 10 s. */
static int cue_metered(pinned* p, int loud)
{
    float peak = 0.0f, rms = 0.0f;
    int i;
    for (i = 0; i < 2000; i++) {
        fa_mixer_get_cue_levels(p->m, 50000000, &peak, &rms, 1);
        if (loud ? peak > 0.05f : peak == 0.0f) return 1;
        fa_sleep_ms(5);
    }
    return 0;
}

/* A deck in the headphones only: the room never gets it, whichever output goes away, and the
 * headphones get nothing of the room's deck. The meter follows. */
static void test_no_fallback_cue_only(void)
{
    pinned p;
    fa_deck* b = NULL;
    fa_stream* room = open_wav(g_rate * 60, 1, 440.0);
    int32_t quiet;
    CHECK(room && pinned_open(&p, FA_CUE_DEVICE));
    fa_mixer_get_deck(p.m, 1, &b);
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_GAIN, 0.0f), FA_OK);
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK(heard(&g_ears_loud[0]));
    CHECK(cue_metered(&p, 1));
    fa_sleep_ms(100);
    quiet = fa_load32(&g_room_loud[0]);
    lose_ears(&p, 0);
    CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
    CHECK(cue_metered(&p, 0));
    CHECK_EQ(loud_in(&g_room_loud[0], 200), 0);
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
    hook_ears(&p);
    CHECK(heard(&g_ears_loud[0]));
    CHECK(cue_metered(&p, 1));
    CHECK_EQ(fa_load32(&g_room_loud[0]), quiet);

    /* The room's own deck, and the speakers gone: nothing of it in the headphones. */
    CHECK_EQ(fa_stream_pause(p.s), FA_OK);
    CHECK_EQ(fa_deck_load(b, room, 0), FA_OK);
    CHECK_EQ(fa_stream_play(room), FA_OK);
    CHECK(heard(&g_room_loud[0]));
    CHECK(cue_metered(&p, 0));
    fa_sleep_ms(200);                                      /* what the headphones still held of deck A */
    quiet = fa_load32(&g_ears_loud[0]);
    fa_device_simulate(p.dev, 1);
    CHECK_EQ(pinned_count(&p, &p.gone, 1), 1);
    CHECK_EQ(loud_in(&g_ears_loud[0], 200), 0);
    CHECK_EQ(fa_mixer_set_device(p.m, "02"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_device(p.m, "01"), FA_OK);
    hook_room(&p);
    CHECK(heard(&g_room_loud[0]));
    CHECK_EQ(fa_load32(&g_ears_loud[0]), quiet);
    fa_deck_load(b, NULL, FA_DECK_LOAD_FORCE);
    pinned_close(&p);
    fa_stream_close(room);
}

/* Closed by the app: silent, no event, the room plays on, the device free for the room, and
 * only fa_mixer_set_cue_device opens headphones again. With and without no fallback. */
static void test_close_cue(void)
{
    pinned p;
    fa_mixer_config c;
    fa_mixer* m = NULL;
    int i;
    CHECK(pinned_open(&p, FA_CUE_DEVICE));
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK(heard(&g_ears_loud[0]));
    CHECK(cue_metered(&p, 1));
    for (i = 0; i < 2; i++) {                              /* twice is fine */
        CHECK_EQ(fa_mixer_close_cue_device(p.m), FA_OK);
        CHECK(!p.m->cue_dev->out);
    }
    CHECK_EQ(loud_in(&g_ears_loud[0], 100), 0);
    CHECK(cue_metered(&p, 0));
    CHECK(heard(&g_room_loud[0]));
    CHECK_EQ(fa_mixer_set_latency_mode(p.m, FA_LATENCY_LOW), FA_OK);
    CHECK(!p.m->cue_dev->out);
    CHECK_EQ(fa_mixer_set_device(p.m, "02"), FA_OK);       /* theirs no longer */
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_OK);
    hook_ears(&p);
    CHECK(heard(&g_ears_loud[0]));
    CHECK(cue_metered(&p, 1));
    CHECK_EQ(p.cue_lost, 0);
    CHECK_EQ(p.gone, 0);
    CHECK_EQ(p.other, 0);
    pinned_close(&p);

    /* Headphones that follow the default: a latency mode must not bring them back either. */
    fa_mixer_config_init(&c);
    c.cue_mode = FA_CUE_DEVICE;
    c.latency = FA_LATENCY_NORMAL;
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_OK);
    CHECK_EQ(fa_mixer_close_cue_device(m), FA_OK);
    CHECK_EQ(fa_mixer_set_latency_mode(m, FA_LATENCY_LOW), FA_OK);
    CHECK(!m->cue_dev->out);
    CHECK_EQ(fa_mixer_set_cue_device(m, NULL), FA_OK);
    CHECK(m->cue_dev->out);
    fa_mixer_destroy(m);
    CHECK_EQ(fa_mixer_create(g_engine, NULL, &m), FA_OK);
    CHECK_EQ(fa_mixer_close_cue_device(m), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_close_cue_device(NULL), FA_ERROR_INVALID_ARG);
    fa_mixer_destroy(m);
}

/* A device that takes SLOW_MS to open (Bluetooth), on a thread of its own. */
#define SLOW_MS 1500
#define PROMPT_MS 200
typedef struct slow_open {
    fa_mixer* m;
    const char* id;
    int master;
    fa_atomic32 started, done;
    fa_result r;
    fa_thread th;
} slow_open;

static void slow_open_proc(void* arg)
{
    slow_open* o = (slow_open*)arg;
    fa_store32(&o->started, 1);
    o->r = o->master ? fa_mixer_set_device(o->m, o->id) : fa_mixer_set_cue_device(o->m, o->id);
    fa_store32(&o->done, 1);
}

/* Returns once the call is well inside the open. */
static void slow_open_begin(slow_open* o, fa_mixer* m, const char* id, int master)
{
    memset(o, 0, sizeof(*o));
    o->m = m;
    o->id = id;
    o->master = master;
    CHECK_EQ(fa_thread_create(&o->th, slow_open_proc, o), 0);
    while (!fa_load32(&o->started)) fa_sleep_ms(1);
    fa_sleep_ms(100);
    CHECK(!fa_load32(&o->done));
}

static double g_slowest;   /* the slowest call timed, ms */
#define TIMED(call) do {                                                          \
        int64_t at_ = fa_monotonic_ns();                                          \
        double ms_;                                                               \
        CHECK_EQ((call), FA_OK);                                                  \
        ms_ = (double)(fa_monotonic_ns() - at_) / 1e6;                            \
        if (ms_ > g_slowest) g_slowest = ms_;                                     \
        if (ms_ >= PROMPT_MS) printf("  %s took %.0f ms\n", #call, ms_);          \
        CHECK(ms_ < PROMPT_MS);                                                   \
    } while (0)

/* What the app does to the room while something opens. */
static void room_calls(pinned* p)
{
    float peak[2], rms[2];
    int32_t open, cue_channel;
    uint32_t channels;
    TIMED(fa_deck_set_param(p->a, FA_DECK_GAIN, 0.9f));
    TIMED(fa_deck_ramp_param(p->a, FA_DECK_GAIN, 1.0f, 100000000, 0, NULL));
    TIMED(fa_deck_set_param(p->a, FA_DECK_CUE, 1.0f));
    TIMED(fa_mixer_set_param(p->m, FA_MIX_CROSSFADER, 0.4f));
    TIMED(fa_mixer_set_param(p->m, FA_MIX_CROSSFADER, 0.5f));
    TIMED(fa_mixer_set_param(p->m, FA_MIX_MASTER_GAIN, 0.9f));
    TIMED(fa_mixer_ramp_param(p->m, FA_MIX_MASTER_GAIN, 1.0f, 100000000, 0, NULL));
    TIMED(fa_mixer_set_param(p->m, FA_MIX_CUE_GAIN, 0.9f));
    TIMED(fa_stream_pause(p->s));
    TIMED(fa_stream_seek(p->s, g_rate));
    TIMED(fa_stream_play(p->s));
    TIMED(fa_stream_stop(p->s));
    TIMED(fa_deck_load(p->a, NULL, FA_DECK_LOAD_FORCE));
    TIMED(fa_deck_load(p->a, p->s, 0));
    TIMED(fa_stream_play(p->s));
    TIMED(fa_deck_get_levels(p->a, 50000000, peak, rms, 2));
    TIMED(fa_mixer_get_cue_levels(p->m, 50000000, peak, rms, 2));
    TIMED(fa_device_get_levels(p->dev, 50000000, peak, rms, 2));
    TIMED(fa_mixer_is_cue_open(p->m, &open));
    TIMED(fa_mixer_get_output_channels(p->m, &channels, &cue_channel));
}

/* Whether the song on deck A moves on, within 10 s. */
static int advances(pinned* p)
{
    fa_frames from = 0, now = 0;
    int i;
    fa_stream_get_position(p->s, &from);
    for (i = 0; i < 2000 && now <= from; i++) {
        fa_sleep_ms(5);
        fa_stream_get_position(p->s, &now);
    }
    return now > from;
}

/* Headphones that take long to open keep nothing of the room waiting, its output's return
 * included. i: 0 = others than the open ones, which play on meanwhile; 1 = again after a loss. */
static void test_slow_headphones(void)
{
    int i;
    for (i = 0; i < 2; i++) {
        pinned p;
        slow_open o;
        CHECK(pinned_open(&p, FA_CUE_DEVICE));
        CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
        CHECK(heard(&g_ears_loud[0]));
        if (i == 1) {
            lose_ears(&p, 0);
            CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
        }
        CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, (fa_time)SLOW_MS * 1000000), FA_OK);
        g_slowest = 0.0;
        slow_open_begin(&o, p.m, i ? "02" : "03", 0);
        room_calls(&p);
        CHECK(advances(&p));
        if (i == 0) CHECK(heard(&g_ears_loud[0]));
        /* The room's output goes and comes back. */
        fa_device_simulate(p.dev, 1);
        CHECK_EQ(pinned_count(&p, &p.gone, 1), 1);
        CHECK_EQ(fa_mixer_set_device(p.m, i ? "02" : "03"), FA_ERROR_INVALID_ARG);   /* theirs already */
        TIMED(fa_mixer_set_device(p.m, "01"));
        CHECK(advances(&p));
        CHECK(!fa_load32(&o.done));                        /* all of it while they opened */
        fa_thread_join(&o.th);
        CHECK_EQ(o.r, FA_OK);
        printf("  slowest call while the headphones opened: %.1f ms\n", g_slowest);
        CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 0), FA_OK);
        hook_ears(&p);
        CHECK(heard(&g_ears_loud[0]));
        CHECK_EQ(((const uint8_t*)&p.m->cue_dev->id)[0], i ? 2 : 3);
        CHECK_EQ(fa_mixer_set_device(p.m, "02"), i ? FA_ERROR_INVALID_ARG : FA_OK);   /* free again when they moved */
        CHECK_EQ(p.cue_lost, i);
        pinned_close(&p);
    }
}

/* Headphones that won't open: the ones before stay, unless they were gone. A loss meanwhile is
 * told once, and what opens then is the cue. */
static void test_slow_headphones_fail_or_go(void)
{
    pinned p;
    slow_open o;
    int32_t open = 0;
    int i;
    CHECK(pinned_open(&p, FA_CUE_DEVICE));
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK(heard(&g_ears_loud[0]));
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, -(fa_time)300 * 1000000), FA_OK);
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "03"), FA_ERROR_DEVICE);
    CHECK(heard(&g_ears_loud[0]));
    CHECK_EQ(fa_mixer_is_cue_open(p.m, &open), FA_OK);
    CHECK_EQ(open, 1);
    CHECK_EQ(((const uint8_t*)&p.m->cue_dev->id)[0], 2);
    CHECK_EQ(fa_mixer_set_device(p.m, "02"), FA_ERROR_INVALID_ARG);
    for (i = 0; i < 2; i++) {                              /* the open fails, then works */
        CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, (fa_time)(i ? 1 : -1) * 1000000000), FA_OK);
        slow_open_begin(&o, p.m, "03", 0);
        lose_ears(&p, 0);
        CHECK_EQ(pinned_count(&p, &p.cue_lost, i + 1), i + 1);
        CHECK_EQ(fa_mixer_is_cue_open(p.m, &open), FA_OK);
        CHECK_EQ(open, 0);
        CHECK(!fa_load32(&o.done));
        fa_thread_join(&o.th);
        CHECK_EQ(o.r, i ? FA_OK : FA_ERROR_DEVICE);
        CHECK_EQ(fa_mixer_is_cue_open(p.m, &open), FA_OK);
        CHECK_EQ(open, i);
        CHECK_EQ(p.m->cue_dev->out != NULL, i);
        CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 0), FA_OK);
        if (i == 0) CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
        hook_ears(&p);
        CHECK(heard(&g_ears_loud[0]));
    }
    CHECK_EQ(p.cue_lost, 2);
    /* Two at once: one after the other, the last one stays. */
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 300000000), FA_OK);
    slow_open_begin(&o, p.m, "04", 0);
    CHECK_EQ(fa_mixer_close_cue_device(p.m), FA_OK);
    fa_thread_join(&o.th);
    CHECK_EQ(o.r, FA_OK);
    CHECK(!p.m->cue_dev->out);
    /* Destroyed while they open: waits for them, and the room is silent at once. */
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 1000000000), FA_OK);
    slow_open_begin(&o, p.m, "02", 0);
    pinned_close(&p);
    fa_thread_join(&o.th);
    CHECK_EQ(o.r, FA_OK);
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 0), FA_OK);
    CHECK_EQ(fa_engine_simulate_open_time(NULL, 0, 0), FA_ERROR_INVALID_ARG);
}

/* The room's own output takes long: it is silent, but no call on the mixer waits. */
static void test_slow_master(void)
{
    pinned p;
    slow_open o;
    CHECK(pinned_open(&p, FA_CUE_DEVICE));
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, (fa_time)SLOW_MS * 1000000, 0), FA_OK);
    g_slowest = 0.0;
    slow_open_begin(&o, p.m, "04", 1);
    room_calls(&p);
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "04"), FA_ERROR_INVALID_ARG);   /* the room's already */
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_ERROR_INVALID_ARG);   /* and still, when that fails */
    TIMED(fa_mixer_set_cue_device(p.m, "03"));
    CHECK(!fa_load32(&o.done));
    fa_thread_join(&o.th);
    CHECK_EQ(o.r, FA_OK);
    printf("  slowest call while the room's output opened: %.1f ms\n", g_slowest);
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 0), FA_OK);
    hook_room(&p);
    CHECK(heard(&g_room_loud[0]));
    CHECK(advances(&p));
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "04"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_cue_device(p.m, "01"), FA_OK);
    CHECK_EQ(p.gone + p.cue_lost, 0);
    /* Destroyed while it moves. */
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 500000000, 0), FA_OK);
    slow_open_begin(&o, p.m, "05", 1);
    pinned_close(&p);
    fa_thread_join(&o.th);
    CHECK_EQ(o.r, FA_OK);
    CHECK_EQ(fa_engine_simulate_open_time(g_engine, 0, 0), FA_OK);
}

/* Lost headphones are silent before the event thread closes them. */
static void test_no_fallback_cue_silent_at_once(void)
{
    pinned p;
    float out[2 * 480];
    int i, k, loud = 0;
    CHECK(pinned_open(&p, FA_CUE_DEVICE));
    CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
    CHECK(heard(&g_ears_loud[0]));
    fa_mixer_test_cue_take_over(p.m, 48000, 480, 10000000);
    for (k = 0; k < 1000 && !loud; k++) {
        fa_mixer_test_cue_pull(p.m, out, 480);
        for (i = 0; i < 2 * 480; i++) loud |= fabsf(out[i]) > 1e-6f;
        fa_sleep_ms(10);
    }
    CHECK(loud);
    fa_mutex_lock(&p.m->lock);                             /* holds the event thread off */
    fa_mixer_test_cue_lose(p.m);
    for (i = 0; i < 2 * 480; i++) out[i] = 1.0f;
    fa_mixer_test_cue_pull(p.m, out, 480);
    fa_mutex_unlock(&p.m->lock);
    for (i = 0; i < 2 * 480; i++) CHECK(out[i] == 0.0f);
    CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
    pinned_close(&p);
}

/* Both gone at once: both reported, neither takes the other's device or the default, and
 * each comes back by its own call, in either order. */
static void test_no_fallback_both_lost(void)
{
    int order;
    for (order = 0; order < 2; order++) {
        pinned p;
        CHECK(pinned_open(&p, FA_CUE_DEVICE));
        CHECK_EQ(fa_deck_set_param(p.a, FA_DECK_CUE, 1.0f), FA_OK);
        CHECK(heard(&g_ears_loud[0]));
        lose_ears(&p, 0);
        fa_device_simulate(p.dev, 1);
        CHECK_EQ(pinned_count(&p, &p.gone, 1), 1);
        CHECK_EQ(pinned_count(&p, &p.cue_lost, 1), 1);
        check_master_gone(&p);
        CHECK(!p.m->cue_dev->out);
        CHECK_EQ(loud_in(&g_ears_loud[0], 100) + loud_in(&g_room_loud[0], 100), 0);
        if (order == 0) {
            CHECK_EQ(fa_mixer_set_device(p.m, "01"), FA_OK);
            hook_room(&p);
            CHECK(heard(&g_room_loud[0]));
            CHECK(!p.m->cue_dev->out);               /* the headphones wait for theirs */
            CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
            hook_ears(&p);
        } else {
            CHECK_EQ(fa_mixer_set_cue_device(p.m, "02"), FA_OK);
            hook_ears(&p);
            CHECK_EQ(loud_in(&g_ears_loud[0], 100), 0);    /* nothing to hear without the master's clock */
            CHECK(!p.dev->device_ok);
            CHECK_EQ(fa_mixer_set_device(p.m, "01"), FA_OK);
            hook_room(&p);
            CHECK(heard(&g_room_loud[0]));
        }
        CHECK(heard(&g_ears_loud[0]));
        CHECK_EQ(p.gone + p.cue_lost, 2);
        pinned_close(&p);
    }
}
#endif

/* fa_mixer_set_device on a mixer that may fall back: any device, or the default. */
static void test_set_device(void)
{
    fa_mixer_config c;
    fa_mixer* m = NULL;
    fa_device* dev = NULL;
    int32_t started = 0;
    fa_mixer_config_init(&c);
    c.latency = FA_LATENCY_NORMAL;
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_OK);
    CHECK_EQ(fa_mixer_get_device(m, &dev), FA_OK);
    CHECK(!dev->no_fallback && !dev->open_has_id);
    CHECK_EQ(fa_mixer_set_device(NULL, "01"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_device(m, "zz"), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_mixer_set_device(m, "#99"), FA_ERROR_NOT_FOUND);
    CHECK_EQ(fa_mixer_set_device(m, "01"), FA_OK);
    CHECK(dev->open_has_id);
    CHECK_EQ(fa_mixer_set_device(m, NULL), FA_OK);
    CHECK(!dev->open_has_id);
    CHECK_EQ(fa_device_is_started(dev, &started), FA_OK);
    CHECK_EQ(started, 1);
    fa_store32(&m->checking, 1);
    CHECK_EQ(fa_mixer_set_device(m, "01"), FA_ERROR_BUSY);   /* not under a latency check */
    CHECK_EQ(fa_device_move(dev, "01"), FA_ERROR_BUSY);
    fa_store32(&m->checking, 0);
    fa_mixer_destroy(m);
}

static void test_config_errors(void)
{
    fa_mixer_config c;
    fa_mixer* m = NULL;
    fa_mixer_config_init(&c);
    CHECK_EQ(c.latency, FA_LATENCY_LOW);
    c.deck_count = 4;
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_NOT_IMPLEMENTED);
    fa_mixer_config_init(&c);
    c.cue_mode = FA_CUE_DEVICE;
    c.cue_device_id = "zz";      /* not hex */
#if defined(__APPLE__) && TARGET_OS_IPHONE
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_NOT_IMPLEMENTED);   /* no second output on iOS */
#else
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_INVALID_ARG);
#endif
    fa_mixer_config_init(&c);
    c.flags = 1u << 5;           /* no such flag */
    CHECK_EQ(fa_mixer_create(g_engine, &c, &m), FA_ERROR_INVALID_ARG);
    CHECK(m == NULL);
    CHECK(strcmp(fa_result_string(FA_ERROR_NOT_ENOUGH_CHANNELS), "unknown error") != 0);
}

int main(void)
{
    fa_engine_config cfg;
    fa_engine_config_init(&cfg);
    cfg.flags = FA_ENGINE_NULL_OUTPUT | FA_ENGINE_NO_DECLICK;   /* sample-exact splices are what these tests measure */
    cfg.worker_threads = 2;
    if (fa_engine_create(&cfg, &g_engine) != FA_OK) { fprintf(stderr, "engine create failed\n"); return 1; }
    if (fa_device_open(g_engine, NULL, &g_dev) != FA_OK) { fprintf(stderr, "device open failed\n"); return 1; }
    g_rate = g_dev->rate;
    printf("null device at %u Hz\n", g_rate);

    RUN(test_loop_ahead_of_decoder);
    RUN(test_loop_out_inside_ring);
    RUN(test_loop_out_just_passed);
    RUN(test_loop_far_behind_goes_to_in);
    RUN(test_loop_off_carries_on);
    RUN(test_seek_past_loop_leaves_it);
    RUN(test_jump_moves_loop);
    RUN(test_reverse_loop_joins);
    RUN(test_reverse_loop_late_and_off);
    RUN(test_reverse_jump);
    RUN(test_loop_beyond_cue_end);
    RUN(test_turn_instant);
    RUN(test_turn_in_loop);
    RUN(test_turn_smooth);
    RUN(test_loop_with_tempo);
    RUN(test_failed_join_keeps_loop);
    RUN(test_loop_region_readers);
    RUN(test_isolator_flat);
    RUN(test_isolator_kills);
    RUN(test_gains);
    RUN(test_crossfader_ramp);
    RUN(test_cue_channels);
    RUN(test_cue_split);
    RUN(test_deck_meter);
    RUN(test_meter_accuracy);
    RUN(test_cue_meter);
    RUN(test_closed_before_play);
    RUN(test_ramp_is_sample_accurate);
    RUN(test_ramp_events);
    RUN(test_tempo_deck_resumes_after_stall);
    RUN(test_workers_look_in_time);
    RUN(test_unload_turned_loop);
    RUN(test_decks_and_lifetime);
    RUN(test_load_across_mixers);
    RUN(test_lowest_latency_no_delay_line);
    RUN(test_config_errors);
    RUN(test_no_fallback_config);
    RUN(test_cue_optional);
    RUN(test_no_fallback_master_lost);
#if PIN_CUE_DEVICE
    RUN(test_no_fallback_cue_lost);
    RUN(test_cue_lost_during_moves);
    RUN(test_no_fallback_cue_only);
    RUN(test_close_cue);
    RUN(test_slow_headphones);
    RUN(test_slow_headphones_fail_or_go);
    RUN(test_slow_master);
    RUN(test_no_fallback_cue_silent_at_once);
    RUN(test_no_fallback_both_lost);
#endif
    RUN(test_set_device);

    fa_device_close(g_dev);
    fa_engine_destroy(g_engine);
    if (g_failures) { fprintf(stderr, "%d failure(s)\n", g_failures); return 1; }
    printf("all mixer tests passed\n");
    return 0;
}
