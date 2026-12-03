/* White-box tests of the karaoke features: stereo balance (FA_PARAM_PAN), the MPX channel
 * select and the vocal reducer. The device runs on the null backend and is never started:
 * this test is the audio thread and calls fa_stream_mix itself, so every output sample
 * can be checked. All audio is generated here (tones and constants); nothing is read from
 * disk. */
#if !defined(_WIN32)
#define _POSIX_C_SOURCE 200809L
#endif
#include "fa_internal.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "test_util.h"

#define PI 3.14159265358979323846

static fa_engine* g_engine;
static fa_device* g_dev;
static int g_buses; /* 1: pump() runs the device's bus bookkeeping around the mix, as a callback does */

/* ---- media ------------------------------------------------------------------ */

/* A 16-bit WAV at the device rate from float channels (1 or 2). */
static fa_stream* open_wav(const float* l, const float* r, uint32_t frames, fa_bus* bus)
{
    uint32_t ch = r ? 2 : 1, rate = g_dev->rate, i, v;
    size_t data = (size_t)frames * ch * 2, n = 44 + data;
    uint8_t* b = (uint8_t*)malloc(n);
    fa_stream* s = NULL;
    if (!b) return NULL;
    memcpy(b, "RIFF", 4);
    v = (uint32_t)(n - 8);
    memcpy(b + 4, &v, 4);
    memcpy(b + 8, "WAVEfmt ", 8);
    v = 16;
    memcpy(b + 16, &v, 4);
    b[20] = 1;
    b[21] = 0;
    b[22] = (uint8_t)ch;
    b[23] = 0;
    memcpy(b + 24, &rate, 4);
    v = rate * ch * 2;
    memcpy(b + 28, &v, 4);
    b[32] = (uint8_t)(ch * 2);
    b[33] = 0;
    b[34] = 16;
    b[35] = 0;
    memcpy(b + 36, "data", 4);
    v = (uint32_t)data;
    memcpy(b + 40, &v, 4);
    for (i = 0; i < frames; i++) {
        long a = lrintf(l[i] * 32768.0f);
        int16_t sv = (int16_t)(a > 32767 ? 32767 : a < -32768 ? -32768 : a);
        memcpy(b + 44 + (size_t)i * ch * 2, &sv, 2);
        if (r) {
            a = lrintf(r[i] * 32768.0f);
            sv = (int16_t)(a > 32767 ? 32767 : a < -32768 ? -32768 : a);
            memcpy(b + 44 + (size_t)i * ch * 2 + 2, &sv, 2);
        }
    }
    if (fa_stream_open_memory(g_engine, b, n, NULL, &s) != FA_OK) s = NULL;
    free(b);
    if (s && fa_stream_attach(s, g_dev, bus) != FA_OK) {
        fa_stream_close(s);
        s = NULL;
    }
    return s;
}

/* What the 16-bit file holds for a float (so references match the stream exactly). */
static float q16(float x)
{
    long a = lrintf(x * 32768.0f);
    return (float)(a > 32767 ? 32767 : a < -32768 ? -32768 : a) / 32768.0f;
}

/* Act as the audio callback for `frames` frames, once the workers have decoded far
 * enough ahead (the vocal reducer looks ahead, as it does in real time). */
static void pump(fa_stream* s, float* out, uint32_t frames)
{
    int i;
    for (i = 0; i < 4000; i++) {
        if (fa_ring_readable(&s->ring) >= (int64_t)frames + 8192 || fa_load32(&s->eof)) break;
        fa_sleep_ms(1);
    }
    memset(out, 0, (size_t)frames * 2 * sizeof(float));
    fa_fetch_add64(&g_dev->epoch, 1);
    if (g_buses) fa_buses_begin(g_dev);
    fa_stream_mix(s, g_dev, out, frames);
    if (g_buses) fa_buses_end(g_dev, frames);
    fa_fetch_add64(&g_dev->epoch, 1);
    fa_fetch_add64(&g_dev->clock, frames);
}

/* Plays `frames` frames from where the stream is into l/r (each `frames` long). */
static void collect(fa_stream* s, float* l, float* r, uint32_t frames)
{
    float out[2 * 480];
    uint32_t done = 0, k, i;
    while (done < frames) {
        k = frames - done < 480 ? frames - done : 480;
        pump(s, out, k);
        for (i = 0; i < k; i++) {
            l[done + i] = out[i * 2];
            r[done + i] = out[i * 2 + 1];
        }
        done += k;
    }
}

/* Amplitude of the tone at `hz` in x[0..n) (Hann window, Goertzel-style single bin). */
static double tone_amp(const float* x, uint32_t n, double hz)
{
    double re = 0.0, im = 0.0, wsum = 0.0, w0 = 2.0 * PI * hz / g_dev->rate;
    uint32_t i;
    for (i = 0; i < n; i++) {
        double w = 0.5 - 0.5 * cos(2.0 * PI * i / n);
        re += x[i] * w * cos(w0 * i);
        im -= x[i] * w * sin(w0 * i);
        wsum += w;
    }
    return 2.0 * sqrt(re * re + im * im) / wsum;
}

static double db(double ratio)
{
    return 20.0 * log10(ratio > 1e-12 ? ratio : 1e-12);
}

/* ---- balance ----------------------------------------------------------------- */

static void fill_const(float* l, float* r, uint32_t n, float lv, float rv)
{
    uint32_t i;
    for (i = 0; i < n; i++) {
        l[i] = lv;
        r[i] = rv;
    }
}

/* A balance control: -1 plays the left side only, 1 the right only; it only turns the
 * opposite side down, and the near side is never boosted or cut. */
static void check_balance(fa_stream* s, fa_bus* bus)
{
    static const float pans[] = { -1.0f, -0.5f, 0.0f, 0.5f, 1.0f };
    float out[2 * 480];
    uint32_t k;
    for (k = 0; k < 5; k++) {
        float pan = pans[k], el = pan > 0.0f ? 0.5f * (1.0f - pan) : 0.5f,
              er = pan < 0.0f ? 0.25f * (1.0f + pan) : 0.25f;
        fa_result r = bus ? fa_bus_set_param(bus, FA_PARAM_PAN, pan) : fa_stream_set_param(s, FA_PARAM_PAN, pan);
        CHECK_EQ(r, FA_OK);
        pump(s, out, 480); /* the 5 ms glide settles */
        pump(s, out, 480);
        CHECK_NEAR(out[100 * 2], el, 1e-6);
        CHECK_NEAR(out[100 * 2 + 1], er, 1e-6);
        CHECK_NEAR(out[479 * 2], el, 1e-6);
        CHECK_NEAR(out[479 * 2 + 1], er, 1e-6);
    }
}

static void test_balance_on_a_stream(void)
{
    uint32_t n = g_dev->rate * 3;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    fa_stream* s;
    CHECK(l && r);
    fill_const(l, r, n, 0.5f, 0.25f);
    s = open_wav(l, r, n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    check_balance(s, NULL);
    fa_stream_close(s);
    free(l);
    free(r);
}

static void test_balance_on_a_bus(void)
{
    uint32_t n = g_dev->rate * 3;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    fa_bus* bus = NULL;
    fa_stream* s;
    CHECK(l && r);
    fill_const(l, r, n, 0.5f, 0.25f);
    CHECK_EQ(fa_bus_create(g_dev, &bus), FA_OK);
    g_buses = 1;
    s = open_wav(l, r, n, bus);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    check_balance(s, bus);
    fa_stream_close(s);
    g_buses = 0;
    fa_bus_destroy(bus);
    free(l);
    free(r);
}

/* A centered signal is as loud at balance 0 as it was: nothing is boosted or cut at the middle. */
static void test_balance_is_not_a_panning_law(void)
{
    uint32_t n = g_dev->rate;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float out[2 * 480];
    fa_stream* s;
    CHECK(l);
    fill_const(l, l, n, 0.5f, 0.5f);
    s = open_wav(l, l, n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    pump(s, out, 480);
    CHECK(out[100 * 2] == 0.5f && out[100 * 2 + 1] == 0.5f);
    fa_stream_close(s);
    free(l);
}

/* ---- MPX --------------------------------------------------------------------- */

static float saw_l(uint32_t i)
{
    return (float)((int)(i % 4096) * 8 - 16384) / 32768.0f;
}
static float saw_r(uint32_t i)
{
    return (float)((int)((i * 3) % 4096) * 8 - 16384) / 32768.0f;
}

static void test_mpx_modes_are_sample_exact(void)
{
    uint32_t n = g_dev->rate * 3, i, at = 0;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    float out[2 * 480];
    fa_mpx_mode mode = FA_MPX_RIGHT_TO_BOTH;
    fa_frames pos = -1;
    fa_stream* s;
    CHECK(l && r);
    for (i = 0; i < n; i++) {
        l[i] = saw_l(i);
        r[i] = saw_r(i);
    }
    s = open_wav(l, r, n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_get_mpx(s, &mode), FA_OK);
    CHECK_EQ(mode, FA_MPX_OFF);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    pump(s, out, 480);
    for (i = 0; i < 480; i++) CHECK(out[i * 2] == l[at + i] && out[i * 2 + 1] == r[at + i]);
    at += 480;
    /* Left channel on both speakers: after the 5 ms glide, sample for sample; the stream
     * never skips or repeats a frame (nothing is re-buffered). */
    CHECK_EQ(fa_stream_set_mpx(s, FA_MPX_LEFT_TO_BOTH), FA_OK);
    CHECK_EQ(fa_stream_get_mpx(s, &mode), FA_OK);
    CHECK_EQ(mode, FA_MPX_LEFT_TO_BOTH);
    pump(s, out, 480);
    at += 480;
    pump(s, out, 480);
    for (i = 0; i < 480; i++) CHECK(out[i * 2] == l[at + i] && out[i * 2 + 1] == l[at + i]);
    at += 480;
    CHECK_EQ(fa_stream_set_mpx(s, FA_MPX_RIGHT_TO_BOTH), FA_OK);
    pump(s, out, 480);
    at += 480;
    pump(s, out, 480);
    for (i = 0; i < 480; i++) CHECK(out[i * 2] == r[at + i] && out[i * 2 + 1] == r[at + i]);
    at += 480;
    CHECK_EQ(fa_stream_set_mpx(s, FA_MPX_OFF), FA_OK);
    pump(s, out, 480);
    at += 480;
    pump(s, out, 480);
    for (i = 0; i < 480; i++) CHECK(out[i * 2] == l[at + i] && out[i * 2 + 1] == r[at + i]);
    at += 480;
    CHECK_EQ(fa_stream_get_position(s, &pos), FA_OK);
    CHECK_EQ(pos, at);
    CHECK_EQ(fa_stream_set_mpx(s, (fa_mpx_mode)3), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_stream_set_mpx(s, (fa_mpx_mode)-1), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_stream_set_mpx(NULL, FA_MPX_OFF), FA_ERROR_INVALID_ARG);
    CHECK_EQ(fa_stream_get_mpx(s, NULL), FA_ERROR_INVALID_ARG);
    fa_stream_close(s);
    free(l);
    free(r);
}

/* Switching glides over 5 ms like a volume change: the biggest step between two samples is
 * the signal's change over the glide, never a jump. A stream that starts in a mode is in it from
 * its first sample. */
static void test_mpx_switch_is_click_free(void)
{
    uint32_t n = g_dev->rate * 2, i, glide = g_dev->rate / 200;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    float out[2 * 480], prev, max_step = 0.0f;
    fa_stream* s;
    CHECK(l && r);
    fill_const(l, r, n, 0.5f, -0.25f);
    s = open_wav(l, r, n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_set_mpx(s, FA_MPX_LEFT_TO_BOTH), FA_OK); /* before it plays */
    CHECK_EQ(fa_stream_play(s), FA_OK);
    pump(s, out, 480);
    CHECK(out[0] == 0.5f && out[1] == 0.5f); /* from the first sample */
    prev = out[479 * 2];
    CHECK_EQ(fa_stream_set_mpx(s, FA_MPX_RIGHT_TO_BOTH), FA_OK);
    pump(s, out, 480);
    for (i = 0; i < 480; i++) {
        float d = fabsf(out[i * 2] - prev);
        if (d > max_step) max_step = d;
        prev = out[i * 2];
        CHECK(out[i * 2] <= 0.5f + 1e-6f && out[i * 2] >= -0.25f - 1e-6f); /* no overshoot */
        CHECK(fabsf(out[i * 2] - out[i * 2 + 1]) <= 0.75f + 1e-6f);
    }
    CHECK(max_step <= 0.75f / (float)glide * 1.05f);
    CHECK_NEAR(out[glide * 2 + 4], -0.25, 1e-6); /* settled after 5 ms */
    CHECK_NEAR(out[glide * 2 + 5], -0.25, 1e-6);
    CHECK_NEAR(out[0], 0.5 - 0.75 / glide, 1e-3); /* and it did glide */
    fa_stream_close(s);
    free(l);
    free(r);
}

/* ---- vocal removal --------------------------------------------------------------- */

typedef struct song {
    uint32_t n;
    float *l, *r;
} song;

/* A centered "voice" (1 kHz), a centered bass (60 Hz), a left-only tone (440 Hz) and a
 * right-only tone (2.2 kHz). */
static int make_song(song* g, uint32_t seconds)
{
    uint32_t i, rate = g_dev->rate;
    g->n = rate * seconds;
    g->l = (float*)malloc((size_t)g->n * sizeof(float));
    g->r = (float*)malloc((size_t)g->n * sizeof(float));
    if (!g->l || !g->r) return 0;
    for (i = 0; i < g->n; i++) {
        double t = (double)i / rate;
        float voice = 0.15f * (float)sin(2.0 * PI * 1000.0 * t), bass = 0.15f * (float)sin(2.0 * PI * 60.0 * t);
        g->l[i] = q16(voice + bass + 0.15f * (float)sin(2.0 * PI * 440.0 * t));
        g->r[i] = q16(voice + bass + 0.15f * (float)sin(2.0 * PI * 2200.0 * t));
    }
    return 1;
}

static void free_song(song* g)
{
    free(g->l);
    free(g->r);
}

static int analyse_window(fa_stream* s, uint32_t skip, uint32_t len, float* l, float* r)
{
    float* junk = (float*)malloc((size_t)skip * 2 * sizeof(float));
    if (!junk) return 0;
    collect(s, junk, junk + skip, skip);
    free(junk);
    collect(s, l, r, len);
    return 1;
}

static void test_vocal_drops_the_center_keeps_the_sides(void)
{
    song g;
    uint32_t len = g_dev->rate, skip = g_dev->rate / 2;
    float *wl = (float*)malloc((size_t)len * sizeof(float)), *wr = (float*)malloc((size_t)len * sizeof(float));
    float *dl = (float*)malloc((size_t)len * sizeof(float)), *dr = (float*)malloc((size_t)len * sizeof(float));
    fa_stream *wet, *dry;
    float strength = -1.0f, bass = -1.0f;
    CHECK(wl && wr && dl && dr && make_song(&g, 3));
    wet = open_wav(g.l, g.r, g.n, NULL);
    dry = open_wav(g.l, g.r, g.n, NULL);
    CHECK(wet && dry);
    CHECK_EQ(fa_stream_get_vocal_removal(wet, &strength, &bass), FA_OK);
    CHECK_EQ(strength, 0.0f);
    CHECK_NEAR(bass, 150.0, 1e-6);
    CHECK_EQ(fa_stream_set_vocal_removal(wet, 1.0f, 150.0f), FA_OK);
    CHECK_EQ(fa_stream_play(wet), FA_OK);
    CHECK_EQ(fa_stream_play(dry), FA_OK);
    CHECK(analyse_window(wet, skip, len, wl, wr));
    CHECK(analyse_window(dry, skip, len, dl, dr));
    {
        double voice_l = db(tone_amp(wl, len, 1000.0) / tone_amp(dl, len, 1000.0));
        double voice_r = db(tone_amp(wr, len, 1000.0) / tone_amp(dr, len, 1000.0));
        double left_l = db(tone_amp(wl, len, 440.0) / tone_amp(dl, len, 440.0));
        double right_r = db(tone_amp(wr, len, 2200.0) / tone_amp(dr, len, 2200.0));
        double bass_l = db(tone_amp(wl, len, 60.0) / tone_amp(dl, len, 60.0));
        double bass_r = db(tone_amp(wr, len, 60.0) / tone_amp(dr, len, 60.0));
        printf("  vocal: voice %.1f / %.1f dB, left tone %.2f dB, right tone %.2f dB, bass %.2f / %.2f dB\n", voice_l,
               voice_r, left_l, right_r, bass_l, bass_r);
        CHECK(voice_l < -25.0 && voice_r < -25.0); /* the centered voice drops */
        CHECK(fabs(left_l) < 1.0 && fabs(right_r) < 1.0); /* the side content stays */
        CHECK(fabs(bass_l) < 1.0 && fabs(bass_r) < 1.0); /* and so does the bass */
    }
    fa_stream_close(wet);
    fa_stream_close(dry);
    free_song(&g);
    free(wl);
    free(wr);
    free(dl);
    free(dr);
}

static void test_vocal_strength_and_bass_cutoff(void)
{
    song g;
    uint32_t len = g_dev->rate, skip = g_dev->rate / 2;
    float *wl = (float*)malloc((size_t)len * sizeof(float)), *wr = (float*)malloc((size_t)len * sizeof(float));
    float *dl = (float*)malloc((size_t)len * sizeof(float)), *dr = (float*)malloc((size_t)len * sizeof(float));
    fa_stream *wet, *dry;
    CHECK(wl && wr && dl && dr && make_song(&g, 3));
    CHECK_EQ(fa_stream_set_vocal_removal(NULL, 1.0f, 150.0f), FA_ERROR_INVALID_ARG);
    /* Half strength takes the voice down about 6 dB; no bass cutoff takes the bass with it. */
    wet = open_wav(g.l, g.r, g.n, NULL);
    dry = open_wav(g.l, g.r, g.n, NULL);
    CHECK(wet && dry);
    CHECK_EQ(fa_stream_set_vocal_removal(wet, 0.5f, 0.0f), FA_OK);
    CHECK_EQ(fa_stream_play(wet), FA_OK);
    CHECK_EQ(fa_stream_play(dry), FA_OK);
    CHECK(analyse_window(wet, skip, len, wl, wr));
    CHECK(analyse_window(dry, skip, len, dl, dr));
    {
        double voice = db(tone_amp(wl, len, 1000.0) / tone_amp(dl, len, 1000.0));
        double bass = db(tone_amp(wl, len, 60.0) / tone_amp(dl, len, 60.0));
        printf("  vocal at 0.5, no bass cutoff: voice %.1f dB, bass %.1f dB\n", voice, bass);
        CHECK(voice < -4.5 && voice > -7.5);
        CHECK(bass < -4.5 && bass > -7.5);
    }
    fa_stream_close(wet);
    fa_stream_close(dry);
    /* Out-of-range values are clamped; NaN is refused. */
    wet = open_wav(g.l, g.r, g.n, NULL);
    CHECK(wet != NULL);
    {
        float st = 0.0f, bz = 0.0f;
        CHECK_EQ(fa_stream_set_vocal_removal(wet, 7.0f, 99999.0f), FA_OK);
        CHECK_EQ(fa_stream_get_vocal_removal(wet, &st, &bz), FA_OK);
        CHECK_NEAR(st, 1.0, 1e-9);
        CHECK_NEAR(bz, 2000.0, 1e-9);
        CHECK_EQ(fa_stream_set_vocal_removal(wet, -3.0f, -3.0f), FA_OK);
        CHECK_EQ(fa_stream_get_vocal_removal(wet, &st, &bz), FA_OK);
        CHECK(st == 0.0f && bz == 0.0f);
        CHECK_EQ(fa_stream_set_vocal_removal(wet, NAN, 100.0f), FA_ERROR_INVALID_ARG);
        CHECK_EQ(fa_stream_set_vocal_removal(wet, 0.5f, NAN), FA_ERROR_INVALID_ARG);
    }
    fa_stream_close(wet);
    free_song(&g);
    free(wl);
    free(wr);
    free(dl);
    free(dr);
}

/* Energy of x[0..n) (n a power of two) between lo and hi Hz, Hann window. */
static double band_energy(const float* x, uint32_t n, double lo, double hi)
{
    float* re = (float*)calloc(n, sizeof(float));
    float* im = (float*)calloc(n, sizeof(float));
    const fa_fft_tables* tb = fa_fft_tables_get(n);
    double e = 0.0;
    uint32_t i;
    if (!re || !im || !tb) {
        free(re);
        free(im);
        return -1.0;
    }
    for (i = 0; i < n; i++) re[i] = x[i] * (float)(0.5 - 0.5 * cos(2.0 * PI * i / n));
    fa_fft(re, im, tb, n);
    for (i = 1; i < n / 2; i++) {
        double hz = (double)i * g_dev->rate / n;
        if (hz >= lo && hz < hi) e += (double)re[i] * re[i] + (double)im[i] * im[i];
    }
    free(re);
    free(im);
    return e;
}

/* Less tidy than pure tones: a sung voice (harmonics with vibrato, centered) over a band with a
 * hard-left and a hard-right instrument and wide stereo ambience (independent noise per side).
 * The voice drops a lot; the instruments and the ambience hardly move. */
static void test_vocal_on_a_voice_with_ambience(void)
{
    uint32_t n = g_dev->rate * 3, i, h, win = 16384, skip = g_dev->rate;
    float *l = (float*)malloc((size_t)n * sizeof(float)), *r = (float*)malloc((size_t)n * sizeof(float));
    float *wl = (float*)malloc((size_t)win * sizeof(float)), *wr = (float*)malloc((size_t)win * sizeof(float));
    float *dl = (float*)malloc((size_t)win * sizeof(float)), *dr = (float*)malloc((size_t)win * sizeof(float));
    float* junk = (float*)malloc((size_t)skip * 2 * sizeof(float));
    double phase = 0.0, vl, gl, gr, amb;
    uint32_t seed = 12345;
    fa_stream *wet, *dry;
    CHECK(l && r && wl && wr && dl && dr && junk);
    for (i = 0; i < n; i++) {
        double t = (double)i / g_dev->rate, f0 = 220.0 * (1.0 + 0.01 * sin(2.0 * PI * 5.5 * t));
        double env = 0.7 + 0.3 * sin(2.0 * PI * 1.3 * t), voice = 0.0, nl, nr;
        phase += 2.0 * PI * f0 / g_dev->rate;
        for (h = 1; h <= 4; h++) voice += sin(phase * h) / h;
        seed = seed * 1664525u + 1013904223u;
        nl = ((double)(seed >> 8) / 8388608.0 - 1.0) * 0.03;
        seed = seed * 1664525u + 1013904223u;
        nr = ((double)(seed >> 8) / 8388608.0 - 1.0) * 0.03;
        l[i] = q16((float)(0.12 * env * voice + 0.1 * sin(2.0 * PI * 1500.0 * t) + nl));
        r[i] = q16((float)(0.12 * env * voice + 0.1 * sin(2.0 * PI * 2600.0 * t) + nr));
    }
    wet = open_wav(l, r, n, NULL);
    dry = open_wav(l, r, n, NULL);
    CHECK(wet && dry);
    CHECK_EQ(fa_stream_set_vocal_removal(wet, 1.0f, 150.0f), FA_OK);
    fa_stream_play(wet);
    fa_stream_play(dry);
    collect(wet, junk, junk + skip, skip);
    collect(dry, junk, junk + skip, skip);
    collect(wet, wl, wr, win);
    collect(dry, dl, dr, win);
    vl = db(sqrt(band_energy(wl, win, 150.0, 1000.0) / band_energy(dl, win, 150.0, 1000.0)));
    gl = db(tone_amp(wl, win, 1500.0) / tone_amp(dl, win, 1500.0));
    gr = db(tone_amp(wr, win, 2600.0) / tone_amp(dr, win, 2600.0));
    amb = db(sqrt(band_energy(wr, win, 4000.0, 12000.0) / band_energy(dr, win, 4000.0, 12000.0)));
    printf("  voice with ambience: voice band %.1f dB, left instrument %.2f dB, right instrument %.2f dB, ambience "
           "%.2f dB\n",
           vl, gl, gr, amb);
    CHECK(vl < -15.0);
    CHECK(fabs(gl) < 1.0 && fabs(gr) < 1.0);
    CHECK(fabs(amb) < 1.5);
    fa_stream_close(wet);
    fa_stream_close(dry);
    free(l);
    free(r);
    free(wl);
    free(wr);
    free(dl);
    free(dr);
    free(junk);
}

/* What the reducer costs: ten seconds of stereo noise through it, in blocks of 16 frames as the
 * mixer feeds it. Printed for the record; the check only catches a gross slowdown. */
static void test_vocal_cost(void)
{
    uint32_t rate = g_dev->rate, total = rate * 10, i, k, seed = 7;
    float* in = (float*)malloc((size_t)total * 2 * sizeof(float));
    float out[2 * 16];
    fa_vocal* v = fa_vocal_create(rate);
    int64_t t0, t1;
    double share;
    CHECK(in && v);
    for (i = 0; i < total * 2; i++) {
        seed = seed * 1664525u + 1013904223u;
        in[i] = ((float)(seed >> 8) / 8388608.0f - 1.0f) * 0.3f;
    }
    fa_vocal_set(v, 1.0f, 150.0f);
    t0 = fa_monotonic_ns();
    for (k = 0; k + 16 <= total; k += 16) fa_vocal_process(v, in + (size_t)k * 2, out, 16);
    t1 = fa_monotonic_ns();
    share = (double)(t1 - t0) / 1e9 / 10.0;
    printf("  vocal removal: %.2f%% of one core at %u Hz (latency %u frames)\n", share * 100.0, rate,
           fa_vocal_latency(v));
    /* Under AddressSanitizer everything runs several times slower (a shared CI runner measured 27% there, against
     * about 0.5% normally), so the limit only catches a gross slowdown of the normal build. */
#if defined(__SANITIZE_ADDRESS__) || defined(__SANITIZE_THREAD__)
    CHECK(share < 1.0);
#elif defined(__has_feature)
#if __has_feature(address_sanitizer) || __has_feature(thread_sanitizer)
    CHECK(share < 1.0);
#else
    CHECK(share < 0.25);
#endif
#else
    CHECK(share < 0.25);
#endif
    CHECK_EQ(fa_vocal_latency(v), fa_vocal_latency_for(rate));
    fa_vocal_free(v);
    free(in);
}

/* Turning the reducer off from half strength fades from the half-strength sound back to the
 * plain one: the voice never drops below where it was (it must not swing toward full removal). */
static void test_vocal_off_fades_from_the_strength_it_had(void)
{
    song g;
    uint32_t skip = g_dev->rate, block = 480, k;
    float* junk = (float*)malloc((size_t)skip * 2 * sizeof(float));
    float bl[480], br[480];
    fa_stream* s;
    double level;
    CHECK(junk && make_song(&g, 3));
    s = open_wav(g.l, g.r, g.n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_set_vocal_removal(s, 0.5f, 150.0f), FA_OK);
    fa_stream_play(s);
    collect(s, junk, junk + skip, skip);
    collect(s, bl, br, block);
    level = tone_amp(bl, block, 1000.0);
    CHECK(level > 0.05 && level < 0.1); /* the voice at half strength: 0.15 * 0.5 */
    CHECK_EQ(fa_stream_set_vocal_removal(s, 0.0f, 150.0f), FA_OK);
    for (k = 0; k < 8; k++) {
        collect(s, bl, br, block);
        CHECK(tone_amp(bl, block, 1000.0) > 0.45 * 0.15); /* never below where it was */
    }
    collect(s, bl, br, block);
    CHECK(tone_amp(bl, block, 1000.0) > 0.9 * 0.15); /* and back to the plain voice */
    fa_stream_close(s);
    free_song(&g);
    free(junk);
}

/* Audio with nothing in the middle is left as it is, and what comes out is the audio of
 * the same moment: no delay (the reducer works ahead of what is heard). */
static void test_vocal_lines_up_with_the_stream(void)
{
    uint32_t n = g_dev->rate * 2, i, len = g_dev->rate / 2, skip = g_dev->rate / 2;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    float* ol = (float*)malloc((size_t)len * sizeof(float));
    float* orr = (float*)malloc((size_t)len * sizeof(float));
    fa_stream* s;
    fa_frames pos = -1;
    double err = 0.0, ref = 0.0;
    CHECK(l && r && ol && orr);
    for (i = 0; i < n; i++) {
        double t = (double)i / g_dev->rate;
        l[i] = q16(0.25f * (float)sin(2.0 * PI * 440.0 * t));
        r[i] = q16(0.25f * (float)sin(2.0 * PI * 2200.0 * t + 1.0));
    }
    s = open_wav(l, r, n, NULL);
    CHECK(s != NULL);
    CHECK_EQ(fa_stream_set_vocal_removal(s, 1.0f, 150.0f), FA_OK);
    CHECK_EQ(fa_stream_play(s), FA_OK);
    {
        float* junk = (float*)malloc((size_t)skip * 2 * sizeof(float));
        CHECK(junk);
        collect(s, junk, junk + skip, skip);
        free(junk);
    }
    collect(s, ol, orr, len);
    for (i = 0; i < len; i++) {
        double dl = ol[i] - l[skip + i], dr = orr[i] - r[skip + i];
        err += dl * dl + dr * dr;
        ref += (double)l[skip + i] * l[skip + i] + (double)r[skip + i] * r[skip + i];
    }
    printf("  vocal on side-only audio: error %.1f dB\n", 10.0 * log10(err / ref + 1e-30));
    CHECK(10.0 * log10(err / ref + 1e-30) < -40.0);
    CHECK_EQ(fa_stream_get_position(s, &pos), FA_OK);
    CHECK_EQ(pos, skip + len); /* the position is the frames heard */
    fa_stream_close(s);
    free(l);
    free(r);
    free(ol);
    free(orr);
}

/* Strength 0 is bit for bit what the stream plays without vocal removal; so is a mono
 * source at any strength, and a stereo recording whose channels are the same keeps its level. */
static void test_vocal_bypass_mono_and_dual_mono(void)
{
    uint32_t n = g_dev->rate * 2, i, len = g_dev->rate / 2, skip = g_dev->rate / 2;
    float *l = (float*)malloc((size_t)n * sizeof(float)), *a = (float*)malloc((size_t)len * sizeof(float));
    float *b = (float*)malloc((size_t)len * sizeof(float)), *c = (float*)malloc((size_t)len * sizeof(float));
    float *d = (float*)malloc((size_t)len * sizeof(float)), *junk = (float*)malloc((size_t)skip * 2 * sizeof(float));
    fa_stream *x, *y;
    double rms_in = 0.0, rms_out = 0.0;
    CHECK(l && a && b && c && d && junk);
    for (i = 0; i < n; i++) l[i] = q16(0.3f * (float)sin(2.0 * PI * 700.0 * i / g_dev->rate));
    /* Strength 0: identical to a stream that never heard of the reducer. */
    x = open_wav(l, l, n, NULL);
    y = open_wav(l, l, n, NULL);
    CHECK(x && y);
    CHECK_EQ(fa_stream_set_vocal_removal(x, 0.0f, 150.0f), FA_OK);
    fa_stream_play(x);
    fa_stream_play(y);
    collect(x, a, b, len);
    collect(y, c, d, len);
    for (i = 0; i < len; i++) CHECK(a[i] == c[i] && b[i] == d[i]);
    fa_stream_close(x);
    fa_stream_close(y);
    /* A mono file: untouched at full strength. */
    x = open_wav(l, NULL, n, NULL);
    y = open_wav(l, NULL, n, NULL);
    CHECK(x && y);
    CHECK_EQ(fa_stream_set_vocal_removal(x, 1.0f, 150.0f), FA_OK);
    fa_stream_play(x);
    fa_stream_play(y);
    collect(x, a, b, len);
    collect(y, c, d, len);
    for (i = 0; i < len; i++) CHECK(a[i] == c[i] && b[i] == d[i]);
    fa_stream_close(x);
    fa_stream_close(y);
    /* Both channels the same: nothing to separate, so the sound stays (never silence). */
    x = open_wav(l, l, n, NULL);
    CHECK(x != NULL);
    CHECK_EQ(fa_stream_set_vocal_removal(x, 1.0f, 150.0f), FA_OK);
    fa_stream_play(x);
    collect(x, junk, junk + skip, skip);
    collect(x, a, b, len);
    for (i = 0; i < len; i++) {
        rms_in += (double)l[skip + i] * l[skip + i];
        rms_out += (double)a[i] * a[i];
    }
    printf("  vocal on dual-mono audio: level %.2f dB\n", 10.0 * log10(rms_out / rms_in));
    CHECK(rms_out > 0.9 * rms_in);
    fa_stream_close(x);
    free(l);
    free(a);
    free(b);
    free(c);
    free(d);
    free(junk);
}

/* 10 log10 of the energy of (a - c, b - d) against the energy of (c, d). */
static double error_db(const float* a, const float* b, const float* c, const float* d, uint32_t len)
{
    double err = 0.0, ref = 0.0;
    uint32_t i;
    for (i = 0; i < len; i++) {
        err += ((double)a[i] - c[i]) * (a[i] - c[i]) + ((double)b[i] - d[i]) * (b[i] - d[i]);
        ref += (double)c[i] * c[i] + (double)d[i] * d[i];
    }
    return 10.0 * log10(err / ref + 1e-30);
}

/* Switched on and off while playing, after a seek, and at the end of the stream: the audio
 * stays the audio of the moment, and off is exactly the plain stream again. The test audio has
 * nothing in the middle, so the processed stream must follow the plain one (y) closely. */
static void test_vocal_toggle_seek_and_end(void)
{
    uint32_t n = g_dev->rate * 3 / 2, i, len = 4800;
    float *l = (float*)malloc((size_t)n * sizeof(float)), *r = (float*)malloc((size_t)n * sizeof(float));
    float *a = (float*)malloc((size_t)n * sizeof(float)), *b = (float*)malloc((size_t)n * sizeof(float));
    float *c = (float*)malloc((size_t)n * sizeof(float)), *d = (float*)malloc((size_t)n * sizeof(float));
    fa_stream *x, *y;
    fa_frames pos = 0;
    CHECK(l && r && a && b && c && d);
    for (i = 0; i < n; i++) {
        double t = (double)i / g_dev->rate;
        l[i] = q16(0.25f * (float)sin(2.0 * PI * 440.0 * t));
        r[i] = q16(0.25f * (float)sin(2.0 * PI * 2200.0 * t + 1.0));
    }
    x = open_wav(l, r, n, NULL);
    y = open_wav(l, r, n, NULL);
    CHECK(x && y);
    CHECK_EQ(fa_stream_set_vocal_removal(x, 1.0f, 150.0f), FA_OK);
    fa_stream_play(x);
    fa_stream_play(y);
    /* On from the start: the first 0.3 s, then the part after the fade-in follows the plain stream. */
    collect(x, a, b, 14400);
    collect(y, c, d, 14400);
    CHECK(error_db(a + 9600, b + 9600, c + 9600, d + 9600, len) < -40.0);
    /* Off: after the fade, bit for bit the plain stream. */
    CHECK_EQ(fa_stream_set_vocal_removal(x, 0.0f, 150.0f), FA_OK);
    collect(x, a, b, 9600);
    collect(y, c, d, 9600);
    collect(x, a, b, len);
    collect(y, c, d, len);
    for (i = 0; i < len; i++) CHECK(a[i] == c[i] && b[i] == d[i]);
    /* On again, then a seek: the reducer starts over at the new place. */
    CHECK_EQ(fa_stream_set_vocal_removal(x, 1.0f, 150.0f), FA_OK);
    collect(x, a, b, 9600);
    collect(y, c, d, 9600);
    CHECK_EQ(fa_stream_seek(x, 20000), FA_OK);
    CHECK_EQ(fa_stream_seek(y, 20000), FA_OK);
    collect(x, a, b, 9600);
    collect(y, c, d, 9600);
    collect(x, a, b, len);
    collect(y, c, d, len);
    CHECK(error_db(a, b, c, d, len) < -40.0);
    /* To the very end: the last frames come out too, lined up. */
    CHECK_EQ(fa_stream_get_position(x, &pos), FA_OK);
    CHECK(pos > 0 && pos < (fa_frames)n);
    {
        uint32_t left = n - (uint32_t)pos;
        CHECK(left > len);
        collect(x, a, b, left);
        collect(y, c, d, left);
        CHECK(error_db(a + left - len, b + left - len, c + left - len, d + left - len, len) < -40.0);
        CHECK(error_db(a + left - 64, b + left - 64, c + left - 64, d + left - 64, 64) <
              -40.0); /* right to the last frames */
    }
    fa_stream_close(x);
    fa_stream_close(y);
    free(l);
    free(r);
    free(a);
    free(b);
    free(c);
    free(d);
}

/* A loop set "now" (or a beat jump or slip return) cuts the decode-ahead and refills it from the loop start,
 * 15 ms ahead of the mix. The reducer reads 43 ms ahead, so it has to start over at the join: otherwise the
 * old continuation plays for the difference. The source is a ramp, so each output frame names its source frame. */
static void test_vocal_loop_starts_on_time(void)
{
    uint32_t rate = g_dev->rate, n = rate * 4, i, skip = rate, len = 6000;
    float* l = (float*)malloc((size_t)n * sizeof(float));
    float* r = (float*)malloc((size_t)n * sizeof(float));
    float* ol = (float*)malloc((size_t)len * sizeof(float));
    float* orr = (float*)malloc((size_t)len * sizeof(float));
    float* sk = (float*)malloc((size_t)skip * sizeof(float));
    float* sk2 = (float*)malloc((size_t)skip * sizeof(float));
    fa_stream* s;
    fa_frames in = 10000, out = skip;
    long settled = -1;
    int vocal;
    CHECK(l && r && ol && orr && sk && sk2);
    if (!(l && r && ol && orr && sk && sk2)) return;
    for (i = 0; i < n; i++) {
        l[i] = q16((float)((double)i / n * 0.9 - 0.45));
        r[i] = -l[i]; /* side only: the reducer passes it through unchanged */
    }
    for (vocal = 0; vocal <= 1; vocal++) {
        s = open_wav(l, r, n, NULL);
        CHECK(s != NULL);
        if (!s) break;
        if (vocal) CHECK_EQ(fa_stream_set_vocal_removal(s, 1.0f, 150.0f), FA_OK);
        CHECK_EQ(fa_stream_play(s), FA_OK);
        collect(s, sk, sk2, skip);
        CHECK_EQ(fa_stream_set_loop_region(s, in, out), FA_OK);
        collect(s, ol, orr, len);
        settled = -1;
        for (i = 0; i < len; i++) {
            double idx = ((double)ol[i] + 0.45) / 0.9 * n;
            if (fabs(idx - ((double)in + i)) < 40.0) {
                settled = (long)i;
                break;
            }
        }
        /* the loop audio starts 15 ms after the call with the reducer off; with it on, it must not be later */
        CHECK(settled >= 0);
        CHECK(settled <= (long)(rate * 15 / 1000) + 8);
        fa_stream_close(s);
    }
    free(l);
    free(r);
    free(ol);
    free(orr);
    free(sk);
    free(sk2);
}

int main(void)
{
    fa_engine_config cfg;
    fa_engine_config_init(&cfg);
    cfg.flags = FA_ENGINE_NULL_OUTPUT | FA_ENGINE_NO_DECLICK;
    cfg.worker_threads = 2;
    if (fa_engine_create(&cfg, &g_engine) != FA_OK) {
        fprintf(stderr, "engine create failed\n");
        return 1;
    }
    if (fa_device_open(g_engine, NULL, &g_dev) != FA_OK) {
        fprintf(stderr, "device open failed\n");
        return 1;
    }
    printf("null device at %u Hz (not started: this test is the audio thread)\n", g_dev->rate);

    RUN(test_balance_on_a_stream);
    RUN(test_balance_on_a_bus);
    RUN(test_balance_is_not_a_panning_law);
    RUN(test_mpx_modes_are_sample_exact);
    RUN(test_mpx_switch_is_click_free);
    RUN(test_vocal_drops_the_center_keeps_the_sides);
    RUN(test_vocal_strength_and_bass_cutoff);
    RUN(test_vocal_on_a_voice_with_ambience);
    RUN(test_vocal_cost);
    RUN(test_vocal_off_fades_from_the_strength_it_had);
    RUN(test_vocal_lines_up_with_the_stream);
    RUN(test_vocal_bypass_mono_and_dual_mono);
    RUN(test_vocal_toggle_seek_and_end);
    RUN(test_vocal_loop_starts_on_time);

    fa_engine_destroy(g_engine);
    if (g_failures) {
        fprintf(stderr, "%d failure(s)\n", g_failures);
        return 1;
    }
    printf("all ok\n");
    return 0;
}
