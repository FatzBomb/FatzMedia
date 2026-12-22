/* The DJ mixer's headphones on a second output device (FA_CUE_DEVICE).
 *
 * The master callback lays the cue out (the cue sends and the master's share, as on
 * channels 3-4) and writes it into a bridge (bridge.c); the headphones' callback reads
 * it at their own rate through the varispeed, nudged by at most 0.05% (about 1 cent),
 * so the drift between the two crystals never builds up and their rates may differ.
 *
 * The two outputs are then lined up from their reported latencies: the master's (its
 * buffer and the limiter's look-ahead) against the headphones' (their buffer and the
 * bridge), plus the app's trim. A faster cue is delayed in the bridge itself (it holds
 * that much more); a faster master goes through a delay line after the limiter, whose
 * length is part of the device's latency, so every heard position follows it. While a
 * mic is monitored the master is never delayed (the singer would hear themselves late).
 * The master callback decides the alignment each block from atomics; nothing here locks
 * or allocates on an audio thread. */
#include "mixer.h"
#include <math.h>
#include <stdlib.h>
#include <string.h>
#if defined(__APPLE__)
#  include <TargetConditionals.h>
#endif

#define CUE_MAX_ADJUST 0.0005    /* the most the ratio is nudged: 0.05%, about 1 cent */
#define CUE_RING_SECONDS 1.0     /* the bridge, plus the most alignment */
#define ALIGN_MAX_MS 500         /* the most either output is delayed */
#define ALIGN_STEP_MS 1.0        /* the outputs count as lined up within this; smaller changes wait */
#define DELAY_FADE_MS 5.0        /* the master's delay changes through a fade out and in */

/* ---- the headphones' callback ----------------------------------------------------- */

static void cue_read(fa_cue_dev* q, float* out, uint32_t frames)
{
    fa_device* dev = q->mixer->device;
    uint32_t done, n, rate = (uint32_t)fa_load32(&q->rate);
    double in_period = (double)fa_load32(&dev->period_frames), out_period = (double)fa_load32(&q->period);
    if (fa_mixer_pinned(q->mixer) && fa_load32(&q->lost)) {
        /* FA_MIXER_NO_FALLBACK and the headphones went away or were moved by the system:
         * nothing more is heard, wherever this output now goes. */
        memset(out, 0, (size_t)frames * FA_DEVICE_CHANNELS * sizeof(float));
        return;
    }
    for (done = 0; done < frames; done += n) {   /* the bridge reads at most a mixer block */
        n = frames - done < FA_MIXER_BLOCK ? frames - done : FA_MIXER_BLOCK;
        fa_bridge_pull(&q->br, out + (size_t)done * FA_DEVICE_CHANNELS, n, rate, in_period, out_period, 0);
    }
}

static void cue_callback(ma_device* d, void* out, const void* in, ma_uint32 frames)
{
    fa_cue_out* o = (fa_cue_out*)d->pUserData;
    (void)in;
    if (o && fa_load32(&o->live)) cue_read(o->cue, (float*)out, frames);
    else memset(out, 0, (size_t)frames * FA_DEVICE_CHANNELS * sizeof(float));
}

static void cue_flag_lost(fa_cue_dev* q)
{
    fa_device* dev = q->mixer->device;
    fa_store32(&q->lost, 1);
    fa_store32(&dev->mixer_events, 1);
    fa_wake_signal(&dev->engine->event_wake);
}

/* The backend's thread: headphones that stop without being asked to have gone away.
 * Default-output headphones the backend moved to the new default (after stopping them)
 * play on: not lost any more, and the event thread forgets the report (take_loss). With
 * FA_MIXER_NO_FALLBACK a move is a loss. Headphones that are not the mixer's yet only note
 * it: cue_install looks after making them live. */
static void cue_notification(const ma_device_notification* n)
{
    fa_cue_out* o = (fa_cue_out*)n->pDevice->pUserData;
    if (!o || fa_load32(&o->stopping)) return;
    if (n->type == ma_device_notification_type_stopped ||
        (n->type == ma_device_notification_type_rerouted && fa_mixer_pinned(o->cue->mixer))) {
        fa_store32(&o->lost, 1);
        if (fa_load32(&o->live)) cue_flag_lost(o->cue);
    } else if (n->type == ma_device_notification_type_rerouted) {
        fa_store32(&o->lost, 0);
        if (fa_load32(&o->live)) {
            fa_device* dev = o->cue->mixer->device;
            fa_store32(&o->cue->lost, 0);
            fa_store32(&dev->mixer_events, 1);
            fa_wake_signal(&dev->engine->event_wake);
        }
    }
}

/* ---- opening and closing (cue_gate, or the mixer not published yet) ----------------- */

void fa_mixer_cue_enter(struct fa_mixer* m)
{
    fa_fetch_add32(&m->cue_calls, 1);
    fa_mutex_lock(&m->cue_gate);
}

void fa_mixer_cue_leave(struct fa_mixer* m)
{
    fa_mutex_unlock(&m->cue_gate);
    fa_mixer_cue_tidy(m);   /* headphones lost meanwhile */
    fa_fetch_add32(&m->cue_calls, -1);
}

/* Closes headphones the mixer no longer has. Slow: never under the mixer lock (but for a
 * latency mode switch). */
static void out_close(fa_cue_out* o)
{
    if (!o) return;
    fa_store32(&o->stopping, 1);
    ma_device_uninit(&o->device);   /* waits for its callback */
    free(o);
}

/* Takes the open headphones from the mixer (mixer lock, or not published yet); the caller closes them. */
static fa_cue_out* cue_detach(fa_cue_dev* q)
{
    fa_cue_out* o = q->out;
    fa_store32(&q->running, 0);
    q->out = NULL;
    q->test_owned = 0;
    return o;
}

/* Opens and starts the output `id` (when has_id) in the period of `mode` (exclusive mode keeps
 * the headphones shared, with the low-latency period: they are not what the singer hears). It
 * plays silence until cue_install. */
static fa_result out_open(fa_cue_dev* q, const ma_device_id* id, int has_id, fa_latency_mode mode, fa_cue_out** out)
{
    struct fa_mixer* m = q->mixer;
    fa_engine* e = m->engine;
    ma_device_config cfg;
    fa_cue_out* o;
    fa_result r = fa_simulated_open(&e->sim_cue_open);
    if (r != FA_OK) return r;
    o = (fa_cue_out*)calloc(1, sizeof(*o));
    if (!o) return FA_ERROR_OUT_OF_MEMORY;
    o->cue = q;
    cfg = ma_device_config_init(ma_device_type_playback);
    cfg.playback.pDeviceID = has_id ? id : NULL;
    cfg.playback.format = ma_format_f32;
    cfg.playback.channels = FA_DEVICE_CHANNELS;
    cfg.sampleRate = 0;                  /* their own rate: the bridge converts, not the OS */
    cfg.periodSizeInMilliseconds = mode == FA_LATENCY_NORMAL ? e->config.period_ms : 5;
    if (e->context.backend == ma_backend_wasapi) {   /* as the master (device.c) */
        cfg.periods = 2;
        if (mode != FA_LATENCY_NORMAL) {
            cfg.periodSizeInMilliseconds = 0;
            cfg.periodSizeInFrames = 16;
            cfg.wasapi.noAutoConvertSRC = MA_TRUE;
        }
    }
    cfg.dataCallback = cue_callback;
    cfg.notificationCallback = cue_notification;
    cfg.pUserData = o;
    cfg.noPreSilencedOutputBuffer = MA_TRUE;   /* the callback fills it all */
    cfg.wasapi.usage = ma_wasapi_usage_pro_audio;
    if (fa_mixer_pinned(m)) {   /* no rerouting by the backend itself, as the master (device.c) */
        cfg.wasapi.noAutoStreamRouting = MA_TRUE;
        cfg.aaudio.noAutoStartAfterReroute = MA_TRUE;
    }
    if (ma_device_init(&e->context, &cfg, &o->device) != MA_SUCCESS) {
        free(o);
        return FA_ERROR_DEVICE;
    }
    if (ma_device_start(&o->device) != MA_SUCCESS) {
        out_close(o);
        return FA_ERROR_DEVICE;
    }
    *out = o;
    return FA_OK;
}

/* Readies the bridge for headphones about to be installed (it allocates: not under the mixer
 * lock). No reader runs; the master may be writing (positions are its business): the first
 * read drops what is there and fills up anew. */
static fa_result cue_ready(fa_cue_dev* q, const fa_cue_out* o)
{
    fa_result r = fa_bridge_reserve(&q->br, o->device.sampleRate);
    fa_store32(&q->br.reset, 1);
    fa_store64(&q->br.held_ns, 0);   /* known again once they read: the alignment waits */
    return r;
}

/* Makes open headphones the mixer's (mixer lock, or not published yet), after cue_ready. */
static void cue_install(fa_cue_dev* q, fa_cue_out* o)
{
    const ma_device* d = &o->device;
    uint32_t rate = d->sampleRate, irate = d->playback.internalSampleRate ? d->playback.internalSampleRate : rate;
    double frames = (double)d->playback.internalPeriodSizeInFrames;
    fa_store32(&q->rate, (int32_t)rate);
    fa_store32(&q->period, (int32_t)(frames * rate / irate + 0.5));
    fa_store64(&q->os_ns, (int64_t)(frames * (double)d->playback.internalPeriods * 1e9 / (double)irate));
    fa_store32(&q->lost, 0);
    q->lost_reported = 0;
    q->out = o;
    fa_store32(&o->live, 1);
    fa_store32(&q->running, 1);
    if (fa_load32(&o->lost)) cue_flag_lost(q);   /* gone before they were live */
}

/* Opens q->id as the mixer's headphones, which has none open (mixer lock, or not published yet). */
static fa_result cue_open(fa_cue_dev* q, fa_latency_mode mode)
{
    fa_cue_out* o = NULL;
    fa_result r = out_open(q, &q->id, q->has_id, mode, &o);
    if (r != FA_OK) return r;
    r = cue_ready(q, o);
    if (r != FA_OK) out_close(o);
    else cue_install(q, o);
    return r;
}

/* The headphones `id` names (mixer lock, or not published yet). With FA_MIXER_NO_FALLBACK
 * they are named, and not the master's. */
static fa_result read_id(struct fa_mixer* m, const char* id, ma_device_id* out_id, int* out_has)
{
    fa_result r;
    memset(out_id, 0, sizeof(*out_id));
    r = fa_device_parse_id(m->engine, FA_DEVICE_PLAYBACK, id, out_id, out_has);
    if (r != FA_OK || !fa_mixer_pinned(m)) return r;
    if (!*out_has || memcmp(out_id, &m->master_id, sizeof(*out_id)) == 0) return FA_ERROR_INVALID_ARG;
    if (m->moving && memcmp(out_id, &m->move_id, sizeof(*out_id)) == 0) return FA_ERROR_INVALID_ARG;
    return FA_OK;
}

/* The mode the headphones open in: the master's, but never exclusive. */
static fa_latency_mode cue_mode_for(fa_latency_mode master)
{
    return master == FA_LATENCY_EXCLUSIVE ? FA_LATENCY_LOW : master;
}

fa_result fa_mixer_cue_create(struct fa_mixer* m, const char* id)
{
    fa_device* dev = m->device;
    fa_cue_dev* q;
    fa_result r, had = FA_OK;   /* had: whether the headphones can be had */
    uint32_t len;
#if defined(__APPLE__) && TARGET_OS_IPHONE
    (void)dev; (void)q; (void)r; (void)had; (void)len; (void)id;
    return FA_ERROR_NOT_IMPLEMENTED;   /* two outputs at once need the MultiRoute session category */
#else
    q = (fa_cue_dev*)calloc(1, sizeof(*q));
    if (!q) return FA_ERROR_OUT_OF_MEMORY;
    q->mixer = m;
    r = fa_bridge_init(&q->br, CUE_MAX_ADJUST);
    if (r == FA_OK) had = read_id(m, id, &q->id, &q->has_id);
    if (r == FA_OK && had != FA_OK) {
        /* FA_MIXER_CUE_OPTIONAL: no headphones yet, and none remembered. */
        if (m->flags & FA_MIXER_CUE_OPTIONAL) {
            memset(&q->id, 0, sizeof(q->id));
            q->has_id = 0;
        } else {
            r = had;
        }
    }
    if (r == FA_OK) r = fa_bridge_size(&q->br, dev->rate, dev->rate, CUE_RING_SECONDS);
    /* The master's delay line: the most alignment, and a block. None for the lowest
     * latency, where the master is never delayed. */
    if (!(m->flags & FA_MIXER_CUE_LOWEST_LATENCY)) {
        dev->align_max = (uint32_t)((uint64_t)dev->rate * ALIGN_MAX_MS / 1000);
        for (len = 1024; len < dev->align_max + FA_MIXER_BLOCK; len *= 2) {}
        m->mdelay.len = len;
        m->mdelay.gain = 1.0f;
        m->mdelay.buf = r == FA_OK ? (float*)calloc((size_t)len * FA_DEVICE_CHANNELS, sizeof(float)) : NULL;
        if (r == FA_OK && !m->mdelay.buf) r = FA_ERROR_OUT_OF_MEMORY;
    }
    if (r == FA_OK) {
        if (had == FA_OK) had = cue_open(q, cue_mode_for(dev->open_mode));
        if (had != FA_OK && (m->flags & FA_MIXER_CUE_OPTIONAL)) {
            /* Closed as after a loss that was reported: only fa_mixer_set_cue_device opens it. */
            fa_store32(&q->lost, 1);
            q->lost_reported = 1;
        } else {
            r = had;
        }
    }
    if (r != FA_OK) {
        fa_bridge_free(&q->br);
        free(q);
        free(m->mdelay.buf);
        m->mdelay.buf = NULL;
        dev->align_max = 0;
        return r;
    }
    if (m->flags & FA_MIXER_CUE_LOWEST_LATENCY) fa_store32(&m->align_kind, FA_CUE_ALIGN_OFF);
    m->cue_dev = q;
    return FA_OK;
#endif
}

void fa_mixer_cue_free(struct fa_mixer* m)
{
    fa_cue_dev* q;
    fa_mutex_lock(&m->cue_gate);   /* the event thread may be closing lost ones (fa_mixer_cue_tidy) */
    fa_mutex_lock(&m->lock);
    q = m->cue_dev;
    m->cue_dev = NULL;
    fa_mutex_unlock(&m->lock);
    if (q) {
        out_close(cue_detach(q));
        fa_bridge_free(&q->br);
        free(q);
    }
    fa_mutex_unlock(&m->cue_gate);
    free(m->mdelay.buf);
    m->mdelay.buf = NULL;
}

void fa_mixer_cue_reopen(struct fa_mixer* m, fa_latency_mode mode)
{
    fa_cue_dev* q = m->cue_dev;
    int was_lost;
    if (!q || q->test_owned || q->closed) return;
    /* FA_MIXER_NO_FALLBACK: headphones that are gone come back only when the app says so. */
    if (fa_mixer_pinned(m) && (fa_load32(&q->lost) || !fa_load32(&q->running))) return;
    was_lost = fa_load32(&q->lost) && q->lost_reported;
    out_close(cue_detach(q));
    if (cue_open(q, cue_mode_for(mode)) != FA_OK) {
        if (was_lost) {             /* still gone: not reported again */
            fa_store32(&q->lost, 1);
            q->lost_reported = 1;
        } else {
            cue_flag_lost(q);
        }
    }
}

/* The device is opened and closed under cue_gate alone; the mixer lock is held only to read
 * and to change what the mixer has. Meanwhile the headphones it had play on, unless they are
 * the same ones (some systems open a device only once) or gone. */
FA_API fa_result FA_CALL fa_mixer_set_cue_device(fa_mixer* mixer, const char* device_id)
{
    fa_cue_dev* q;
    fa_cue_out *old = NULL, *o = NULL;
    fa_latency_mode mode;
    fa_result r;
    ma_device_id did;
    int has_id, keep;
    if (!mixer) return FA_ERROR_INVALID_ARG;
    fa_mixer_cue_enter(mixer);
    fa_mutex_lock(&mixer->lock);
    q = mixer->cue_dev;
    /* A malformed or refused id leaves the headphones playing as they are. */
    r = q && !mixer->closing ? read_id(mixer, device_id, &did, &has_id) : FA_ERROR_INVALID_ARG;
    if (r != FA_OK) {
        fa_mutex_unlock(&mixer->lock);
        fa_mixer_cue_leave(mixer);
        return r;
    }
    keep = q->out && !fa_load32(&q->lost) && (has_id != q->has_id || (has_id && memcmp(&did, &q->id, sizeof(did)) != 0));
    if (!keep) {
        old = cue_detach(q);
        q->id = did;
        q->has_id = has_id;
        q->closed = 0;
        q->lost_reported = 1;   /* a loss not told yet is this call's to mend */
    }
    q->opening_id = did;
    q->opening = has_id;
    mode = cue_mode_for(mixer->device->open_mode);   /* changed under cue_gate too */
    fa_mutex_unlock(&mixer->lock);
    out_close(old);

    r = out_open(q, &did, has_id, mode, &o);
    if (r == FA_OK && keep) {   /* the bridge has one reader: the old headphones go first */
        fa_mutex_lock(&mixer->lock);
        old = cue_detach(q);
        q->lost_reported = 1;
        fa_mutex_unlock(&mixer->lock);
        out_close(old);
    }
    if (r == FA_OK && (r = cue_ready(q, o)) != FA_OK) {
        out_close(o);
        keep = 0;
    }
    fa_mutex_lock(&mixer->lock);
    q->opening = 0;
    if (r == FA_OK || !keep || fa_load32(&q->lost)) {   /* else they stay the ones they were */
        q->id = did;
        q->has_id = has_id;
        q->closed = 0;
    }
    if (r == FA_OK) cue_install(q, o);
    fa_mutex_unlock(&mixer->lock);
    fa_mixer_cue_leave(mixer);
    return r;
}

FA_API fa_result FA_CALL fa_mixer_close_cue_device(fa_mixer* mixer)
{
    fa_cue_dev* q;
    fa_cue_out* old = NULL;
    fa_result r;
    if (!mixer) return FA_ERROR_INVALID_ARG;
    fa_mixer_cue_enter(mixer);
    fa_mutex_lock(&mixer->lock);
    q = mixer->cue_dev;
    if (q) {
        old = cue_detach(q);
        memset(&q->id, 0, sizeof(q->id));   /* no longer the headphones': the master may have it */
        q->has_id = 0;
        q->closed = 1;
        /* As after a loss that was reported: silent, and no event. */
        q->lost_reported = 1;
        fa_store32(&q->lost, 1);
    }
    r = q ? FA_OK : FA_ERROR_INVALID_ARG;
    fa_mutex_unlock(&mixer->lock);
    out_close(old);
    fa_mixer_cue_leave(mixer);
    return r;
}

FA_API fa_result FA_CALL fa_mixer_is_cue_open(fa_mixer* mixer, int32_t* out_is_open)
{
    if (!mixer || !out_is_open) return FA_ERROR_INVALID_ARG;
    fa_mutex_lock(&mixer->lock);
    *out_is_open = mixer->cue_dev && mixer->cue_dev->out && !fa_load32(&mixer->cue_dev->lost);
    fa_mutex_unlock(&mixer->lock);
    return FA_OK;
}

int fa_mixer_cue_take_loss(struct fa_mixer* m)
{
    fa_cue_dev* q = m->cue_dev;
    if (!q) return 0;
    if (!fa_load32(&q->lost)) {   /* back (rerouted): a later loss is reported again */
        q->lost_reported = 0;
        return 0;
    }
    if (q->lost_reported) return 0;
    q->lost_reported = 1;
    /* Closed, so that nothing can start them again on another output: once the mixer lock is
     * free (fa_mixer_cue_tidy). They are silent already. */
    if (fa_mixer_pinned(m)) fa_store32(&m->cue_close_wanted, 1);
    return 1;
}

void fa_mixer_cue_tidy(struct fa_mixer* m)
{
    /* Whoever has the gate looks here after leaving it, so nothing is forgotten. */
    while (fa_load32(&m->cue_close_wanted)) {
        fa_cue_out* old = NULL;
        if (!fa_mutex_trylock(&m->cue_gate)) return;
        if (fa_exchange32(&m->cue_close_wanted, 0)) {
            fa_mutex_lock(&m->lock);
            if (m->cue_dev && fa_load32(&m->cue_dev->lost)) old = cue_detach(m->cue_dev);
            fa_mutex_unlock(&m->lock);
            out_close(old);
        }
        fa_mutex_unlock(&m->cue_gate);
    }
}

void fa_mixer_cue_latency(struct fa_mixer* m, fa_time* cue, fa_time* alignment, int32_t* kind)
{
    fa_cue_dev* q = m->cue_dev;
    *alignment = 0;
    *kind = FA_CUE_ALIGN_NONE;
    if (!q) return;
    *alignment = fa_load64(&m->align_ns);
    *kind = fa_load32(&m->align_kind);
    *cue = fa_load64(&q->os_ns) + fa_load64(&q->br.held_ns) + (*kind == FA_CUE_ALIGN_CUE ? *alignment : 0);
}

/* ---- the master callback ------------------------------------------------------------ */

/* Whether any mic is heard through the master (or about to be). */
static int mics_monitored(struct fa_mixer* m)
{
    int i;
    for (i = 0; i < FA_MIC_MAX; i++) {
        struct fa_mic* mic = (struct fa_mic*)fa_load_ptr(&m->mics[i]);
        const fa_param_voice* v;
        if (!mic) continue;
        v = &mic->lanes[MIC_MONITOR].v;
        if (v->value > 0.0f || (v->active && v->target > 0.0f)) return 1;
    }
    return 0;
}

static void publish_align(struct fa_mixer* m, int64_t frames, int kind, uint32_t rate)
{
    m->align_now = kind == FA_CUE_ALIGN_MASTER ? -frames : kind == FA_CUE_ALIGN_CUE ? frames : 0;
    fa_store64(&m->align_ns, (int64_t)((double)frames * 1e9 / (double)rate));
    fa_store32(&m->align_kind, kind);
}

/* Decides which output is delayed, and by how much. */
static void align(struct fa_mixer* m, fa_device* dev)
{
    fa_cue_dev* q = m->cue_dev;
    uint32_t rate = dev->rate;
    int64_t step = (int64_t)((double)rate * ALIGN_STEP_MS / 1000.0), most = (int64_t)dev->align_max;
    int64_t held = fa_load64(&q->br.held_ns), diff_ns, v;
    int kind, monitored = mics_monitored(m);
    if (monitored && m->mdelay.want > 0) {
        /* A mic is heard: the master's delay goes at once, whatever else happens. */
        m->mdelay.want = 0;
        publish_align(m, 0, FA_CUE_ALIGN_SKIPPED, rate);
    }
    if (m->flags & FA_MIXER_CUE_LOWEST_LATENCY) {
        if (fa_load32(&m->align_kind) != FA_CUE_ALIGN_OFF) publish_align(m, 0, FA_CUE_ALIGN_OFF, rate);
        return;
    }
    /* Headphones not open, gone, or not read yet (the bridge's size is known once they
     * have been): the alignment stays as it is. */
    if (!fa_load32(&q->running) || fa_load32(&q->lost) || held == 0) return;
    diff_ns = fa_load64(&dev->latency_ns) + (int64_t)((double)dev->limiter.delay * 1e9 / (double)rate) +
              (int64_t)(fa_load_float(&m->cue_trim) * 1e6f) - (fa_load64(&q->os_ns) + held);
    v = (int64_t)((double)diff_ns * (double)rate / 1e9 + (diff_ns < 0 ? -0.5 : 0.5));
    if (v > most) v = most;
    if (v < -most) v = -most;
    if (v > -step && v < step) {
        v = 0;
        kind = FA_CUE_ALIGN_NONE;
    } else if (v > 0) {
        kind = FA_CUE_ALIGN_CUE;
    } else if (monitored) {
        v = 0;
        kind = FA_CUE_ALIGN_SKIPPED;
    } else {
        kind = FA_CUE_ALIGN_MASTER;
    }
    if (kind == fa_load32(&m->align_kind) && llabs(v - m->align_now) < step) return;
    fa_store32(&q->br.extra, (int32_t)(v > 0 ? v : 0));
    m->mdelay.want = v < 0 ? -v : 0;
    publish_align(m, v < 0 ? -v : v, kind, rate);
}

/* The master through its delay line, in place. */
static void delay_run(fa_master_delay* d, fa_device* dev, float* x, uint32_t frames)
{
    uint32_t i, mask = d->len - 1;
    float step = 1.0f / ((float)DELAY_FADE_MS * 0.001f * (float)dev->rate);
    if (d->cur == 0 && d->want == 0 && d->gain == 1.0f) {
        /* Nothing delayed: only the history is kept, for a delay that may come. */
        for (i = 0; i < frames;) {
            uint32_t at = (d->pos + i) & mask, run = d->len - at;
            if (run > frames - i) run = frames - i;
            memcpy(d->buf + (size_t)at * 2, x + (size_t)i * 2, (size_t)run * 2 * sizeof(float));
            i += run;
        }
        d->pos += frames;
        return;
    }
    for (i = 0; i < frames; i++, d->pos++) {
        float* w = d->buf + (size_t)(d->pos & mask) * 2;
        const float* y;
        w[0] = x[i * 2];
        w[1] = x[i * 2 + 1];
        if (d->cur != d->want) {
            d->gain -= step;
            if (d->gain <= 0.0f) {   /* silent: jump to the new delay, and fade in there */
                d->gain = 0.0f;
                d->cur = d->want;
                fa_store32(&dev->align_frames, (int32_t)d->cur);
            }
        } else if (d->gain < 1.0f) {
            d->gain = d->gain + step < 1.0f ? d->gain + step : 1.0f;
        }
        y = d->buf + (size_t)((d->pos - (uint32_t)d->cur) & mask) * 2;
        x[i * 2] = y[0] * d->gain;
        x[i * 2 + 1] = y[1] * d->gain;
    }
}

void fa_mixer_cue_render(struct fa_mixer* m, fa_device* dev, float* master, uint32_t frames)
{
    fa_bridge_write(&m->cue_dev->br, m->cue, frames);   /* as channels 3-4 would carry it, before the master's delay */
    align(m, dev);
    if (m->mdelay.buf) delay_run(&m->mdelay, dev, master, frames);
}

/* ---- tests -------------------------------------------------------------------------- */

void fa_mixer_test_cue_take_over(fa_mixer* m, uint32_t rate, uint32_t period, fa_time os_ns)
{
    fa_cue_dev* q = m->cue_dev;
    fa_mutex_lock(&m->lock);
    if (q->out) {
        fa_store32(&q->out->stopping, 1);
        ma_device_stop(&q->out->device);
    }
    q->test_owned = 1;   /* a latency mode switch leaves it alone */
    fa_store32(&q->rate, (int32_t)rate);
    fa_store32(&q->period, (int32_t)period);
    fa_store64(&q->os_ns, os_ns);
    fa_bridge_reserve(&q->br, rate);
    fa_store32(&q->br.reset, 1);
    fa_store64(&q->br.held_ns, 0);
    fa_store32(&q->br.underruns, 0);   /* what the real devices did before is not the test's */
    fa_store32(&q->br.overruns, 0);
    fa_store32(&q->lost, 0);
    q->lost_reported = 0;
    fa_store32(&q->running, 1);
    fa_mutex_unlock(&m->lock);
}

void fa_mixer_test_cue_pull(fa_mixer* m, float* out, uint32_t frames)
{
    cue_read(m->cue_dev, out, frames);
}

void fa_mixer_test_cue_lose(fa_mixer* m)
{
    cue_flag_lost(m->cue_dev);
}

void fa_mixer_test_cue_stats(fa_mixer* m, double* out_target, double* out_fill, int32_t* out_underruns,
                             int32_t* out_overruns)
{
    fa_bridge* b = &m->cue_dev->br;
    if (out_target) *out_target = b->target;
    if (out_fill) *out_fill = fa_bridge_fill(b);
    if (out_underruns) *out_underruns = fa_load32(&b->underruns);
    if (out_overruns) *out_overruns = fa_load32(&b->overruns);
}
