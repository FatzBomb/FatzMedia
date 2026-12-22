#include "fa_internal.h"
#include "acache.h"
#include "cdg.h"
#include <stdlib.h>
#include <string.h>
#ifndef _WIN32
#  include <unistd.h>
#endif

FA_API uint32_t FA_CALL fa_version(void)
{
    return ((uint32_t)FA_VERSION_MAJOR << 16) | ((uint32_t)FA_VERSION_MINOR << 8) | (uint32_t)FA_VERSION_PATCH;
}

FA_API const char* FA_CALL fa_result_string(fa_result result)
{
    switch (result) {
    case FA_OK: return "ok";
    case FA_ERROR_GENERIC: return "generic error";
    case FA_ERROR_INVALID_ARG: return "invalid argument";
    case FA_ERROR_OUT_OF_MEMORY: return "out of memory";
    case FA_ERROR_NOT_FOUND: return "not found";
    case FA_ERROR_UNSUPPORTED_FORMAT: return "unsupported format";
    case FA_ERROR_DEVICE: return "device error";
    case FA_ERROR_IO: return "i/o error";
    case FA_ERROR_NETWORK: return "network error";
    case FA_ERROR_NOT_SEEKABLE: return "not seekable";
    case FA_ERROR_BUSY: return "busy";
    case FA_ERROR_END_OF_STREAM: return "end of stream";
    case FA_ERROR_NOT_IMPLEMENTED: return "not implemented";
    case FA_ERROR_PROVIDER_MISSING: return "provider missing";
    case FA_ERROR_NO_DISC: return "no disc";
    case FA_ERROR_NO_SOUNDFONT: return "no soundfont for MIDI";
    case FA_ERROR_PROTECTED_CONTENT: return "protected content";
    case FA_ERROR_TOO_LARGE: return "too large to unpack in memory";
    case FA_ERROR_SIZE_MISMATCH: return "the buffer is not the size the surface draws";
    case FA_ERROR_NOT_ENOUGH_CHANNELS: return "the device does not have that channel";
    case FA_ERROR_PERMISSION_DENIED: return "permission denied (microphone)";
    case FA_ERROR_OUT_OF_RANGE: return "out of range";
    case FA_ERROR_CANCELLED: return "cancelled";
    case FA_ERROR_DISK_FULL: return "not enough free disk space for a temp file";
    default: return "unknown result";
    }
}

FA_API void FA_CALL fa_engine_config_init(fa_engine_config* config)
{
    if (!config) return;
    memset(config, 0, sizeof(*config));
    config->struct_size = (uint32_t)sizeof(*config);
}

/* ---- Decode workers ------------------------------------------------------- */

void fa_engine_wake_workers(fa_engine* e)
{
    fa_mutex_lock(&e->list_lock);
    fa_cond_broadcast(&e->work_cond);
    fa_mutex_unlock(&e->list_lock);
}

void fa_engine_track_stream(fa_engine* e, struct fa_stream* s, int add)
{
    struct fa_stream** pp;
    fa_mutex_lock(&e->list_lock);
    for (pp = &e->streams; *pp; pp = &(*pp)->next)
        if (*pp == s) { *pp = s->next; break; }
    s->next = NULL;
    /* Leaving the list: events it spilled would no longer be found. */
    if (!add) fa_event_rescue_stream(e, s);
    if (add) {
        s->next = e->streams;
        e->streams = s;
        fa_cond_broadcast(&e->work_cond);
    }
    fa_mutex_unlock(&e->list_lock);
}

/* The polling worker's next sleep: until the stream whose ring empties first could
 * want a top-up. Caller holds list_lock. */
static uint32_t poll_ms_locked(fa_engine* e)
{
    uint32_t ms = FA_WORKER_POLL_IDLE_MS;
    struct fa_stream* s;
    for (s = e->streams; s; s = s->next) {
        uint32_t t = fa_stream_poll_ms(s);
        if (t && t < ms) ms = t;
    }
    return ms;
}

/* Each worker repeatedly takes the attached stream with the emptiest buffer that
 * nobody else is decoding (try-lock on its decode lock) and tops it up. A stream
 * another worker is busy with is skipped, so one slow source never keeps idle
 * workers from the others. The audio thread never has to signal anything: of the
 * workers with nothing to do, one polls as often as the emptiest ring needs (a
 * quarter of what it holds, 5 to 50 ms; 100 ms while no stream has anything to
 * decode: the API calls that change that wake it), and the others sleep until it,
 * or an API call with work for them (a push, a seek, a new stream), wakes them. A worker that
 * finds more streams wanting decoding than the one it takes wakes one more, which
 * does the same, so busy moments still get every worker. A worker that goes idle when a
 * stream needs a look before the poller wakes polls in its place. Workers with no decoding to
 * do render ahead for drawing surfaces that asked for it (cdg.c). */
static int decode_wanted_locked(fa_engine* e)
{
    struct fa_stream* s;
    for (s = e->streams; s; s = s->next)
        if (fa_stream_needs_work(s)) return 1;
    return 0;
}

/* Drawing work (helping a shared job, rendering ahead) may take every worker but
 * one, so one is always free to decode however long a frame takes: render-ahead runs
 * only with two or more workers (cdg.c), and a stream that needs audio never waits
 * for a frame to finish. Caller holds list_lock. */
static int render_room_locked(fa_engine* e)
{
    return e->render_workers + 1 < e->worker_count;
}

/* Takes part in the first job with items left and room for a helper, until it is
 * done or a stream wants decoding (the others finish it). Caller holds list_lock,
 * which is released while working. */
static int par_help(fa_engine* e)
{
    fa_par_job* j;
    int slot, i, stop = 0;
    if (!render_room_locked(e)) return 0;
    for (j = e->par; j; j = j->next_job)
        if (j->joined < j->slots && fa_load32(&j->next) < j->count) break;
    if (!j) return 0;
    slot = ++j->joined;
    j->helpers++;
    e->render_workers++;
    while (!stop && (i = fa_fetch_add32(&j->next, 1)) < j->count) {
        fa_mutex_unlock(&e->list_lock);
        j->run(j->ctx, i, slot);
        fa_mutex_lock(&e->list_lock);
        stop = decode_wanted_locked(e);
    }
    e->render_workers--;
    if (--j->helpers == 0) fa_cond_broadcast(&j->done);
    return 1;
}

/* The emptiest stream `wants` (fa_stream_needs_work, or before drawing work
 * fa_stream_wants_top_up: short of its full buffer, not only below the 3/4 that makes
 * it ask, so a long frame starts with full buffers) that nobody else is decoding,
 * returned with its decode_lock held, or NULL; `wanted` counts the streams that want
 * it. Caller holds list_lock. */
static struct fa_stream* pick_locked(fa_engine* e, int (*wants)(struct fa_stream*), int* wanted)
{
    struct fa_stream* s;
    struct fa_stream* pick = NULL;
    double best = 2.0;
    for (s = e->streams; s; s = s->next) {
        double fill;
        if (!wants(s)) continue;
        (*wanted)++;
        /* A pending seek first: its buffer is stale, however full. */
        fill = fa_load64(&s->seek_pending) >= 0 ? -1.0 : (double)fa_ring_readable(&s->ring) / (double)s->ring.capacity;
        if (fill >= best || !fa_mutex_trylock(&s->decode_lock)) continue;
        if (pick) fa_mutex_unlock(&pick->decode_lock);
        best = fill;
        pick = s;
    }
    return pick;
}

void fa_engine_parallel(fa_engine* e, fa_par_job* job)
{
    int i, shared = e && e->worker_count > 1 && job->slots > 0 && job->count > 1 && fa_cond_init(&job->done) == 0;
    fa_store32(&job->next, 0);
    job->joined = job->helpers = 0;
    if (shared) {
        fa_mutex_lock(&e->list_lock);
        job->next_job = e->par;
        e->par = job;
        fa_cond_broadcast(&e->work_cond);
        fa_mutex_unlock(&e->list_lock);
    }
    while ((i = fa_fetch_add32(&job->next, 1)) < job->count) job->run(job->ctx, i, 0);
    if (!shared) return;
    /* No one joins from here on; those who did finish the items they took. */
    fa_mutex_lock(&e->list_lock);
    {
        fa_par_job** pp;
        for (pp = &e->par; *pp; pp = &(*pp)->next_job)
            if (*pp == job) { *pp = job->next_job; break; }
    }
    while (job->helpers) fa_cond_wait_ms(&job->done, &e->list_lock, UINT32_MAX);
    fa_mutex_unlock(&e->list_lock);
    fa_cond_destroy(&job->done);
}

/* Top-ups (fa_stream_wants_top_up) a worker does before it takes drawing work: a bound,
 * so a stream whose top-up cannot move (waiting for its data) never keeps it spinning. */
#define FA_TOP_UP_TURNS 4

static void worker_main(void* arg)
{
    fa_engine* e = (fa_engine*)arg;
    int top_ups = 0;
    fa_thread_raise_for_audio();
    fa_mutex_lock(&e->list_lock);
    while (!fa_load32(&e->quit)) {
        struct fa_stream* pick;
        int wanted = 0, topping = 0;
        fa_event_collect_locked(e);  /* keeps the audio thread's event queues drained */
        pick = pick_locked(e, fa_stream_needs_work, &wanted);
        /* Drawing work waiting, and room for it: streams first. */
        if (!pick && top_ups < FA_TOP_UP_TURNS && render_room_locked(e) && (e->par || fa_load32(&e->cdg_render_count)) &&
            (pick = pick_locked(e, fa_stream_wants_top_up, &topping)) != NULL)
            top_ups++;
        if (pick) {
            /* Others want work too (or are some other worker's already): one more.
             * The poller taking work wakes one too, which then polls in its place, so
             * a slow source never leaves the others unwatched. */
            if ((wanted > 1 || !e->work_poller) && e->workers_idle > 0) fa_cond_signal(&e->work_cond);
            fa_mutex_unlock(&e->list_lock);
            /* Top up to full, in turns of at most half a buffer so one stream
             * cannot starve the others. */
            int64_t t0 = fa_monotonic_ns();
            int busy = !fa_stream_work(pick, pick->ring.capacity / 2);
            fa_mutex_unlock(&pick->decode_lock);
            fa_fetch_add64(&e->worker_busy_ns, fa_monotonic_ns() - t0);
            fa_mutex_lock(&e->list_lock);
            /* A seek waiting for an API call to finish: try again shortly. */
            if (busy) fa_cond_wait_ms(&e->work_cond, &e->list_lock, 1);
            continue;
        }
        /* No stream wants decoding: help with work being shared out, which someone
         * waits for, then a surface rendering ahead may want a frame (cdg.c). */
        top_ups = 0;
        {
            int64_t t0 = fa_monotonic_ns();
            if (par_help(e)) {
                fa_fetch_add64(&e->worker_busy_ns, fa_monotonic_ns() - t0);
                continue;
            }
        }
        if (fa_load32(&e->cdg_render_count) && render_room_locked(e)) {
            int64_t t0;
            int prio;
            e->render_workers++;
            fa_mutex_unlock(&e->list_lock);
            t0 = fa_monotonic_ns();
            /* Lower while it renders ahead, so decoding wins on a busy CPU. Not while
             * helping a shared job: its owner (the app's drawing thread, or a
             * render-ahead job) waits for the helpers. */
            prio = fa_thread_lower_priority();
            fa_cdg_render_one(e);
            fa_thread_restore_priority(prio);
            fa_fetch_add64(&e->worker_busy_ns, fa_monotonic_ns() - t0);
            fa_mutex_lock(&e->list_lock);
            e->render_workers--;
            continue;
        }
        e->workers_idle++;
        {
            /* The poller chose its sleep before this worker filled a stream (it may have seen
             * nothing to decode, and sleep 100 ms): a stream that needs a look sooner than that
             * would run dry, so this worker polls in its place. */
            uint32_t ms = poll_ms_locked(e);
            int64_t until = fa_monotonic_ns() + (int64_t)ms * 1000000;
            if (!e->work_poller || until < e->work_poll_until) {
                uint32_t turn = ++e->work_poll_turn;
                e->work_poller = 1;
                e->work_poll_until = until;
                fa_cond_wait_ms(&e->work_cond, &e->list_lock, ms);
                if (e->work_poll_turn == turn) {
                    int64_t late = fa_monotonic_ns() - until;
                    if (late > e->worker_late_ns) e->worker_late_ns = late;
                    e->work_poller = 0;
                }
            } else {
                fa_cond_wait_ms(&e->work_cond, &e->list_lock, UINT32_MAX);   /* until woken */
            }
        }
        e->workers_idle--;
    }
    fa_mutex_unlock(&e->list_lock);
}

void fa_event_thread_main(void* arg);

FA_API fa_result FA_CALL fa_engine_get_stats(fa_engine* engine, fa_engine_stats* out_stats)
{
    fa_engine_stats st;
    struct fa_device* d;
    struct fa_stream* s;
    int64_t now, busy;
    if (!engine || !out_stats || out_stats->struct_size < sizeof(uint32_t)) return FA_ERROR_INVALID_ARG;
    memset(&st, 0, sizeof(st));
    st.struct_size = sizeof(st);
    st.workers = engine->worker_count;
    now = fa_monotonic_ns();
    fa_mutex_lock(&engine->list_lock);
    for (d = engine->devices; d; d = d->next) {
        int64_t last = fa_load64(&d->cb_time);
        float peak = fa_load_float(&d->load_peak);
        st.devices++;
        /* A stopped or lost output keeps its last figures: it mixes nothing now. */
        if (last == 0 || now - last > 500000000) continue;
        st.audio_load += fa_load_float(&d->load);
        if (peak > st.audio_load_peak) st.audio_load_peak = peak;
    }
    for (s = engine->streams; s; s = s->next) st.attached_streams++;
    st.underruns = (uint32_t)fa_load32(&engine->underruns);
    /* Workers: over the time since the previous call (since the engine started, the
     * first time); calls closer together than 100 ms repeat the previous value. */
    busy = fa_load64(&engine->worker_busy_ns);
    if (now - engine->stats_at >= 100000000) {
        engine->stats_worker_load = (float)(100.0 * (double)(busy - engine->stats_busy_ns) / (double)(now - engine->stats_at));
        engine->stats_worker_late = (float)((double)engine->worker_late_ns / 1e6);
        engine->worker_late_ns = 0;
        engine->stats_at = now;
        engine->stats_busy_ns = busy;
    }
    st.worker_load = engine->stats_worker_load;
    st.worker_late_peak = engine->stats_worker_late;
    fa_mutex_unlock(&engine->list_lock);
    fa_copy_sized(out_stats, &st, sizeof(st));
    return FA_OK;
}

/* The app's temp directory gets a folder of FatzAudio's own, so the sweep never
 * touches the app's files. One that cannot be made now is tried again when a song
 * needs it (FA_ERROR_IO then). */
static fa_result temp_folder_prepare(fa_engine* e, const char* dir, int make_dir)
{
    size_t n = strlen(dir);
    int sep = dir[n - 1] == '/' || dir[n - 1] == '\\';
    char* folder = (char*)malloc(n + 40);
    if (!folder) return FA_ERROR_OUT_OF_MEMORY;
#if defined(_WIN32)
    snprintf(folder, n + 40, "%s%sfatzaudio-tmp", dir, sep ? "" : "/");
#else
    /* The OS directory is shared by every user (/tmp): one folder each, or the first
     * user's would lock the others out. The app's own directory is its own. */
    if (make_dir) snprintf(folder, n + 40, "%s%sfatzaudio-tmp", dir, sep ? "" : "/");
    else snprintf(folder, n + 40, "%s%sfatzaudio-tmp-%lu", dir, sep ? "" : "/", (unsigned long)getuid());
#endif
    /* Under the OS directory the folder is only made when a song needs it. */
    if (make_dir ? (fa_mkdir_utf8(dir) == 0 && fa_mkdir_utf8(folder) == 0) : 1) fa_temp_folder_sweep(folder);
    e->temp_folder = folder;
    return FA_OK;
}

/* Also the loudness cache, which keeps a copy of cache_directory. */
static void free_strings(fa_engine* e)
{
    fa_lcache_free(e->lcache);
    e->lcache = NULL;
    fa_acache_free(e->acache);
    e->acache = NULL;
    free((char*)e->config.cache_directory);
    free((char*)e->config.temp_directory);
    free(e->temp_folder);
}

FA_API fa_result FA_CALL fa_engine_create(const fa_engine_config* config, fa_engine** out_engine)
{
    fa_engine* e;
    ma_result r;
    uint32_t i, n;
    if (!out_engine) return FA_ERROR_INVALID_ARG;
    *out_engine = NULL;

    e = (fa_engine*)calloc(1, sizeof(*e));
    if (!e) return FA_ERROR_OUT_OF_MEMORY;
    fa_engine_config_init(&e->config);
    if (config && fa_read_sized(&e->config, config, sizeof(e->config), FA_V1(fa_engine_config)) != FA_OK) {
        free(e);
        return FA_ERROR_INVALID_ARG;
    }
    /* Keep our own copies: the caller's strings (marshalled ones, in .NET) may not outlive this call. */
    if (e->config.cache_directory && !e->config.cache_directory[0]) e->config.cache_directory = NULL;
    if (e->config.cache_directory) {
        e->config.cache_directory = fa_strdup(e->config.cache_directory);
        if (!e->config.cache_directory) { free(e); return FA_ERROR_OUT_OF_MEMORY; }
    } else if (!(e->config.flags & FA_ENGINE_NO_CACHE)) {
        /* Not set: the OS's per-user cache folder, so the cache works without any setup. */
        char os_dir[1024], dir[1100];
        if (fa_os_cache_dir(os_dir, sizeof(os_dir))) {
            snprintf(dir, sizeof(dir), "%s/FatzAudio", os_dir);
            e->config.cache_directory = fa_strdup(dir);
            if (!e->config.cache_directory) { free(e); return FA_ERROR_OUT_OF_MEMORY; }
            e->cache_default = 1;
        }
    }
    if (e->config.cache_directory) {
        /* The whole path, not one level. A folder that cannot be made is not an error of the engine
         * (it is only a cache), but fa_engine_get_cache_info reports it. */
        if (fa_mkdirs_utf8(e->config.cache_directory) != 0) e->cache_dir_failed = 1;
        e->lcache = fa_lcache_new(e->config.cache_directory);   /* read on first use */
    }
    if (!(e->config.flags & FA_ENGINE_NO_ARCHIVE_CACHE))   /* out of memory: no cache, nothing else lost */
        e->acache = fa_acache_new(e->config.archive_cache_seconds, e->config.zip_memory_limit_mb
                                                                       ? (uint64_t)e->config.zip_memory_limit_mb << 20
                                                                       : FA_ZIP_DEFAULT_MEMORY_LIMIT);
    if (e->config.temp_directory && e->config.temp_directory[0]) {
        e->config.temp_directory = fa_strdup(e->config.temp_directory);
        if (!e->config.temp_directory || temp_folder_prepare(e, e->config.temp_directory, 1) != FA_OK) { free_strings(e); free(e); return FA_ERROR_OUT_OF_MEMORY; }
    } else {
        /* No folder from the app: the OS's temp directory, so a big song just works.
         * The OS directory itself is not made; its fatzaudio-tmp folder is, and swept. */
        char os_dir[1024];
        e->config.temp_directory = NULL;
        if (!(e->config.flags & FA_ENGINE_NO_TEMP_FILES) && fa_os_temp_dir(os_dir, sizeof(os_dir)) &&
            temp_folder_prepare(e, os_dir, 0) != FA_OK) { free_strings(e); free(e); return FA_ERROR_OUT_OF_MEMORY; }
    }

    if (ma_mutex_init(&e->lock) != MA_SUCCESS) { free_strings(e); free(e); return FA_ERROR_GENERIC; }
    if (fa_mutex_init(&e->scan_lock) != 0) { ma_mutex_uninit(&e->lock); free_strings(e); free(e); return FA_ERROR_GENERIC; }
    if (fa_cond_init(&e->scan_cond) != 0) {
        fa_mutex_destroy(&e->scan_lock); ma_mutex_uninit(&e->lock); free_strings(e); free(e);
        return FA_ERROR_GENERIC;
    }
    e->stats_at = fa_monotonic_ns();
    fa_store32(&e->norm_mode, FA_NORMALIZE_OFF);
    fa_store_float(&e->norm_target, -16.0f);
    fa_store_float(&e->norm_prov_boost, 12.0f);
    fa_store32(&e->norm_start_wait_ms, 200);
    fa_store32(&e->limiter_mode, FA_LIMITER_AUTO);
    fa_store_float(&e->limiter_ceiling, -1.0f);
    if (fa_mutex_init(&e->list_lock) != 0 || fa_mutex_init(&e->system_soundfont_lock) != 0 || fa_cond_init(&e->work_cond) != 0 ||
        fa_wake_init(&e->event_wake) != 0) {
        fa_wake_destroy(&e->event_wake); fa_cond_destroy(&e->work_cond); fa_mutex_destroy(&e->list_lock);
        fa_mutex_destroy(&e->system_soundfont_lock);
        fa_cond_destroy(&e->scan_cond); fa_mutex_destroy(&e->scan_lock);
        ma_mutex_uninit(&e->lock);
        free_strings(e); free(e);
        return FA_ERROR_GENERIC;
    }
    if (e->config.flags & FA_ENGINE_NULL_OUTPUT) {
        ma_backend null_backend = ma_backend_null;
        r = ma_context_init(&null_backend, 1, NULL, &e->context);
    } else {
        r = ma_context_init(NULL, 0, NULL, &e->context);
    }
    if (r != MA_SUCCESS) {
        fa_wake_destroy(&e->event_wake); fa_cond_destroy(&e->work_cond); fa_mutex_destroy(&e->list_lock);
        fa_mutex_destroy(&e->system_soundfont_lock);
        fa_cond_destroy(&e->scan_cond); fa_mutex_destroy(&e->scan_lock);
        ma_mutex_uninit(&e->lock);
        free_strings(e); free(e);
        return FA_ERROR_DEVICE;
    }

    n = e->config.worker_threads;
    if (n == 0) n = fa_cpu_count();
    if (n > FA_MAX_WORKERS) n = FA_MAX_WORKERS;
    for (i = 0; i < n; i++) {
        if (fa_thread_create(&e->workers[i], worker_main, e) != 0) break;
        /* Under list_lock: running workers read it (render_room_locked). */
        fa_mutex_lock(&e->list_lock);
        e->worker_count++;
        fa_mutex_unlock(&e->list_lock);
    }
    if (e->worker_count == 0 || fa_thread_create(&e->event_thread, fa_event_thread_main, e) != 0) {
        fa_engine_destroy(e);
        return FA_ERROR_GENERIC;
    }
    *out_engine = e;
    return FA_OK;
}

void fa_engine_free(fa_engine* e)
{
    ma_context_uninit(&e->context);
    ma_mutex_uninit(&e->lock);
    fa_cond_destroy(&e->scan_cond);
    fa_mutex_destroy(&e->scan_lock);
    fa_wake_destroy(&e->event_wake);
    fa_cond_destroy(&e->work_cond);
    fa_mutex_destroy(&e->list_lock);
    fa_mutex_destroy(&e->system_soundfont_lock);
    free(e->pending);
    free_strings(e);
    fa_soundfont_release(e->soundfont);
    fa_soundfont_release(e->system_soundfont);
    free(e);
}

FA_API void FA_CALL fa_engine_destroy(fa_engine* engine)
{
    uint32_t i;
    int on_event_thread;
    if (!engine) return;
    /* Devices left open would keep calling into freed streams: close them first. */
    while (engine->devices) fa_device_close(engine->devices);

    on_event_thread = engine->event_thread.impl &&
        (int64_t)fa_thread_current_id() == fa_load64(&engine->event_thread_id);
    fa_store32(&engine->quit, 1);
    fa_mutex_lock(&engine->list_lock);
    if (on_event_thread) engine->destroy_on_event_thread = 1;
    fa_cond_broadcast(&engine->work_cond);
    fa_wake_signal(&engine->event_wake);
    fa_mutex_unlock(&engine->list_lock);
    for (i = 0; i < engine->worker_count; i++) fa_thread_join(&engine->workers[i]);
    fa_scan_shutdown(engine);
    if (on_event_thread) {
        /* Called from an event callback: the event thread cannot join itself. It
         * finishes delivering, then frees the engine as it exits. */
        fa_thread_detach(&engine->event_thread);
        return;
    }
    fa_thread_join(&engine->event_thread); /* delivers what is queued and frees closed streams */
    fa_engine_free(engine);
}
