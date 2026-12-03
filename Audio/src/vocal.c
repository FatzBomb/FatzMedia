/* The vocal reducer (fa_stream_set_vocal_removal): spectral center-channel
 * extraction with an overlap-add STFT.
 *
 * A stereo frame is windowed (square-root Hann, 75% overlap), transformed, and for
 * every bin the two channels' similarity says how "center" it is: 2 Re(L R*) /
 * (|L|^2 + |R|^2) is 1 when both channels carry the same level in phase (a centered
 * voice) and falls toward 0 as the bin is panned or the channels differ. A soft mask
 * is made from it, smoothed across neighbouring bins and over time (fewer "musical
 * noise" bursts), kept off below the bass cutoff, and the masked mid signal
 * (L + R) / 2 is subtracted from both channels. What sits at the sides keeps its own
 * stereo image, because only the common part is taken out.
 *
 * The processor is a pure stream filter: out[i] is the result for in[i - latency]. The
 * mixer feeds it frames from `latency` frames ahead in the stream's ring (decoded
 * audio waiting to be heard), so what it returns lines up with what is heard now and
 * the stream's position and clock need no correction. Nothing here allocates or locks
 * after fa_vocal_create. */
#include "fa_internal.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>

#define VOC_HOP_DIV 4 /* overlap: hop = size / 4 */
#define VOC_PSI_LO 0.55f /* similarity below this: not center at all */
#define VOC_PSI_HI 0.92f /* above this: fully center */
#define VOC_TIME_SMOOTH 0.6f /* share of a new frame's mask taken (0..1) */
#define VOC_MONO_LO_DB -50.0f /* side/mid energy below this: mono, untouched */
#define VOC_MONO_HI_DB -35.0f /* above this: real stereo, fully processed */
#define VOC_BASS_SLOPE 1.25f /* bass kept fully up to the cutoff, faded out by cutoff x this */

struct fa_vocal {
    uint32_t rate;
    uint32_t size; /* frame length */
    uint32_t hop;
    uint32_t bins; /* size / 2 + 1 */
    const fa_fft_tables* tb;
    float* win; /* square-root Hann, size */
    float* in_l; /* the last `size` input frames */
    float* in_r;
    float* pend; /* input frames since the last STFT frame (interleaved), hop */
    float* re; /* FFT work, size */
    float* im;
    float* lr; /* spectra, bins: left and right, real and imaginary */
    float* li;
    float* rr;
    float* ri;
    float* mask; /* smoothed mask of the last frame, bins */
    float* raw; /* this frame's raw mask, bins */
    float* keep; /* 1 - bass weight, bins */
    float* ola_l; /* overlap-add accumulators, size */
    float* ola_r;
    float* wsum; /* what the windows added up to at each sample, size */
    float* out_l; /* finished frames not yet handed out (a ring of out_cap) */
    float* out_r;
    uint32_t out_cap, out_head, out_count;
    uint32_t pending; /* frames in pend */
    float strength, bass_hz; /* as set */
    float keep_hz; /* bass_hz `keep` was made for */
    float mono_w; /* 0 = mono so far, 1 = stereo: smoothed */
};

static uint32_t fft_size_for(uint32_t rate)
{
    return rate > 64000 ? 4096 : 2048;
}

uint32_t fa_vocal_latency_for(uint32_t rate)
{
    return fft_size_for(rate);
}

void fa_vocal_free(fa_vocal* v)
{
    if (!v) return;
    free(v->win);
    free(v);
}

/* One allocation holds every array of the processor. */
fa_vocal* fa_vocal_create(uint32_t rate)
{
    uint32_t n = fft_size_for(rate), bins = n / 2 + 1, out_cap = 2 * n, i;
    size_t floats = (size_t)n * 10 + (size_t)n / VOC_HOP_DIV * 2 + (size_t)bins * 8 + (size_t)out_cap * 2;
    fa_vocal* v = (fa_vocal*)calloc(1, sizeof(*v));
    float* p;
    if (!v) return NULL;
    v->tb = fa_fft_tables_get(n);
    v->win = (float*)calloc(floats, sizeof(float));
    if (!v->tb || !v->win) {
        fa_vocal_free(v);
        return NULL;
    }
    v->rate = rate;
    v->size = n;
    v->hop = n / VOC_HOP_DIV;
    v->bins = bins;
    v->out_cap = out_cap;
    p = v->win;
    p += n;
    v->in_l = p;
    p += n;
    v->in_r = p;
    p += n;
    v->pend = p;
    p += v->hop * 2;
    v->re = p;
    p += n;
    v->im = p;
    p += n;
    v->ola_l = p;
    p += n;
    v->ola_r = p;
    p += n;
    v->wsum = p;
    p += n;
    v->lr = p;
    p += bins;
    v->li = p;
    p += bins;
    v->rr = p;
    p += bins;
    v->ri = p;
    p += bins;
    v->mask = p;
    p += bins;
    v->raw = p;
    p += bins;
    v->keep = p;
    p += bins;
    v->out_l = p;
    p += out_cap;
    v->out_r = p;
    p += out_cap;
    for (i = 0; i < n; i++) v->win[i] = (float)sqrt(0.5 - 0.5 * cos(2.0 * 3.14159265358979323846 * i / n));
    v->bass_hz = 150.0f;
    v->keep_hz = -1.0f;
    fa_vocal_reset(v);
    return v;
}

uint32_t fa_vocal_latency(const fa_vocal* v)
{
    return v->size;
}
uint32_t fa_vocal_rate(const fa_vocal* v)
{
    return v->rate;
}

float fa_vocal_strength(const fa_vocal* v)
{
    return v->strength > 0.0f ? v->strength : 1.0f;
}

void fa_vocal_set(fa_vocal* v, float strength, float bass_hz)
{
    v->strength = strength < 0.0f ? 0.0f : strength > 1.0f ? 1.0f : strength;
    v->bass_hz = bass_hz < 0.0f ? 0.0f : bass_hz;
}

/* Back to silence: the next frames start a new stretch of audio. */
void fa_vocal_reset(fa_vocal* v)
{
    uint32_t n = v->size, i;
    memset(v->in_l, 0, (size_t)n * sizeof(float));
    memset(v->in_r, 0, (size_t)n * sizeof(float));
    memset(v->ola_l, 0, (size_t)n * sizeof(float));
    memset(v->ola_r, 0, (size_t)n * sizeof(float));
    memset(v->wsum, 0, (size_t)n * sizeof(float));
    memset(v->mask, 0, (size_t)v->bins * sizeof(float));
    v->pending = 0;
    v->mono_w = 1.0f;
    /* One hop of silence ahead of the first frame's output makes the delay exactly
     * `size` frames: output i is the result for input i - size. */
    v->out_head = 0;
    v->out_count = v->hop;
    for (i = 0; i < v->hop; i++) v->out_l[i] = v->out_r[i] = 0.0f;
}

/* 1 for bins below the cutoff, fading to 0 by cutoff x VOC_BASS_SLOPE. */
static void make_keep(fa_vocal* v)
{
    uint32_t k;
    float hz_per_bin = (float)v->rate / (float)v->size, lo = v->bass_hz, hi = v->bass_hz * VOC_BASS_SLOPE;
    for (k = 0; k < v->bins; k++) {
        float f = (float)k * hz_per_bin, w;
        if (lo <= 0.0f || f >= hi)
            w = 0.0f;
        else if (f <= lo)
            w = 1.0f;
        else
            w = 0.5f + 0.5f * cosf(3.14159265f * (f - lo) / (hi - lo));
        v->keep[k] = 1.0f - w;
    }
    v->keep_hz = v->bass_hz;
}

static float smooth01(float x)
{
    if (x <= 0.0f) return 0.0f;
    if (x >= 1.0f) return 1.0f;
    return x * x * (3.0f - 2.0f * x);
}

/* One STFT frame: the last `size` input frames in, `hop` finished frames out. */
static void run_frame(fa_vocal* v)
{
    uint32_t n = v->size, hop = v->hop, bins = v->bins, k, i;
    float *re = v->re, *im = v->im;
    double em = 0.0, es = 0.0;
    float mono_target, strength = v->strength;
    if (v->keep_hz != v->bass_hz) make_keep(v);
    for (i = 0; i < n; i++) {
        re[i] = v->in_l[i] * v->win[i];
        im[i] = v->in_r[i] * v->win[i];
    }
    fa_fft(re, im, v->tb, n);
    /* One complex FFT carried both channels (z = l + j r): pull them apart. */
    for (k = 0; k < bins; k++) {
        uint32_t kk = (n - k) & (n - 1);
        float zr = re[k], zi = im[k], cr = re[kk], ci = -im[kk];
        v->lr[k] = 0.5f * (zr + cr);
        v->li[k] = 0.5f * (zi + ci);
        v->rr[k] = 0.5f * (zi - ci);
        v->ri[k] = -0.5f * (zr - cr);
    }
    for (k = 1; k + 1 < bins; k++) {
        float mr = 0.5f * (v->lr[k] + v->rr[k]), mi = 0.5f * (v->li[k] + v->ri[k]);
        float sr = 0.5f * (v->lr[k] - v->rr[k]), si = 0.5f * (v->li[k] - v->ri[k]);
        em += (double)mr * mr + (double)mi * mi;
        es += (double)sr * sr + (double)si * si;
    }
    for (k = 0; k < bins; k++) {
        float lr = v->lr[k], li = v->li[k], rr = v->rr[k], ri = v->ri[k];
        float power = lr * lr + li * li + rr * rr + ri * ri;
        float psi = power > 1e-24f ? 2.0f * (lr * rr + li * ri) / power : 0.0f;
        v->raw[k] = smooth01((psi - VOC_PSI_LO) / (VOC_PSI_HI - VOC_PSI_LO));
    }
    /* A recording that is mono (or nearly) has nothing but "center": taking it out
     * would take out the song. The side energy against the mid energy says. */
    if (em < 1e-14)
        mono_target = 1.0f;
    else
        mono_target =
            smooth01(((float)(10.0 * log10(es / em + 1e-30)) - VOC_MONO_LO_DB) / (VOC_MONO_HI_DB - VOC_MONO_LO_DB));
    v->mono_w += 0.5f * (mono_target - v->mono_w);
    /* Mask: smoothed over three bins, then over time; then the output spectra. */
    for (k = 0; k < bins; k++) {
        float a = v->raw[k > 0 ? k - 1 : 0], b = v->raw[k], c = v->raw[k + 1 < bins ? k + 1 : bins - 1];
        float m = 0.25f * a + 0.5f * b + 0.25f * c;
        v->mask[k] += VOC_TIME_SMOOTH * (m - v->mask[k]);
        if (v->mask[k] < 1e-20f) v->mask[k] = 0.0f; /* no denormal tail after silence */
    }
    for (k = 0; k < bins; k++) {
        float g = strength * v->mask[k] * v->keep[k] * v->mono_w;
        float mr = 0.5f * (v->lr[k] + v->rr[k]), mi = 0.5f * (v->li[k] + v->ri[k]);
        v->lr[k] -= g * mr;
        v->li[k] -= g * mi;
        v->rr[k] -= g * mr;
        v->ri[k] -= g * mi;
    }
    /* Back to z = l + j r with the conjugate half restored, and one inverse FFT (the
     * forward one with real and imaginary parts swapped). */
    for (k = 0; k < bins; k++) {
        re[k] = v->lr[k] - v->ri[k];
        im[k] = v->li[k] + v->rr[k];
    }
    for (k = 1; k + 1 < bins; k++) {
        re[n - k] = v->lr[k] + v->ri[k];
        im[n - k] = -v->li[k] + v->rr[k];
    }
    fa_fft(im, re, v->tb, n);
    {
        float scale = 1.0f / (float)n;
        for (i = 0; i < n; i++) {
            float w = v->win[i];
            v->ola_l[i] += re[i] * scale * w;
            v->ola_r[i] += im[i] * scale * w;
            v->wsum[i] += w * w;
        }
    }
    /* The oldest `hop` frames have had every window added: they are finished. */
    for (i = 0; i < hop; i++) {
        uint32_t at = (v->out_head + v->out_count + i) % v->out_cap;
        float d = v->wsum[i] > 1e-3f ? 1.0f / v->wsum[i] : 0.0f;
        v->out_l[at] = v->ola_l[i] * d;
        v->out_r[at] = v->ola_r[i] * d;
    }
    v->out_count += hop;
    memmove(v->ola_l, v->ola_l + hop, (size_t)(n - hop) * sizeof(float));
    memmove(v->ola_r, v->ola_r + hop, (size_t)(n - hop) * sizeof(float));
    memmove(v->wsum, v->wsum + hop, (size_t)(n - hop) * sizeof(float));
    memset(v->ola_l + (n - hop), 0, (size_t)hop * sizeof(float));
    memset(v->ola_r + (n - hop), 0, (size_t)hop * sizeof(float));
    memset(v->wsum + (n - hop), 0, (size_t)hop * sizeof(float));
}

void fa_vocal_process(fa_vocal* v, const float* in, float* out, int64_t count)
{
    int64_t i;
    uint32_t hop = v->hop, n = v->size;
    for (i = 0; i < count; i++) {
        float l = in[i * 2], r = in[i * 2 + 1];
        uint32_t at;
        v->pend[v->pending * 2] = l;
        v->pend[v->pending * 2 + 1] = r;
        if (++v->pending == hop) {
            memmove(v->in_l, v->in_l + hop, (size_t)(n - hop) * sizeof(float));
            memmove(v->in_r, v->in_r + hop, (size_t)(n - hop) * sizeof(float));
            for (at = 0; at < hop; at++) {
                v->in_l[n - hop + at] = v->pend[at * 2];
                v->in_r[n - hop + at] = v->pend[at * 2 + 1];
            }
            v->pending = 0;
            run_frame(v);
        }
        /* Never empty: the first frame comes after `hop` inputs and starts with `hop`
         * frames of silence queued. */
        out[i * 2] = v->out_l[v->out_head];
        out[i * 2 + 1] = v->out_r[v->out_head];
        v->out_head = (v->out_head + 1) % v->out_cap;
        v->out_count--;
    }
}
